namespace AutoRetainer.Modules.GcHandin;

/// <summary>登出事件的種類；只有 <see cref="ConnectionLost"/> 准許自動接續。</summary>
internal enum LogoutKind
{
    Normal,
    ConnectionLost,
    /// <summary>沒看過或只在登入途中出現的代碼：不猜，一律不接續。</summary>
    Unknown,
}

internal enum DisconnectAction
{
    /// <summary>不接手，照原本的流程走（停下，或由換角重送收尾）。</summary>
    LeaveAsIs,
    Reconnect,
    LimitReached,
}

internal enum ReconnectWaitAction
{
    Continue,
    /// <summary>還沒送過登入，就有人登入了別的角色：只可能是使用者。</summary>
    OtherCharacterByUser,
    /// <summary>送過登入之後登入在別的角色上：分不出是使用者還是登入錯角色。</summary>
    OtherCharacterUnclear,
    /// <summary>接回之後又登出，而且不是連線中斷。</summary>
    LoggedOutAgain,
    TimedOut,
}

// 純判斷，不碰遊戲與 Dalamud：離線探針直接編這一個檔。
/// <summary>連線中斷後要不要接續、等待中什麼時候停。狀態只在記憶體，屬於「使用者這一次手動開始的執行」：
/// 開始與停止循環時都要 <see cref="Reset"/>。</summary>
internal sealed class ReconnectTracker
{
    /// <summary>偶發斷線一趟很少超過這個數；更多次代表網路不穩，或另一台電腦在用同一個帳號，不該一直搶登入。</summary>
    internal const int MaxPerRun = 3;

    /// <summary>一次登入失敗再重來約兩分半（錯誤視窗、一分鐘冷卻、標題安定、登入），最多送三次約八分鐘，其餘留給登入排隊。</summary>
    internal const long WaitLimitMs = 15 * 60 * 1000;

    /// <summary>「登入在別的角色上」要連續這麼久才算數；必須短於 <see cref="RelogRetryTracker.OtherCharacterSettleMs"/>。</summary>
    internal const long OtherCharacterConfirmMs = 5000;

    private long StartedAt;
    private bool LoginSent;
    private bool SeenLogin;
    private bool OnOther;
    private long OtherSince;

    /// <summary>這一趟已經接續幾次（含正在等的這次）。</summary>
    internal int Used { get; private set; }
    internal bool Waiting { get; private set; }

    internal void Reset()
    {
        Used = 0;
        EndWait();
    }

    /// <summary>接回或放棄：結束這一次等待，不動已用次數。</summary>
    internal void EndWait()
    {
        Waiting = false;
        LoginSent = false;
        SeenLogin = false;
        OnOther = false;
    }

    internal void BeginWait(long now)
    {
        EndWait();
        Used++;
        Waiting = true;
        StartedAt = now;
    }

    internal void NoteLoginSent() => LoginSent = true;

    internal long Elapsed(long now) => now - StartedAt;

    internal static LogoutKind Classify(int type, int code) => (type, code) switch
    {
        (0, 10000) => LogoutKind.Normal,
        (2, 90001) or (2, 90002) => LogoutKind.ConnectionLost,
        _ => LogoutKind.Unknown,
    };

    /// <summary>登入的角色不是這一趟正在處理的角色。編號是 0（過場、未登入）或不知道預期是誰＝不算不同。</summary>
    /// <param name="switchingCharacter">換角階段（送出換角、等登入）：角色本來就會不同，由那兩個階段自己判斷。</param>
    internal static bool IsWrongCharacter(bool switchingCharacter, bool loggedIn, ulong currentCID, ulong expectedCID)
        => !switchingCharacter && loggedIn && currentCID != 0 && expectedCID != 0 && currentCID != expectedCID;

    /// <param name="switchingCharacter">換角已經送出、正在等登入：那一段自己會重送，不重複接手。</param>
    internal DisconnectAction OnLogout(bool enabled, bool switchingCharacter, LogoutKind kind)
    {
        if(!enabled || switchingCharacter || Waiting || kind != LogoutKind.ConnectionLost) return DisconnectAction.LeaveAsIs;
        return Used >= MaxPerRun ? DisconnectAction.LimitReached : DisconnectAction.Reconnect;
    }

    /// <summary>等待中每幀呼叫。<paramref name="newLogout"/>＝上次呼叫之後出現的登出事件，沒有就是 null。</summary>
    internal ReconnectWaitAction Advance(long now, bool loggedIn, bool characterAvailable, ulong currentCID, ulong targetCID, LogoutKind? newLogout)
    {
        if(newLogout != null && SeenLogin)
        {
            SeenLogin = false;
            if(newLogout != LogoutKind.ConnectionLost) return ReconnectWaitAction.LoggedOutAgain;
        }
        SeenLogin |= loggedIn;

        if(loggedIn && characterAvailable && currentCID != 0 && currentCID != targetCID)
        {
            if(!OnOther)
            {
                OnOther = true;
                OtherSince = now;
            }
            if(now - OtherSince >= OtherCharacterConfirmMs)
            {
                return LoginSent ? ReconnectWaitAction.OtherCharacterUnclear : ReconnectWaitAction.OtherCharacterByUser;
            }
        }
        else
        {
            OnOther = false;
        }
        return Elapsed(now) >= WaitLimitMs ? ReconnectWaitAction.TimedOut : ReconnectWaitAction.Continue;
    }
}
