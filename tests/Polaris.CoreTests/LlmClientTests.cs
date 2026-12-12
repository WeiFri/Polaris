using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Services;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 大模型客户端：传输策略（明文 http 只许连本机）、请求格式、响应解析与各类失败路径。
/// 全部用本地 HTTP 桩，不联网、不需要真实 API Key。
/// </summary>
public sealed class LlmClientTests
{
    private static AiSettings Settings(string baseUrl, int timeoutSeconds = 5) => new()
    {
        BaseUrl = baseUrl,
        Model = "mock-model",
        TimeoutSeconds = timeoutSeconds,
        MaxOutputTokens = 300,
        Temperature = 0.2
    };

    /// <summary>取一个当前没人监听的本机端口，用来模拟"服务没启动"。</summary>
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // ---------------- 传输策略 ----------------

    [Theory]
    [InlineData("https://api.example.com/v1", false, true)]
    [InlineData("HTTPS://API.EXAMPLE.COM/v1", false, true)]
    [InlineData(" https://api.example.com/v1 ", false, true)]
    [InlineData("http://127.0.0.1:18081", false, true)]
    [InlineData("http://127.0.0.2:18081", false, true)]
    [InlineData("http://localhost:11434/v1", false, true)]
    [InlineData("http://LOCALHOST:11434", false, true)]
    [InlineData("http://[::1]:8080", false, true)]
    [InlineData("http://api.example.com/v1", true, true)]
    [InlineData("http://192.168.1.10:8080", false, false)]
    [InlineData("http://10.0.0.5", false, false)]
    [InlineData("http://api.example.com/v1", false, false)]
    [InlineData("ws://example.com", false, false)]
    [InlineData("ftp://example.com", false, false)]
    [InlineData("file:///c:/temp", false, false)]
    [InlineData("api.example.com/v1", false, false)]
    [InlineData("", false, false)]
    [InlineData("   ", false, false)]
    [InlineData(null, false, false)]
    public void ValidateEndpoint_FollowsTransportPolicy(string? url, bool allowInsecure, bool expected)
    {
        var ok = LlmClient.ValidateEndpoint(url, allowInsecure, out var error);

        Assert.Equal(expected, ok);
        Assert.Equal(expected, string.IsNullOrEmpty(error));
    }

    [Fact]
    public void ValidateEndpoint_RemotePlaintext_ExplainsHowToFix()
    {
        Assert.False(LlmClient.ValidateEndpoint("http://api.example.com/v1", false, out var error));
        Assert.Contains("明文 http 只能连接本机地址", error);
        Assert.Contains("https", error);
    }

    [Theory]
    [InlineData("", "未填写服务地址")]
    [InlineData("v1/chat", "不是合法的绝对 URL")]
    [InlineData("ws://example.com", "不支持的协议：ws")]
    public void ValidateEndpoint_FailureReasons(string url, string expected)
    {
        Assert.False(LlmClient.ValidateEndpoint(url, false, out var error));
        Assert.Contains(expected, error);
    }

    // ---------------- 正常请求 ----------------

    [Fact]
    public async Task ChatAsync_SendsBearerKeyAndParsesReply()
    {
        using var server = StubLlmServer.Reply("你好，我是本地模拟模型", "mock-model", 128, 1);
        using var client = new LlmClient();

        var reply = await client.ChatAsync(Settings(server.BaseUrl), "sk-test-123", "系统提示", "用户提示", CancellationToken.None);

        Assert.Equal("你好，我是本地模拟模型", reply.Content);
        Assert.Equal("mock-model", reply.Model);
        Assert.Equal(128, reply.PromptTokens);
        Assert.Equal(1, reply.CompletionTokens);

        var request = Assert.IsType<StubRequest>(server.LastRequest);
        Assert.Equal("Bearer sk-test-123", request.Authorization);
        Assert.Contains("\"model\":\"mock-model\"", request.Body);
        Assert.Contains("\"stream\":false", request.Body);
        Assert.Contains("\"temperature\":0.2", request.Body);
        Assert.Contains("\"max_tokens\":300", request.Body);
        Assert.Contains("\"role\":\"system\"", request.Body);
        Assert.Contains("\"role\":\"user\"", request.Body);
    }

    [Fact]
    public async Task ChatAsync_AppendsChatCompletionsPath_IgnoringTrailingSlash()
    {
        using var server = StubLlmServer.Reply("ok");
        using var client = new LlmClient();

        await client.ChatAsync(Settings(server.BaseUrl + "/v1/"), "sk-test", "s", "u", CancellationToken.None);

        var request = Assert.IsType<StubRequest>(server.LastRequest);
        Assert.StartsWith("POST /v1/chat/completions ", request.RequestLine);
    }

    [Fact]
    public async Task ChatAsync_MissingUsage_DefaultsTokenCountsToZero()
    {
        const string body = "{\"model\":\"m\",\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"hi\"}}]}";
        using var server = new StubLlmServer(_ => StubResponse.Ok(body));
        using var client = new LlmClient();

        var reply = await client.ChatAsync(Settings(server.BaseUrl), "sk-test", "s", "u", CancellationToken.None);

        Assert.Equal("hi", reply.Content);
        Assert.Equal("m", reply.Model);
        Assert.Equal(0, reply.PromptTokens);
        Assert.Equal(0, reply.CompletionTokens);
    }

