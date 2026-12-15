namespace AutoRetainer.Modules.GcHandin;

/// <summary>換角等待中，這一幀屬於哪一種狀態。只有兩個「可以重送」的狀態會累計持續時間。</summary>
internal enum RelogRetryState
{
    /// <summary>已登入到目標角色（可能還在載入）：永遠不送。</summary>
    OnTarget,
    /// <summary>任務佇列、繳交或 Lifestream 還在跑：上一次換角可能還沒結束。</summary>
    Busy,
    /// <summary>未登入，標題選單不能按（連線中、角色選擇畫面、排隊、開場動畫）。</summary>
    LoginScreenNotReady,
    /// <summary>連線錯誤視窗還開著。</summary>
    ErrorWindowOpen,
    /// <summary>剛按掉連線錯誤視窗或剛從角色選擇畫面退回標題，照多角色模式的間隔等。</summary>
    LoginCooldown,
    /// <summary>登入在別的角色上，但角色不能動（載入中、被佔用、背包讀不到、戰鬥或副本中）。</summary>
    OtherCharacterNotReady,
    /// <summary>標題畫面，可以登入。</summary>
    TitleReady,
    /// <summary>登入在別的角色上，而且閒著。</summary>
    OtherCharacterReady,
}

internal enum RelogRetryAction
{
    Wait,
    Resend,
    GiveUp,
}

/// <summary>換角等待中的一幀快照；由呼叫端在框架執行緒當場讀好。</summary>
internal readonly record struct RelogRetryInput(
    bool Busy,
    bool LoggedIn,
    ulong CurrentCID,
    ulong TargetCID,
    bool TitleReady,
    bool ErrorWindowOpen,
    bool LoginCooldown,
    bool CharacterFree);

// 純判斷，不碰遊戲與 Dalamud：離線探針直接編這一個檔。
/// <summary>決定換角等待中要不要重送。狀態只屬於「這一次換角」：開始換角、停止循環時都要 <see cref="Reset"/>。</summary>
internal sealed class RelogRetryTracker
{
    internal const int MaxRetries = 3;

    /// <summary>標題畫面要連續可登入這麼久。</summary>
    internal const long TitleSettleMs = 10000;

    /// <summary>登入在別的角色上要連續閒置這麼久；比標題長，留時間給使用者按停止。</summary>
    internal const long OtherCharacterSettleMs = 15000;

    /// <summary>離換角總上限不到這麼久就不再送：送了也等不到結果，只會白白登出一次。</summary>
    internal const long MinRemainingMs = 30000;

    private RelogRetryState LastState = RelogRetryState.Busy;
    private ulong LastCID;
    private long StateSince;

    internal int Sent { get; private set; }

    internal void Reset()
    {
        Sent = 0;
        Interrupt();
    }

    /// <summary>持續時間從頭算（不動已重送次數）。</summary>
    internal void Interrupt()
    {
        LastState = RelogRetryState.Busy;
        LastCID = 0;
        StateSince = 0;
    }

    /// <summary>重送真的排進佇列之後才呼叫。</summary>
    internal void NoteSent()
    {
        Sent++;
        Interrupt();
    }

    internal static RelogRetryState Classify(in RelogRetryInput x)
    {
        if(x.LoggedIn && x.CurrentCID == x.TargetCID) return RelogRetryState.OnTarget;
        if(x.Busy) return RelogRetryState.Busy;
        if(x.LoggedIn) return x.CurrentCID != 0 && x.CharacterFree ? RelogRetryState.OtherCharacterReady : RelogRetryState.OtherCharacterNotReady;
        if(x.ErrorWindowOpen) return RelogRetryState.ErrorWindowOpen;
        if(!x.TitleReady) return RelogRetryState.LoginScreenNotReady;
        return x.LoginCooldown ? RelogRetryState.LoginCooldown : RelogRetryState.TitleReady;
    }

    internal RelogRetryAction Advance(in RelogRetryInput x, long now, long remainingMs, out RelogRetryState state)
    {
        state = Classify(x);
        if(state != LastState || x.CurrentCID != LastCID)
        {
            LastState = state;
            LastCID = x.CurrentCID;
            StateSince = now;
        }
        var settle = state switch
        {
            RelogRetryState.TitleReady => TitleSettleMs,
            RelogRetryState.OtherCharacterReady => OtherCharacterSettleMs,
            _ => long.MaxValue,
        };
        if(settle == long.MaxValue || now - StateSince < settle) return RelogRetryAction.Wait;
        if(Sent >= MaxRetries) return RelogRetryAction.GiveUp;
        return remainingMs < MinRemainingMs ? RelogRetryAction.Wait : RelogRetryAction.Resend;
    }
}
