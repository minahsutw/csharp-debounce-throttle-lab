# [C#] Debounce vs Throttle on .NET 11: a timeline lab for search boxes

![Debounce vs Throttle](assets/cover.png)

[中文版](README.md)

I was cleaning up search-box input handling recently.

One API call per keystroke is wasteful. Delay it, and the UI feels dead.

I honestly thought debounce and throttle were just two names for "slow it down a bit" and either one would do.

Then I ran the same input through both. They are not interchangeable. And one common throttle setup silently swallows the final value, leaving stale results on screen with no error anywhere. That is the worst kind of bug.

So I wrote it down as a runnable lab.

## Experiment design

One input timeline, three strategies side by side. Time is driven by a fake clock, so the output is identical on every run. No real waiting.

| Item | Setup |
| --- | --- |
| Input | One keystroke every 100ms from t=0 to 400ms, a 600ms pause, then two more |
| Strategy A | Debounce 300ms |
| Strategy B | Throttle 300ms, leading + trailing |
| Strategy C | Throttle 300ms, leading only (trailing off) |
| Pass condition | Does the final value "csharp sqlite wal" ever get emitted? |

Environment: .NET SDK 11.0.101, Ubuntu 24.04 x64. The core has zero external packages, only the built-in `TimeProvider`.

## Code

Two small classes live in `src/DebounceThrottle/`.

The whole debounce trick is one line: every push resets the timer.

```csharp
public void Push(T value)
{
    lock (_gate)
    {
        _pending = value;
        _hasPending = true;
        _timer ??= _time.CreateTimer(static s => ((Debouncer<T>)s!).Fire(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer.Change(_quietPeriod, Timeout.InfiniteTimeSpan); // reset the clock
    }
}
```

Throttle keeps only the latest value during cooldown and emits it when the interval ends (trailing). Values dropped during cooldown are the trade-off, not a bug.

Usage:

```csharp
using var debouncer = new Debouncer<string>(
    TimeSpan.FromMilliseconds(300),
    text => Search(text)); // only searches after 300ms of quiet

searchBox.TextChanged += (_, _) => debouncer.Push(searchBox.Text);
```

Tests use a hand-written fake clock (`ManualTimeProvider`), so nothing actually waits 300ms and CI does not flake when the machine is busy.

## Measured results

Real output from `dotnet run --project src/Demo`:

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

As a table:

| Strategy | Emissions | First emit | Final value delivered? |
| --- | ---: | --- | --- |
| Debounce 300ms | 2 | t=700ms | Yes |
| Throttle leading+trailing | 5 | t=0ms | Yes |
| Throttle leading only | 3 | t=0ms | **No** |

The third row is the failure worth keeping.

Change exactly one variable, turn trailing back on, and the final value arrives at t=1300ms. Leave it off and "csharp sqlite wal" never emits. The user stares at the previous search result and assumes they typed it wrong.

Two more numbers matter. Debounce makes only 2 API calls, but the first result waits until t=700ms. Throttle reacts instantly at the cost of 5 calls, including half-typed queries like "c" and "csh".

## Run it

```bash
dotnet build -c Release
dotnet test -c Release
dotnet run -c Release --project src/Demo
```

7 tests cover: fast typing emits only the last value, long pauses emit per burst, Flush/Cancel, leading emits immediately, cooldown keeps only the latest, trailing off loses the final value, and a sustained stream emits at most once per 300ms.

## Limitations

Honest boundaries:

- This is in-memory, single-process gating, not distributed rate limiting. Do not use it to stop API abuse across servers.
- Callbacks run on a timer thread. UI apps must marshal back to the UI thread themselves.
- Debounce has the classic flaw: if the user never stops typing, nothing ever emits. Production code usually adds a maxWait cap. Not in this version; that is the next experiment.
- The fake clock proves the logic, not the timing precision of the real `TimeProvider.System`. Under load, timers fire late. That is normal.
- Exceptions thrown by the emit callback are not handled for you. Wrap `onEmit` in try/catch before shipping.

## Conclusion

Search boxes want debounce. Scroll, resize, and progress reporting want throttle with trailing on.

One-line test: do you want "act when it stops" or "keep acting, just not too often"? The answer picks the tool.

Next I want to measure debounce with a maxWait cap while typing non-stop for 5 seconds.

References:

- [TimeProvider Class - Microsoft Learn](https://learn.microsoft.com/en-us/dotnet/api/system.timeprovider)
- [ITimer Interface - Microsoft Learn](https://learn.microsoft.com/en-us/dotnet/api/system.threading.itimer)

---

I am Mina. I run experiments in public and keep the failures in. I keep personal details private — let's focus on the code. Corrections via Issues are welcome.
