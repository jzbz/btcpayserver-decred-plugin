using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BTCPayServer.Plugins.Decred.Services;

public sealed class DecredRateProvider : IRateProvider
{
    public const string ProviderId = "decred";
    public const string HttpClientName = "DCRrates";
    internal const int DefaultMaxResponseBytes = 1024 * 1024;

    // 5 sources * 3.5s = 17.5s worst-case total, fitting within BTCPay's
    // 20-second RatesHostedService refresh budget while bounding both header
    // and response-body reads.
    internal static readonly TimeSpan DefaultPerSourceTimeout = TimeSpan.FromSeconds(3.5);

    public const string KrakenTickerUrl = "https://api.kraken.com/0/public/Ticker?pair=DCRUSD,XXBTZUSD";
    public const string CoinGeckoPriceUrl = "https://api.coingecko.com/api/v3/simple/price?ids=decred&vs_currencies=usd,btc";
    public const string CoinPaprikaTickerUrl = "https://api.coinpaprika.com/v1/tickers/dcr-decred?quotes=USD,BTC";
    public const string KuCoinDcrUsdtUrl = "https://api.kucoin.com/api/v1/market/orderbook/level1?symbol=DCR-USDT";
    public const string KuCoinBtcUsdtUrl = "https://api.kucoin.com/api/v1/market/orderbook/level1?symbol=BTC-USDT";
    public const string GateIoDcrUsdtUrl = "https://api.gateio.ws/api/v4/spot/tickers?currency_pair=DCR_USDT";
    public const string GateIoBtcUsdtUrl = "https://api.gateio.ws/api/v4/spot/tickers?currency_pair=BTC_USDT";

    static readonly CurrencyPair DcrUsdPair = new("DCR", "USD");
    static readonly CurrencyPair DcrBtcPair = new("DCR", "BTC");

    readonly IHttpClientFactory _httpClientFactory;
    readonly ILogger<DecredRateProvider> _logger;
    readonly int _maxResponseBytes;
    readonly TimeSpan _perSourceTimeout;

    public DecredRateProvider(IHttpClientFactory httpClientFactory, ILogger<DecredRateProvider>? logger = null)
        : this(httpClientFactory, logger, DefaultMaxResponseBytes, DefaultPerSourceTimeout)
    {
    }

    internal DecredRateProvider(
        IHttpClientFactory httpClientFactory,
        ILogger<DecredRateProvider>? logger,
        int maxResponseBytes,
        TimeSpan? perSourceTimeout = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        var resolvedTimeout = perSourceTimeout ?? DefaultPerSourceTimeout;
        if (resolvedTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(perSourceTimeout));

        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _logger = logger ?? NullLogger<DecredRateProvider>.Instance;
        _maxResponseBytes = maxResponseBytes;
        _perSourceTimeout = resolvedTimeout;
    }

    public RateSourceInfo RateSourceInfo => new(
        ProviderId,
        "Decred (Kraken / Fallbacks)",
        KrakenTickerUrl);

    public async Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = _httpClientFactory.CreateClient(HttpClientName);

        (string Name, bool IsUsdtProxy, Func<HttpClient, CancellationToken, Task<PairRate[]>> Fetch)[] sources =
        [
            ("Kraken", false, FetchKrakenAsync),
            ("CoinGecko", false, FetchCoinGeckoAsync),
            ("CoinPaprika", false, FetchCoinPaprikaAsync),
            ("KuCoin", true, FetchKuCoinAsync),
            ("Gate.io", true, FetchGateIoAsync)
        ];

        List<string>? errors = null;
        for (var i = 0; i < sources.Length; i++)
        {
            var (name, isUsdtProxy, fetch) = sources[i];
            cancellationToken.ThrowIfCancellationRequested();
            using var sourceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sourceCts.CancelAfter(_perSourceTimeout);
            try
            {
                var rates = await fetch(client, sourceCts.Token);
                if (rates.Length > 0)
                {
                    if (isUsdtProxy)
                    {
                        _logger.LogWarning(
                            "Fetched DCR rates from USDT-proxy fallback source {RateSource} after primary USD sources failed",
                            name);
                    }
                    else if (i > 0)
                    {
                        _logger.LogInformation(
                            "Fetched DCR rates from fallback source {RateSource} after primary source failed",
                            name);
                    }
                    return rates;
                }

                (errors ??= []).Add($"{name}: returned no rates");
                _logger.LogWarning("Rate source {RateSource} returned no DCR rates", name);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (sourceCts.IsCancellationRequested)
            {
                (errors ??= []).Add($"{name}: timed out after {_perSourceTimeout.TotalSeconds:0.#}s");
                _logger.LogWarning(ex, "Timed out fetching DCR rates from {RateSource} after {TimeoutSeconds}s",
                    name, _perSourceTimeout.TotalSeconds);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add($"{name}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to fetch DCR rates from {RateSource}", name);
            }
        }

        throw new InvalidOperationException(
            $"Unable to fetch DCR rates from any configured source ({string.Join("; ", errors ?? [])}).");
    }

