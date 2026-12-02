using AutoRetainer.Internal.InventoryManagement;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace AutoRetainer.Modules.GcHandin;

/// <summary>每輪收尾一行 <c>[RoundTiming]</c> 診斷：各段毫秒、開僱員次數、全被擋次數、靠記憶跳過次數、軍營步行有沒有衝刺、
/// 實際交出件數（含兵裝庫原本就有的）與軍票增量。
/// 契約：只記受控的時刻與計數，不存原生指標；不印角色名、僱員名；量不到的欄位印「?」不印 0。</summary>
internal static unsafe partial class GCExpertDeliveryLoop
{
    /// <summary>與 Lifestream 判定「已在衝刺」的同一組狀態。</summary>
    private static readonly uint[] SprintStatusIds = [50, 1199, 4209];
    private const long SprintSampleIntervalMs = 250;

    // 這一輪的時刻點；0＝這一輪沒走到那裡。
    private static long RoundStartAt;
    private static long RoundBellReachedAt;
    private static long RoundLeftBellAt;
    private static long RoundGcArrivedAt;
    private static uint RoundBellTerritory;
    private static uint RoundGcTerritory;
    private static long RoundSprintSampledAt;
    private static bool RoundSprintSampled;
    private static bool RoundSprintSeen;
    private static int RoundRetainersOpened;
    private static int RoundAllBlockedOpens;

    // 繳交前的快照；RoundHeldBefore.Bags＜0＝這一輪沒有繳交。
    private static (int Bags, int Armoury, bool Partial) RoundHeldBefore = (-1, -1, false);
    private static int RoundLoopStowedBefore;
    private static int RoundHandinCyclesBefore;
    private static long RoundSealsBefore;
    private static long RoundSealsSpentBefore;

    private static void ResetRoundTiming()
    {
        RoundStartAt = 0;
        ResetRoundFromBell();
    }

    private static void ResetRoundFromBell()
    {
        RoundBellReachedAt = 0;
        RoundLeftBellAt = 0;
        RoundGcArrivedAt = 0;
        RoundBellTerritory = 0;
        RoundGcTerritory = 0;
        RoundSprintSampledAt = 0;
        RoundSprintSampled = false;
        RoundSprintSeen = false;
        RoundRetainersOpened = 0;
        RoundAllBlockedOpens = 0;
        RoundVerifyWalk = false;
        RoundHeldBefore = (-1, -1, false);
    }

    private static void MarkRoundStart()
    {
        if(RoundStartAt == 0) RoundStartAt = Environment.TickCount64;
    }

    private static void MarkBellReached()
    {
        ResetRoundFromBell();
        RoundBellReachedAt = Environment.TickCount64;
        BlockedOnlyRetainers.BeginRound();
    }

    private static void MarkLeftBell()
    {
        RoundLeftBellAt = Environment.TickCount64;
        RoundBellTerritory = Player.Available ? Player.Territory : 0;
        RoundGcTerritory = 0;
        if(!HasGCTarget) return;
        var gc = GetGCDestination(Player.CID);
        foreach(var f in global::AutoRetainer.UI.NeoUI.InventoryManagementEntries.GCDeliveryEntries.ExpertDeliveryLoop.GetFavorites())
        {
            if(f.Id == gc.Id && f.SubIndex == gc.Sub)
            {
                RoundGcTerritory = f.Territory;
                break;
            }
        }
    }

    private static void MarkGcArrived()
    {
        if(RoundGcArrivedAt == 0) RoundGcArrivedAt = Environment.TickCount64;
    }

    /// <summary>只在進了軍營那一區、還沒走到之前取樣；鈴與軍營同一區時分不出是哪一段的衝刺，就不取樣（印「?」）。</summary>
    private static void SampleGcSprint()
    {
        if(RoundLeftBellAt == 0 || RoundGcArrivedAt != 0) return;
        if(RoundGcTerritory == 0 || RoundGcTerritory == RoundBellTerritory) return;
        if(!Player.Available || Player.Territory != RoundGcTerritory) return;
        var now = Environment.TickCount64;
        if(now - RoundSprintSampledAt < SprintSampleIntervalMs) return;
        RoundSprintSampledAt = now;
        RoundSprintSampled = true;
        if(RoundSprintSeen) return;
        foreach(var status in Player.Object.StatusList)
        {
            if(status == null) continue;
            if(SprintStatusIds.Contains(status.StatusId))
            {
                RoundSprintSeen = true;
                return;
            }
        }
    }

