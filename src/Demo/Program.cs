using DebounceThrottle;

// 用假時鐘跑同一條輸入時間軸，三種策略並排看。
// 輸入：搜尋框打字 t=0..400ms 每 100ms 一個字，停 600ms，再打兩個字。
// 時間是假的，所以輸出每次都一樣，可以直接貼進 README 對照。

var inputs = new (int AtMs, string Text)[]
{
    (0, "c"), (100, "cs"), (200, "csh"), (300, "csha"), (400, "csharp"),
    (1000, "csharp sqlite"), (1100, "csharp sqlite wal"),
};

Console.WriteLine("Input timeline (search box typing):");
foreach (var (at, text) in inputs)
    Console.WriteLine($"  t={at,5}ms  push \"{text}\"");
Console.WriteLine();

Run("Debounce 300ms", clock => new Debouncer<string>(
    TimeSpan.FromMilliseconds(300), v => Print(clock, v), clock));
Run("Throttle 300ms leading+trailing", clock => new Throttler<string>(
    TimeSpan.FromMilliseconds(300), v => Print(clock, v), timeProvider: clock));
Run("Throttle 300ms leading only (trailing off)", clock => new Throttler<string>(
    TimeSpan.FromMilliseconds(300), v => Print(clock, v),
    leading: true, trailing: false, timeProvider: clock));

void Run(string title, Func<ManualClock, IDisposable> make)
{
    var clock = new ManualClock();
    Console.WriteLine($"== {title} ==");
    using var gate = make(clock);
    Action<string> push = gate switch
    {
        Debouncer<string> d => d.Push,
        Throttler<string> t => t.Push,
        _ => throw new InvalidOperationException(),
    };
    foreach (var (at, text) in inputs)
    {
        clock.AdvanceTo(at);
        push(text);
    }
    clock.AdvanceTo(3000);
    Console.WriteLine();
}

static void Print(ManualClock clock, string value) =>
    Console.WriteLine($"  t={clock.NowMs,5}ms  EMIT \"{value}\"");

/// <summary>Demo 專用假時鐘，跟 Verify 專案裡的是同一套想法。</summary>
sealed class ManualClock : TimeProvider
{
    private readonly List<ManualTimer> _timers = new();
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    public int NowMs => (int)(_now - DateTimeOffset.UnixEpoch).TotalMilliseconds;
    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void AdvanceTo(int ms)
    {
        var target = DateTimeOffset.UnixEpoch + TimeSpan.FromMilliseconds(ms);
        while (true)
        {
            var next = _timers.Where(t => t.DueAt is not null && t.DueAt <= target)
                .OrderBy(t => t.DueAt).FirstOrDefault();
            if (next is null) break;
            _now = next.DueAt!.Value;
            next.Fire();
        }
        _now = target;
    }

    internal DateTimeOffset Now => _now;

    sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period;
        public DateTimeOffset? DueAt { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.Now + dueTime;
            return true;
        }
        public void Fire()
        {
            DueAt = _period == Timeout.InfiniteTimeSpan ? null : owner.Now + _period;
            callback(state);
        }
        public void Dispose() => DueAt = null;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
