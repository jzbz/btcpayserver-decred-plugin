using System;
using System.Buffers;
using System.Collections.Generic;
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

        // HttpClient.Timeout stops applying once ResponseHeadersRead returns.
        // Link an explicit timeout CTS across both SendAsync and body streaming
        // so a stalled body cannot wedge polling or send locks indefinitely.
        using var timeoutCts = CreateRequestTimeoutCts(cancellationToken);
        var requestToken = timeoutCts?.Token ?? cancellationToken;

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                httpRequest, HttpCompletionOption.ResponseHeadersRead, requestToken);
        }
        catch (OperationCanceledException ex) when (
            !cancellationToken.IsCancellationRequested &&
            timeoutCts is { IsCancellationRequested: true })
        {
            throw new TaskCanceledException(
                $"JSON-RPC '{method}' request timed out after {_httpClient.Timeout.TotalSeconds:0.#}s.", ex);
        }

        using (response)
        {
            var statusCode = (int)response.StatusCode;
            PooledBufferStream responseBuffer;
            try
            {
                responseBuffer = await ReadBoundedResponseAsync(response, statusCode, requestToken);
            }
            catch (OperationCanceledException ex) when (
                !cancellationToken.IsCancellationRequested &&
                timeoutCts is { IsCancellationRequested: true })
            {
                throw new TaskCanceledException(
                    $"JSON-RPC '{method}' response body timed out after {_httpClient.Timeout.TotalSeconds:0.#}s.", ex);
            }

            using (responseBuffer)
            {
                JToken? errorToken = null;
                T? result = default;
                JsonSerializationException? deserializeError = null;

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
                                try
                                {
                                    result = Serializer.Deserialize<T>(jsonReader);
                                }
                                catch (JsonSerializationException ex)
                                {
                                    // Preserve error scanning when a response places a
                                    // mismatched result before a non-null error object.
                                    deserializeError = ex;
                                    while (jsonReader.Depth > 1 && jsonReader.Read()) { }
                                }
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
                    // failures (bad credentials, proxy 502/504, wrong endpoint) come
                    // back as plain text or HTML. Mark IsRpcError=false so callers
                    // like WalletSend treat post-broadcast errors as ambiguous.
                    var body = ReadErrorSnippet(responseBuffer);
                    throw new JsonRpcException(statusCode,
                        $"Non-JSON response from wallet (HTTP {statusCode}): {body}",
                        isRpcError: false);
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
                        throw new JsonRpcException(errorCode, errorMessage, isRpcError: true);
                    }

                    throw new JsonRpcException(-1, errorToken.ToString(), isRpcError: true);
                }

                // dcrwallet answers 200 even for JSON-RPC errors, so a failure status
                // with no error object comes from something in between (a proxy, an
                // ingress). Its body is not a result and must not be read as one.
                if (!response.IsSuccessStatusCode)
                    throw new JsonRpcException(statusCode,
                        $"Wallet returned HTTP {statusCode} without a JSON-RPC error",
                        isRpcError: false);

                if (deserializeError != null)
                {
                    throw new JsonRpcException(statusCode,
                        $"Malformed JSON-RPC result from wallet (HTTP {statusCode}): {deserializeError.Message}",
                        isRpcError: false);
                }

                return result;
            }
        }
    }

    CancellationTokenSource? CreateRequestTimeoutCts(CancellationToken cancellationToken)
    {
        var timeout = _httpClient.Timeout;
        if (timeout == Timeout.InfiniteTimeSpan || timeout <= TimeSpan.Zero)
            return null;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        return cts;
    }

    async Task<PooledBufferStream> ReadBoundedResponseAsync(
        HttpResponseMessage response, int statusCode, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long contentLength &&
            contentLength > _maxResponseBytes)
        {
            throw new JsonRpcException(statusCode,
                $"Wallet response exceeded maximum allowed size of {_maxResponseBytes} bytes",
                isRpcError: false,
                isResponseTooLarge: true);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new PooledBufferStream();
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
                {
                    throw new JsonRpcException(statusCode,
                        $"Wallet response exceeded maximum allowed size of {_maxResponseBytes} bytes",
                        isRpcError: false,
                        isResponseTooLarge: true);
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
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    static string ReadErrorSnippet(Stream responseBuffer)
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

    // Segmented Stream backed by 64 KiB ArrayPool<byte> chunks (below the 85 KiB
    // LOH threshold), avoiding doubling MemoryStream reallocations on large RPC replies.
    sealed class PooledBufferStream : Stream
    {
        const int SegmentSize = 64 * 1024;

        readonly List<byte[]> _segments = [];
        long _length;
        long _position;
        bool _disposed;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _length || count == 0)
                return 0;

            var remaining = (int)Math.Min(count, _length - _position);
            var totalRead = 0;
            while (remaining > 0)
            {
                var segIdx = (int)(_position / SegmentSize);
                var segOff = (int)(_position % SegmentSize);
                var toCopy = Math.Min(remaining, SegmentSize - segOff);
                Buffer.BlockCopy(_segments[segIdx], segOff, buffer, offset + totalRead, toCopy);
                _position += toCopy;
                totalRead += toCopy;
                remaining -= toCopy;
            }

            return totalRead;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            var remaining = count;
            var srcOff = offset;
            while (remaining > 0)
            {
                var segIdx = (int)(_position / SegmentSize);
                var segOff = (int)(_position % SegmentSize);
                while (_segments.Count <= segIdx)
                    _segments.Add(ArrayPool<byte>.Shared.Rent(SegmentSize));

                var toCopy = Math.Min(remaining, SegmentSize - segOff);
                Buffer.BlockCopy(buffer, srcOff, _segments[segIdx], segOff, toCopy);
                _position += toCopy;
                srcOff += toCopy;
                remaining -= toCopy;
                if (_position > _length)
                    _length = _position;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = next;
            return next;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                for (var i = 0; i < _segments.Count; i++)
                    ArrayPool<byte>.Shared.Return(_segments[i]);
                _segments.Clear();
            }
            base.Dispose(disposing);
        }
    }
}

public class JsonRpcException(int code, string message, bool isRpcError = true, bool isResponseTooLarge = false)
    : Exception(message)
{
    public int Code { get; } = code;
    public bool IsRpcError { get; } = isRpcError;
    public bool IsResponseTooLarge { get; } = isResponseTooLarge;
}
