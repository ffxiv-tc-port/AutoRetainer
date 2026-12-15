using System;

namespace AutoRetainer.Helpers;

/// <summary>
/// 交易視窗（Trade）由誰拒絕的讓位判斷：Lifestream 忙碌期間 Trade 歸 Lifestream 拒絕；
/// AutoRetainer 只在自己忙、而且 Lifestream 連續 <see cref="IdleFramesRequired"/> 幀不忙時才按。
/// 純判斷、不碰原生記憶體；Trade 在時每幀呼叫一次 <see cref="Evaluate"/>，Trade 不在時呼叫 <see cref="Reset"/>。
/// 回 <see cref="Verdict.Decline"/> 只代表「輪到我們」，同一扇只按一次仍由 <c>DialogGuards.TryPressOnce</c> 把關。
/// </summary>
internal sealed class TradeDeclineGate
{
    /// <summary>比照 Splatoon 腳本 DenyAllTrades：Lifestream 剛轉閒的那幾幀可能已經按過這扇窗、正在關閉。</summary>
    internal const int IdleFramesRequired = 30;

    internal enum Verdict
    {
        Wait,
        YieldToLifestream,
        Decline,
    }

    private nint window;
    private int idleFrames;
    private nint yieldLoggedFor;

    internal int IdleFrames => idleFrames;

    internal void Reset()
    {
        window = 0;
        idleFrames = 0;
        yieldLoggedFor = 0;
    }

    /// <param name="addon">Trade 實例位址，只拿來比等值、不解參。</param>
    /// <param name="lifestreamBusy">只在視窗就緒且自己忙時才呼叫（要走一次 IPC）。</param>
    /// <param name="firstYield">這扇窗第一次讓位時為 <see langword="true"/>：讓位的 log 每扇窗只寫一行。</param>
    internal Verdict Evaluate(nint addon, bool ready, bool selfBusy, Func<bool> lifestreamBusy, out bool firstYield)
    {
        firstYield = false;
        if(addon == 0)
        {
            Reset();
            return Verdict.Wait;
        }
        if(addon != window)
        {
            window = addon;
            idleFrames = 0;
        }
        if(!ready || !selfBusy)
        {
            idleFrames = 0;
            return Verdict.Wait;
        }
        if(lifestreamBusy())
        {
            idleFrames = 0;
            firstYield = yieldLoggedFor != addon;
            yieldLoggedFor = addon;
            return Verdict.YieldToLifestream;
        }
        if(idleFrames < IdleFramesRequired) idleFrames++;
        return idleFrames >= IdleFramesRequired ? Verdict.Decline : Verdict.Wait;
    }
}
