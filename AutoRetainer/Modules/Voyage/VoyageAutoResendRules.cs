namespace AutoRetainer.Modules.Voyage;

/// <summary>進入航行管制面板時「自動開航行排程」（設定 SubsAutoResend2）的純判斷（離線探針直接編這一檔）。</summary>
/// <remarks>契約：別的插件壓制 AutoRetainer 期間不自動開——那段期間 MiniTA 不按維修／登錄確認框，開了只會卡到逾時；
/// 使用者自己勾選航行排程不經這裡、照常。</remarks>
internal static class VoyageAutoResendRules
{
    internal enum OnEnter
    {
        Nothing,
        Enable,
        DeferUntilUnsuppressed,
    }

    internal static OnEnter DecideOnEnter(bool autoResendEnabled, bool userHeldSuppressKey, bool suppressedByOtherPlugin)
    {
        if(userHeldSuppressKey || !autoResendEnabled) return OnEnter.Nothing;
        return suppressedByOtherPlugin ? OnEnter.DeferUntilUnsuppressed : OnEnter.Enable;
    }

    /// <summary>延後的那一次：人還在面板、壓制已解除才補開；離開面板就作廢。</summary>
    internal static bool ShouldApplyDeferred(bool deferred, bool stillInPanel, bool suppressedByOtherPlugin)
        => deferred && stillInPanel && !suppressedByOtherPlugin;
}
