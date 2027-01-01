using AutoRetainer.Modules.Voyage;
using AutoRetainer.Services.Lifestream;
using Dalamud.Game.ClientState.Conditions;
using ECommons.Automation.NeoTaskManager;
using ECommons.ExcelServices;
using ECommons.ExcelServices.TerritoryEnumeration;
using ECommons.GameHelpers;
using ECommons.IPC;
using ECommons.IPC.Subscribers.LifestreamIPC;

namespace AutoRetainer.Scheduler.Tasks;
public static class TaskTeleportToProperty
{
    public static uint[] Apartments = [Houses.Ingleside_Apartment, Houses.Kobai_Goten_Apartment, Houses.Lily_Hills_Apartment, Houses.Sultanas_Breath_Apartment, Houses.Topmast_Apartment];

    private const int ArrivalTimeLimitMs = 5 * 60 * 1000;
    private const uint TeleportActionId = 5;
    private const uint ReturnActionId = 6;

    private static ulong RetryHeldCid;
    private static long RetryHeldUntil;

    /// <summary>重新開啟多角色模式＝使用者要它再試一次。</summary>
    internal static void ClearRetryHold() => RetryHeldCid = 0;

    /// <summary>回 true ＝上一趟被中途放棄，還不到重試時間：呼叫端照「已經在處理」等著，不可改去找鈴。</summary>
    /// <remarks>重試間隔維持與等滿上限時相同；立刻重排會一直把使用者拉回家、重複付傳送費。</remarks>
    private static bool IsRetryHeld()
    {
        if(RetryHeldCid == 0 || RetryHeldCid != Player.CID || Environment.TickCount64 >= RetryHeldUntil) return false;
        MultiMode.BlockInteraction(1);
        return true;
    }

    // 只認傳送與返回的詠唱：戰鬥中的詠唱也算的話，閒置計時永遠累積不到。
    private static bool IsTravelling() => !Player.Interactable
        || Svc.Condition[ConditionFlag.BetweenAreas]
        || Svc.Condition[ConditionFlag.BetweenAreas51]
        || !IsScreenReady()
        || (Player.Object.IsCasting && Player.Object.CastActionId is TeleportActionId or ReturnActionId);

    /// <summary>排入「等 Lifestream 把人送到」。</summary>
    /// <param name="atDestination">true＝人已在目的地、false＝還沒、null＝照舊中止整條佇列。</param>
    /// <param name="followUps">同一趟接在後面的步驟；中途放棄時只拿掉這些，佇列裡別人排的工作照常。</param>
    private static void EnqueueArrivalWait(string taskName, Func<bool?> atDestination, List<TaskManagerTask> followUps = null)
    {
        var startedAt = Environment.TickCount64;
        long? idleSince = null;
        P.TaskManager.Enqueue(() =>
        {
            if(!Svc.ClientState.IsLoggedIn)
            {
                PluginLog.Warning($"Logout while waiting to return to home; expecting DC travel. Aborting and waiting for relogging.");
                return null;
            }
            var here = atDestination();
            if(here == null) return null;
            var now = Environment.TickCount64;
            (var verdict, idleSince) = HomeArrivalRules.Decide(here.Value, Utils.LifestreamIsBusy(), IsTravelling(), now, idleSince);
            if(verdict != HomeArrivalVerdict.Abandoned) return verdict == HomeArrivalVerdict.Arrived;
            var removed = followUps == null ? 0 : P.TaskManager.Tasks.RemoveAll(followUps.Contains);
            RetryHeldCid = Player.CID;
            RetryHeldUntil = startedAt + ArrivalTimeLimitMs;
            PluginLog.Information($"[{taskName}] 停止等待到家：Lifestream 已連續 {(now - idleSince.Value) / 1000.0:F1} 秒沒有在跑，人卻不在目的地（區域 {Player.Territory}），多半是傳送被取消或失敗。已拿掉這一趟後面的 {removed} 個進屋步驟，佇列其餘 {P.TaskManager.Tasks.Count} 步照常；多角色模式 {Math.Max(0, RetryHeldUntil - now) / 1000} 秒內不會自動重試（重新開啟就立刻再試）。");
            return true;
        }, taskName, new(timeLimitMS: ArrivalTimeLimitMs));
    }

