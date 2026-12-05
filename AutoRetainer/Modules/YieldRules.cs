namespace AutoRetainer.Modules;

/// <summary>要求 YesAlready／TextAdvance 暫停（讓位）與 MiniTA 點 Talk 的條件，純判斷（離線探針直接編這一檔）。</summary>
/// <remarks>契約：MiniTA 會點 Talk 的每一種情況（收尾鎖持有中除外），TextAdvance 都必須已被要求暫停——同幀搶按是攔不到的 AVE。
/// 這裡的改動只准讓兩邊更常暫停。</remarks>
internal static class YieldRules
{
    /// <summary>MiniTA 這一幀會不會替主佇列／排程點 Talk。</summary>
    internal static bool MiniTaClicksTalk(bool suppressed, bool queueBusy, bool atBell, bool schedulerEnabled, bool conditionWasEnabled)
        => !suppressed && (queueBusy || (atBell && (schedulerEnabled || conditionWasEnabled)));

    /// <summary>收尾鎖持有中照舊放開（持鎖方自己要用它們）；收尾中替對方回房時例外。
    /// 稀有品繳交循環跑著的整段（含不排佇列、直接取裝備與搬兵裝庫的那幾步）也算。</summary>
    internal static bool HoldTextAdvance(bool utilsBusy, bool voyageEnabled, bool panelResume, bool expertLoopRunning, bool miniTaClicksTalk, bool postprocessLocked, bool homeReturnRunning)
        => ((utilsBusy || voyageEnabled || panelResume || expertLoopRunning || miniTaClicksTalk) && !postprocessLocked) || homeReturnRunning;

    internal static bool HoldYesAlready(bool utilsBusy, bool voyageEnabled, bool panelResume, bool expertLoopRunning, bool postprocessLocked, bool homeReturnRunning)
        => ((utilsBusy || voyageEnabled || panelResume || expertLoopRunning) && !postprocessLocked) || homeReturnRunning;
}