    /// <summary>背包與兵裝庫裡可繳交裝備的格數（不分是不是循環取出或放進去的）。讀不到的容器跳過並標 Partial。每輪呼叫兩次。</summary>
    private static (int Bags, int Armoury, bool Partial) CountDeliverableHeld()
    {
        var im = Data.GetIMSettings();
        var partial = false;
        int Count(InventoryType[] types)
        {
            var n = 0;
            foreach(var type in types)
            {
                var inv = RetainerRetrieve.TryGetReadableContainer(type);
                if(inv == null)
                {
                    partial = true;
                    continue;
                }
                for(var i = 0; i < inv->Size; i++)
                {
                    var item = inv->GetInventorySlot(i);
                    if(item != null && IsDeliverableGear(item->ItemId, im)) n++;
                }
            }
            return n;
        }
        var bags = Count(Utils.PlayerInvetories);
        var armoury = Count(Utils.PlayerArmory);
        return (bags, armoury, partial);
    }

    private static void BeginRoundHandinCounts()
    {
        RoundHeldBefore = CountDeliverableHeld();
        RoundLoopStowedBefore = LoopStowedRemaining();
        RoundHandinCyclesBefore = AutoGCHandin.HandinCyclesTotal;
        RoundSealsBefore = AutoGCHandin.GetSeals();
        RoundSealsSpentBefore = GCContinuation.SealsSpentTotal;
    }

    /// <summary>交出件數＝繳交前後可繳交裝備的差；其中兵裝庫原本就有的＝兵裝庫的差扣掉循環自己放進去的差。
    /// 軍票增量把這一輪中途兌換花掉的加回去。</summary>
    private static string DescribeRoundHandin()
    {
        if(RoundHeldBefore.Bags < 0) return "handedInTotal=? handedInPreexistingArmoury=? handinCycles=? sealsGained=? sealsSpent=?";
        var after = CountDeliverableHeld();
        var total = RoundHeldBefore.Bags + RoundHeldBefore.Armoury - after.Bags - after.Armoury;
        var preexisting = RoundHeldBefore.Armoury - after.Armoury - (RoundLoopStowedBefore - LoopStowedRemaining());
        var spent = GCContinuation.SealsSpentTotal - RoundSealsSpentBefore;
        var gained = (long)AutoGCHandin.GetSeals() - RoundSealsBefore + spent;
        var partial = RoundHeldBefore.Partial || after.Partial ? " (部分：有容器讀不到)" : "";
        return $"handedInTotal={total} handedInPreexistingArmoury={preexisting}{partial} handinCycles={AutoGCHandin.HandinCyclesTotal - RoundHandinCyclesBefore} sealsGained={gained} sealsSpent={spent}";
    }

    private static string SpanMs(long from, long to) => from != 0 && to != 0 && to >= from ? (to - from).ToString() : "?";

    private static void LogRoundTiming(bool handedIn, int blockedUnique, string next)
    {
        var now = Environment.TickCount64;
        if(RoundLeftBellAt == 0) RoundLeftBellAt = now;
        var end = handedIn ? now : 0;
        var sprint = RoundSprintSampled ? (RoundSprintSeen ? "yes" : "no") : "?";
        PluginLog.Information($"[ExpertDeliveryLoop] [RoundTiming] round={HandinRounds} handinRan={handedIn} toBellMs={SpanMs(RoundStartAt, RoundBellReachedAt)} bellMs={SpanMs(RoundBellReachedAt, RoundLeftBellAt)} toGcMs={SpanMs(RoundLeftBellAt, RoundGcArrivedAt)} handinMs={SpanMs(RoundGcArrivedAt, end)} gcTotalMs={SpanMs(RoundLeftBellAt, end)} retainerOpens={RoundRetainersOpened} allBlockedOpens={RoundAllBlockedOpens} memorySkips={BlockedOnlyRetainers.SkippedThisRound} verifyWalk={RoundVerifyWalk} gcSprint={sprint} retrieved={RetrievedThisRound} blockedUnique={blockedUnique} roundEnd={RoundEndReason} {DescribeRoundHandin()} next={next}");
        RoundStartAt = 0;
    }
}
