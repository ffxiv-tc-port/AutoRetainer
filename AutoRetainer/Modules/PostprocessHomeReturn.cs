using AutoRetainer.Internal;
using AutoRetainer.Modules.Voyage;
using AutoRetainer.Modules.Voyage.Tasks;
using Dalamud.Game.ClientState.Conditions;
using ECommons.Automation.NeoTaskManager;
using ECommons.Automation.NeoTaskManager.Tasks;
using ECommons.ExcelServices.TerritoryEnumeration;
using ECommons.GameHelpers;
using ECommons.IPC;
using ECommons.IPC.Subscribers.LifestreamIPC;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace AutoRetainer.Modules;

/// <summary>
/// Takes the current character back into its own Free Company or private house (and on into the Company Workshop
/// when no bell is in reach inside) on behalf of the plugin holding a character postprocess
/// (<see cref="SchedulerMain.CharacterPostProcessLocked"/>), for a character standing where there is no summoning bell.
/// </summary>
/// <remarks>
/// 契約:只在框架執行緒進出。收尾期間主佇列被無時限的等待占住,所以整條鏈跑在 <c>P.HomeReturnTaskManager</c>;
/// 步驟沿用 TaskTeleportToProperty 的簡易傳送(Lifestream 傳到門口)與 TaskNeoHET 的進屋/進工坊步驟。
/// 每條結束路徑都經 <see cref="Finish"/>;收尾鎖一放開就中止整條鏈。物件每幀重找,不跨幀留 IGameObject。
/// 刻意不去公寓與旅館:第一版只做「有房子才回去」,其餘照舊由呼叫端跳過。
/// </remarks>
internal static unsafe class PostprocessHomeReturn
{
    /// <summary>Values handed out over IPC; never renumber.</summary>
    internal enum State
    {
        Idle = 0,
        Running = 1,
        Arrived = 2,
        GaveUp = 3,
    }

    /// <summary>Start results handed out over IPC; never renumber.</summary>
    internal const int StartAccepted = 1;
    internal const int StartRefused = 0;
    internal const int StartNoHouse = -1;

    private const long OverallTimeoutMs = 8 * 60 * 1000;
    private const long LifestreamStartGraceMs = 15_000;
    private const int ArrivalTimeoutMs = 5 * 60 * 1000;
    private const int FindEntranceTimeoutMs = 10_000;
    private const float EntranceSearchRange = 40f;

    /// <summary>一次傳送約 250 Gil;門檻刻意抓寬,低於它就不出發,免得傳送失敗後才知道。</summary>
    private const int MinGil = 1000;

    private static volatile int CurrentState = (int)State.Idle;

    private static long StartedAt;
    private static long LifestreamRequestedAt;
    private static bool LifestreamRequested;
    private static PropertyType Target;
    private static string LastStep = string.Empty;

    /// <summary>Lock-free read for the IPC state endpoint.</summary>
    internal static int StateValue => CurrentState;

    internal static bool IsRunning => CurrentState == (int)State.Running;

    /// <remarks>必非 null：<see cref="TryStart"/> 只由 IPC 進來，而 Load 先建好這條佇列、最後才註冊 IPC。</remarks>
    private static TaskManager Tm => P.HomeReturnTaskManager;

    internal static int TryStart(out string why)
    {
        why = null;
        bool? fc = null;
        bool? home = null;
        var gil = -1;
        if(!Player.Available) why = "player is not available";
        else if(!SchedulerMain.CharacterPostProcessLocked) why = "no character postprocess is holding AutoRetainer";
        else if(IsRunning || Tm.IsBusy) why = "a home return is already running";
        else if(WorkshopBellApproach.IsWalking) why = "already walking to a summoning bell";
        else if(AutoGCHandin.Operation) why = "a Grand Company handin is running";
        else if(Player.IsInDuty || Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56] || Svc.Condition[ConditionFlag.BoundByDuty95]) why = "the character is in a duty";
        else if(IsOccupied()) why = "the character is occupied";
        else if(Utils.GetReachableRetainerBell(false) != null) why = "a summoning bell is already within reach";
        else if(Houses.List.Contains((ushort)Player.Territory)) why = $"already inside a house or workshop (territory {Player.Territory})";
        else if(TaskNeoHET.GivenUpEntering) why = "house entry already gave up for this login";
        else if(!ECommonsIPC.Lifestream.Available) why = "Lifestream is not loaded";
        else if(Utils.LifestreamIsBusy()) why = "Lifestream is busy";
        else if(!Player.IsInHomeWorld) why = "the character is not on its home world";
        else
        {
            try
            {
                fc = ECommonsIPC.Lifestream.HasFreeCompanyHouse();
                home = ECommonsIPC.Lifestream.HasPrivateHouse();
            }
            catch(Exception e)
            {
                why = $"could not ask Lifestream about houses ({e.Message})";
            }
            if(why == null)
            {
                if(fc == false && home == false)
                {
                    why = "the character has neither a Free Company house nor a private house";
                    PluginLog.Information($"[PostprocessHomeReturn] No house: {why}.");
                    return StartNoHouse;
                }
                if(fc != true && home != true) why = $"Lifestream could not tell whether the character has a house (FC={Show(fc)}, private={Show(home)})";
                else if((gil = GetGil()) < MinGil) why = gil < 0 ? "could not read Gil" : $"only {gil:N0} Gil (needs at least {MinGil:N0} to pay for the teleport)";
            }
        }
        if(why != null) return StartRefused;

