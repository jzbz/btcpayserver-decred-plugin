using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.RPC;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class JsonRpcClientTests
{
    static JsonRpcClient CreateClient(string responseJson, HttpStatusCode status = HttpStatusCode.OK, int? maxResponseBytes = null)
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(responseJson, status));
        var http = new HttpClient(handler);
        return maxResponseBytes.HasValue
            ? new JsonRpcClient(new Uri("https://127.0.0.1:9110"), http, maxResponseBytes.Value)
            : new JsonRpcClient(new Uri("https://127.0.0.1:9110"), http);
    }

    sealed class UnsizedStreamContent(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
            => stream.WriteAsync(data, 0, data.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [UnitTest]
    public static async Task SendCommandAsync_StringErrorPayload_ThrowsJsonRpcException()
    {
        var client = CreateClient("""{"result":null,"error":"service unavailable","id":1}""");
        var ex = await Assert.ThrowsAsync<JsonRpcException>(() => client.SendCommandAsync<string>("getinfo"));
        Assert.Equal(-1, ex.Code);
        Assert.True(ex.IsRpcError);
        Assert.Contains("service unavailable", ex.Message);
    }

    [UnitTest]
    public static async Task SendCommandAsync_NonIntegerErrorCode_ThrowsJsonRpcException()
    {
        var client = CreateClient("""{"result":null,"error":{"code":"ERR_AUTH","message":"denied"},"id":1}""");
        var ex = await Assert.ThrowsAsync<JsonRpcException>(() => client.SendCommandAsync<string>("getinfo"));
        Assert.Equal(-1, ex.Code);
        Assert.Equal("denied", ex.Message);
    }

    [UnitTest]
    public static async Task SendCommandAsync_StandardErrorObject_PreservesCodeAndMessage()
    {
        var client = CreateClient("""{"result":null,"error":{"code":-32601,"message":"Method not found"},"id":1}""");
        var ex = await Assert.ThrowsAsync<JsonRpcException>(() => client.SendCommandAsync<string>("syncstatus"));
        Assert.Equal(-32601, ex.Code);
        Assert.True(ex.IsRpcError);
        Assert.Equal("Method not found", ex.Message);
    }

    [UnitTest]
    public static async Task SendCommandAsync_ResponseExceedingSizeLimit_ThrowsJsonRpcException()
    {
        var payload = $"{{\"result\":\"{new string('a', 300)}\",\"error\":null,\"id\":1}}";

        // With Content-Length header
        var clientWithLength = CreateClient(payload, maxResponseBytes: 128);
        var exWithLen = await Assert.ThrowsAsync<JsonRpcException>(() => clientWithLength.SendCommandAsync<string>("getinfo"));
        Assert.Contains("maximum allowed size", exWithLen.Message);
        Assert.False(exWithLen.IsRpcError);
        Assert.True(exWithLen.IsResponseTooLarge);

        // Without Content-Length header (streaming chunked body)
        var bytes = Encoding.UTF8.GetBytes(payload);
        var streamHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnsizedStreamContent(bytes)
        });
        var streamClient = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(streamHandler), 128);
        var exChunked = await Assert.ThrowsAsync<JsonRpcException>(() => streamClient.SendCommandAsync<string>("getinfo"));
        Assert.Contains("maximum allowed size", exChunked.Message);
        Assert.False(exChunked.IsRpcError);
        Assert.True(exChunked.IsResponseTooLarge);

        // Response just under the cap succeeds
        var okClient = CreateClient(payload, maxResponseBytes: bytes.Length);
        var result = await okClient.SendCommandAsync<string>("getinfo");
        Assert.Equal(300, result.Length);
    }

    [UnitTest]
    public static async Task SendCommandAsync_ExcessiveJsonDepth_ThrowsJsonRpcException()
    {
        var deep = new string('[', 80) + "1" + new string(']', 80);
        var client = CreateClient($"{{\"result\":{deep},\"error\":null,\"id\":1}}");
        var ex = await Assert.ThrowsAsync<JsonRpcException>(() => client.SendCommandAsync<object>("getinfo"));
        Assert.Contains("Non-JSON response", ex.Message);
    }

    [UnitTest]
    public static async Task SendCommandAsync_NonJsonResponse_TruncatesSnippetAndHandlesNonSuccessStatus()
    {
        var longPlainText = new string('X', 250) + "TAIL_MARKER";
        var plainClient = CreateClient(longPlainText, HttpStatusCode.Unauthorized);
        var plainEx = await Assert.ThrowsAsync<JsonRpcException>(() => plainClient.SendCommandAsync<string>("getinfo"));
        Assert.Equal(401, plainEx.Code);
        Assert.False(plainEx.IsRpcError, "Non-JSON transport/proxy failures must have IsRpcError=false");
        Assert.Contains("HTTP 401", plainEx.Message);
        Assert.False(plainEx.Message.Contains("TAIL_MARKER"), "Non-JSON error snippet must be truncated to 200 chars");

        var err503Client = CreateClient("""{"result":"ignored","error":null,"id":1}""", HttpStatusCode.ServiceUnavailable);
        var err503 = await Assert.ThrowsAsync<JsonRpcException>(() => err503Client.SendCommandAsync<string>("getinfo"));
        Assert.Equal(503, err503.Code);
        Assert.False(err503.IsRpcError);
        Assert.Contains("HTTP 503", err503.Message);
    }

    [UnitTest]
    public static async Task SendCommandAsync_ResultTypeMismatchBeforeError_SurfacesRealRpcErrorOrWraps()
    {
        // When mismatched result precedes a real error object, the error must not be masked.
        var errAfterBadResult = CreateClient("""{"result":{"unexpected":1},"error":{"code":-4,"message":"wallet locked"},"id":1}""");
        var rpcEx = await Assert.ThrowsAsync<JsonRpcException>(() => errAfterBadResult.SendCommandAsync<string>("sendfrom"));
        Assert.True(rpcEx.IsRpcError);
        Assert.Equal(-4, rpcEx.Code);
        Assert.Equal("wallet locked", rpcEx.Message);

        // When mismatched result has no error object, JsonSerializationException is wrapped as non-RPC error.
        var badResultOnly = CreateClient("""{"result":{"unexpected":1},"error":null,"id":1}""");
        var wrapEx = await Assert.ThrowsAsync<JsonRpcException>(() => badResultOnly.SendCommandAsync<string>("getinfo"));
        Assert.False(wrapEx.IsRpcError);
        Assert.Contains("Malformed JSON-RPC result", wrapEx.Message);
    }

    sealed class StallingBodyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [UnitTest]
    public static async Task SendCommandAsync_StalledResponseBodyAfterHeaders_EnforcesHttpClientTimeout()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingBodyStream())
        });
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) };
        var client = new JsonRpcClient(new Uri("https://127.0.0.1:9110"), http);

        await Assert.ThrowsAsync<TaskCanceledException>(() => client.SendCommandAsync<string>("getinfo"));
    }
}
