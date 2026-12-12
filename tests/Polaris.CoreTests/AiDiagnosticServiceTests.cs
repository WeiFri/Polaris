using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartPCManager.Config;
using SmartPCManager.Services;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// AI 诊断的"模型分析"环节：请求失败时保留本地结论；模型输出必须过校验（动作白名单、条数、长度）。
/// 这里的每一条都对应一类真实风险：模型幻觉出表外动作、输出夹带散文、超长字段撑爆界面。
/// </summary>
public sealed class AiDiagnosticServiceTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        public List<T> Items { get; } = new();

        public void Report(T value) => Items.Add(value);
    }

    private static DiagnosticReport SampleReport() => new(
        new DateTime(2026, 12, 12, 20, 0, 0, DateTimeKind.Local),
        false,
        42.5,
        71.0,
        16.0,
        4.6,
        3.0,
        TimeSpan.FromHours(53),
        new[] { new DiskBrief("C:", 512.0, 120.0, 76.6) },
        180,
        1,
        3,
        640.0,
        new[] { "chrome.exe", "code.exe" },
        2048.0,
        12345,
        new[]
        {
            new DiagnosticFinding("memory-high", "内存占用偏高", "warning", "物理内存已用 71.0%。", new[] { "release-memory" })
        });

    /// <summary>每个测试一份独立配置，AI 指向本地桩服务。</summary>
    private (AiDiagnosticService Service, TestLogSink Log, ConfigManager Config) CreateService(
        string baseUrl,
        Action<AppConfig>? customize = null)
    {
        var config = new ConfigManager(_workspace.File($"config-{Guid.NewGuid():N}.json"));
        config.Load();
        config.Current.Ai.Enabled = true;
        config.Current.Ai.BaseUrl = baseUrl;
        config.Current.Ai.Model = "mock-model";
        config.Current.Ai.TimeoutSeconds = 5;
        customize?.Invoke(config.Current);

        var log = new TestLogSink();
        return (new AiDiagnosticService(config, null!, log), log, config);
    }

    /// <summary>请求体里的中文会被 System.Text.Json 转成 \uXXXX，断言前先解码成原文。</summary>
    private static (string System, string User) Prompts(StubRequest request)
    {
        using var doc = JsonDocument.Parse(request.Body);
        var messages = doc.RootElement.GetProperty("messages");

        return (
            messages[0].GetProperty("content").GetString()!,
            messages[1].GetProperty("content").GetString()!);
    }

    // ---------------- 正常解析 ----------------

    [Fact]
    public async Task AnalyzeAsync_ValidJson_KeepsOnlyWhitelistedActions()
    {
        const string content =
            "{\"summary\":\"整体可用\",\"findings\":[" +
            "{\"title\":\"内存有优化空间\",\"severity\":\"warning\",\"detail\":\"可用内存偏少\",\"actionIds\":[\"release-memory\",\"format-disk\",\"clean-user-temp\"]}," +
            "{\"title\":\"编造的动作\",\"severity\":\"critical\",\"detail\":\"没有可执行动作\",\"actionIds\":[\"run-powershell\",\"delete-system32\"]}]}";

        using var server = StubLlmServer.Reply(content);
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();
        var report = SampleReport();

        var result = await service.AnalyzeAsync(report, client, "sk-test", null, CancellationToken.None);

        Assert.Null(result.AiError);
        Assert.Equal("整体可用", result.AiSummary);

        var findings = Assert.IsAssignableFrom<IReadOnlyList<DiagnosticFinding>>(result.AiFindings);
        Assert.Equal(2, findings.Count);

        // 表外动作 format-disk 被丢弃；顺序保留；每条最多 2 个动作
        Assert.Equal(new[] { "release-memory", "clean-user-temp" }, findings[0].ActionIds);
        Assert.Equal("ai-1", findings[0].Id);
        Assert.Equal("warning", findings[0].Severity);

        Assert.Empty(findings[1].ActionIds);
        Assert.Equal("critical", findings[1].Severity);

        // 本地结论原样保留
        Assert.Same(report.LocalFindings, result.LocalFindings);
    }

    [Fact]
    public async Task AnalyzeAsync_DropsActionsNotAvailableOnThisMachine()
    {
        const string content =
            "{\"summary\":\"s\",\"findings\":[{\"title\":\"t\",\"severity\":\"info\",\"detail\":\"d\",\"actionIds\":[\"clean-browser-cache\",\"release-memory\"]}]}";

        using var server = StubLlmServer.Reply(content);
        var (service, _, _) = CreateService(server.BaseUrl,
            c => c.Cleaner.EnabledItemIds = new List<string> { "user-temp" });
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        // 本机没启用浏览器缓存清理，模型就算推荐也不会出现在候选里
        Assert.Equal(new[] { "release-memory" }, result.AiFindings![0].ActionIds);
    }

    [Fact]
    public async Task AnalyzeAsync_KeepsAtMostFiveFindings()
    {
        var items = Enumerable.Range(1, 8)
            .Select(i => $"{{\"title\":\"问题 {i}\",\"severity\":\"info\",\"detail\":\"d\",\"actionIds\":[]}}");
        var content = "{\"summary\":\"s\",\"findings\":[" + string.Join(",", items) + "]}";

        using var server = StubLlmServer.Reply(content);
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        Assert.Equal(5, result.AiFindings!.Count);
        Assert.Equal("问题 1", result.AiFindings[0].Title);
        Assert.Equal("问题 5", result.AiFindings[4].Title);
    }

    [Fact]
    public async Task AnalyzeAsync_TruncatesLongText_AndNormalizesSeverity()
    {
        var longTitle = new string('长', 200);
        var longDetail = new string('细', 500);
        var content =
            $"{{\"summary\":\"{new string('概', 300)}\",\"findings\":[" +
            $"{{\"title\":\"{longTitle}\",\"severity\":\"CRITICAL\",\"detail\":\"{longDetail}\",\"actionIds\":[]}}," +
            "{\"title\":\"未知等级\",\"severity\":\"高\",\"detail\":\"d\",\"actionIds\":[]}," +
            "{\"title\":\"大小写\",\"severity\":\" Warning \",\"detail\":\"d\",\"actionIds\":[]}]}";

        using var server = StubLlmServer.Reply(content);
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        Assert.Equal(121, result.AiSummary!.Length);                 // 120 + 省略号
        Assert.Equal(81, result.AiFindings![0].Title.Length);        // 80 + 省略号
        Assert.Equal(401, result.AiFindings[0].Detail.Length);       // 400 + 省略号
        Assert.Equal("critical", result.AiFindings[0].Severity);
        Assert.Equal("info", result.AiFindings[1].Severity);
        Assert.Equal("warning", result.AiFindings[2].Severity);
    }

    [Fact]
    public async Task AnalyzeAsync_SkipsFindingsWithoutTitle()
    {
        const string content =
            "{\"summary\":\"s\",\"findings\":[" +
            "{\"title\":\"  \",\"severity\":\"info\",\"detail\":\"d\",\"actionIds\":[]}," +
            "{\"severity\":\"info\",\"detail\":\"d\",\"actionIds\":[]}," +
            "{\"title\":\"保留\",\"severity\":\"info\",\"detail\":\"d\",\"actionIds\":[]}]}";

        using var server = StubLlmServer.Reply(content);
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        var finding = Assert.Single(result.AiFindings!);
        Assert.Equal("保留", finding.Title);
    }

    [Fact]
    public async Task AnalyzeAsync_DeduplicatesActionsCaseInsensitively_AndTrims()
    {
        const string content =
            "{\"summary\":\"s\",\"findings\":[{\"title\":\"t\",\"severity\":\"info\",\"detail\":\"d\"," +
            "\"actionIds\":[\" release-memory \",\"RELEASE-MEMORY\",\"release-memory\",\"clean-user-temp\",\"empty-recycle-bin\"]}]}";

        using var server = StubLlmServer.Reply(content);
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        Assert.Equal(new[] { "release-memory", "clean-user-temp" }, result.AiFindings![0].ActionIds);
    }

    [Theory]
    [InlineData("```json\n{\"summary\":\"正常\",\"findings\":[]}\n```")]
    [InlineData("好的，结果如下：\n{\"summary\":\"正常\",\"findings\":[]}\n以上。")]
    public async Task AnalyzeAsync_ExtractsJsonFromSurroundingText(string content)
    {
        using var server = StubLlmServer.Reply(content);
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        Assert.Null(result.AiError);
        Assert.Equal("正常", result.AiSummary);
        Assert.Empty(result.AiFindings!);
    }

    [Fact]
    public async Task AnalyzeAsync_SummaryOnly_IsAccepted()
    {
        using var server = StubLlmServer.Reply("{\"summary\":\"一切正常\",\"findings\":[]}");
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        Assert.Null(result.AiError);
        Assert.Equal("一切正常", result.AiSummary);
        Assert.Empty(result.AiFindings!);
    }

    [Fact]
    public async Task AnalyzeAsync_FindingsOnly_IsAccepted()
    {
        const string content =
            "{\"findings\":[{\"title\":\"只有结论\",\"severity\":\"info\",\"detail\":\"d\",\"actionIds\":[]}]}";

        using var server = StubLlmServer.Reply(content);
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        Assert.Null(result.AiError);
        Assert.Equal(string.Empty, result.AiSummary);
        Assert.Single(result.AiFindings!);
    }

    // ---------------- 模型输出不可用 ----------------

    [Theory]
    [InlineData("我觉得应该清理一下", "找不到 JSON 对象")]
    [InlineData("{ this is not json }", "模型输出无法解析")]
    [InlineData("{\"summary\":\"s\",\"findings\":[]", "模型输出无法解析")]
    public async Task AnalyzeAsync_UnparsableOutput_KeepsLocalReportAndExplains(string content, string expected)
    {
        using var server = StubLlmServer.Reply(content);
        var (service, log, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();
        var report = SampleReport();

        var result = await service.AnalyzeAsync(report, client, "sk-test", null, CancellationToken.None);

        Assert.NotNull(result.AiError);
        Assert.Contains(expected, result.AiError);
        Assert.Null(result.AiSummary);
        Assert.Null(result.AiFindings);
        Assert.Same(report.LocalFindings, result.LocalFindings);
        Assert.True(log.Contains("模型输出解析失败"));
    }

    [Fact]
    public async Task AnalyzeAsync_EmptyConclusion_ReportsError()
    {
        using var server = StubLlmServer.Reply("{\"summary\":\"  \",\"findings\":[]}");
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        var result = await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        Assert.Contains("模型没有给出结论", result.AiError);
        Assert.Null(result.AiFindings);
    }

    // ---------------- 请求失败 ----------------

    [Fact]
    public async Task AnalyzeAsync_AuthFailure_KeepsLocalFindings()
    {
        using var server = new StubLlmServer(_ => StubResponse.Error(401, "{\"error\":{\"message\":\"Invalid API key\"}}"));
        var (service, log, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();
        var report = SampleReport();

        var result = await service.AnalyzeAsync(report, client, "sk-bad", null, CancellationToken.None);

        Assert.Contains("接口返回 401", result.AiError);
        Assert.Null(result.AiSummary);
        Assert.Null(result.AiFindings);
        Assert.Same(report.LocalFindings, result.LocalFindings);
        Assert.True(log.Contains("大模型请求失败"));
    }

    [Fact]
    public async Task AnalyzeAsync_Timeout_KeepsLocalFindings()
    {
        using var server = new StubLlmServer(_ => StubResponse.Slow(StubLlmServer.ChatCompletionJson("{}"), 4000));
        var (service, _, _) = CreateService(server.BaseUrl, c => c.Ai.TimeoutSeconds = 1);
        using var client = new LlmClient();
        var report = SampleReport();

        var result = await service.AnalyzeAsync(report, client, "sk-test", null, CancellationToken.None);

        Assert.Contains("请求超时", result.AiError);
        Assert.Same(report.LocalFindings, result.LocalFindings);
    }

    [Fact]
    public async Task AnalyzeAsync_Cancellation_IsNotSwallowed()
    {
        using var server = new StubLlmServer(_ => StubResponse.Slow(StubLlmServer.ChatCompletionJson("{}"), 4000));
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();
        using var cts = new CancellationTokenSource(300);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.AnalyzeAsync(SampleReport(), client, "sk-test", null, cts.Token));
    }

    // ---------------- 发给模型的内容 ----------------

    [Fact]
    public async Task AnalyzeAsync_PromptCarriesFactsAndCandidates_ButNotTheApiKey()
    {
        using var server = StubLlmServer.Reply("{\"summary\":\"s\",\"findings\":[]}");
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();

        await service.AnalyzeAsync(SampleReport(), client, "sk-secret-value", null, CancellationToken.None);

        var request = Assert.IsType<StubRequest>(server.LastRequest);
        Assert.Equal("Bearer sk-secret-value", request.Authorization);
        Assert.DoesNotContain("sk-secret-value", request.Body);

        var (system, user) = Prompts(request);

        Assert.Contains("CPU 占用：42.5%", user);
        Assert.Contains("内存占用偏高", user);                // 本地结论
        Assert.Contains("- release-memory：释放物理内存", user); // 候选动作
        Assert.Contains("chrome.exe", user);                  // 默认包含进程名

        Assert.Contains("只输出一个 JSON 对象", system);
        Assert.Contains("actionIds 只能使用候选动作列表里的 id", system);
    }

    [Fact]
    public async Task AnalyzeAsync_OmitsProcessNamesWhenDisabled()
    {
        using var server = StubLlmServer.Reply("{\"summary\":\"s\",\"findings\":[]}");
        var (service, _, _) = CreateService(server.BaseUrl, c => c.Ai.IncludeProcessNames = false);
        using var client = new LlmClient();

        await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        var (_, user) = Prompts(Assert.IsType<StubRequest>(server.LastRequest));

        Assert.DoesNotContain("chrome.exe", user);
        Assert.DoesNotContain("code.exe", user);
    }

    [Fact]
    public async Task AnalyzeAsync_PromptOnlyOffersAvailableActions()
    {
        using var server = StubLlmServer.Reply("{\"summary\":\"s\",\"findings\":[]}");
        var (service, _, _) = CreateService(server.BaseUrl,
            c => c.Cleaner.EnabledItemIds = new List<string> { "user-temp" });
        using var client = new LlmClient();

        await service.AnalyzeAsync(SampleReport(), client, "sk-test", null, CancellationToken.None);

        var (_, user) = Prompts(Assert.IsType<StubRequest>(server.LastRequest));

        Assert.Contains("- clean-user-temp：", user);
        Assert.DoesNotContain("- clean-browser-cache：", user);
        Assert.DoesNotContain("- empty-recycle-bin：", user);
    }

    [Fact]
    public async Task AnalyzeAsync_ReportsProgress()
    {
        using var server = StubLlmServer.Reply("{\"summary\":\"s\",\"findings\":[]}");
        var (service, _, _) = CreateService(server.BaseUrl);
        using var client = new LlmClient();
        var progress = new RecordingProgress<string>();

        await service.AnalyzeAsync(SampleReport(), client, "sk-test", progress, CancellationToken.None);

        Assert.Contains(progress.Items, m => m.Contains("请求大模型"));
        Assert.Contains(progress.Items, m => m.Contains("校验模型输出"));
    }
}
