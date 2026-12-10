using ECommons.GameHelpers;
using AutoRetainer.Scheduler.Handlers;
using AutoRetainer.Scheduler.Tasks;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AutoRetainer.Internal.InventoryManagement;

/// <summary>
/// Lets an outside caller walk several retainers' item storage in one summoning-bell visit: pick a retainer from the
/// list, open its storage, and on the next call go back to the list and pick the next one. The bell is only left when
/// the caller asks for it. Same steps as the expert delivery loop's retainer walk.
/// </summary>
/// <remarks>
/// Contract: only called on the framework thread (the IPC surface gates it). Every step is a task with the queue's
/// default time limit, so a chain that cannot finish ends on its own and <see cref="Utils.IsBusy"/> drops back.
/// 🔴 Opening the bell from here never enables AutoRetainer's own scheduler: no <c>IsInteractionAutomatic</c>, and the
/// open-bell behaviour is skipped for that one opening (see <see cref="ConsumeOpenBellSuppression"/>).
/// </remarks>
internal static unsafe class RetainerBellRound
{
    internal const int ApiVersion = 1;

    internal const int EnqueuedFromList = 1;
    internal const int EnqueuedAfterLeavingRetainer = 2;
    internal const int EnqueuedWithBellInteraction = 3;
    internal const int NothingToDo = 0;
    internal const int RefusedPlayerUnavailable = -1;
    internal const int RefusedBusy = -2;
    internal const int RefusedNotARetainer = -3;
    internal const int RefusedNoBell = -4;
    internal const int RefusedNoName = -5;

    /// <summary>How long after our own bell interaction the next bell opening counts as ours.</summary>
    private const long OpenBellSuppressionMs = 10000;

    private static long OpenBellSuppressedUntil;

    private static bool RetainerListReady => TryGetAddonByName<AtkUnitBase>("RetainerList", out var a) && IsAddonReady(a);

    /// <summary>True once, for the first bell opening within the window after our own interaction.</summary>
    internal static bool ConsumeOpenBellSuppression()
    {
        if(OpenBellSuppressedUntil == 0) return false;
        var active = Environment.TickCount64 < OpenBellSuppressedUntil;
        OpenBellSuppressedUntil = 0;
        if(active) PluginLog.Information("[RetainerBellRound] The summoning bell was opened for an outside caller's retrieve round, so AutoRetainer's own open-bell behaviour (auto-enable and the open-bell setting) is skipped for this opening.");
        return active;
    }

    private static int Refuse(string what, int code, string why)
    {
        PluginLog.Information($"[RetainerBellRound] {what} refused ({code}): {why}.");
        return code;
    }

    private static int CheckCommon(string what)
    {
        if(!Player.Available) return Refuse(what, RefusedPlayerUnavailable, "player is not available");
        if(Utils.IsBusy || GCExpertDeliveryLoop.Running) return Refuse(what, RefusedBusy, "AutoRetainer, the expert delivery loop or Lifestream is busy");
        return NothingToDo;
    }

    /// <summary>Enqueues: get to the retainer list (leaving an open retainer, or interacting with the bell), pick
    /// <paramref name="retainerName"/>, open its item storage. Returns one of the codes above.</summary>
    internal static int TryEnqueueOpenItemStorage(string retainerName)
    {
        const string what = "Open item storage";
        if(retainerName.IsNullOrEmpty()) return Refuse(what, RefusedNoName, "no retainer name given");
        var common = CheckCommon(what);
        if(common != NothingToDo) return common;
        // 清單沒載入時名字查不到不代表不存在，那時不擋（開鈴後自然載入）。
        if(GCExpertDeliveryLoop.RetainerListLoaded && !Utils.TryGetRetainerByName(retainerName, out _))
        {
            return Refuse(what, RefusedNotARetainer, $"{retainerName} is not a retainer of the current character");
        }

        int code;
        if(RetainerListReady)
        {
            code = EnqueuedFromList;
        }
        else if(Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedSummoningBell])
        {
            EnqueueLeaveRetainer();
            code = EnqueuedAfterLeavingRetainer;
        }
        else if(!IsOccupied() && Utils.GetReachableRetainerBell(true) != null)
        {
            EnqueueOpenBell();
            code = EnqueuedWithBellInteraction;
        }
        else
        {
            return Refuse(what, RefusedNoBell, IsOccupied() ? "the character is occupied with something other than a summoning bell" : "no summoning bell within reach");
        }

        TaskSelectRetainer.Enqueue(retainerName);
        P.TaskManager.Enqueue(RetainerHandlers.SelectEntrustItems, $"RetainerBellRound.SelectEntrustItems({retainerName})");
        P.TaskManager.Enqueue(InventorySpaceManager.IsRetainerInventoryLoaded, $"RetainerBellRound.WaitRetainerInventoryLoaded({retainerName})");
        PluginLog.Information($"[RetainerBellRound] Enqueued opening the item storage of {retainerName} (code {code}).");
        return code;
    }

    /// <summary>Enqueues leaving any open retainer and closing the retainer list, back out to the world.
    /// Returns <see cref="NothingToDo"/> when no bell is open.</summary>
    internal static int TryEnqueueCloseBell()
    {
        const string what = "Close bell";
        var common = CheckCommon(what);
        if(common != NothingToDo) return common;
        if(!Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedSummoningBell]) return NothingToDo;

        if(!RetainerListReady) EnqueueLeaveRetainer();
        P.TaskManager.Enqueue(RetainerListHandlers.CloseRetainerList, "RetainerBellRound.CloseRetainerList");
        P.TaskManager.Enqueue(() => !IsOccupied(), "RetainerBellRound.WaitUntilNotOccupiedAfterBell");
        PluginLog.Information("[RetainerBellRound] Enqueued closing the summoning bell.");
        return EnqueuedFromList;
    }

    /// <summary>Close the storage window if it is open, choose Quit on the retainer's menu, wait for the list.</summary>
    /// <remarks>Each step is a no-op when its window is already gone, so a menu-only state does not wait out a time limit.</remarks>
    private static void EnqueueLeaveRetainer()
    {
        P.TaskManager.Enqueue(() => !InventorySpaceManager.IsRetainerInventoryLoaded() || RetainerHandlers.CloseAgentRetainer() == true, "RetainerBellRound.CloseRetainerStorage");
        P.TaskManager.Enqueue(() => RetainerListReady || RetainerHandlers.SelectQuit() == true, "RetainerBellRound.SelectQuit");
        P.TaskManager.Enqueue(() => RetainerListReady, "RetainerBellRound.WaitRetainerList");
    }

    private static void EnqueueOpenBell()
    {
        // interact:false：只做走近與選鈴，不標成自動互動（那會讓開鈴時啟用排程器）。
        TaskInteractWithNearestBell.Enqueue(false);
        P.TaskManager.Enqueue(() =>
        {
            var result = PlayerWorldHandlers.InteractWithTargetedBell();
            if(result == true) OpenBellSuppressedUntil = Environment.TickCount64 + OpenBellSuppressionMs;
            return result;
        }, "RetainerBellRound.InteractWithBell");
        P.TaskManager.Enqueue(() => GCExpertDeliveryLoop.RetainerListLoaded && RetainerListReady, "RetainerBellRound.WaitRetainerList");
    }
}
