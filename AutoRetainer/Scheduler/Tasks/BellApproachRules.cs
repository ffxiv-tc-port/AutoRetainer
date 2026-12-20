namespace AutoRetainer.Scheduler.Tasks;

internal enum BellApproachAction
{
    /// <summary>不需要走（遊戲接受，或兩邊都說構不到＝不歸這一步管）。</summary>
    Pass,
    Walk,
    /// <summary>走到遊戲接受了，停下。</summary>
    Arrived,
    /// <summary>走不到，停下並照舊放行。</summary>
    GiveUp,
}

/// <summary><see cref="TaskApproachBellUntilInRange"/> 的純判斷，不碰遊戲（離線探針直接編這個檔）。</summary>
internal static class BellApproachRules
{
    internal const long GiveUpMs = 3_000;
    internal const float MaxDriftAway = 1f;

    /// <param name="game">遊戲 <c>CheckInteractRange</c> 的答案。</param>
    /// <param name="constant">常數門檻的答案（距離＜門檻且可選取）。</param>
    /// <param name="walking">已經送出 /automove on。</param>
    /// <param name="elapsedMs">從第一次判定要走起算；還沒開始＝0。</param>
    /// <param name="startDistance">第一次判定要走時的距離；還沒開始＝目前距離。</param>
    internal static BellApproachAction Decide(bool game, bool constant, bool walking, long elapsedMs, float distance, float startDistance)
    {
        if(game) return walking ? BellApproachAction.Arrived : BellApproachAction.Pass;
        if(!walking && !constant) return BellApproachAction.Pass;
        if(elapsedMs > GiveUpMs || distance > startDistance + MaxDriftAway) return BellApproachAction.GiveUp;
        return BellApproachAction.Walk;
    }
}
