namespace AutoRetainer.Modules.GcHandin;

/// <summary>稀有品繳交循環「這位僱員要不要打開」的判定。純函式、不碰遊戲狀態（離線探針直接編這一檔）。
/// 契約：判斷不出來一律回 <see cref="RetainerVisitSkip.None"/>＝照常打開；猜錯只准多開，不准漏取。</summary>
internal static class ExpertDeliveryLoopSkipRules
{
    internal enum RetainerVisitSkip
    {
        None,
        /// <summary>這個角色這一趟已經把它取到沒有可繳交裝備；循環只取不存，期間也拿著僱員自動化的互斥鎖。</summary>
        AlreadyEmptied,
        /// <summary>這次開鈴讀到的僱員清單說它背包 0 件，而且清單已經通過校準。</summary>
        ListShowsEmpty,
    }

    internal static RetainerVisitSkip Decide(bool emptiedThisCharacter, int listItemCount, bool listTrusted)
    {
        if(emptiedThisCharacter) return RetainerVisitSkip.AlreadyEmptied;
        if(listTrusted && listItemCount == 0) return RetainerVisitSkip.ListShowsEmpty;
        return RetainerVisitSkip.None;
    }

    /// <summary>僱員清單的件數可以拿來跳過的條件，缺一不可：
    /// 這次的清單是循環自己點鈴叫出來的、清單視窗已就緒、這次開鈴至少一位被打開的僱員件數與實際格數相符、這一趟沒有出現過不符。</summary>
    internal static bool IsListTrusted(bool bellOpenedByLoop, bool listWindowReady, bool calibratedThisBell, bool distrustedThisRun)
        => bellOpenedByLoop && listWindowReady && calibratedThisBell && !distrustedThisRun;

    /// <summary>「這位僱員已經取完」只在：最後一趟一件都沒送就找不到可繳交裝備、沒有被判拿不到（獨占等）的、
    /// 沒有還在飛的指令、七頁背包都讀得到。獨占品被擋的那位繳完之後可能拿得到，所以不算取完。</summary>
    internal static bool IsEmptiedVerdict(bool noGearWithNothingFired, int skippedItems, int deferredItems, bool allPagesReadable)
        => noGearWithNothingFired && skippedItems == 0 && deferredItems == 0 && allPagesReadable;

    /// <summary>這位僱員剩下的可繳交裝備是不是全被「身上已有同一件珍稀品」擋下：最後一趟一件都沒送就找不到、沒有在飛的指令、
    /// 七頁都讀得到、而且被跳過的道具恰好就是被擋的那些（有任何別的原因跳過就不算）。</summary>
    internal static bool IsBlockedOnlyVerdict(bool noGearWithNothingFired, IReadOnlySet<uint> skippedItems, IReadOnlySet<uint> blockedItems, int deferredItems, bool allPagesReadable)
        => noGearWithNothingFired && deferredItems == 0 && allPagesReadable && blockedItems.Count > 0 && skippedItems.SetEquals(blockedItems);

    /// <summary>名單走完、這一輪一件都沒取到、卻有僱員是靠記憶跳過的＝離鈴前不用記憶把那幾位再開一次（每輪最多一次）。
    /// 這一輪沒取到就不會再有下一輪，不補開的話假設一旦不成立，東西就靜默留在僱員身上。</summary>
    internal static bool NeedsVerifyWalk(int retrievedThisRound, int skippedByMemoryThisRound, bool alreadyWalkedThisRound)
        => !alreadyWalkedThisRound && retrievedThisRound == 0 && skippedByMemoryThisRound > 0;

    internal enum AfterRound { Finish, AnotherRound, DeferBlocked }

