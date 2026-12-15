using AutoRetainer.Internal;
using AutoRetainer.Internal.InventoryManagement;
using AutoRetainer.Scheduler.Handlers;
using AutoRetainer.Scheduler.Tasks;
using AutoRetainerAPI.Configuration;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.ExcelServices;
using ECommons.GameHelpers;
using ECommons.IPC;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AutoRetainer.Modules.GcHandin;

internal static unsafe partial class GCExpertDeliveryLoop
{
    /// <summary>這些容器裡可繳交裝備的格數。讀不到的容器跳過（只會少報），並以 AllReadable＝false 標出來。</summary>
    internal static (int Count, bool AllReadable) CountDeliverableIn(InventoryType[] types, InventoryManagementSettings imSettings)
    {
        var n = 0;
        var allReadable = true;
        foreach(var type in types)
        {
            var inv = RetainerRetrieve.TryGetReadableContainer(type);
            if(inv == null)
            {
                allReadable = false;
                continue;
            }
            for(var i = 0; i < inv->Size; i++)
            {
                var item = inv->GetInventorySlot(i);
                if(item != null && IsDeliverableGear(item->ItemId, imSettings)) n++;
            }
        }
        return (n, allReadable);
    }

    private static void TickHandin()
    {
        if(Utils.IsBusy) return;
        MarkLeftBell();

        if(!HasDeliverableGear())
        {
            if(RoundEndReason == RoundEnd.ReserveReached)
            {
                LogRoundTiming(false, RoundBlockedUnique, "stop");
                Stop(Loc.T("Stopped: the inventory is down to the reserve but holds nothing that can be delivered."));
                return;
            }
            LogRoundTiming(false, RoundBlockedUnique, "finish");
            FinishSuccessfully(Loc.T("Finished: the retainers have no more gear to deliver."));
            return;
        }

        PluginLog.Information($"[ExpertDeliveryLoop] Starting handin round {HandinRounds + 1} with {RetrievedThisRound} item(s) retrieved this round.");
        BeginHandinRoundStats();
        BeginRoundHandinCounts();
        if(HasGCTarget)
        {
            // 使用者指定了繳交點:自己導航過去,然後只接繳交那一段。
            // 走內建流程的話它會再送一次自己的移動指令,等於導航兩次。
            var gc = GetGCDestination(Player.CID);
            if(!GoToFavorite(gc.Id, gc.Sub, "Grand Company"))
            {
                Stop(Loc.T("Stopped: could not travel to the chosen Grand Company destination - check that it is still starred in Lifestream."));
                return;
            }
            P.TaskManager.Enqueue(() => !Utils.LifestreamIsBusy(), "WaitLifestreamBeforeHandin", new(timeLimitMS: 5 * 60 * 1000));
            P.TaskManager.Enqueue(() =>
            {
                MarkGcArrived();
                LogGcArrivalOnce();
                GCContinuation.EnqueueInitiation(true);
            }, "EnqueueInitiation");
        }
        else
        {
            TaskDeliverItems.Enqueue();
        }
        // 這一段一定含移動,整段都算導航窗。
        NavigationDeadline = Environment.TickCount64 + NavigationGraceMs;
        HandinRounds++;
        SetPhase(Phase.HandinWait);
    }

    /// <summary>正常完成的收尾。
    /// 🔴 只有**正常完成**才做回鈴停靠:錯誤停止與使用者手動停止一律原地不動 ——
    /// 出錯時多一段導航只會把現場弄得更難查。
    /// 停在鈴邊是為了跟外掛平常的停靠慣例一致,多角色連跑與日常僱員流程可以直接接手 ——
    /// 📌 多角色連跑更用得到這一點:登出前停在鈴邊,下次換回這個角色時就直接登入在鈴旁邊。</summary>
    private static void FinishSuccessfully(string reason)
    {
        if(GetPreferredBell() != null)
        {
            FinishAtBell(reason);
            return;
        }

        // 沒有可用的回程手段就照樣收工,不要卡在這裡。沒設目的地就是沒有回程手段。
        if(FinishReturnAttempted || !HasBellTarget)
        {
            FinishCharacter(reason);
            return;
        }

        PendingFinishReason = reason;
        SetPhase(Phase.FinishReturnToBell);
    }

    private static void TickFinishReturnToBell()
    {
        if(Utils.IsBusy) return;

        FinishReturnAttempted = true;

        // 📌 只有 HasBellTarget 為真才進得了這個階段(FinishSuccessfully 的閘門),所以這裡不必再判一次。
        var bell = GetBellDestination(Player.CID);
        if(!GoToFavorite(bell.Id, bell.Sub, "bell"))
        {
            FinishWithoutReturning();
            return;
        }
        SetPhase(Phase.FinishReturnToBellWait);
    }

