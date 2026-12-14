using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SmartPCManager.Core;

/// <summary>
/// 轻量事件总线：模块 → UI / 模块 → 模块 的解耦通信通道。
/// 订阅按事件类型精确匹配，处理器异常不会影响发布方。
/// </summary>
public interface IEventBus
{
    void Publish<T>(T message) where T : notnull;
    IDisposable Subscribe<T>(Action<T> handler) where T : notnull;
}

public sealed class EventBus : IEventBus
{
    private readonly Dictionary<Type, List<Delegate>> _handlers = new();
    private readonly object _lock = new();

    public void Publish<T>(T message) where T : notnull
    {
        List<Delegate> snapshot;
        lock (_lock)
        {
            if (!_handlers.TryGetValue(typeof(T), out var list)) return;
            snapshot = new List<Delegate>(list);
        }

        foreach (var d in snapshot)
        {
            try
            {
                ((Action<T>)d)(message);
            }
            catch (Exception ex)
            {
                // 事件处理器异常不应中断发布方
                Debug.WriteLine($"[EventBus] 处理器异常：{ex}");
            }
        }
    }

    public IDisposable Subscribe<T>(Action<T> handler) where T : notnull
    {
        lock (_lock)
        {
            if (!_handlers.TryGetValue(typeof(T), out var list))
            {
                list = new List<Delegate>();
                _handlers[typeof(T)] = list;
            }
            list.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (_lock)
            {
                if (_handlers.TryGetValue(typeof(T), out var l)) l.Remove(handler);
            }
        });
    }

    private sealed class Subscription : IDisposable
    {
        private readonly Action _dispose;
        private bool _disposed;

        public Subscription(Action dispose) => _dispose = dispose;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _dispose();
        }
    }
}