    async Task<PairRate[]> FetchKrakenAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync(client, KrakenTickerUrl, cancellationToken);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("Kraken response root must be a JSON object.");

        if (root.TryGetProperty("error", out var errorProp) &&
            errorProp.ValueKind == JsonValueKind.Array &&
            errorProp.GetArrayLength() > 0)
        {
            var messages = errorProp.EnumerateArray().Select(e => e.ToString());
            throw new InvalidOperationException($"Kraken API error: {string.Join(", ", messages)}");
        }

        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            throw new FormatException("Kraken response missing result object.");

        if (!result.TryGetProperty("DCRUSD", out var dcrTicker))
            throw new FormatException("Kraken response missing DCRUSD ticker.");

        if (!result.TryGetProperty("XXBTZUSD", out var btcTicker) &&
            !result.TryGetProperty("XBTUSD", out btcTicker))
            throw new FormatException("Kraken response missing XXBTZUSD ticker.");

        var dcrUsd = ParseKrakenBidAsk(dcrTicker, "Kraken DCRUSD");
        var btcUsd = ParseKrakenBidAsk(btcTicker, "Kraken XXBTZUSD");
        return CreateCrossRatePairRates(dcrUsd, btcUsd);
    }

    static BidAsk ParseKrakenBidAsk(JsonElement ticker, string label)
    {
        if (ticker.ValueKind != JsonValueKind.Object ||
            !ticker.TryGetProperty("b", out var bidArray) || bidArray.ValueKind != JsonValueKind.Array || bidArray.GetArrayLength() == 0 ||
            !ticker.TryGetProperty("a", out var askArray) || askArray.ValueKind != JsonValueKind.Array || askArray.GetArrayLength() == 0 ||
            !TryReadPositiveDecimal(bidArray[0], out var bid) ||
            !TryReadPositiveDecimal(askArray[0], out var ask))
        {
            throw new FormatException($"Invalid {label} ticker payload.");
        }

        return CreateValidatedBidAsk(bid, ask, label);
    }

    async Task<PairRate[]> FetchCoinGeckoAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync(client, CoinGeckoPriceUrl, cancellationToken);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("decred", out var decred) || decred.ValueKind != JsonValueKind.Object ||
            !decred.TryGetProperty("usd", out var usdEl) || !TryReadPositiveDecimal(usdEl, out var usd) ||
            !decred.TryGetProperty("btc", out var btcEl) || !TryReadPositiveDecimal(btcEl, out var btc))
        {
            throw new FormatException("Invalid CoinGecko response payload.");
        }

        return
        [
            new PairRate(DcrUsdPair, new BidAsk(usd)),
            new PairRate(DcrBtcPair, new BidAsk(btc))
        ];
    }

    async Task<PairRate[]> FetchCoinPaprikaAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync(client, CoinPaprikaTickerUrl, cancellationToken);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("quotes", out var quotes) || quotes.ValueKind != JsonValueKind.Object ||
            !quotes.TryGetProperty("USD", out var usdQuote) || usdQuote.ValueKind != JsonValueKind.Object ||
            !usdQuote.TryGetProperty("price", out var usdEl) || !TryReadPositiveDecimal(usdEl, out var usd) ||
            !quotes.TryGetProperty("BTC", out var btcQuote) || btcQuote.ValueKind != JsonValueKind.Object ||
            !btcQuote.TryGetProperty("price", out var btcEl) || !TryReadPositiveDecimal(btcEl, out var btc))
        {
            throw new FormatException("Invalid CoinPaprika response payload.");
        }

        return
        [
            new PairRate(DcrUsdPair, new BidAsk(usd)),
            new PairRate(DcrBtcPair, new BidAsk(btc))
        ];
    }

    // KuCoin and Gate.io only list USDT pairs (not fiat USD). As 4th/5th
    // emergency fallbacks behind three USD sources, USDT is treated as a USD
    // proxy for DCR_USD while DCR_BTC cancels USDT out cleanly.
    async Task<PairRate[]> FetchKuCoinAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var dcrTask = FetchKuCoinTickerAsync(client, KuCoinDcrUsdtUrl, "KuCoin DCR-USDT", cancellationToken);
        var btcTask = FetchKuCoinTickerAsync(client, KuCoinBtcUsdtUrl, "KuCoin BTC-USDT", cancellationToken);
        await Task.WhenAll(dcrTask, btcTask);
        return CreateCrossRatePairRates(await dcrTask, await btcTask);
    }

    async Task<BidAsk> FetchKuCoinTickerAsync(
        HttpClient client, string url, string label, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync(client, url, cancellationToken);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("code", out var codeEl) || codeEl.ValueKind != JsonValueKind.String ||
            !string.Equals(codeEl.GetString(), "200000", StringComparison.Ordinal) ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("bestBid", out var bidEl) || !TryReadPositiveDecimal(bidEl, out var bid) ||
            !data.TryGetProperty("bestAsk", out var askEl) || !TryReadPositiveDecimal(askEl, out var ask))
        {
            throw new FormatException($"Invalid {label} ticker payload.");
        }

        return CreateValidatedBidAsk(bid, ask, label);
    }

    async Task<PairRate[]> FetchGateIoAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var dcrTask = FetchGateIoTickerAsync(client, GateIoDcrUsdtUrl, "DCR_USDT", cancellationToken);
        var btcTask = FetchGateIoTickerAsync(client, GateIoBtcUsdtUrl, "BTC_USDT", cancellationToken);
        await Task.WhenAll(dcrTask, btcTask);
        return CreateCrossRatePairRates(await dcrTask, await btcTask);
    }

    async Task<BidAsk> FetchGateIoTickerAsync(
        HttpClient client, string url, string expectedPair, CancellationToken cancellationToken)
    {
        using var doc = await GetJsonAsync(client, url, cancellationToken);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
            throw new FormatException($"Invalid Gate.io {expectedPair} response payload.");

        JsonElement? matched = null;
        foreach (var entry in root.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object &&
                entry.TryGetProperty("currency_pair", out var pairEl) &&
                pairEl.ValueKind == JsonValueKind.String &&
                string.Equals(pairEl.GetString(), expectedPair, StringComparison.OrdinalIgnoreCase))
            {
                matched = entry;
                break;
            }
        }

        if (matched is not JsonElement ticker ||
            !ticker.TryGetProperty("highest_bid", out var bidEl) || !TryReadPositiveDecimal(bidEl, out var bid) ||
            !ticker.TryGetProperty("lowest_ask", out var askEl) || !TryReadPositiveDecimal(askEl, out var ask))
        {
            throw new FormatException($"Invalid Gate.io {expectedPair} ticker payload.");
        }

        return CreateValidatedBidAsk(bid, ask, $"Gate.io {expectedPair}");
    }

    async Task<JsonDocument> GetJsonAsync(
        HttpClient client, string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        // Enforce the byte cap on the decompressed stream so neither oversized
        // responses nor gzip/brotli decompression bombs can exhaust host memory.
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            long totalRead = 0;
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken);
                if (read == 0)
                    break;

                totalRead += read;
                if (totalRead > _maxResponseBytes)
                    throw new FormatException(
                        $"Rate response from {url} exceeded maximum size of {_maxResponseBytes} bytes.");

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    static PairRate[] CreateCrossRatePairRates(BidAsk dcrUsd, BidAsk btcUsd)
    {
        var dcrBtc = CreateValidatedBidAsk(
            dcrUsd.Bid / btcUsd.Ask,
            dcrUsd.Ask / btcUsd.Bid,
            "DCR/BTC cross");
        return
        [
            new PairRate(DcrUsdPair, dcrUsd),
            new PairRate(DcrBtcPair, dcrBtc)
        ];
    }

    static BidAsk CreateValidatedBidAsk(decimal bid, decimal ask, string label)
    {
        if (bid <= 0m || ask <= 0m || bid > ask)
            throw new FormatException($"Invalid {label} bid/ask ({bid}/{ask}).");

        return new BidAsk(bid, ask);
    }

    static bool TryReadPositiveDecimal(JsonElement element, out decimal value)
    {
        string? raw = element.ValueKind switch
        {
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.String => element.GetString(),
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(raw) &&
            decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            value > 0m)
        {
            return true;
        }

        value = 0m;
        return false;
    }
}