    /// <summary>一輪繳完之後怎麼走。關掉「留到下一趟」時與原本逐一相同；開著時只在：這一輪名單走完、下一輪只為被擋的珍稀品而跑、
    /// 背包與兵裝庫沒有還能繳交的、且下一輪最多取得到的件數 ≤ 上限，才回 <see cref="AfterRound.DeferBlocked"/>。
    /// 被擋的 ID 數 0 而份數 &gt; 0＝計數對不上，照舊再跑一輪。</summary>
    internal static AfterRound DecideAfterHandinRound(bool noGearLeft, int retrievedThisRound, int blockedCopies, int blockedIds, int retrievableIds, bool deliverableLeft, bool deferEnabled, int deferMaxItems)
    {
        if(!noGearLeft) return AfterRound.AnotherRound;
        if(blockedCopies <= 0 || retrievedThisRound <= 0) return AfterRound.Finish;
        if(!deferEnabled || deliverableLeft || blockedIds <= 0) return AfterRound.AnotherRound;
        return Math.Min(retrievableIds, blockedIds) <= deferMaxItems ? AfterRound.DeferBlocked : AfterRound.AnotherRound;
    }

    /// <summary>一輪繳交之後要不要因為「一件都沒交出去」而停下。件數是可繳交裝備的總數（背包＋循環放進兵裝庫還在的），-1＝有容器讀不到。
    /// 契約：與兵裝庫緩衝開不開、這一輪怎麼結束（保留格／名單走完）都無關；任一端不知道就不停（不把讀不到當 0）。</summary>
    internal static bool ShouldStopForNoYield(int deliverableBefore, int deliverableAfter)
        => deliverableBefore >= 0 && deliverableAfter >= 0 && deliverableAfter >= deliverableBefore;

    internal enum Calibration { Inconclusive, Match, Mismatch }

    /// <summary>打開僱員那一刻，清單上的件數與實際佔用格數比對。讀不全＝不下結論。</summary>
    internal static Calibration Calibrate(int listItemCount, int occupiedSlots, bool allPagesReadable)
    {
        if(!allPagesReadable || listItemCount < 0) return Calibration.Inconclusive;
        return listItemCount == occupiedSlots ? Calibration.Match : Calibration.Mismatch;
    }
}

/// <summary>這個角色這一趟裡「剩下的全被珍稀品擋下」的僱員。只存名字、離開時的格數、被擋的道具 ID；換角色時清空、補開前忘掉。
/// 契約：條件缺一就照開；跳過的僱員回傳它被擋的件數，呼叫端要照樣算進被擋（否則少跑一輪）。</summary>
internal sealed class ExpertDeliveryBlockedOnlyMemory
{
    private readonly Dictionary<string, (int OccupiedSlots, uint[] BlockedItemIds)> Entries = [];
    private readonly HashSet<string> SkippedNamesThisRound = [];

    internal int SkippedThisRound => SkippedNamesThisRound.Count;
    internal int Count => Entries.Count;

    internal void Clear()
    {
        Entries.Clear();
        SkippedNamesThisRound.Clear();
    }

    /// <summary>只忘掉記住的僱員；這一輪跳過了誰照留，補開要靠它挑人。</summary>
    internal void ForgetAll() => Entries.Clear();

    internal void BeginRound() => SkippedNamesThisRound.Clear();

    internal bool WasSkippedThisRound(string retainer) => SkippedNamesThisRound.Contains(retainer);

    internal void Forget(string retainer) => Entries.Remove(retainer);

    internal void Remember(string retainer, int occupiedSlots, IReadOnlySet<uint> blockedItemIds)
    {
        if(occupiedSlots < 0 || blockedItemIds.Count == 0) return;
        Entries[retainer] = (occupiedSlots, [.. blockedItemIds]);
    }

    /// <summary>回 0＝照開；回 N＞0＝不開，這位僱員有 N 件被擋，並把那些 ID 併進 <paramref name="blockedIdsOut"/>。
    /// 清單可信、清單件數等於上次離開時的格數、記下的每一件身上都還有一份，才不開。</summary>
    internal int TrySkip(string retainer, bool listTrusted, int listItemCount, Func<uint, bool> stillHeld, ISet<uint> blockedIdsOut = null)
    {
        if(!listTrusted || listItemCount < 0) return 0;
        if(!Entries.TryGetValue(retainer, out var e) || e.OccupiedSlots != listItemCount) return 0;
        foreach(var id in e.BlockedItemIds)
        {
            if(!stillHeld(id)) return 0;
        }
        SkippedNamesThisRound.Add(retainer);
        blockedIdsOut?.UnionWith(e.BlockedItemIds);
        return e.BlockedItemIds.Length;
    }
}
