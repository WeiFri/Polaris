using System;
using System.IO;
using SmartPCManager.Core;
using Xunit;

namespace Polaris.CoreTests;

/// <summary>
/// 便携数据锚点：必须指向真实 EXE 所在目录，而不是单文件发布时解压出来的临时目录。
/// </summary>
public sealed class AppPathsTests
{
    [Fact]
    public void BaseDirectory_IsRootedEndsWithSeparatorAndExists()
    {
        var dir = AppPaths.BaseDirectory;

        Assert.True(Path.IsPathRooted(dir));
        Assert.EndsWith(Path.DirectorySeparatorChar.ToString(), dir);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void BaseDirectory_AnchorsToRealExecutableDirectory()
    {
        var processPath = Environment.ProcessPath;

        var hostedByRealExe = !string.IsNullOrEmpty(processPath)
                              && processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                              && !Path.GetFileName(processPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase);

        var expected = hostedByRealExe
            ? Path.GetDirectoryName(processPath)! + Path.DirectorySeparatorChar
            : AppContext.BaseDirectory;

        Assert.Equal(expected, AppPaths.BaseDirectory);
    }

    [Fact]
    public void BaseDirectory_IsStableAcrossCalls()
        => Assert.Same(AppPaths.BaseDirectory, AppPaths.BaseDirectory);
}
