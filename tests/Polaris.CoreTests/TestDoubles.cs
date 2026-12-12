using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Services;

namespace Polaris.CoreTests;

/// <summary>收集日志的测试替身：既实现 ILogSink，也能按片段断言。</summary>
public sealed class TestLogSink : ILogSink
{
    private readonly object _lock = new();
    private readonly List<string> _lines = new();

    public IReadOnlyList<string> Lines
    {
        get { lock (_lock) return _lines.ToList(); }
    }

    public void Info(string source, string message) => Add("Info", source, message, null);

    public void Warn(string source, string message) => Add("Warn", source, message, null);

    public void Error(string source, string message, Exception? ex = null) => Add("Error", source, message, ex);

    public bool Contains(string fragment)
        => Lines.Any(l => l.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    public int Count(string fragment)
        => Lines.Count(l => l.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    public string Dump() => string.Join(Environment.NewLine, Lines);

    private void Add(string level, string source, string message, Exception? ex)
    {
        var line = $"[{level}] [{source}] {message}";
        if (ex != null) line += $" | {ex.GetType().Name}: {ex.Message}";
        lock (_lock) _lines.Add(line);
    }
}

/// <summary>每个测试独占的临时目录，结束后整棵删除。</summary>
public sealed class TempWorkspace : IDisposable
{
    public string Root { get; }

    public TempWorkspace()
    {
        Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "polaris-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string File(string name) => System.IO.Path.Combine(Root, name);

    public string Directory_(string name)
    {
        var dir = System.IO.Path.Combine(Root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Root, recursive: true); }
        catch { /* 测试收尾失败不影响结论 */ }
    }
}

/// <summary>
/// 最小 HTTP 桩：回放预先准备好的响应，用来在不联网的前提下测 LlmClient / AiDiagnosticService。
///
/// 用 TcpListener 而不是 HttpListener：后者在非管理员下要注册 URL ACL，测试会偶发失败。
/// 只监听 127.0.0.1 的随机端口。
/// </summary>
public sealed class StubLlmServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Func<StubRequest, StubResponse> _responder;

    public int Port { get; }

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public StubRequest? LastRequest { get; private set; }

    public StubLlmServer(Func<StubRequest, StubResponse> responder)
    {
        _responder = responder;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>固定返回 200 + 指定内容的便捷构造。</summary>
    public static StubLlmServer Reply(string content, string model = "mock-model", int promptTokens = 12, int completionTokens = 7)
        => new(_ => StubResponse.Ok(ChatCompletionJson(content, model, promptTokens, completionTokens)));

    /// <summary>OpenAI 兼容的 /chat/completions 响应体。</summary>
    public static string ChatCompletionJson(string content, string model = "mock-model", int promptTokens = 12, int completionTokens = 7)
        => "{\"id\":\"stub\",\"object\":\"chat.completion\",\"model\":\"" + model + "\","
           + "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":" + JsonSerializer.Serialize(content) + "},\"finish_reason\":\"stop\"}],"
           + "\"usage\":{\"prompt_tokens\":" + promptTokens + ",\"completion_tokens\":" + completionTokens
           + ",\"total_tokens\":" + (promptTokens + completionTokens) + "}}";

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch { break; }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var header = await ReadHeaderAsync(stream).ConfigureAwait(false);
                if (header == null) return;

                var lines = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var requestLine = lines.Length > 0 ? lines[0] : string.Empty;
                var contentLength = 0;
                string? authorization = null;

                foreach (var line in lines.Skip(1))
                {
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;

                    var name = line[..idx].Trim();
                    var value = line[(idx + 1)..].Trim();

                    if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(value, out contentLength);
                    else if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                        authorization = value;
                }

                var body = new byte[contentLength];
                var read = 0;
                while (read < contentLength)
                {
                    var n = await stream.ReadAsync(body, read, contentLength - read, _cts.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    read += n;
                }

                var request = new StubRequest(requestLine, authorization, Encoding.UTF8.GetString(body, 0, read));
                LastRequest = request;

                var response = _responder(request);
                if (response.DelayMs > 0)
                    await Task.Delay(response.DelayMs, _cts.Token).ConfigureAwait(false);

                var payload = Encoding.UTF8.GetBytes(response.Body);
                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {response.Status} {(response.Status is >= 200 and < 300 ? "OK" : "Error")}\r\n"
                    + "Content-Type: application/json\r\n"
                    + $"Content-Length: {payload.Length}\r\n"
                    + (response.ExtraHeaders == null ? string.Empty : response.ExtraHeaders.TrimEnd('\r', '\n') + "\r\n")
                    + "Connection: close\r\n\r\n");

                await stream.WriteAsync(head, _cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(payload, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // 测试结束、客户端超时断开都会走到这里，不需要处理
        }
    }

    private async Task<string?> ReadHeaderAsync(NetworkStream stream)
    {
        var buffer = new MemoryStream();
        var one = new byte[1];

        while (buffer.Length <= 64 * 1024)
        {
            var n = await stream.ReadAsync(one, 0, 1, _cts.Token).ConfigureAwait(false);
            if (n == 0) return null;

            buffer.WriteByte(one[0]);
            var b = buffer.GetBuffer();
            var len = (int)buffer.Length;

            if (len >= 4 && b[len - 4] == '\r' && b[len - 3] == '\n' && b[len - 2] == '\r' && b[len - 1] == '\n')
                return Encoding.ASCII.GetString(b, 0, len);
        }

        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _loop.Wait(1000); } catch { }
        _cts.Dispose();
    }
}

public sealed record StubRequest(string RequestLine, string? Authorization, string Body);

public sealed record StubResponse(int Status, string Body, int DelayMs = 0, string? ExtraHeaders = null)
{
    public static StubResponse Ok(string body) => new(200, body);

    public static StubResponse Error(int status, string body) => new(status, body);

    public static StubResponse Slow(string body, int delayMs) => new(200, body, delayMs);
}