    /// <summary>進屋步驟排在等待之後，並登記成這一趟的後續步驟。</summary>
    private static void EnqueueHouseEntry(List<TaskManagerTask> followUps)
    {
        var before = P.TaskManager.Tasks.Count;
        TaskNeoHET.Enqueue(null);
        followUps.AddRange(P.TaskManager.Tasks.Skip(before));
    }

    public static bool EnqueueIfNeededAndPossible(bool isSubmersibleOperation)
    {
        if(TaskNeoHET.GivenUpEntering) return false;
        if(Player.Territory.EqualsAny(VoyageUtils.Workshops)) return false;
        if(!isSubmersibleOperation && C.NoTeleportHetWhenNextToBell && Utils.GetReachableRetainerBell(false) != null) return false;
        var fcTeleportEnabled = (Data.GetAllowFcTeleportForRetainers() && !isSubmersibleOperation) || (Data.GetAllowFcTeleportForSubs() && isSubmersibleOperation);
        var data = LifestreamHousePath.Get(Player.CID);
        var info = ECommonsIPC.Lifestream.GetCurrentPlotInfo();
        {
            var canPrivate = Data.GetAllowPrivateTeleportForRetainers() && data.Private != null && data.Private.PathToEntrance.Count > 0;
            var canFc = (fcTeleportEnabled && data.FC != null && data.FC.PathToEntrance.Count > 0);
            if((isSubmersibleOperation || !canPrivate) && canFc)
            {
                return Process(true);
            }
            if(!isSubmersibleOperation && canPrivate)
            {
                return Process(false);
            }
        }

        if(C.AllowSimpleTeleport)
        {
            var canFc = fcTeleportEnabled && ECommonsIPC.Lifestream.HasFreeCompanyHouse() != false;
            var canPrivate = Data.GetAllowPrivateTeleportForRetainers() && ECommonsIPC.Lifestream.HasPrivateHouse() != false;
            if((isSubmersibleOperation || !canPrivate) && canFc)
            {
                return ProcessSimple(true);
            }
            if(!isSubmersibleOperation && canPrivate)
            {
                return ProcessSimple(false);
            }
        }

        if(!isSubmersibleOperation && Data.GetIsTeleportEnabledForRetainers())
        {
            //apartment logic
            if(Data.GetAllowApartmentTeleportForRetainers())
            {
                if(ECommonsIPC.Lifestream.HasApartment() == true && Apartments.Contains(Player.Territory)) return false;
                if(ECommonsIPC.Lifestream.HasApartment() != false)
                {
                    if(IsRetryHeld()) return true;
                    P.TaskManager.Enqueue(() => ECommonsIPC.Lifestream.EnterApartment(true), "TeleportToProperty.EnterApartment");
                    EnqueueArrivalWait("TeleportToProperty.WaitApartmentArrival", () =>
                    {
                        if(Player.Interactable && ECommonsIPC.Lifestream.HasApartment() == false)
                        {
                            PluginLog.Warning("Upon returning home, apartment not found. Aborting and retrying.");
                            return null;
                        }
                        return IsScreenReady() && Player.Interactable && Apartments.Contains(Player.Territory);
                    });
                    return true;
                }
            }
            //inn logic
            if(!Inns.List.Contains((ushort)Player.Territory))
            {
                if(IsRetryHeld()) return true;
                P.TaskManager.Enqueue(() => ECommonsIPC.Lifestream.EnqueueInnShortcut(1), "TeleportToProperty.EnqueueInnShortcut");
                EnqueueArrivalWait("TeleportToProperty.WaitInnArrival", () => IsScreenReady() && Player.Interactable && Inns.List.Contains((ushort)Player.Territory));
                return true;
            }
        }

        //if at this point no decision was made, just invoke HET if needed, enter any house and don't care about it

        if(ExcelTerritoryHelper.Get(Player.Territory)?.TerritoryIntendedUse.RowId == (uint)TerritoryIntendedUseEnum.Residential_Area)
        {
            if(TaskNeoHET.IsInMarkerHousingPlot(TaskNeoHET.CurrentFcOrPrivateMarkers))
            {
                TaskNeoHET.Enqueue(null);
                return true;
            }
            else if(TaskNeoHET.GetApartmentEntrance() != null && Player.DistanceTo(TaskNeoHET.GetApartmentEntrance()) < 40f)
            {
                TaskNeoHET.Enqueue(null);
                return true;
            }
        }

        return false;

        bool Process(bool fc)
        {
            var pathData = fc ? data.FC : data.Private;
            if(info != null
                && info.Value.Plot == pathData.Plot
                && info.Value.Ward == pathData.Ward
                && info.Value.Kind == pathData.ResidentialDistrict)
            {
                if(Player.Territory.EqualsAny([.. Houses.List]))
                {
                    return false;
                }
                else
                {
                    TaskNeoHET.Enqueue(null);
                    return true; //already here
                }
            }
            if(IsRetryHeld()) return true;
            List<TaskManagerTask> followUps = [];
            P.TaskManager.Enqueue(() => S.LifestreamExtra.EnqueuePropertyShortcut(fc ? PropertyType.FC : PropertyType.Home, HouseEnterMode.Walk_to_door), "TeleportToPlot.EnqueuePropertyShortcut");
            EnqueueArrivalWait("TeleportToPlot.WaitPlotArrival", () =>
            {
                if(!Player.Interactable) return false;
                // 每次 IPC 呼叫都走一趟 JSON 轉換，一幀只取一次。
                var plotInfo = ECommonsIPC.Lifestream.GetCurrentPlotInfo();
                return plotInfo != null
                && plotInfo.Value.Plot == pathData.Plot
                && plotInfo.Value.Ward == pathData.Ward
                && plotInfo.Value.Kind == pathData.ResidentialDistrict;
            }, followUps);
            EnqueueHouseEntry(followUps);
            return true;
        }

        bool ProcessSimple(bool fc)
        {
            var isHere = TaskNeoHET.IsInMarkerHousingPlot(fc ? TaskNeoHET.FcMarkers : TaskNeoHET.PrivateMarkers);
            var noProperty = !(fc ? ECommonsIPC.Lifestream.HasFreeCompanyHouse() : ECommonsIPC.Lifestream.HasPrivateHouse());
            if(noProperty == true)
            {
                return false;
            }
            if(Player.Territory.EqualsAny([.. Houses.List]) && (!fc || TaskNeoHET.GetWorkshopEntrance() != null))
            {
                return false;
            }
            else if(isHere)
            {
                TaskNeoHET.Enqueue(null);
                return true; //already here
            }
            if(IsRetryHeld()) return true;
            List<TaskManagerTask> followUps = [];
            P.TaskManager.Enqueue(() => S.LifestreamExtra.EnqueuePropertyShortcut(fc ? PropertyType.FC : PropertyType.Home, HouseEnterMode.Walk_to_door), "TeleportToProperty.EnqueuePropertyShortcut");
            EnqueueArrivalWait("TeleportToProperty.WaitResidentialArrival", () => Player.Interactable && Player.Territory.EqualsAny([.. ResidentalAreas.List]), followUps);
            EnqueueHouseEntry(followUps);
            return true;
        }
    }

    public static bool ShouldVoidHET()
    {
        if(!Player.Available) return false;
        if(Data == null) return true;
        var subsSoon = Data.WorkshopEnabled && Data.AnyEnabledVesselsAvailable() && MultiMode.EnabledSubmarines && (!Data.ShouldWaitForAllWhenLoggedIn() || Data.AreAnyEnabledVesselsReturnInNext(1, true));
        var retainersSoon = MultiMode.AnyRetainersAvailable(0) && MultiMode.EnabledRetainers;
        var blockHet = subsSoon || retainersSoon;
        if(C.AllowSimpleTeleport && (Data.GetAllowFcTeleportForRetainers() || Data.GetAllowPrivateTeleportForRetainers())) return blockHet;
        var data = LifestreamHousePath.Get(Player.CID);
        if(Data.GetAllowFcTeleportForRetainers() && data.FC != null && data.FC.PathToEntrance.Count > 0) return blockHet;
        if(Data.GetAllowPrivateTeleportForRetainers() && data.Private != null && data.Private.PathToEntrance.Count > 0) return blockHet;
        return false;
    }
}
