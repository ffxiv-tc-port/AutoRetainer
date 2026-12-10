namespace AutoRetainer.Scheduler;

/// <summary>
/// 「與傳喚鈴互動時按住暫時鍵＝這次開鈴只領取」的時間窗判斷。純函式、無相依（探針直接編這個檔）。
/// 時間一律是同一個單調時鐘的毫秒數（Environment.TickCount64）。
/// </summary>
internal static class TempCollectWindow
{
    /// <summary>開鈴（OccupiedSummoningBell 變成 true）前後各算多少毫秒。
    /// 前段要蓋住「按著鍵點鈴、點完馬上放開」到伺服器回應開鈴之間的延遲；後段蓋住「鈴開了才按下去」。</summary>
    internal const long WindowMs = 1500;

    /// <summary>在 <paramref name="heldAt"/> 這一刻看到鍵按著，算不算「這次開鈴時按住」。</summary>
    internal static bool HeldCountsForBell(long heldAt, long bellOpenedAt)
        => heldAt >= bellOpenedAt - WindowMs && heldAt <= bellOpenedAt + WindowMs;

    /// <summary>開鈴當下：最後一次看到鍵按著（null＝這次啟動以來沒按過）是否落在開鈴前的窗內。</summary>
    internal static bool ShouldLockAtBellOpen(long? lastHeldAt, long bellOpenedAt)
        => lastHeldAt is long t && HeldCountsForBell(t, bellOpenedAt);

    /// <summary>開鈴之後的每一幀：鍵現在按著、而且還在開鈴後的窗內，才補鎖定。</summary>
    internal static bool ShouldLockWhileOpen(bool heldNow, long now, long bellOpenedAt)
        => heldNow && HeldCountsForBell(now, bellOpenedAt);
}