        Target = fc == true ? PropertyType.FC : PropertyType.Home;
        StartedAt = Environment.TickCount64;
        LifestreamRequested = false;
        LifestreamRequestedAt = 0;
        LastStep = "start";
        CurrentState = (int)State.Running;
        var markers = Target == PropertyType.FC ? TaskNeoHET.FcMarkers : TaskNeoHET.PrivateMarkers;
        var alreadyAtPlot = ResidentalAreas.List.Contains((ushort)Player.Territory) && TaskNeoHET.IsInMarkerHousingPlot(markers);
        PluginLog.Information($"[PostprocessHomeReturn] Started: going back to the {Describe(Target)} from territory {Player.Territory} ({gil:N0} Gil on hand; {(alreadyAtPlot ? "already at the plot, no teleport" : "teleport costs about 250 Gil")}; gives up after {OverallTimeoutMs / 60000} min).");
        if(!alreadyAtPlot)
        {
            Tm.Enqueue(RequestTeleport, "PostprocessHomeReturn.EnqueuePropertyShortcut");
            Tm.Enqueue(WaitResidentialArrival, "PostprocessHomeReturn.WaitResidentialArrival", new(timeLimitMS: ArrivalTimeoutMs));
        }
        Tm.EnqueueTask(NeoTasks.WaitForNotOccupied(new(timeLimitMS: 60_000)));
        Tm.Enqueue(EnqueueEnterHouse, "PostprocessHomeReturn.FindEntrance", new(timeLimitMS: FindEntranceTimeoutMs));
        return StartAccepted;
    }

    /// <summary>Driven from the framework update; the chain itself is ticked by its own task manager.</summary>
    internal static void Tick()
    {
        if(!IsRunning) return;
        try
        {
            if(!SchedulerMain.CharacterPostProcessLocked) Finish(State.GaveUp, "the character postprocess hold was released");
            else if(Environment.TickCount64 - StartedAt > OverallTimeoutMs) Finish(State.GaveUp, $"not inside after {OverallTimeoutMs / 60000} min (last step: {LastStep})");
            else if(!Tm.IsBusy) Finish(State.GaveUp, $"the task chain stopped before reaching the house (last step: {LastStep}; a step timed out or failed, see the line above)");
        }
        catch(Exception e)
        {
            Finish(State.GaveUp, $"unexpected error: {e.Message}");
        }
    }

    /// <summary>Emergency stop and unload: ends a running chain as given up; does nothing otherwise.</summary>
    internal static void Cancel(string why)
    {
        if(IsRunning) Finish(State.GaveUp, $"cancelled ({why})");
    }

    private static bool? RequestTeleport()
    {
        S.LifestreamExtra.EnqueuePropertyShortcut(Target, HouseEnterMode.Walk_to_door);
        LifestreamRequested = true;
        LifestreamRequestedAt = Environment.TickCount64;
        Step($"asked Lifestream to teleport to the {Describe(Target)} and walk to the door");
        return true;
    }

    private static bool? WaitResidentialArrival()
    {
        if(!Svc.ClientState.IsLoggedIn)
        {
            Step("logged out while travelling");
            return null;
        }
        var lifestreamBusy = Utils.LifestreamIsBusy();
        var inResidential = ResidentalAreas.List.Contains((ushort)Player.Territory);
        if(Player.Interactable && inResidential && !lifestreamBusy)
        {
            Step($"arrived in the residential area (territory {Player.Territory})");
            return true;
        }
        // 傳送被拒(Gil、所在地不能傳)時 Lifestream 很快就不忙了;等滿五分鐘只會讓呼叫端白等。
        if(!lifestreamBusy && !inResidential && Environment.TickCount64 - LifestreamRequestedAt > LifestreamStartGraceMs)
        {
            Step($"Lifestream stopped without reaching the residential area (territory {Player.Territory})");
            return null;
        }
        return false;
    }

    private static bool? EnqueueEnterHouse()
    {
        var entrance = TaskNeoHET.GetFcOrPrivateEntranceFromMarkers();
        if(entrance == null || Player.DistanceTo(entrance) >= EntranceSearchRange) return false;
        Step($"entering the house (entrance {Player.DistanceTo(entrance):F1} m away)");
        Tm.InsertMulti(
            NeoTasks.WaitForNotOccupied(),
            NeoTasks.ApproachObjectViaAutomove(TaskNeoHET.GetFcOrPrivateEntranceFromMarkers, 4f),
            NeoTasks.InteractWithObject(TaskNeoHET.GetFcOrPrivateEntranceFromMarkers),
            new(HouseEnterTask.SelectYesno, "PostprocessHomeReturn.SelectYesno"),
            new(HouseEnterTask.WaitUntilLeavingZone, "PostprocessHomeReturn.WaitUntilLeavingZone"),
            NeoTasks.WaitForScreenAndPlayer(),
            new(AfterEnteringHouse, "PostprocessHomeReturn.AfterEnteringHouse"));
        return true;
    }

    /// <summary>與 TaskNeoHET 進屋後同一個判斷:屋裡搆不到鈴又有工坊入口才進工坊。不賣 NPC、不查金庫。</summary>
    private static bool? AfterEnteringHouse()
    {
        if(Utils.GetReachableRetainerBell(false) != null || TaskNeoHET.GetWorkshopEntrance() == null)
        {
            Finish(State.Arrived, $"inside the house (territory {Player.Territory})");
            return true;
        }
        Step("inside the house with no bell in reach, entering the Company Workshop");
        var tasks = new List<TaskManagerTask>();
        if(ECommonsIPC.Lifestream.CanMoveToWorkshop())
        {
            tasks.Add(new(S.LifestreamExtra.MoveToWorkshop, "PostprocessHomeReturn.MoveToWorkshop"));
            tasks.Add(new(() => !Utils.LifestreamIsBusy(), "PostprocessHomeReturn.WaitMoveToWorkshop"));
        }
        tasks.Add(NeoTasks.ApproachObjectViaAutomove(TaskNeoHET.GetWorkshopEntrance, 4f));
        tasks.Add(NeoTasks.InteractWithObject(TaskNeoHET.GetWorkshopEntrance));
        tasks.Add(new(TaskContinueHET.SelectEnterWorkshop, "PostprocessHomeReturn.SelectEnterWorkshop"));
        tasks.Add(new(() => VoyageUtils.Workshops.Contains(Svc.ClientState.TerritoryType), "PostprocessHomeReturn.WaitWorkshop"));
        tasks.Add(NeoTasks.WaitForScreenAndPlayer());
        tasks.Add(new(() =>
        {
            Finish(State.Arrived, $"inside the Company Workshop (territory {Player.Territory})");
            return true;
        }, "PostprocessHomeReturn.Arrived"));
        Tm.InsertMulti([.. tasks]);
        return true;
    }

    private static void Finish(State result, string why)
    {
        CurrentState = (int)result;
        if(result == State.Arrived)
        {
            PluginLog.Information($"[PostprocessHomeReturn] Arrived: {why} after {(Environment.TickCount64 - StartedAt) / 1000.0:F0} s.");
            return;
        }
        PluginLog.Information($"[PostprocessHomeReturn] Gave up: {why}.");
        try
        {
            Tm.Abort();
            if(LifestreamRequested && Utils.LifestreamIsBusy())
            {
                PluginLog.Information("[PostprocessHomeReturn] Lifestream is still travelling for this request - asking it to stop.");
                ECommonsIPC.Lifestream.Abort();
            }
            // 走向入口那一步用的是 /automove;鏈被中止就沒有人送 off,主佇列被占住時 AutomoveManager 也不補救。
            if(Player.Available && AutomoveManager.IsAutoRunning()) AutomoveManager.Off();
        }
        catch(Exception e)
        {
            PluginLog.Information($"[PostprocessHomeReturn] Cleanup after giving up failed: {e.Message}");
        }
    }

    private static void Step(string what)
    {
        LastStep = what;
        PluginLog.Information($"[PostprocessHomeReturn] {what}.");
    }

    private static int GetGil()
    {
        var im = InventoryManager.Instance();
        return im == null ? -1 : im->GetInventoryItemCount(1);
    }

    private static string Describe(PropertyType type) => type == PropertyType.FC ? "Free Company house" : "private house";

    private static string Show(bool? b) => b == null ? "?" : b.Value ? "yes" : "no";
}
