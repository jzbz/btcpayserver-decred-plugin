using System;
using System.Net.Http;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Decred.RPC;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class JsonRpcClientTests
{
    static JsonRpcClient CreateClient(string responseJson)
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(responseJson));
        return new JsonRpcClient(new Uri("https://127.0.0.1:9110"), new HttpClient(handler));
    }

    [UnitTest]
    public static async Task SendCommandAsync_StringErrorPayload_ThrowsJsonRpcException()
    {
        var client = CreateClient("""{"result":null,"error":"service unavailable","id":1}""");
        var ex = await Assert.ThrowsAsync<JsonRpcException>(() => client.SendCommandAsync<string>("getinfo"));
        Assert.Equal(-1, ex.Code);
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
        Assert.Equal("Method not found", ex.Message);
    }
}