    // ---------------- 请求发出前的校验 ----------------

    [Fact]
    public async Task ChatAsync_RemotePlaintext_IsRejectedBeforeAnyRequest()
    {
        using var client = new LlmClient();

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.ChatAsync(Settings("http://api.example.com/v1"), "sk-test", "s", "u", CancellationToken.None));

        Assert.Contains("明文 http", ex.Message);
    }

    [Fact]
    public async Task ChatAsync_RequiresModelName()
    {
        using var server = StubLlmServer.Reply("ok");
        using var client = new LlmClient();

        var settings = Settings(server.BaseUrl);
        settings.Model = "  ";

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.ChatAsync(settings, "sk-test", "s", "u", CancellationToken.None));

        Assert.Contains("未填写模型名", ex.Message);
        Assert.Null(server.LastRequest);
    }

    [Fact]
    public async Task ChatAsync_RequiresApiKey()
    {
        using var server = StubLlmServer.Reply("ok");
        using var client = new LlmClient();

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.ChatAsync(Settings(server.BaseUrl), "  ", "s", "u", CancellationToken.None));

        Assert.Contains("未填写 API Key", ex.Message);
        Assert.Null(server.LastRequest);
    }

    // ---------------- 服务端返回异常 ----------------

    [Theory]
    [InlineData(401, "{\"error\":{\"message\":\"Invalid API key\"}}")]
    [InlineData(404, "{\"error\":{\"message\":\"model not found\"}}")]
    [InlineData(429, "{\"error\":{\"message\":\"rate limit\"}}")]
    [InlineData(500, "internal error")]
    public async Task ChatAsync_NonSuccessStatus_ReportsStatusAndBody(int status, string body)
    {
        using var server = new StubLlmServer(_ => StubResponse.Error(status, body));
        using var client = new LlmClient();

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.ChatAsync(Settings(server.BaseUrl), "sk-test", "s", "u", CancellationToken.None));

        Assert.Contains($"接口返回 {status}", ex.Message);
        Assert.Contains(body.Length > 20 ? body[..20] : body, ex.Message);
    }

    [Fact]
    public async Task ChatAsync_DoesNotFollowRedirects()
    {
        // 跟随重定向会把带 API Key 的请求发到别的地址，所以必须原样把 302 报出来。
        using var server = new StubLlmServer(_ =>
            new StubResponse(302, string.Empty, 0, "Location: http://127.0.0.1:1/steal\r\n"));
        using var client = new LlmClient();

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.ChatAsync(Settings(server.BaseUrl), "sk-test", "s", "u", CancellationToken.None));

        Assert.Contains("接口返回 302", ex.Message);
    }

    [Theory]
    [InlineData("not json at all", "不是合法 JSON")]
    [InlineData("<html>login</html>", "不是合法 JSON")]
    [InlineData("[]", "不是对象")]
    [InlineData("\"just a string\"", "不是对象")]
    [InlineData("null", "不是对象")]
    [InlineData("123", "不是对象")]
    [InlineData("{}", "没有 choices")]
    [InlineData("{\"choices\":[]}", "没有 choices")]
    [InlineData("{\"choices\":\"x\"}", "没有 choices")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"\"}}]}", "模型返回内容为空")]
    [InlineData("{\"choices\":[{\"message\":{}}]}", "模型返回内容为空")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":123}}]}", "模型返回内容为空")]
    [InlineData("{\"choices\":[{\"text\":\"legacy completions\"}]}", "模型返回内容为空")]
    public async Task ChatAsync_UnusableBody_ThrowsReadableError(string body, string expected)
    {
        using var server = new StubLlmServer(_ => StubResponse.Ok(body));
        using var client = new LlmClient();

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.ChatAsync(Settings(server.BaseUrl), "sk-test", "s", "u", CancellationToken.None));

        Assert.Contains(expected, ex.Message);
    }

    // ---------------- 超时、取消、网络 ----------------

    [Fact]
    public async Task ChatAsync_Timeout_ReportsConfiguredSeconds()
    {
        using var server = new StubLlmServer(_ => StubResponse.Slow(StubLlmServer.ChatCompletionJson("ok"), 4000));
        using var client = new LlmClient();

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.ChatAsync(Settings(server.BaseUrl, timeoutSeconds: 1), "sk-test", "s", "u", CancellationToken.None));

        Assert.Contains("请求超时（超过 1 秒）", ex.Message);
    }

    [Fact]
    public async Task ChatAsync_ExternalCancellation_PropagatesAsCancellation()
    {
        using var server = new StubLlmServer(_ => StubResponse.Slow(StubLlmServer.ChatCompletionJson("ok"), 4000));
        using var client = new LlmClient();
        using var cts = new CancellationTokenSource(300);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ChatAsync(Settings(server.BaseUrl, timeoutSeconds: 30), "sk-test", "s", "u", cts.Token));
    }

    [Fact]
    public async Task ChatAsync_ServerUnreachable_ReportsNetworkFailure()
    {
        using var client = new LlmClient();
        var url = $"http://127.0.0.1:{FreePort()}";

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.ChatAsync(Settings(url), "sk-test", "s", "u", CancellationToken.None));

        Assert.Contains("网络请求失败", ex.Message);
    }
}
