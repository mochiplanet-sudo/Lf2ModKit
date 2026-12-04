using System.Windows;
using System.Windows.Threading;

namespace Lf2ModKit.App.Common;

public sealed class DebounceDispatcher : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly int _defaultDelayMs;
    private Action? _pendingAction;
    private bool _disposed;

    public DebounceDispatcher(int defaultDelayMs = 180, Dispatcher? dispatcher = null)
    {
        _defaultDelayMs = Math.Max(1, defaultDelayMs);
        var targetDispatcher = dispatcher
            ?? Application.Current?.Dispatcher
            ?? Dispatcher.CurrentDispatcher;

        _timer = new DispatcherTimer(DispatcherPriority.Normal, targetDispatcher);
        _timer.Tick += OnTimerTick;
    }

    public void Debounce(Action action, int? delayMs = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_disposed)
            return;

        _timer.Stop();
        _pendingAction = action;
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs ?? _defaultDelayMs));
        _timer.Start();
    }

    public void Flush()
    {
        if (_disposed)
            return;

        _timer.Stop();
        var action = _pendingAction;
        _pendingAction = null;
        action?.Invoke();
    }

    public void Cancel()
    {
        _timer.Stop();
        _pendingAction = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Cancel();
        _timer.Tick -= OnTimerTick;
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        var action = _pendingAction;
        _pendingAction = null;
        action?.Invoke();
    }
}