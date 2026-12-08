namespace AutoRetainer.Modules.Multi;

/// <summary>遊戲啟動時「自動登入」那一步的結局。</summary>
internal enum AutoLoginOutcome
{
    /// <summary>沒設定自動登入，或設的是「上次登入的角色」而查不到：照舊什麼都不做、不提示。</summary>
    Skipped,
    /// <summary>登入步驟已排進佇列。</summary>
    LoginQueued,
    /// <summary>等待中玩家已經自己登入：算完成。</summary>
    AlreadyLoggedIn,
    /// <summary>等到上限，標題畫面仍未就緒。</summary>
    GaveUp,
    /// <summary>指定的角色不在角色清單裡或被鎖定。</summary>
    CharacterUnavailable,
    /// <summary>這一步擲了例外。</summary>
    Failed,
}

/// <summary>遊戲啟動時要不要、什麼時候照 MultiAutoStart 開啟多角色模式。</summary>
internal enum MultiAutoStartTiming
{
    /// <summary>沒勾 MultiAutoStart。</summary>
    No,
    Now,
    /// <summary>等到角色已登入，或標題畫面就緒且佇列空（多角色模式自己登入的時機）才開。</summary>
    WhenSafe,
}

// 純判斷，不碰遊戲與 Dalamud：離線探針直接編這一個檔。本檔不可宣告帶初始式的 static 欄位（partial 跨檔初始化順序）。
internal static class AutoStartRules
{
    /// <summary>從自動登入那一步開始跑起，最多等標題畫面就緒這麼久。</summary>
    internal const long LoginWaitLimitMs = 60000;

    /// <summary>給任務佇列的上限：只當保險，正常一定先被 <see cref="LoginWaitLimitMs"/> 收掉。</summary>
    internal const int LoginTaskSafetyLimitMs = (int)LoginWaitLimitMs + 15000;

    internal static bool WaitExpired(long startedAt, long now) => now - startedAt >= LoginWaitLimitMs;

    /// <remarks>
    /// 沒排上登入而角色還沒登入時一律延後：多角色模式開著、人在角色選擇畫面時，
    /// 角色選擇脫困（BailoutManager）會把正在手動選角的玩家退回標題、改登它自己挑的角色。
    /// </remarks>
    internal static MultiAutoStartTiming DecideMultiAutoStart(bool multiAutoStart, AutoLoginOutcome outcome, bool loggedIn)
    {
        if(!multiAutoStart) return MultiAutoStartTiming.No;
        return outcome switch
        {
            AutoLoginOutcome.Skipped or AutoLoginOutcome.LoginQueued or AutoLoginOutcome.AlreadyLoggedIn => MultiAutoStartTiming.Now,
            _ => loggedIn ? MultiAutoStartTiming.Now : MultiAutoStartTiming.WhenSafe,
        };
    }

    /// <summary>true＝要在聊天欄提示一次「自動登入被略過」。</summary>
    internal static bool ShouldNotify(AutoLoginOutcome outcome)
        => outcome is AutoLoginOutcome.GaveUp or AutoLoginOutcome.CharacterUnavailable or AutoLoginOutcome.Failed;
}
