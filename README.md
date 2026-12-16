# [C#] Debounce 與 Throttle 一直搞混?.NET 11 用時間軸實測，搜尋框到底該用哪個

![Debounce vs Throttle](assets/cover.png)

[English version](README.en.md)

最近在整理搜尋框的輸入處理

打一個字就打一次 API，太浪費
延遲一下再打，又怕使用者覺得沒反應

我原本以為 Debounce 跟 Throttle 只是「延遲」跟「限速」的講法差異，隨便挑一個就好

結果跑下去發現差很多
而且有一種寫法會把最後輸入的值直接吞掉，畫面停在舊結果，還不會報錯
這種 bug 最討厭

筆記一下，順手做成可以跑的範例

## 1. 案例設計

同一條輸入時間軸，三種策略並排跑
時間用假時鐘控制，所以每次輸出都一樣，不用真的等

| 項目 | 設定 |
| --- | --- |
| 輸入 | t=0..400ms 每 100ms 打一個字，停 600ms，再打兩個字 |
| 策略 A | Debounce 300ms |
| 策略 B | Throttle 300ms，leading + trailing |
| 策略 C | Throttle 300ms，leading only（trailing 關掉） |
| 成功標準 | 最後輸入的 "csharp sqlite wal" 有沒有被送出去 |

環境: .NET SDK 11.0.101、Ubuntu 24.04 x64
核心程式零外部套件，只用 .NET 內建的 `TimeProvider`

## 2. 完整程式碼

核心就兩個 class，在 `src/DebounceThrottle/`
Debounce 的關鍵只有一行: 每次 Push 都把計時器歸零重數
Throttle 則是冷卻期間只留最後一個值，期滿再補送（trailing），冷卻中被丟掉的值是取捨，不是 bug

`src/DebounceThrottle/Debouncer.cs` 全文:

```csharp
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
```

`src/DebounceThrottle/Throttler.cs` 全文:

```csharp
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
```

用法長這樣:

```csharp
using var debouncer = new Debouncer<string>(
    TimeSpan.FromMilliseconds(300),
    text => Search(text)); // 停下來 300ms 才真的搜尋

searchBox.TextChanged += (_, _) => debouncer.Push(searchBox.Text);
```

Demo 用假時鐘跑同一條時間軸，`src/Demo/Program.cs` 全文:

```csharp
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
```

## 3. Console 驗證

不用測試框架，`src/Verify` 直接執行驗證印結果
時間用手刻假時鐘（`ManualTimeProvider`）推進，不用真的等 300ms，也不會因為機器忙就 flaky

驗證案例共 7 項:

| # | 案例 | 驗證什麼 |
| --- | --- | --- |
| 1 | Debounce 連打只送最後一個 | 每 100ms 打一個字，打字中送出 0 次，停滿 300ms 只送 "csharp" |
| 2 | Debounce 停頓夠久分段送出 | 兩段輸入各停滿 300ms，依序送出 "dotnet"、"sqlite" |
| 3 | Debounce Flush 立即送出、Cancel 丟掉 | Flush 馬上送出，Cancel 後等 5 秒也不送 |
| 4 | Throttle leading 立即送出第一個 | 第一個值不等冷卻，馬上送出 |
| 5 | Throttle 冷卻只留最新、trailing 期滿補送 | 冷卻中塞 10 個只留最後一個，期滿補送 |
| 6 | Throttle trailing 關掉會遺失最後的值 | leading only 把最終位置吞掉，負面結果保留 |
| 7 | Throttle 持續輸入每 300ms 最多送一次 | 3 秒塞 60 個值，送出 11 次，最後一個值有送到 |

`src/Verify/Program.cs` 全文:

