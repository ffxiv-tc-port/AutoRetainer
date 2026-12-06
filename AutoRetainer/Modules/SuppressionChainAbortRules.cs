namespace AutoRetainer.Modules;

/// <summary>壓制到達時要不要中止已排進的僱員任務鏈（純判斷，離線探針直接編這個檔）。</summary>
/// <remarks>
/// 契約：只處理「壓制開始那一刻佇列就在忙」的鏈；壓制期間才排進的工作（多半是壓制方自己要的）不碰。
/// 只在角色已經站在傳喚鈴前時動手：不會走到鈴前的鏈（換角、航行、繳交）照舊跑，行為不變。
/// </remarks>
internal static class SuppressionChainAbortRules
{
    /// <summary>下一幀的「待中止」記號：壓制開始那一幀佇列在忙就記下；壓制解除或佇列跑完就清掉。</summary>
    internal static bool NextArmed(bool wasSuppressed, bool suppressed, bool queueBusy, bool armed)
    {
        if(!suppressed || !queueBusy) return false;
        return wasSuppressed ? armed : true;
    }

    /// <param name="otherProtocolOwnsQueue">佇列正由別的協定掌管（稀有品繳交循環、收尾鎖、替對方回房），那些自己處理壓制。</param>
    internal static bool ShouldAbort(bool armed, bool suppressed, bool queueBusy, bool atBell, bool otherProtocolOwnsQueue)
        => armed && suppressed && queueBusy && atBell && !otherProtocolOwnsQueue;
}
