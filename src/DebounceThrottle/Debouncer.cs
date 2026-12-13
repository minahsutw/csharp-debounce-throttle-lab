namespace DebounceThrottle;

/// <summary>
/// Debounce：一直有新值進來就一直延後，停下來滿 quietPeriod 才送出最後一個值。
/// 適合搜尋框：使用者還在打字，就不要一直打 API。
/// </summary>
public sealed class Debouncer<T> : IDisposable
{
    private readonly TimeSpan _quietPeriod;
    private readonly Action<T> _onEmit;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private ITimer? _timer;
    private T? _pending;
    private bool _hasPending;
    private bool _disposed;

    public Debouncer(TimeSpan quietPeriod, Action<T> onEmit, TimeProvider? timeProvider = null)
    {
        if (quietPeriod <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(quietPeriod), "quiet period must be positive");
        _quietPeriod = quietPeriod;
        _onEmit = onEmit ?? throw new ArgumentNullException(nameof(onEmit));
        _time = timeProvider ?? TimeProvider.System;
    }

    public void Push(T value)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pending = value;
            _hasPending = true;
            // 關鍵就這行：每次 Push 都把計時器歸零重數。
            _timer ??= _time.CreateTimer(static s => ((Debouncer<T>)s!).Fire(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Change(_quietPeriod, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>不等了，馬上送出待送的值（例如使用者按了 Enter）。</summary>
    public void Flush()
    {
        T value;
        lock (_gate)
        {
            if (!_hasPending) return;
            value = _pending!;
            _hasPending = false;
            _pending = default;
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        _onEmit(value);
    }

    /// <summary>丟掉待送的值，不送出。</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _hasPending = false;
            _pending = default;
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire()
    {
        T value;
        lock (_gate)
        {
            if (!_hasPending || _disposed) return;
            value = _pending!;
            _hasPending = false;
            _pending = default;
        }
        _onEmit(value);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _hasPending = false;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