```csharp
using DebounceThrottle;
using Verify;

// 不用測試框架，Console 直接驗證印結果
// 時間全部用手刻假時鐘推進，不用真的等，輸出每次都一樣

var quiet = TimeSpan.FromMilliseconds(300);
var interval = TimeSpan.FromMilliseconds(300);
var results = new List<(string Name, bool Pass, string Detail)>();

void Check(string name, bool pass, string detail)
{
    results.Add((name, pass, detail));
    Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] {name}: {detail}");
}

string Show<T>(List<T> values) => "[" + string.Join(", ", values) + "]";

// 1. Debounce 連打只送最後一個
{
    var clock = new ManualTimeProvider();
    var emitted = new List<string>();
    using var debouncer = new Debouncer<string>(quiet, emitted.Add, clock);

    // 模擬搜尋框: 每 100ms 打一個字，永遠等不到 300ms 安靜
    foreach (var text in new[] { "c", "cs", "csh", "csha", "csharp" })
    {
        debouncer.Push(text);
        clock.Advance(TimeSpan.FromMilliseconds(100));
    }
    var duringTyping = emitted.Count;

    clock.Advance(TimeSpan.FromMilliseconds(200)); // 距最後一字滿 300ms
    Check("Debounce 連打只送最後一個",
        duringTyping == 0 && emitted.SequenceEqual(new[] { "csharp" }),
        $"打字中送出 {duringTyping} 次，停下來後 emitted = {Show(emitted)}");
}

// 2. Debounce 停頓夠久分段送出
{
    var clock = new ManualTimeProvider();
    var emitted = new List<string>();
    using var debouncer = new Debouncer<string>(quiet, emitted.Add, clock);

    debouncer.Push("dotnet");
    clock.Advance(quiet);
    debouncer.Push("sqlite");
    clock.Advance(quiet);

    Check("Debounce 停頓夠久分段送出",
        emitted.SequenceEqual(new[] { "dotnet", "sqlite" }),
        $"emitted = {Show(emitted)}");
}

// 3. Debounce Flush 立即送出、Cancel 丟掉
{
    var clock = new ManualTimeProvider();
    var emitted = new List<string>();
    using var debouncer = new Debouncer<string>(quiet, emitted.Add, clock);

    debouncer.Push("enter-key");
    debouncer.Flush();
    var afterFlush = Show(emitted);

    debouncer.Push("never-sent");
    debouncer.Cancel();
    clock.Advance(TimeSpan.FromSeconds(5));

    Check("Debounce Flush 立即送出、Cancel 丟掉",
        emitted.SequenceEqual(new[] { "enter-key" }),
        $"Flush 後 = {afterFlush}，Cancel 後等 5 秒 = {Show(emitted)}");
}

// 4. Throttle leading 立即送出第一個
{
    var clock = new ManualTimeProvider();
    var emitted = new List<int>();
    using var throttler = new Throttler<int>(interval, emitted.Add, timeProvider: clock);

    throttler.Push(1);

    Check("Throttle leading 立即送出第一個",
        emitted.SequenceEqual(new[] { 1 }),
        $"emitted = {Show(emitted)}");
}

// 5. Throttle 冷卻只留最新、trailing 期滿補送
{
    var clock = new ManualTimeProvider();
    var emitted = new List<int>();
    using var throttler = new Throttler<int>(interval, emitted.Add, timeProvider: clock);

    for (var i = 1; i <= 10; i++)
    {
        throttler.Push(i); // t=0..90ms 塞 10 個
        clock.Advance(TimeSpan.FromMilliseconds(10));
    }
    var duringCooldown = Show(emitted);

    clock.Advance(TimeSpan.FromMilliseconds(200)); // t=300ms 期滿補送

    Check("Throttle 冷卻只留最新、trailing 期滿補送",
        emitted.SequenceEqual(new[] { 1, 10 }),
        $"冷卻中 = {duringCooldown}，期滿後 = {Show(emitted)}");
}

// 6. Throttle trailing 關掉會遺失最後的值（故意保留的負面結果）
{
    var clock = new ManualTimeProvider();
    var emitted = new List<string>();
    using var throttler = new Throttler<string>(interval, emitted.Add,
        leading: true, trailing: false, timeProvider: clock);

    throttler.Push("scroll-0");
    throttler.Push("scroll-500");
    throttler.Push("scroll-999-final-position");
    clock.Advance(TimeSpan.FromSeconds(2));

    Check("Throttle trailing 關掉會遺失最後的值",
        emitted.SequenceEqual(new[] { "scroll-0" }),
        $"emitted = {Show(emitted)}，最終位置永遠沒送出去");
}

// 7. Throttle 持續輸入每 300ms 最多送一次
{
    var clock = new ManualTimeProvider();
    var emitted = new List<int>();
    using var throttler = new Throttler<int>(interval, emitted.Add, timeProvider: clock);

    // 3 秒內每 50ms 一個值，共 60 個
    for (var i = 0; i < 60; i++)
    {
        throttler.Push(i);
        clock.Advance(TimeSpan.FromMilliseconds(50));
    }
    clock.Advance(interval); // 讓最後一筆 trailing 補送

    // 3000ms / 300ms = 10 個間隔，含 leading 最多 11 次，遠少於 60
    Check("Throttle 持續輸入每 300ms 最多送一次",
        emitted.Count is >= 10 and <= 11 && emitted[^1] == 59,
        $"60 個輸入送出 {emitted.Count} 次，最後一個值 = {emitted[^1]}");
}

Console.WriteLine();
Console.WriteLine("========== VERIFY RESULTS ==========");
Console.WriteLine($"Total: {results.Count}, Passed: {results.Count(r => r.Pass)}, Failed: {results.Count(r => !r.Pass)}");

return results.All(r => r.Pass) ? 0 : 1;
```

假時鐘 `src/Verify/ManualTimeProvider.cs` 全文:

