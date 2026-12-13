using DebounceThrottle;

namespace DebounceThrottle.Tests;

public class DebouncerTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    [Fact]
    public void Typing_fast_emits_only_the_last_value_once()
    {
        var clock = new ManualTimeProvider();
        var emitted = new List<string>();
        using var debouncer = new Debouncer<string>(Quiet, emitted.Add, clock);

        // 模擬搜尋框：每 100ms 打一個字，永遠等不到 300ms 安靜
        foreach (var text in new[] { "c", "cs", "csh", "csha", "csharp" })
        {
            debouncer.Push(text);
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
        Assert.Empty(emitted);

        clock.Advance(TimeSpan.FromMilliseconds(200)); // 距最後一字滿 300ms
        Assert.Equal(new[] { "csharp" }, emitted);
    }

    [Fact]
    public void Pause_long_enough_emits_each_burst()
    {
        var clock = new ManualTimeProvider();
        var emitted = new List<string>();
        using var debouncer = new Debouncer<string>(Quiet, emitted.Add, clock);

        debouncer.Push("dotnet");
        clock.Advance(Quiet);
        debouncer.Push("sqlite");
        clock.Advance(Quiet);

        Assert.Equal(new[] { "dotnet", "sqlite" }, emitted);
    }

    [Fact]
    public void Flush_emits_immediately_and_cancel_drops()
    {
        var clock = new ManualTimeProvider();
        var emitted = new List<string>();
        using var debouncer = new Debouncer<string>(Quiet, emitted.Add, clock);

        debouncer.Push("enter-key");
        debouncer.Flush();
        Assert.Equal(new[] { "enter-key" }, emitted);

        debouncer.Push("never-sent");
        debouncer.Cancel();
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "enter-key" }, emitted);
    }
}

public class ThrottlerTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(300);

    [Fact]
    public void Leading_emits_first_value_immediately()
    {
        var clock = new ManualTimeProvider();
        var emitted = new List<int>();
        using var throttler = new Throttler<int>(Interval, emitted.Add, timeProvider: clock);

        throttler.Push(1);
        Assert.Equal(new[] { 1 }, emitted);
    }

    [Fact]
    public void Cooldown_keeps_only_latest_and_trailing_emits_it()
    {
        var clock = new ManualTimeProvider();
        var emitted = new List<int>();
        using var throttler = new Throttler<int>(Interval, emitted.Add, timeProvider: clock);

        for (var i = 1; i <= 10; i++)
        {
            throttler.Push(i); // t=0..90ms 塞 10 個
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }
        Assert.Equal(new[] { 1 }, emitted); // 冷卻中，2..10 只留最後一個

        clock.Advance(TimeSpan.FromMilliseconds(200)); // t=300ms 期滿補送
        Assert.Equal(new[] { 1, 10 }, emitted);
    }

    [Fact]
    public void Without_trailing_the_last_value_is_lost()
    {
        // 這一筆是故意保留的負面結果：leading-only throttle 會把最後的值吞掉。
        var clock = new ManualTimeProvider();
        var emitted = new List<string>();
        using var throttler = new Throttler<string>(Interval, emitted.Add,
            leading: true, trailing: false, timeProvider: clock);

        throttler.Push("scroll-0");
        throttler.Push("scroll-500");
        throttler.Push("scroll-999-final-position");
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(new[] { "scroll-0" }, emitted); // 最終位置永遠沒送出去
    }

    [Fact]
    public void Sustained_stream_emits_at_most_once_per_interval()
    {
        var clock = new ManualTimeProvider();
        var emitted = new List<int>();
        using var throttler = new Throttler<int>(Interval, emitted.Add, timeProvider: clock);

        // 3 秒內每 50ms 一個值，共 60 個
        for (var i = 0; i < 60; i++)
        {
            throttler.Push(i);
            clock.Advance(TimeSpan.FromMilliseconds(50));
        }
        clock.Advance(Interval); // 讓最後一筆 trailing 補送

        // 3000ms / 300ms = 10 個間隔，含 leading 最多 11 次，遠少於 60
        Assert.InRange(emitted.Count, 10, 11);
        Assert.Equal(59, emitted[^1]); // 最後一個值有送到
    }
}
