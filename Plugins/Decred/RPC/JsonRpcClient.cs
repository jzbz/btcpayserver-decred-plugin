using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.RPC;

public class JsonRpcClient
{
    public const int DefaultMaxResponseBytes = 32 * 1024 * 1024;
    const int MaxJsonDepth = 64;
    const int ErrorSnippetLength = 200;

    static readonly JsonSerializer Serializer = JsonSerializer.CreateDefault();

    readonly Uri _rpcUri;
    readonly HttpClient _httpClient;
    readonly int _maxResponseBytes;
    int _nextId;

    public JsonRpcClient(Uri rpcUri, HttpClient httpClient)
        : this(rpcUri, httpClient, DefaultMaxResponseBytes)
    {
    }

    internal JsonRpcClient(Uri rpcUri, HttpClient httpClient, int maxResponseBytes)
    {
        ArgumentNullException.ThrowIfNull(rpcUri);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);

        _rpcUri = rpcUri;
        _httpClient = httpClient;
        _maxResponseBytes = maxResponseBytes;
    }

    public async Task<T?> SendCommandAsync<T>(string method, object[]? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var request = new JObject
        {
            ["jsonrpc"] = "1.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters != null ? JArray.FromObject(parameters) : new JArray()
        };

        using var content = new StringContent(request.ToString(Formatting.None), Encoding.UTF8, "application/json");
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _rpcUri) { Content = content };
        using var response = await _httpClient.SendAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        var statusCode = (int)response.StatusCode;
        using var responseBuffer = await ReadBoundedResponseAsync(response, statusCode, cancellationToken);

        JToken? errorToken = null;
        T? result = default;

        try
        {
            responseBuffer.Position = 0;
            using var streamReader = new StreamReader(
                responseBuffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
            using var jsonReader = new JsonTextReader(streamReader)
            {
                MaxDepth = MaxJsonDepth,
                CloseInput = false
            };

            if (!jsonReader.Read() || jsonReader.TokenType != JsonToken.StartObject)
                throw new JsonReaderException("Expected JSON-RPC response object.");

            while (jsonReader.Read())
            {
                if (jsonReader.TokenType == JsonToken.EndObject)
                    break;

                if (jsonReader.TokenType != JsonToken.PropertyName)
                    throw new JsonReaderException($"Unexpected token {jsonReader.TokenType} in JSON-RPC envelope.");

                var propertyName = (string?)jsonReader.Value;
                if (!jsonReader.Read())
                    throw new JsonReaderException("Unexpected end of JSON-RPC response.");

                if (string.Equals(propertyName, "error", StringComparison.Ordinal))
                {
                    if (jsonReader.TokenType != JsonToken.Null)
                        errorToken = JToken.ReadFrom(jsonReader);
                }
                else if (string.Equals(propertyName, "result", StringComparison.Ordinal))
                {
                    if (jsonReader.TokenType == JsonToken.Null)
                    {
                        result = default;
                    }
                    else if (errorToken != null)
                    {
                        jsonReader.Skip();
                    }
                    else
                    {
                        result = Serializer.Deserialize<T>(jsonReader);
                    }
                }
                else
                {
                    jsonReader.Skip();
                }
            }

            if (jsonReader.Read())
                throw new JsonReaderException("Unexpected trailing content after JSON-RPC response object.");
        }
        catch (JsonReaderException)
        {
            // dcrwallet returns JSON-RPC errors as JSON, but transport-level
            // failures (bad credentials, wrong endpoint) come back as plain text.
            var body = ReadErrorSnippet(responseBuffer);
            throw new JsonRpcException(statusCode,
                $"Non-JSON response from wallet (HTTP {statusCode}): {body}");
        }

        if (errorToken != null && errorToken.Type != JTokenType.Null)
        {
            if (errorToken is JObject errorObj)
            {
                var errorMessage = errorObj["message"]?.ToString() ?? "Unknown RPC error";
                var codeToken = errorObj["code"];
                var errorCode = codeToken != null &&
                    int.TryParse(codeToken.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : -1;
                throw new JsonRpcException(errorCode, errorMessage);
            }

            throw new JsonRpcException(-1, errorToken.ToString());
        }

        // dcrwallet answers 200 even for JSON-RPC errors, so a failure status
        // with no error object comes from something in between (a proxy, an
        // ingress). Its body is not a result and must not be read as one.
        if (!response.IsSuccessStatusCode)
            throw new JsonRpcException(statusCode,
                $"Wallet returned HTTP {statusCode} without a JSON-RPC error");

        return result;
    }

    async Task<MemoryStream> ReadBoundedResponseAsync(
        HttpResponseMessage response, int statusCode, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long contentLength &&
            contentLength > _maxResponseBytes)
        {
            throw new JsonRpcException(statusCode,
                $"Wallet response exceeded maximum allowed size of {_maxResponseBytes} bytes");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var initialCapacity = response.Content.Headers.ContentLength is long len && len > 0
            ? (int)Math.Min(len, 64 * 1024)
            : 4096;
        var buffer = new MemoryStream(initialCapacity);
        try
        {
            var chunk = new byte[8192];
            long totalRead = 0;
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken);
                if (read == 0)
                    break;

                totalRead += read;
                if (totalRead > _maxResponseBytes)
                {
                    throw new JsonRpcException(statusCode,
                        $"Wallet response exceeded maximum allowed size of {_maxResponseBytes} bytes");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    static string ReadErrorSnippet(MemoryStream responseBuffer)
    {
        responseBuffer.Position = 0;
        using var snippetReader = new StreamReader(
            responseBuffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 512, leaveOpen: true);
        var chars = new char[ErrorSnippetLength];
        var read = snippetReader.ReadBlock(chars, 0, chars.Length);
        return new string(chars, 0, read);
    }

    public Task SendCommandAsync(string method, object[]? parameters = null,
        CancellationToken cancellationToken = default)
    {
        return SendCommandAsync<JToken>(method, parameters, cancellationToken);
    }
}

public class JsonRpcException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}
