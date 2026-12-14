using System;
using System.Windows.Threading;
using SmartPCManager.Core;

namespace SmartPCManager.Wpf.Platform;

/// <summary>WPF 界面线程调度器（Dispatcher 的适配）。</summary>
internal sealed class WpfDispatcher : IUiDispatcher
{
    private readonly Dispatcher _dispatcher;

    public WpfDispatcher(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public bool HasThreadAccess => _dispatcher.CheckAccess();

    public bool TryEnqueue(Action action)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return false;

        _dispatcher.BeginInvoke(action);
        return true;
    }

    public IUiTimer CreateTimer() => new WpfUiTimer(_dispatcher);

    private sealed class WpfUiTimer : IUiTimer
    {
        private readonly DispatcherTimer _timer;
        private bool _isRepeating = true;

        public WpfUiTimer(Dispatcher dispatcher)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
            _timer.Tick += OnTick;
        }

        public TimeSpan Interval { get => _timer.Interval; set => _timer.Interval = value; }

        /// <summary>WPF 的 DispatcherTimer 只会重复触发；单次触发由这里在第一次 Tick 后停表。</summary>
        public bool IsRepeating
        {
            get => _isRepeating;
            set => _isRepeating = value;
        }

        public event EventHandler? Tick;

        public void Start() => _timer.Start();

        public void Stop() => _timer.Stop();

        private void OnTick(object? sender, EventArgs e)
        {
            if (!_isRepeating) _timer.Stop();
            Tick?.Invoke(this, EventArgs.Empty);
        }
    }
}
