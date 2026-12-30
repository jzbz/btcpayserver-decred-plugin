using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.Services;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class DecredRateProviderTests
{
    sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public string LastRequestedClientName { get; private set; }

        public HttpClient CreateClient(string name)
        {
            LastRequestedClientName = name;
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    static DecredRateProvider CreateProvider(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        out StubHttpClientFactory factory)
    {
        factory = new StubHttpClientFactory(new StubHttpMessageHandler(handler));
        return new DecredRateProvider(factory);
    }

    static DecredRateProvider CreateProvider(
        Func<HttpRequestMessage, HttpResponseMessage> handler,
        out StubHttpClientFactory factory)
        => CreateProvider((req, _) => Task.FromResult(handler(req)), out factory);

    static PairRate FindPair(PairRate[] rates, string left, string right)
        => rates.Single(r => r.CurrencyPair == new CurrencyPair(left, right));

    const string ValidKrakenJson =
        """{"error":[],"result":{"DCRUSD":{"a":["7.4110000","4","4.000"],"b":["7.4060000","2","2.000"]},"XXBTZUSD":{"a":["50010.00000","1","1.000"],"b":["50000.00000","1","1.000"]}}}""";

    const string ValidCoinGeckoJson =
        """{"decred":{"usd":7.39,"btc":0.00015659}}""";

    const string ValidCoinPaprikaJson =
        """{"id":"dcr-decred","quotes":{"USD":{"price":7.3869},"BTC":{"price":0.00015661}}}""";

    const string ValidKuCoinDcrJson =
        """{"code":"200000","data":{"bestBid":"7.29","bestAsk":"7.38"}}""";

    const string ValidKuCoinBtcJson =
        """{"code":"200000","data":{"bestBid":"47139.7","bestAsk":"47141.9"}}""";

    const string ValidGateIoDcrJson =
        """[{"currency_pair":"DCR_USDT","highest_bid":"7.292","lowest_ask":"7.331"}]""";

    const string ValidGateIoBtcJson =
        """[{"currency_pair":"BTC_USDT","highest_bid":"47211.7","lowest_ask":"47211.8"}]""";

    [UnitTest]
    public static async Task GetRatesAsync_KrakenPrimary_ReturnsDcrUsdAndDerivedDcrBtc()
    {
        var requestedUrls = new List<string>();
        string acceptHeader = null;
        var provider = CreateProvider(req =>
        {
            requestedUrls.Add(req.RequestUri!.AbsoluteUri);
            acceptHeader = req.Headers.Accept.ToString();
            return StubHttpMessageHandler.JsonResponse(ValidKrakenJson);
        }, out var factory);

        var rates = await provider.GetRatesAsync(CancellationToken.None);

        Assert.Equal(DecredRateProvider.HttpClientName, factory.LastRequestedClientName);
        Assert.Equal(1, requestedUrls.Count);
        Assert.Equal(DecredRateProvider.KrakenTickerUrl, requestedUrls[0]);
        Assert.Contains("application/json", acceptHeader);

        var dcrUsd = FindPair(rates, "DCR", "USD");
        Assert.Equal(7.406m, dcrUsd.BidAsk.Bid);
        Assert.Equal(7.411m, dcrUsd.BidAsk.Ask);

        var dcrBtc = FindPair(rates, "DCR", "BTC");
        Assert.Equal(7.406m / 50010m, dcrBtc.BidAsk.Bid);
        Assert.Equal(7.411m / 50000m, dcrBtc.BidAsk.Ask);
        Assert.True(dcrBtc.BidAsk.Bid <= dcrBtc.BidAsk.Ask);
    }

    [UnitTest]
    public static async Task GetRatesAsync_KrakenApiError_FallsBackToCoinGecko()
    {
        var requestedUrls = new List<string>();
        var provider = CreateProvider(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);
            if (url == DecredRateProvider.KrakenTickerUrl)
                return StubHttpMessageHandler.JsonResponse("""{"error":["EQuery:Unknown asset pair"],"result":{}}""");
            if (url == DecredRateProvider.CoinGeckoPriceUrl)
                return StubHttpMessageHandler.JsonResponse(ValidCoinGeckoJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }, out _);

        var rates = await provider.GetRatesAsync(CancellationToken.None);

        Assert.Equal(2, requestedUrls.Count);
        Assert.Equal(DecredRateProvider.KrakenTickerUrl, requestedUrls[0]);
        Assert.Equal(DecredRateProvider.CoinGeckoPriceUrl, requestedUrls[1]);

        var dcrUsd = FindPair(rates, "DCR", "USD");
        Assert.Equal(7.39m, dcrUsd.BidAsk.Bid);
        Assert.Equal(7.39m, dcrUsd.BidAsk.Ask);

        var dcrBtc = FindPair(rates, "DCR", "BTC");
        Assert.Equal(0.00015659m, dcrBtc.BidAsk.Bid);
        Assert.Equal(0.00015659m, dcrBtc.BidAsk.Ask);
    }

    [UnitTest]
    public static async Task GetRatesAsync_KrakenAndCoinGeckoFail_FallsBackToCoinPaprika()
    {
        var requestedUrls = new List<string>();
        var provider = CreateProvider(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);
            if (url == DecredRateProvider.KrakenTickerUrl)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (url == DecredRateProvider.CoinGeckoPriceUrl)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (url == DecredRateProvider.CoinPaprikaTickerUrl)
                return StubHttpMessageHandler.JsonResponse(ValidCoinPaprikaJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }, out _);

        var rates = await provider.GetRatesAsync(CancellationToken.None);

        Assert.Equal(3, requestedUrls.Count);
        Assert.Equal(DecredRateProvider.CoinPaprikaTickerUrl, requestedUrls[2]);
        Assert.Equal(7.3869m, FindPair(rates, "DCR", "USD").BidAsk.Bid);
        Assert.Equal(0.00015661m, FindPair(rates, "DCR", "BTC").BidAsk.Bid);
    }

    [UnitTest]
    public static async Task GetRatesAsync_AggregatorsFail_FallsBackToKuCoin()
    {
        var requestedUrls = new List<string>();
        var provider = CreateProvider(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            lock (requestedUrls)
                requestedUrls.Add(url);
            if (url == DecredRateProvider.KuCoinDcrUsdtUrl)
                return StubHttpMessageHandler.JsonResponse(ValidKuCoinDcrJson);
            if (url == DecredRateProvider.KuCoinBtcUsdtUrl)
                return StubHttpMessageHandler.JsonResponse(ValidKuCoinBtcJson);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }, out _);

        var rates = await provider.GetRatesAsync(CancellationToken.None);

        Assert.Equal(5, requestedUrls.Count);
        Assert.True(requestedUrls.Contains(DecredRateProvider.KuCoinDcrUsdtUrl));
        Assert.True(requestedUrls.Contains(DecredRateProvider.KuCoinBtcUsdtUrl));

        var dcrUsd = FindPair(rates, "DCR", "USD");
        Assert.Equal(7.29m, dcrUsd.BidAsk.Bid);
        Assert.Equal(7.38m, dcrUsd.BidAsk.Ask);

        var dcrBtc = FindPair(rates, "DCR", "BTC");
        Assert.Equal(7.29m / 47141.9m, dcrBtc.BidAsk.Bid);
        Assert.Equal(7.38m / 47139.7m, dcrBtc.BidAsk.Ask);
    }

    [UnitTest]
    public static async Task GetRatesAsync_KuCoinReturnsNullData_FallsBackToGateIo()
    {
        var requestedUrls = new List<string>();
        var provider = CreateProvider(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            lock (requestedUrls)
                requestedUrls.Add(url);
            if (url == DecredRateProvider.KuCoinDcrUsdtUrl)
                return StubHttpMessageHandler.JsonResponse("""{"code":"200000","data":null}""");
            if (url == DecredRateProvider.GateIoDcrUsdtUrl)
                return StubHttpMessageHandler.JsonResponse(ValidGateIoDcrJson);
            if (url == DecredRateProvider.GateIoBtcUsdtUrl)
                return StubHttpMessageHandler.JsonResponse(ValidGateIoBtcJson);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }, out _);

        var rates = await provider.GetRatesAsync(CancellationToken.None);

        Assert.True(requestedUrls.Contains(DecredRateProvider.GateIoDcrUsdtUrl));
        Assert.True(requestedUrls.Contains(DecredRateProvider.GateIoBtcUsdtUrl));

        var dcrUsd = FindPair(rates, "DCR", "USD");
        Assert.Equal(7.292m, dcrUsd.BidAsk.Bid);
        Assert.Equal(7.331m, dcrUsd.BidAsk.Ask);

        var dcrBtc = FindPair(rates, "DCR", "BTC");
        Assert.Equal(7.292m / 47211.8m, dcrBtc.BidAsk.Bid);
        Assert.Equal(7.331m / 47211.7m, dcrBtc.BidAsk.Ask);
    }

    [UnitTest]
    public static async Task GetRatesAsync_RejectsCrossedBookZeroAndNegativeRates_FallsBack()
    {
        var provider = CreateProvider(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url == DecredRateProvider.KrakenTickerUrl)
                return StubHttpMessageHandler.JsonResponse(
                    """{"error":[],"result":{"DCRUSD":{"a":["7.0"],"b":["8.0"]},"XXBTZUSD":{"a":["50000"],"b":["49999"]}}}""");
            if (url == DecredRateProvider.CoinGeckoPriceUrl)
                return StubHttpMessageHandler.JsonResponse("""{"decred":{"usd":0,"btc":0.00015}}""");
            if (url == DecredRateProvider.CoinPaprikaTickerUrl)
                return StubHttpMessageHandler.JsonResponse("""{"quotes":{"USD":{"price":7.4},"BTC":{"price":-0.0001}}}""");
            if (url == DecredRateProvider.KuCoinDcrUsdtUrl)
                return StubHttpMessageHandler.JsonResponse("""{"code":"400000","data":{"bestBid":"7.29","bestAsk":"7.38"}}""");
            if (url == DecredRateProvider.GateIoDcrUsdtUrl)
                return StubHttpMessageHandler.JsonResponse(ValidGateIoDcrJson);
            if (url == DecredRateProvider.GateIoBtcUsdtUrl)
                return StubHttpMessageHandler.JsonResponse(ValidGateIoBtcJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }, out _);

        var rates = await provider.GetRatesAsync(CancellationToken.None);

        Assert.Equal(7.292m, FindPair(rates, "DCR", "USD").BidAsk.Bid);
        Assert.Equal(7.331m, FindPair(rates, "DCR", "USD").BidAsk.Ask);
    }

    [UnitTest]
    public static async Task GetRatesAsync_HttpClientTimeout_FallsBackInsteadOfAborting()
    {
        var requestedUrls = new List<string>();
        var provider = CreateProvider((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);
            if (url == DecredRateProvider.KrakenTickerUrl)
                throw new TaskCanceledException("Simulated HttpClient timeout");
            if (url == DecredRateProvider.CoinGeckoPriceUrl)
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(ValidCoinGeckoJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }, out _);

        var rates = await provider.GetRatesAsync(CancellationToken.None);

        Assert.Equal(2, requestedUrls.Count);
        Assert.Equal(7.39m, FindPair(rates, "DCR", "USD").BidAsk.Bid);
    }

    [UnitTest]
    public static async Task GetRatesAsync_CallerCancellation_PropagatesImmediately()
    {
        using var cts = new CancellationTokenSource();
        var requestedUrls = new List<string>();
        var provider = CreateProvider((req, ct) =>
        {
            requestedUrls.Add(req.RequestUri!.AbsoluteUri);
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(ValidKrakenJson));
        }, out _);

        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.GetRatesAsync(cts.Token));
        Assert.Equal(1, requestedUrls.Count);
    }

    [UnitTest]
    public static async Task GetRatesAsync_AllSourcesFail_ThrowsWithSourceSummary()
    {
        var provider = CreateProvider(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), out _);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetRatesAsync(CancellationToken.None));
        Assert.Contains("Kraken", ex.Message);
        Assert.Contains("CoinGecko", ex.Message);
        Assert.Contains("CoinPaprika", ex.Message);
        Assert.Contains("KuCoin", ex.Message);
        Assert.Contains("Gate.io", ex.Message);
    }

    [UnitTest]
    public static async Task GetRatesAsync_OversizedResponse_RejectedAndFallsBackToNextSource()
    {
        var oversizedKraken = ValidKrakenJson + new string(' ', 512);
        var requestedUrls = new System.Collections.Generic.List<string>();
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);
            if (url == DecredRateProvider.KrakenTickerUrl)
                return StubHttpMessageHandler.JsonResponse(oversizedKraken);
            if (url == DecredRateProvider.CoinGeckoPriceUrl)
                return StubHttpMessageHandler.JsonResponse(ValidCoinGeckoJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var provider = new DecredRateProvider(factory, logger: null, maxResponseBytes: 300);
        var rates = await provider.GetRatesAsync(CancellationToken.None);

        Assert.Equal(2, requestedUrls.Count);
        Assert.Equal(DecredRateProvider.KrakenTickerUrl, requestedUrls[0]);
        Assert.Equal(DecredRateProvider.CoinGeckoPriceUrl, requestedUrls[1]);
        Assert.Equal(7.39m, FindPair(rates, "DCR", "USD").BidAsk.Bid);
    }

    [UnitTest]
    public static void DefaultRateRules_ResolveDirectUsdBtcAndCrossFiatViaPreferredExchange()
    {
        var services = new ServiceCollection();
        new DecredPlugin().Execute(services);
        services.AddSingleton<DefaultRules>(new DefaultRules.Recommendation("USD", "kraken")
        {
            Order = DefaultRules.HardcodedRecommendedExchangeOrder
        });
        services.AddSingleton<DefaultRules>(new DefaultRules.Recommendation("EUR", "kraken")
        {
            Order = DefaultRules.HardcodedRecommendedExchangeOrder
        });
        services.AddSingleton<DefaultRules>(new DefaultRules.Recommendation("JPY", "bitbank")
        {
            Order = DefaultRules.HardcodedRecommendedExchangeOrder
        });

        using var sp = services.BuildServiceProvider();
        var defaultRules = new DefaultRulesCollection(sp.GetServices<DefaultRules>());

        // Default consolidated rules
        var consolidated = defaultRules.Consolidated;
        Assert.Equal("decred(DCR_USD)", consolidated.GetRuleFor(new CurrencyPair("DCR", "USD")).ToString());
        Assert.Equal("decred(DCR_BTC)", consolidated.GetRuleFor(new CurrencyPair("DCR", "BTC")).ToString());
        Assert.Equal("decred(DCR_BTC) * kraken(BTC_EUR)", consolidated.GetRuleFor(new CurrencyPair("DCR", "EUR")).ToString());
        Assert.Equal("decred(DCR_BTC) * bitbank(BTC_JPY)", consolidated.GetRuleFor(new CurrencyPair("DCR", "JPY")).ToString());
        Assert.Equal("1 / decred(DCR_USD)", consolidated.GetRuleFor(new CurrencyPair("USD", "DCR")).ToString());

        // Explicit preferred exchange overrides BTC_<fiat> leg while preserving decred(...) for DCR
        var coinbaseRules = defaultRules.WithPreferredExchange("coinbasepro");
        Assert.Equal("decred(DCR_USD)", coinbaseRules.GetRuleFor(new CurrencyPair("DCR", "USD")).ToString());
        Assert.Equal("decred(DCR_BTC)", coinbaseRules.GetRuleFor(new CurrencyPair("DCR", "BTC")).ToString());
        Assert.Equal("decred(DCR_BTC) * coinbasepro(BTC_EUR)", coinbaseRules.GetRuleFor(new CurrencyPair("DCR", "EUR")).ToString());

        // End-to-end numeric evaluation for DCR_USD and DCR_EUR
        var usdRule = consolidated.GetRuleFor(new CurrencyPair("DCR", "USD"));
        usdRule.ExchangeRates.SetRate("decred", new CurrencyPair("DCR", "USD"), new BidAsk(7.40m, 7.42m));
        Assert.True(usdRule.Reevaluate());
        Assert.Equal(7.40m, usdRule.BidAsk!.Bid);
        Assert.Equal(7.42m, usdRule.BidAsk!.Ask);

        var eurRule = consolidated.GetRuleFor(new CurrencyPair("DCR", "EUR"));
        eurRule.ExchangeRates.SetRate("decred", new CurrencyPair("DCR", "BTC"), new BidAsk(0.00015m, 0.00016m));
        eurRule.ExchangeRates.SetRate("kraken", new CurrencyPair("BTC", "EUR"), new BidAsk(40000m, 40100m));
        Assert.True(eurRule.Reevaluate());
        Assert.Equal(6.0m, eurRule.BidAsk!.Bid);
        Assert.Equal(6.416m, eurRule.BidAsk!.Ask);
    }

    [UnitTest]
    public static void Execute_RegistersDecredRateProviderAndStrictTlsHttpClient()
    {
        var oldUri = Environment.GetEnvironmentVariable("BTCPAY_DCR_WALLET_URI");
        var oldUser = Environment.GetEnvironmentVariable("BTCPAY_DCR_RPC_USERNAME");
        var oldPass = Environment.GetEnvironmentVariable("BTCPAY_DCR_RPC_PASSWORD");
        try
        {
            Environment.SetEnvironmentVariable("BTCPAY_DCR_WALLET_URI", "https://127.0.0.1:9110");
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_USERNAME", "btcpay");
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_PASSWORD", "secret-rpc-pass");

            var services = new ServiceCollection();
            new DecredPlugin().Execute(services);
            // Register Kraken alongside Decred to confirm RateProviderFactory has zero ID collision.
            services.AddSingleton<IRateProvider, KrakenExchangeRateProvider>();

            using var sp = services.BuildServiceProvider();
            var rateProviders = sp.GetServices<IRateProvider>().ToList();
            var decredProvider = rateProviders.OfType<DecredRateProvider>().SingleOrDefault();
            Assert.NotNull(decredProvider);
            Assert.Equal(DecredRateProvider.ProviderId, decredProvider!.RateSourceInfo.Id);

            var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
            var rateProviderFactory = new RateProviderFactory(httpFactory, rateProviders);
            Assert.True(rateProviderFactory.Providers.ContainsKey("kraken"));
            Assert.True(rateProviderFactory.Providers.ContainsKey(DecredRateProvider.ProviderId));
            Assert.True(rateProviderFactory.Providers[DecredRateProvider.ProviderId] is BackgroundFetcherRateProvider);

            var rateClient = httpFactory.CreateClient(DecredRateProvider.HttpClientName);
            Assert.Equal(TimeSpan.FromSeconds(10), rateClient.Timeout);
            Assert.Null(rateClient.DefaultRequestHeaders.Authorization);
            Assert.Contains("BTCPayServer.Plugins.Decred", rateClient.DefaultRequestHeaders.UserAgent.ToString());

            var handlerFactory = sp.GetRequiredService<IHttpMessageHandlerFactory>();
            using var handler = handlerFactory.CreateHandler(DecredRateProvider.HttpClientName);
            HttpMessageHandler current = handler;
            while (current is DelegatingHandler delegating && delegating.InnerHandler != null)
                current = delegating.InnerHandler;
            var primary = current as HttpClientHandler;
            Assert.NotNull(primary);
            Assert.Null(primary!.ServerCertificateCustomValidationCallback);
            Assert.Equal(DecompressionMethods.All, primary.AutomaticDecompression);
            Assert.False(primary.AllowAutoRedirect, "DCRrates HttpClient must disable automatic redirects");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BTCPAY_DCR_WALLET_URI", oldUri);
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("BTCPAY_DCR_RPC_PASSWORD", oldPass);
        }
    }

    sealed class StallingRateBodyStream : System.IO.Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    sealed class RecordingRateLogger : Microsoft.Extensions.Logging.ILogger<DecredRateProvider>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception exception, Func<TState, Exception, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    [UnitTest]
    public static async Task GetRatesAsync_StalledBodyReadHitsPerSourceTimeoutAndLogsFallback()
    {
        var logger = new RecordingRateLogger();
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url == DecredRateProvider.KrakenTickerUrl)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new StallingRateBodyStream())
                });
            }
            if (url == DecredRateProvider.KuCoinDcrUsdtUrl)
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(ValidKuCoinDcrJson));
            if (url == DecredRateProvider.KuCoinBtcUsdtUrl)
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(ValidKuCoinBtcJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }));

        var provider = new DecredRateProvider(
            factory, logger, DecredRateProvider.DefaultMaxResponseBytes, TimeSpan.FromMilliseconds(120));

        var rates = await provider.GetRatesAsync(CancellationToken.None);
        Assert.Equal(7.29m, FindPair(rates, "DCR", "USD").BidAsk.Bid);
        Assert.True(logger.Entries.Any(e =>
                e.Level == Microsoft.Extensions.Logging.LogLevel.Warning &&
                e.Message.Contains("USDT-proxy fallback source KuCoin", StringComparison.Ordinal)),
            "Fallback to a USDT-proxy source must log a warning naming the answering source");
    }
}