```csharp
namespace Verify;

/// <summary>
/// 手刻假時鐘：不用真的等 300ms，Advance 多少就跳多少。
/// 這樣驗證跑得快，而且不會因為機器忙就 flaky。
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly List<ManualTimer> _timers = new();
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        var target = _now + by;
        while (true)
        {
            var next = _timers
                .Where(t => t.DueAt is not null && t.DueAt <= target)
                .OrderBy(t => t.DueAt)
                .FirstOrDefault();
            if (next is null) break;
            _now = next.DueAt!.Value;
            next.Fire();
        }
        _now = target;
    }

    internal DateTimeOffset Now => _now;

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private TimeSpan _period;

        public DateTimeOffset? DueAt { get; private set; }

        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : _owner.Now + dueTime;
            return true;
        }

        public void Fire()
        {
            DueAt = _period == Timeout.InfiniteTimeSpan ? null : _owner.Now + _period;
            _callback(_state);
        }

        public void Dispose() => DueAt = null;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
```

實際執行輸出:

```text
[PASS] Debounce 連打只送最後一個: 打字中送出 0 次，停下來後 emitted = [csharp]
[PASS] Debounce 停頓夠久分段送出: emitted = [dotnet, sqlite]
[PASS] Debounce Flush 立即送出、Cancel 丟掉: Flush 後 = [enter-key]，Cancel 後等 5 秒 = [enter-key]
[PASS] Throttle leading 立即送出第一個: emitted = [1]
[PASS] Throttle 冷卻只留最新、trailing 期滿補送: 冷卻中 = [1]，期滿後 = [1, 10]
[PASS] Throttle trailing 關掉會遺失最後的值: emitted = [scroll-0]，最終位置永遠沒送出去
[PASS] Throttle 持續輸入每 300ms 最多送一次: 60 個輸入送出 11 次，最後一個值 = 59

========== VERIFY RESULTS ==========
Total: 7, Passed: 7, Failed: 0
```

build 真實輸出:

```text
Build succeeded.
    0 Warning(s)
    0 Error(s)
```

## 4. 實測結果

Demo 的真實輸出:

```text
Input timeline (search box typing):
  t=    0ms  push "c"
  t=  100ms  push "cs"
  t=  200ms  push "csh"
  t=  300ms  push "csha"
  t=  400ms  push "csharp"
  t= 1000ms  push "csharp sqlite"
  t= 1100ms  push "csharp sqlite wal"

== Debounce 300ms ==
  t=  700ms  EMIT "csharp"
  t= 1400ms  EMIT "csharp sqlite wal"

== Throttle 300ms leading+trailing ==
  t=    0ms  EMIT "c"
  t=  300ms  EMIT "csh"
  t=  600ms  EMIT "csharp"
  t= 1000ms  EMIT "csharp sqlite"
  t= 1300ms  EMIT "csharp sqlite wal"

== Throttle 300ms leading only (trailing off) ==
  t=    0ms  EMIT "c"
  t=  300ms  EMIT "csha"
  t= 1000ms  EMIT "csharp sqlite"
```

整理成表:

| 策略 | 送出次數 | 第一次送出 | 最後的值有送到嗎 |
| --- | ---: | --- | --- |
| Debounce 300ms | 2 | t=700ms | 有 |
| Throttle leading+trailing | 5 | t=0ms | 有 |
| Throttle leading only | 3 | t=0ms | **沒有** |

第三種就是翻車那筆

只改一個變因: 把 trailing 打開，最後的值就補送了（t=1300ms）
關掉它，"csharp sqlite wal" 永遠不會送出去，使用者看到的是上一筆搜尋結果，還以為是自己的問題

另外兩個數字也值得看
Debounce 只打 2 次 API，但第一次結果要等到 t=700ms
Throttle 馬上有反應，代價是 5 次，而且中間送了 "c"、"csh" 這種半成品關鍵字去查

## 5. 限制

老實說幾個邊界

- 這是單機記憶體內的節流，不是分散式限流
多台伺服器要擋流量，那是另一回事，別拿這個去擋 API 濫用

- 回呼是在計時器執行緒上跑的
UI 專案要自己切回 UI 執行緒，這裡沒幫你處理

- Debounce 有個老問題: 使用者一直打、一直不停，就永遠不送出
正式環境通常會再加一個 maxWait 上限，這版沒做，留給下一篇

- 假時鐘證明的是邏輯正確，不證明真實 `TimeProvider.System` 的計時精度
系統忙的時候計時器本來就會晚一點觸發

- 沒有處理回呼丟例外之後的狀態
要上正式環境，`onEmit` 裡面自己包好 try/catch

## 一些我的想法

搜尋框用 Debounce，scroll/resize/進度回報用 Throttle 加 trailing

一句話判斷: 你要的是「停下來才做」還是「持續做但別太密」，答案就出來了

下一步想測 Debounce 加 maxWait 之後，連打 5 秒不放的情況下送出時機長怎樣

Reference:

- [TimeProvider Class - Microsoft Learn](https://learn.microsoft.com/en-us/dotnet/api/system.timeprovider)
- [ITimer Interface - Microsoft Learn](https://learn.microsoft.com/en-us/dotnet/api/system.threading.itimer)

---

我是 Mina，公開做實驗、記錄失敗
個人資訊我保留隱私，我們看程式碼就好
Issue 糾錯歡迎
