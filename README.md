# [C#] Debounce 與 Throttle 一直搞混？.NET 8 用時間軸實測，搜尋框到底該用哪個

![Debounce vs Throttle](assets/cover.png)

[English version](README.en.md)

最近在整理搜尋框的輸入處理。

打一個字就打一次 API，太浪費。延遲一下再打，又怕使用者覺得沒反應。

我原本以為 Debounce 跟 Throttle 只是「延遲」跟「限速」的講法差異，隨便挑一個就好。

結果跑下去發現差很多。而且有一種寫法會把最後輸入的值直接吞掉，畫面停在舊結果，還不會報錯。這種 bug 最討厭。

筆記一下，順手做成可以跑的範例。

## 案例設計

同一條輸入時間軸，三種策略並排跑。時間用假時鐘控制，所以每次輸出都一樣，不用真的等。

| 項目 | 設定 |
| --- | --- |
| 輸入 | t=0..400ms 每 100ms 打一個字，停 600ms，再打兩個字 |
| 策略 A | Debounce 300ms |
| 策略 B | Throttle 300ms，leading + trailing |
| 策略 C | Throttle 300ms，leading only（trailing 關掉） |
| 成功標準 | 最後輸入的 "csharp sqlite wal" 有沒有被送出去 |

環境：.NET SDK 8.0.428、Ubuntu 24.04 x64。核心程式零外部套件，只用 .NET 內建的 `TimeProvider`。

## 程式碼

核心就兩個 class，在 `src/DebounceThrottle/`。

Debounce 的關鍵只有一行：每次 Push 都把計時器歸零重數。

```csharp
public void Push(T value)
{
    lock (_gate)
    {
        _pending = value;
        _hasPending = true;
        _timer ??= _time.CreateTimer(static s => ((Debouncer<T>)s!).Fire(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer.Change(_quietPeriod, Timeout.InfiniteTimeSpan); // 歸零重數
    }
}
```

Throttle 則是冷卻期間只留最後一個值，期滿再補送（trailing）。冷卻中被丟掉的值是取捨，不是 bug。

用法長這樣：

```csharp
using var debouncer = new Debouncer<string>(
    TimeSpan.FromMilliseconds(300),
    text => Search(text)); // 停下來 300ms 才真的搜尋

searchBox.TextChanged += (_, _) => debouncer.Push(searchBox.Text);
```

測試用手刻的假時鐘（`ManualTimeProvider`），不用真的等 300ms，CI 上也不會因為機器忙就 flaky。

## 實測結果

`dotnet run --project src/Demo` 的真實輸出：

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

整理成表：

| 策略 | 送出次數 | 第一次送出 | 最後的值有送到嗎 |
| --- | ---: | --- | --- |
| Debounce 300ms | 2 | t=700ms | 有 |
| Throttle leading+trailing | 5 | t=0ms | 有 |
| Throttle leading only | 3 | t=0ms | **沒有** |

第三種就是翻車那筆。

只改一個變因：把 trailing 打開，最後的值就補送了（t=1300ms）。關掉它，"csharp sqlite wal" 永遠不會送出去，使用者看到的是上一筆搜尋結果，還以為是自己的問題。

另外兩個數字也值得看。Debounce 只打 2 次 API，但第一次結果要等到 t=700ms。Throttle 馬上有反應，代價是 5 次，而且中間送了 "c"、"csh" 這種半成品關鍵字去查。

## 怎麼跑

```bash
dotnet build -c Release
dotnet test -c Release
dotnet run -c Release --project src/Demo
```

測試共 7 個，涵蓋：連打只送最後一個、停頓夠久分段送出、Flush/Cancel、leading 立即送出、冷卻只留最新、trailing 關掉會遺失最後的值、持續輸入每 300ms 最多送一次。

## 限制

老實說幾個邊界。

- 這是單機記憶體內的節流，不是分散式限流。多台伺服器要擋流量，那是另一回事，別拿這個去擋 API 濫用。
- 回呼是在計時器執行緒上跑的。UI 專案要自己切回 UI 執行緒，這裡沒幫你處理。
- Debounce 有個老問題：使用者一直打、一直不停，就永遠不送出。正式環境通常會再加一個 maxWait 上限，這版沒做，留給下一篇。
- 假時鐘證明的是邏輯正確，不證明真實 `TimeProvider.System` 的計時精度。系統忙的時候計時器本來就會晚一點觸發。
- 沒有處理回呼丟例外之後的狀態。要上正式環境，`onEmit` 裡面自己包好 try/catch。

## 結論

搜尋框用 Debounce，scroll/resize/進度回報用 Throttle 加 trailing。

一句話判斷：你要的是「停下來才做」還是「持續做但別太密」，答案就出來了。

下一步想測 Debounce 加 maxWait 之後，連打 5 秒不放的情況下送出時機長怎樣。

Reference:

- [TimeProvider Class - Microsoft Learn](https://learn.microsoft.com/en-us/dotnet/api/system.timeprovider)
- [ITimer Interface - Microsoft Learn](https://learn.microsoft.com/en-us/dotnet/api/system.threading.itimer)

---

我是 Mina，公開做實驗、記錄失敗。個人資訊我保留隱私，我們看程式碼就好。Issue 糾錯歡迎。
