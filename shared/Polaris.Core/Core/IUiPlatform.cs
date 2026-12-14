using System;

namespace SmartPCManager.Core;

/// <summary>
/// 界面线程上的定时器：WinUI 的 DispatcherQueueTimer 与 WPF 的 DispatcherTimer 的共同抽象。
/// </summary>
public interface IUiTimer
{
    TimeSpan Interval { get; set; }
    bool IsRepeating { get; set; }
    event EventHandler Tick;
    void Start();
    void Stop();
}

/// <summary>
/// 界面线程调度器的抽象。共享库不能直接依赖 WinUI 或 WPF，
/// 需要切回界面线程时一律通过它，由界面工程在启动时注入实现。
/// </summary>
public interface IUiDispatcher
{
    /// <summary>当前线程是否就是界面线程。</summary>
    bool HasThreadAccess { get; }

    /// <summary>把操作排到界面线程执行；界面线程已关闭时返回 false。</summary>
    bool TryEnqueue(Action action);

    /// <summary>创建运行在界面线程上的定时器。</summary>
    IUiTimer CreateTimer();
}

/// <summary>
/// 剪贴板抽象：WinUI 用 WinRT 的 DataPackage，WPF 用 System.Windows.Clipboard。
/// </summary>
public interface IUiClipboard
{
    void SetText(string text);
}
