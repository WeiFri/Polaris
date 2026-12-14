using System;
using Microsoft.UI.Dispatching;
using SmartPCManager.Core;

namespace SmartPCManager.Platform;

/// <summary>WinUI 3 界面线程调度器（DispatcherQueue 的适配）。</summary>
internal sealed class WinUiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue _queue;

    public WinUiDispatcher(DispatcherQueue queue) => _queue = queue;

    public bool HasThreadAccess => _queue.HasThreadAccess;

    public bool TryEnqueue(Action action) => _queue.TryEnqueue(() => action());

    public IUiTimer CreateTimer() => new WinUiTimer(_queue.CreateTimer());

    private sealed class WinUiTimer : IUiTimer
    {
        private readonly DispatcherQueueTimer _timer;

        public WinUiTimer(DispatcherQueueTimer timer)
        {
            _timer = timer;
            _timer.Tick += OnTick;
        }

        public TimeSpan Interval { get => _timer.Interval; set => _timer.Interval = value; }

        public bool IsRepeating { get => _timer.IsRepeating; set => _timer.IsRepeating = value; }

        public event EventHandler? Tick;

        public void Start() => _timer.Start();

        public void Stop() => _timer.Stop();

        private void OnTick(DispatcherQueueTimer sender, object args) => Tick?.Invoke(this, EventArgs.Empty);
    }
}
