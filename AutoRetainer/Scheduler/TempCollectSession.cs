using Dalamud.Game.ClientState.Conditions;
using ECommons.Interop;

namespace AutoRetainer.Scheduler;

/// <summary>
/// 「與傳喚鈴互動時按住暫時鍵（C.TempCollectB）＝這一次開鈴全程只領取、不重新指派」。
/// 契約：只在框架執行緒呼叫；鎖定不存檔、不改任何設定，離開傳喚鈴（OccupiedSummoningBell 變回 false）就解除。
/// 「互動」有兩個錨點：開鈴，以及傳喚鈴開著時排程器變成啟用（勾選、開鈴行為、多角色模式、IPC 等任何來源）；時間窗與狀態見 <see cref="TempCollectWindow"/>、<see cref="TempCollectState"/>。
/// 「現在按著」本身照舊也算（沿用原本的即時判斷），鎖定只是把那一刻的按鍵延續到整次開鈴。
/// 因暫時鍵只領取過的僱員，同一次開鈴內不再指派、也不再排入（<see cref="TempCollectedThisBell"/>）。
/// </summary>
internal static unsafe class TempCollectSession
{
    private static readonly TempCollectState State = new();

    internal static bool Locked => State.Locked;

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

    /// <summary>每幀呼叫（在 SchedulerMain.Tick 之前）：記下按鍵、偵測排程器啟用的邊緣、窗內補鎖定。</summary>
    internal static void Tick()
    {
        var locked = State.OnFrame(Environment.TickCount64, HeldNow(), Svc.Condition[ConditionFlag.OccupiedSummoningBell], SchedulerMain.PluginEnabled);
        if(locked is { } l) Announce(l.Anchor, l.OffsetMs);
    }

    internal static void OnBellOccupiedChanged(bool occupied)
    {
        if(occupied)
        {
            if(State.OnBellOpened(Environment.TickCount64) is { } l) Announce(l.Anchor, l.OffsetMs);
            return;
        }
        var count = State.TempCollectedCount;
        if(State.OnBellLeft())
        {
            PluginLog.Information($"[TempCollect] 離開傳喚鈴，解除這次開鈴的暫時只領取（這次有 {count} 位僱員因此只領取、沒有重新指派）。");
        }
    }

    /// <summary>這位僱員這次開鈴是否已因暫時鍵只領取過。</summary>
    internal static bool TempCollectedThisBell(string retainer) => State.WasTempCollected(retainer);

    /// <summary>EnqueueVentureBusiness 每排一位僱員呼叫一次；只在決策是因暫時鍵而變的時候記錄並寫一行。</summary>
    internal static void NoteDecision(string retainer, string action, bool tempCollectedBefore)
    {
        if(tempCollectedBefore)
        {
            PluginLog.Information($"[TempCollect] 僱員 {retainer}：這次開鈴已因暫時鍵只領取過＝不再指派（決策 {action}）。");
            return;
        }
        var active = Active;
        if(!TempCollectWindow.CountsAsTempCollect(C._dontReassign, active, action)) return;
        State.RecordTempCollected(retainer);
        var source = Locked ? "這次開鈴已鎖定" : $"排入當下按著 {KeyLabel(C.TempCollectB)}";
        var what = action == "collect" ? "只領取回報、不重新指派" : "沒有進行中的探險，不指派快速探險";
        PluginLog.Information($"[TempCollect] 僱員 {retainer}：暫時只領取（{source}）＝{what}（決策 {action}）；這次開鈴不再指派這位。");
    }

    private static void Announce(TempCollectAnchor anchor, long offsetMs)
    {
        var key = KeyLabel(C.TempCollectB);
        if(anchor == TempCollectAnchor.SchedulerEnabled)
        {
            PluginLog.Information($"[TempCollect] 這次開鈴暫時只領取、不重新指派：在傳喚鈴前啟用 AutoRetainer 的前後 {TempCollectWindow.WindowMs} 毫秒內按住了 {key}（相對啟用 {offsetMs:+#;-#;0} 毫秒）；離開傳喚鈴就解除，不改任何設定。");
            Svc.Chat.Print(string.Format(Loc.T("AutoRetainer: you enabled AutoRetainer at the Summoning Bell while holding {0}, so this time only venture rewards will be collected and retainers will not be reassigned."), key));
            return;
        }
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
