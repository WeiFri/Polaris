using System.Security.Principal;
using SmartPCManager.Services;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 后台服务启停：没有管理员权限时必须把"一项都做不了"如实报成失败，
/// 而不是返回 0/0/0 —— 否则界面和远程控制端都会把"什么都没做"当成"成功"。
///
/// 以管理员身份运行测试时这些用例会真的去停服务，所以直接跳过（返回即通过）。
/// </summary>
public sealed class PerformanceTweakServiceTests
{
    private static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    [Fact]
    public void ApplyServices_WithoutAdmin_CountsEveryRequestedServiceAsFailed()
    {
        if (IsAdmin()) return;

        var result = PerformanceTweakService.ApplyServices(stop: true, new[] { "SysMain", "WSearch" });

        Assert.Equal(0, result.Succeeded);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(2, result.Failed);
        Assert.Contains(result.Details, d => d.Contains("管理员"));
    }

    [Fact]
    public void ApplyServices_WithoutAdmin_DeduplicatesAndIgnoresBlankNames()
    {
        if (IsAdmin()) return;

        var result = PerformanceTweakService.ApplyServices(
            stop: true, new[] { "SysMain", "sysmain", "  ", "" });

        Assert.Equal(1, result.Failed);
    }

    [Fact]
    public void ApplyServices_WithoutAdmin_NoServices_ReportsNothing()
    {
        if (IsAdmin()) return;

        var result = PerformanceTweakService.ApplyServices(stop: false, new[] { " ", "" });

        Assert.Equal(0, result.Succeeded);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.Failed);
    }

    [Fact]
    public void ApplyServices_WithoutAdmin_DoesNotTouchProtectedServices()
    {
        if (IsAdmin()) return;

        // 受保护服务同样计入失败：没权限时压根不会走到"跳过"分支
        var result = PerformanceTweakService.ApplyServices(stop: true, new[] { "WinDefend", "EventLog" });

        Assert.Equal(2, result.Failed);
        Assert.Equal(0, result.Skipped);
    }
}
