namespace DebounceThrottle;

/// <summary>
/// Throttle：每個 interval 最多送出一次。
/// leading=true 時第一個值立刻送出；trailing=true 時，冷卻期間最後一個值會在期滿補送。
/// 適合 scroll / resize / 進度回報：要持續有反應，但不要洗版。
/// </summary>
public sealed class Throttler<T> : IDisposable
{
    private readonly TimeSpan _interval;
    private readonly Action<T> _onEmit;
    private readonly TimeProvider _time;
    private readonly bool _leading;
    private readonly bool _trailing;
    private readonly object _gate = new();
    private ITimer? _timer;
    private bool _coolingDown;
    private T? _pending;
    private bool _hasPending;
    private bool _disposed;

    public Throttler(TimeSpan interval, Action<T> onEmit,
        bool leading = true, bool trailing = true, TimeProvider? timeProvider = null)
    {
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), "interval must be positive");
        if (!leading && !trailing)
            throw new ArgumentException("leading and trailing cannot both be false; nothing would ever emit");
        _interval = interval;
        _onEmit = onEmit ?? throw new ArgumentNullException(nameof(onEmit));
        _leading = leading;
        _trailing = trailing;
        _time = timeProvider ?? TimeProvider.System;
    }

    public void Push(T value)
    {
        T? emitNow = default;
        var shouldEmit = false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_coolingDown)
            {
                _coolingDown = true;
                _timer ??= _time.CreateTimer(static s => ((Throttler<T>)s!).OnCooldownEnd(), this,
                    Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _timer.Change(_interval, Timeout.InfiniteTimeSpan);
                if (_leading)
                {
                    emitNow = value;
                    shouldEmit = true;
                }
                else if (_trailing)
                {
                    _pending = value;
                    _hasPending = true;
                }
            }
            else if (_trailing)
            {
                // 冷卻中只留最後一個，前面的直接丟掉。這是 throttle 的取捨，不是 bug。
                _pending = value;
                _hasPending = true;
            }
            // trailing=false 且冷卻中：值直接被丟掉。Demo 裡有實測這一筆。
        }
        if (shouldEmit) _onEmit(emitNow!);
    }

    private void OnCooldownEnd()
    {
        T? emitNow = default;
        var shouldEmit = false;
        lock (_gate)
        {
            if (_disposed) return;
            if (_hasPending)
            {
                emitNow = _pending;
                shouldEmit = true;
                _pending = default;
                _hasPending = false;
                // 補送之後重新進入冷卻，避免下一個值馬上又送，間隔就破了。
                _timer?.Change(_interval, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _coolingDown = false;
            }
        }
        if (shouldEmit) _onEmit(emitNow!);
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
