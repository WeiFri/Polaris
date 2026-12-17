using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;

namespace SmartPCManager.Services;

public sealed class LlmException : Exception
{
    public LlmException(string message) : base(message) { }
}

public sealed record LlmReply(string Content, string Model, int PromptTokens, int CompletionTokens);

/// <summary>
/// OpenAI 兼容的大模型客户端（/chat/completions）。
///
/// 之所以选"OpenAI 兼容"而不是绑定某一家：DeepSeek、通义千问、豆包、Kimi、
/// 本地 Ollama / vLLM 都能用同一套接口接入，只需要改 baseUrl 和 model。
/// </summary>
public sealed class LlmClient : IDisposable
{
    private readonly HttpClient _http;

    public LlmClient()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            // 不让连接无限期复用，避免服务端侧的会话残留
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = false
        });
    }

    /// <summary>
    /// 校验服务地址。与云端模块同一条规则：明文 http 只允许连本机，
    /// 否则 API Key 与诊断数据都会在网络上裸奔。
    /// </summary>
    public static bool ValidateEndpoint(string? baseUrl, bool allowInsecure, out string error)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            error = "未填写服务地址";
            return false;
        }

        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri))
        {
            error = "服务地址不是合法的绝对 URL";
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttps) return true;

        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            if (IsLoopback(uri.Host) || allowInsecure) return true;

            error = "明文 http 只能连接本机地址；连接远程服务请使用 https"
                    + "（确实需要明文时，可在配置里显式开启允许明文传输）";
            return false;
        }

        error = $"不支持的协议：{uri.Scheme}";
        return false;
    }

    private static bool IsLoopback(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;

        // Uri.Host 对 IPv6 字面量会带方括号（[::1]），IPAddress.TryParse 不接受方括号
        var bare = host.Length > 1 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        return IPAddress.TryParse(bare, out var ip) && IPAddress.IsLoopback(ip);
    }

    /// <summary>发起一次对话请求，返回模型输出的文本。</summary>
    public async Task<LlmReply> ChatAsync(
        AiSettings settings,
        string apiKey,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct)
    {
        if (!ValidateEndpoint(settings.BaseUrl, settings.AllowInsecureTransport, out var endpointError))
            throw new LlmException(endpointError);

        if (string.IsNullOrWhiteSpace(settings.Model))
            throw new LlmException("未填写模型名");

        if (string.IsNullOrWhiteSpace(apiKey))
            throw new LlmException("未填写 API Key（或当前保存的密钥无法在本机解密）");

        var endpoint = settings.BaseUrl.Trim().TrimEnd('/') + "/chat/completions";

        var payload = new
        {
            model = settings.Model,
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            },
            temperature = settings.Temperature,
            max_tokens = settings.MaxOutputTokens,
            stream = false
        };

        var json = JsonSerializer.Serialize(payload);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        // 超时与外部取消分开处理：超时给出明确提示，外部取消照常抛 OperationCanceledException
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException($"请求超时（超过 {settings.TimeoutSeconds} 秒）");
        }
        catch (HttpRequestException ex)
        {
            throw new LlmException($"网络请求失败：{ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new LlmException($"接口返回 {(int)response.StatusCode}：{Truncate(body, 300)}");
            }

            return ParseReply(body);
        }
    }

    private static LlmReply ParseReply(string body)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new LlmException("接口返回的内容不是合法 JSON");
        }

        using (doc)
        {
            var root = doc.RootElement;

            // 顶层不是对象（例如数组、字符串、null）时后面所有 TryGetProperty 都会抛
            // InvalidOperationException，这里统一转成可读的业务异常。
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new LlmException("接口返回的 JSON 不是对象（可能是地址填错，请求到了别的接口）");
            }

            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                throw new LlmException("接口返回里没有 choices（可能是地址或模型名填错）");
            }

            var first = choices[0];
            string? content = null;

            if (first.ValueKind == JsonValueKind.Object
                && first.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("content", out var contentElement)
                && contentElement.ValueKind == JsonValueKind.String)
            {
                content = contentElement.GetString();
            }

            if (string.IsNullOrWhiteSpace(content))
                throw new LlmException("模型返回内容为空");

            // 字段类型不对（数字、对象等）时 GetString 会抛 InvalidOperationException，
            // 这里只认字符串，其余一律当作没有该字段。
            var model = root.TryGetProperty("model", out var modelElement)
                && modelElement.ValueKind == JsonValueKind.String
                ? modelElement.GetString() ?? string.Empty
                : string.Empty;

            var promptTokens = 0;
            var completionTokens = 0;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var pv)) promptTokens = pv;
                if (usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var cv)) completionTokens = cv;
            }

            return new LlmReply(content, model, promptTokens, completionTokens);
        }
    }

    private static string Truncate(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text.Substring(0, max) + "…";
    }

    public void Dispose() => _http.Dispose();
}
