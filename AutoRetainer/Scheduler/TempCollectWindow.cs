namespace AutoRetainer.Scheduler;

/// <summary>
/// 「按住暫時鍵＝這次開鈴只領取」的時間窗判斷。純函式、無相依（探針直接編這個檔）。
/// 時間一律是同一個單調時鐘的毫秒數（Environment.TickCount64）。
/// 錨點有兩種：開鈴（OccupiedSummoningBell 變成 true），以及傳喚鈴開著時排程器從停用變啟用；兩者用同一個窗。
/// </summary>
internal static class TempCollectWindow
{
    /// <summary>錨點前後各算多少毫秒。
    /// 前段要蓋住「按著鍵點鈴、點完馬上放開」到伺服器回應開鈴之間的延遲；後段蓋住「鈴開了才按下去」。</summary>
    internal const long WindowMs = 1500;

    /// <summary>在 <paramref name="heldAt"/> 這一刻看到鍵按著，算不算「錨點那一刻按住」。</summary>
    internal static bool HeldCountsForBell(long heldAt, long anchorAt)
        => heldAt >= anchorAt - WindowMs && heldAt <= anchorAt + WindowMs;

    /// <summary>開鈴當下：最後一次看到鍵按著（null＝這次啟動以來沒按過）是否落在開鈴前的窗內。</summary>
    internal static bool ShouldLockAtBellOpen(long? lastHeldAt, long bellOpenedAt)
        => lastHeldAt is long t && HeldCountsForBell(t, bellOpenedAt);

    /// <summary>錨點之後的每一幀：鍵現在按著、而且還在錨點後的窗內，才補鎖定。</summary>
    internal static bool ShouldLockWhileOpen(bool heldNow, long now, long bellOpenedAt)
        => heldNow && HeldCountsForBell(now, bellOpenedAt);

    /// <summary>傳喚鈴開著時排程器剛變成啟用：最後一次看到鍵按著是否落在啟用前的窗內。</summary>
    internal static bool ShouldLockAtSchedulerEnable(long? lastHeldAt, long enabledAt)
        => lastHeldAt is long t && HeldCountsForBell(t, enabledAt);

    /// <summary>這次決策算不算「因暫時鍵而只領取」：常駐領取模式本身不算；只有領取與「不指派快速探險」兩種結果算。</summary>
    internal static bool CountsAsTempCollect(bool permanentCollect, bool tempActive, string action)
        => !permanentCollect && tempActive && (action is "collect" or "none");

    /// <summary>排入時可不可以重新指派／指派快速探險。<paramref name="allowed"/>＝不看本次開鈴記錄時的原判斷。</summary>
    internal static bool AllowsAssignment(bool allowed, bool tempCollectedThisBell)
        => allowed && !tempCollectedThisBell;

    /// <summary>僱員這次開鈴還要不要排入。<paramref name="otherwiseNeeded"/>＝原本的待處理判斷。
    /// 已因暫時鍵只領取過的不再排入：它沒有探險又不准指派，排入只會原地重訪。</summary>
    internal static bool NeedsVisit(bool tempCollectedThisBell, bool otherwiseNeeded)
        => !tempCollectedThisBell && otherwiseNeeded;
}

internal enum TempCollectAnchor
{
    BellOpened,
    SchedulerEnabled,
}

/// <summary>
/// 一次開鈴的暫時只領取狀態（鎖定與「這次開鈴因暫時鍵只領取過的僱員」）。純狀態、無相依。
/// 契約：只在框架執行緒呼叫；不存檔；離開傳喚鈴全部清掉，開鈴時清掉僱員記錄。
/// 回傳 <c>(錨點, 毫秒)</c>＝這一刻鎖定；毫秒是「看到鍵按著」相對錨點的位移，只給 log 用。
/// </summary>
internal sealed class TempCollectState
{
    private long? lastHeldAt;
    private long? bellOpenedAt;
    private long? enabledAt;
    private bool wasEnabled;
    private readonly HashSet<string> tempCollected = new(StringComparer.Ordinal);

    internal bool Locked { get; private set; }

    internal int TempCollectedCount => tempCollected.Count;

    internal (TempCollectAnchor Anchor, long OffsetMs)? OnBellOpened(long now)
    {
        bellOpenedAt = now;
        enabledAt = null;
        tempCollected.Clear();
        if(!Locked && TempCollectWindow.ShouldLockAtBellOpen(lastHeldAt, now)) return Lock(TempCollectAnchor.BellOpened, lastHeldAt.Value - now);
        return null;
    }

    /// <summary>離開傳喚鈴；回傳離開前是否鎖著。</summary>
    internal bool OnBellLeft()
    {
        var was = Locked;
        Locked = false;
        bellOpenedAt = null;
        enabledAt = null;
        tempCollected.Clear();
        return was;
    }

    /// <summary>每幀一次。<paramref name="schedulerEnabled"/> 要是排程器實際生效的值：被 IPC 壓住再放開也算一次啟用。
    /// 啟用錨點只在傳喚鈴開著時成立；開鈴事件先於同一幀的這個呼叫送達。</summary>
    internal (TempCollectAnchor Anchor, long OffsetMs)? OnFrame(long now, bool heldNow, bool bellOccupied, bool schedulerEnabled)
    {
        if(heldNow) lastHeldAt = now;
        var enabledEdge = schedulerEnabled && !wasEnabled;
        wasEnabled = schedulerEnabled;
        if(!schedulerEnabled || !bellOccupied)
        {
            enabledAt = null;
        }
        else if(enabledEdge)
        {
            enabledAt = now;
            if(!Locked && TempCollectWindow.ShouldLockAtSchedulerEnable(lastHeldAt, now)) return Lock(TempCollectAnchor.SchedulerEnabled, lastHeldAt.Value - now);
        }
        if(Locked || !heldNow) return null;
        if(bellOpenedAt is long o && TempCollectWindow.ShouldLockWhileOpen(true, now, o)) return Lock(TempCollectAnchor.BellOpened, now - o);
        if(enabledAt is long e && TempCollectWindow.ShouldLockWhileOpen(true, now, e)) return Lock(TempCollectAnchor.SchedulerEnabled, now - e);
        return null;
    }

    internal bool WasTempCollected(string retainer) => tempCollected.Contains(retainer);

    internal void RecordTempCollected(string retainer) => tempCollected.Add(retainer);

    private (TempCollectAnchor, long) Lock(TempCollectAnchor anchor, long offsetMs)
    {
        Locked = true;
        return (anchor, offsetMs);
    }
}
