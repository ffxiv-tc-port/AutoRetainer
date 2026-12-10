using ECommons.Interop;

namespace AutoRetainer.Scheduler;

/// <summary>
/// 「與傳喚鈴互動時按住暫時鍵（C.TempCollectB）＝這一次開鈴全程只領取、不重新指派」。
/// 契約：只在框架執行緒呼叫；鎖定不存檔、不改任何設定，離開傳喚鈴（OccupiedSummoningBell 變回 false）就解除。
/// 時間窗見 <see cref="TempCollectWindow"/>；手動點鈴與 AutoRetainer 自己點鈴都走同一個條件旗標，所以同一套規則。
/// 「現在按著」本身照舊也算（沿用原本的即時判斷），鎖定只是把開鈴那一刻的按鍵延續到整次開鈴。
/// </summary>
internal static unsafe class TempCollectSession
{
    private static long? LastHeldAt;
    private static long? BellOpenedAt;
    private static int TempCollectedCount;

    internal static bool Locked { get; private set; }

    /// <summary>暫時鍵現在按著（遊戲視窗非作用中不算：IsKeyPressed 連別的程式裡按的鍵都讀得到）。</summary>
    internal static bool HeldNow()
    {
        if(C.TempCollectB == LimitedKeys.None || !IsKeyPressed(C.TempCollectB)) return false;
        // CSFramework.Instance() 是 isPointer:true 的靜態位址，會合法回 null；讀不到就當作視窗非作用中。
        var framework = CSFramework.Instance();
        return framework != null && !framework->WindowInactive;
    }

    /// <summary>暫時只領取是否生效（不含「領取回報」常駐模式本身）。</summary>
    internal static bool Active => Locked || HeldNow();

    /// <summary>每幀呼叫：記下最後一次看到鍵按著的時間；開鈴後的窗內補鎖定。</summary>
    internal static void Tick()
    {
        if(!HeldNow()) return;
        var now = Environment.TickCount64;
        LastHeldAt = now;
        if(!Locked && BellOpenedAt is long opened && TempCollectWindow.ShouldLockWhileOpen(true, now, opened))
        {
            Lock(now - opened);
        }
    }

    internal static void OnBellOccupiedChanged(bool occupied)
    {
        var now = Environment.TickCount64;
        if(occupied)
        {
            BellOpenedAt = now;
            TempCollectedCount = 0;
            if(!Locked && TempCollectWindow.ShouldLockAtBellOpen(LastHeldAt, now))
            {
                Lock(LastHeldAt.Value - now);
            }
            return;
        }
        BellOpenedAt = null;
        if(Locked)
        {
            Locked = false;
            PluginLog.Information($"[TempCollect] 離開傳喚鈴，解除這次開鈴的暫時只領取（這次有 {TempCollectedCount} 位僱員因此只領取、沒有重新指派）。");
        }
        TempCollectedCount = 0;
    }

    /// <summary>EnqueueVentureBusiness 每排一位僱員呼叫一次；只在決策是因暫時鍵而變的時候記一行。</summary>
    internal static void NoteDecision(string retainer, string action)
    {
        if(C._dontReassign || !Active) return;
        if(action is not ("collect" or "none")) return;
        TempCollectedCount++;
        var source = Locked ? "這次開鈴已鎖定" : $"排入當下按著 {KeyLabel(C.TempCollectB)}";
        var what = action == "collect" ? "只領取回報、不重新指派" : "沒有進行中的探險，不指派快速探險";
        PluginLog.Information($"[TempCollect] 僱員 {retainer}：暫時只領取（{source}）＝{what}（決策 {action}）。");
    }

    private static void Lock(long offsetMs)
    {
        Locked = true;
        var key = KeyLabel(C.TempCollectB);
        PluginLog.Information($"[TempCollect] 這次開鈴暫時只領取、不重新指派：開鈴前後 {TempCollectWindow.WindowMs} 毫秒內按住了 {key}（相對開鈴 {offsetMs:+#;-#;0} 毫秒）；離開傳喚鈴就解除，不改任何設定。");
        Svc.Chat.Print(string.Format(Loc.T("AutoRetainer: this time at the Summoning Bell, only venture rewards will be collected and retainers will not be reassigned (you held {0})."), key));
    }

    /// <summary>給人看的按鍵名稱：修飾鍵分左右譯出，其餘沿用列舉名。</summary>
    internal static string KeyLabel(LimitedKeys key) => key switch
    {
        LimitedKeys.None => Loc.T("(not set)"),
        LimitedKeys.LeftShiftKey => Loc.T("Left Shift"),
        LimitedKeys.RightShiftKey => Loc.T("Right Shift"),
        LimitedKeys.LeftControlKey => Loc.T("Left Ctrl"),
        LimitedKeys.RightControlKey => Loc.T("Right Ctrl"),
        LimitedKeys.LeftAltKey => Loc.T("Left Alt"),
        LimitedKeys.RightAltKey => Loc.T("Right Alt"),
        _ => key.ToString(),
    };
}