    private static void TickFinishReturnToBellWait()
    {
        if(!ChainFinished) return;

        if(GetPreferredBell() != null)
        {
            PluginLog.Information($"[ExpertDeliveryLoop] Back at the summoning bell, this character is complete.");
            FinishAtBell(PendingFinishReason + " " + Loc.T("Back at the summoning bell."));
            return;
        }
        FinishWithoutReturning();
    }

    /// <summary>被擋的珍稀品之中，身上那一份已經不在（剛交掉）、下一輪才取得出來的 ID 數。</summary>
    private static int CountRetrievableBlockedIds()
    {
        var n = 0;
        foreach(var id in RoundBlockedIds)
        {
            if(!IsUniqueCopyHeld(id)) n++;
        }
        return n;
    }

    /// <summary>最後幾輪只剩被擋的珍稀品時先收工。走正常完成路徑（回鈴、探險收尾、換下一位角色）；份數寫進收工理由，聊天視窗不另加一行。</summary>
    private static void DeferBlockedToNextRun(int blockedCopies, int blockedIds, int retrievableIds, string idList)
    {
        DeferredBlockedCopies += blockedCopies;
        DeferredBlockedCharacters++;
        DeferredByThisCharacter = blockedCopies;
        PluginLog.Information($"[ExpertDeliveryLoop] [DeferBlocked] Round {HandinRounds}: {blockedCopies} item(s) of {blockedIds} unique item ID(s) were blocked by a copy already held; at most {retrievableIds} could come out next round (limit {C.ExpertDeliveryLoopDeferBlockedTailMaxItems}), so they are left with the retainers for the next run instead of another round. ids={idList}");
        FinishSuccessfully(string.Format(Loc.T("Finished: {0} duplicate unique item(s) were left with the retainers; the next run will pick them up."), blockedCopies));
    }

    /// <summary>回不去鈴邊時照樣算完成 —— 東西已經全部繳完了,停不到定位不該被講成失敗。</summary>
    private static void FinishWithoutReturning()
    {
        PluginLog.Information($"[ExpertDeliveryLoop] This character is complete, but could not park at a summoning bell.");
        FinishCharacter(PendingFinishReason + " " + Loc.T("Could not return to a summoning bell."));
    }

    private static void TickHandinWait()
    {
        SampleGcSprint();
        if(ChainFinished)
        {
            PluginLog.Information($"[ExpertDeliveryLoop] Handin round {HandinRounds} finished. Round end reason: {RoundEndReason}.");
            // EndHandinRoundStats 會把這兩個計數歸零，先抄下來。
            var blockedUnique = RoundBlockedUnique;
            var blockedIds = RoundBlockedIds.Count;
            var noGearLeft = RoundEndReason == RoundEnd.NoGearLeft;
            // 只在可能留到下一趟時才讀背包；選項關著時與原本走的完全相同。
            var mayDefer = C.ExpertDeliveryLoopDeferBlockedTail && noGearLeft && blockedUnique > 0 && RetrievedThisRound > 0;
            var retrievableIds = mayDefer ? CountRetrievableBlockedIds() : blockedIds;
            var deliverableLeft = mayDefer && HasDeliverableGear();
            var after = ExpertDeliveryLoopSkipRules.DecideAfterHandinRound(noGearLeft, RetrievedThisRound, blockedUnique, blockedIds, retrievableIds, deliverableLeft, C.ExpertDeliveryLoopDeferBlockedTail, C.ExpertDeliveryLoopDeferBlockedTailMaxItems);
            var deferredIdList = after == ExpertDeliveryLoopSkipRules.AfterRound.DeferBlocked ? string.Join(",", RoundBlockedIds) : null;
            LogRoundTiming(true, blockedUnique, after switch
            {
                ExpertDeliveryLoopSkipRules.AfterRound.Finish => "finish",
                ExpertDeliveryLoopSkipRules.AfterRound.DeferBlocked => "deferBlocked",
                _ => "anotherRound",
            });
            if(EndHandinRoundStats()) return;
            switch(after)
            {
                case ExpertDeliveryLoopSkipRules.AfterRound.AnotherRound:
                    // 身上已有同一件珍稀品而取不出來的，那一件剛交掉就取得出來了；有界：下一輪取不到東西時繳交閘門會收工。
                    if(noGearLeft) PluginLog.Information($"[ExpertDeliveryLoop] {blockedUnique} item(s) could not be retrieved this round because a copy of the same unique item was held; this handin may have freed them, so starting another round.");
                    SetPhase(Phase.EnsureBell);
                    return;
                case ExpertDeliveryLoopSkipRules.AfterRound.DeferBlocked:
                    DeferBlockedToNextRun(blockedUnique, blockedIds, retrievableIds, deferredIdList);
                    return;
                default:
                    FinishSuccessfully(Loc.T("Finished: everything has been delivered."));
                    return;
            }
        }

        if(TimeInPhase > C.ExpertDeliveryLoopHandinTimeoutMinutes * 60L * 1000L)
        {
            Stop(Loc.T("Stopped: the handin round did not finish in time."));
        }
    }
}
