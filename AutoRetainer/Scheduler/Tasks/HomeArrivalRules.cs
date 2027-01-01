namespace AutoRetainer.Scheduler.Tasks;

internal enum HomeArrivalVerdict
{
    Waiting,
    Arrived,
    /// <summary>Lifestream 已經停下、人也不在移動途中，卻不在目的地：這一趟不會到了。</summary>
    Abandoned,
}

// 純判斷，不碰遊戲與 Dalamud：離線探針直接編這一個檔。
internal static class HomeArrivalRules
{
    /// <summary>連續閒置這麼久才算放棄：要比「送出傳送到畫面變黑」整段更長，認不出詠唱時也不會誤判。</summary>
    internal const long AbandonAfterIdleMs = 8000;

    /// <param name="idleSince">上一次回傳的值；新的一趟從 null 開始。</param>
    /// <returns>判斷，以及下一次要帶入的閒置起點（只要 Lifestream 在忙或人在移動途中就歸零）。</returns>
    internal static (HomeArrivalVerdict Verdict, long? IdleSince) Decide(bool atDestination, bool lifestreamBusy, bool travelling, long now, long? idleSince)
    {
        if(atDestination && !lifestreamBusy) return (HomeArrivalVerdict.Arrived, null);
        if(lifestreamBusy || travelling) return (HomeArrivalVerdict.Waiting, null);
        var since = idleSince ?? now;
        return (now - since >= AbandonAfterIdleMs ? HomeArrivalVerdict.Abandoned : HomeArrivalVerdict.Waiting, since);
    }
}
