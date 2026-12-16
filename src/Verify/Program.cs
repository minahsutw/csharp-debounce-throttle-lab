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
