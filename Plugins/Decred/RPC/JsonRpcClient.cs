using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Decred.RPC;

public class JsonRpcClient
{
    readonly HttpClient _httpClient;
    readonly Uri _rpcUri;
    int _nextId;

    public JsonRpcClient(Uri rpcUri, HttpClient httpClient)
    {
        _rpcUri = rpcUri;
        _httpClient = httpClient;
    }

    public async Task<T> SendCommandAsync<T>(string method, object[] parameters = null,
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
        using var response = await _httpClient.PostAsync(_rpcUri, content, cancellationToken);
        var responseString = await response.Content.ReadAsStringAsync(cancellationToken);

        JObject responseJson;
        try
        {
            responseJson = JObject.Parse(responseString);
        }
        catch (JsonReaderException)
        {
            // dcrwallet returns JSON-RPC errors as JSON, but transport-level
            // failures (bad credentials, wrong endpoint) come back as plain text.
            var body = responseString.Length > 200 ? responseString[..200] : responseString;
            throw new JsonRpcException((int)response.StatusCode,
                $"Non-JSON response from wallet (HTTP {(int)response.StatusCode}): {body}");
        }

        var errorToken = responseJson["error"];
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
            throw new JsonRpcException((int)response.StatusCode,
                $"Wallet returned HTTP {(int)response.StatusCode} without a JSON-RPC error");

        var result = responseJson["result"];
        if (result == null || result.Type == JTokenType.Null)
            return default;
        return result.ToObject<T>();
    }

    public Task SendCommandAsync(string method, object[] parameters = null,
        CancellationToken cancellationToken = default)
    {
        return SendCommandAsync<JToken>(method, parameters, cancellationToken);
    }
}

public class JsonRpcException : Exception
{
    public int Code { get; }

    public JsonRpcException(int code, string message) : base(message)
    {
        Code = code;
    }
}
