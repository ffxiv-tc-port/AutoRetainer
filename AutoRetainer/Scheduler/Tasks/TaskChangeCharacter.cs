using Dalamud.Utility;
using ECommons.Automation;
using ECommons.ExcelServices;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace AutoRetainer.Scheduler.Tasks;
public static unsafe class TaskChangeCharacter
{
    // 每一步一行 Information（[CharSwitch]），帶與上一步的時間差；不記角色名，只記角色清單裡的位置。
    private static readonly CharacterSwitchTrace Trace = new();

    public static void Enqueue(string currentWorld, string charaName, string charaWorld, int account)
    {
        if(Svc.ClientState.IsLoggedIn)
        {
            EnqueueLogout();
        }
        ArmTrace(charaName, charaWorld);
        EnqueueLoginCore(currentWorld, charaName, charaWorld, account);
    }

    public static void EnqueueLogout()
    {
        Trace.End();
        P.TaskManager.Enqueue(Logout);
        P.TaskManager.Enqueue(SelectYesLogout, new(timeLimitMS: 100000));
    }

    public static void EnqueueLogin(string currentWorld, string charaName, string charaWorld, int account)
    {
        ArmTrace(charaName, charaWorld);
        EnqueueLoginCore(currentWorld, charaName, charaWorld, account);
    }

    private static void ArmTrace(string charaName, string charaWorld)
    {
        var index = 0;
        var i = 0;
        foreach(var x in C.OfflineData)
        {
            i++;
            if(x.Name == charaName && x.World == charaWorld)
            {
                index = i;
                break;
            }
        }
        Trace.Arm(Environment.TickCount64, index);
    }

    /// <param name="step">固定字面值。</param>
    private static void TraceStep(string step, bool withSelectStats = false, bool withStartStats = false)
    {
        var now = Environment.TickCount64;
        if(!Trace.Mark(now, out var sincePrev, out var sinceStart, out var first)) return;
        var queued = first ? $"，排入後等前面的任務 {Trace.QueueWaitMs}ms 才開始換角" : "";
        var select = withSelectStats ? $"；點角色 {Trace.SelectClicks} 次、點伺服器 {Trace.WorldClicks} 次、清單暫時鎖住 {Trace.LockedMs}ms" : "";
        var start = !withStartStats ? "" : Trace.StartClicks == 0 ? "；沒按「開始」" : $"；按了 {Trace.StartClicks} 次「開始」、第一次按後 {now - Trace.FirstStartClickAt}ms";
        PluginLog.Information($"[CharSwitch] 換角 #{Trace.Seq}（角色清單第 {Trace.CharIndex} 位）{step}：距上一步 {sincePrev}ms、距排入 {sinceStart}ms{queued}{select}{start}");
    }

    /// <summary>給連線錯誤診斷用：最近一次換角在標題畫面按了幾次「開始」。只在框架執行緒呼叫。</summary>
    internal static string DescribeStartClicks()
    {
        if(Trace.LastArmedAt == 0) return "本次載入沒有換角紀錄";
        var state = Trace.Armed ? "進行中" : "已結束或逾期";
        return $"換角 #{Trace.Seq}（{state}、排入後 {(Environment.TickCount64 - Trace.LastArmedAt) / 1000.0:F1} 秒）按了 {Trace.StartClicks} 次「開始」";
    }

    /// <summary>登入後角色可操作時呼叫（MultiMode 的 ProperOnLogin）；沒有進行中的換角就什麼都不做。</summary>
    internal static void NoteLoginDone()
    {
        TraceStep("登入完成（角色可操作）");
        Trace.End();
    }

    private static void EnqueueLoginCore(string currentWorld, string charaName, string charaWorld, int account)
    {
        BailoutManager.IsLogOnTitleEnabled = false;
        if((int)Svc.Data.Language < 4)
        {
            var dc = (int)ExcelWorldHelper.Get(currentWorld).Value.DataCenter.RowId;
            PluginLog.Information($"Enqueue login: world={currentWorld}, charaName: {charaName}, charaWorld={charaWorld}, acc={account}, dc={dc}");
            if(dc == 0)
            {
                DuoLog.Warning($"Invalid data for {charaName}@{charaWorld}. Attempting to auto-fix...");
                currentWorld = charaWorld;
                dc = (int)ExcelWorldHelper.Get(currentWorld).Value.DataCenter.RowId;
                if(dc == 0)
                {
                    DuoLog.Error("Failed to fix world data. Log in manually.");
                    return;
                }
            }
            P.TaskManager.Enqueue(ClickSelectDataCenter, new(timeLimitMS: 1000000));
            P.TaskManager.Enqueue(() => SelectDataCenter(dc), $"Connect to DC {dc}");
            P.TaskManager.Enqueue(() => SelectServiceAccount(account), $"SelectServiceAccount {account}");
        }
        else
        {
            P.TaskManager.Enqueue(ClickStart);
        }
        P.TaskManager.Enqueue(() => SelectCharacter(charaName, charaWorld), $"Select chara {charaName}@{charaWorld}", new(timeLimitMS: 1000000));
        P.TaskManager.Enqueue(ConfirmLogin);
        if(C.PostLoginSceneSettleDelay > 0)
        {
            PluginLog.Verbose($"Waiting {C.PostLoginSceneSettleDelay}s for scene to settle after login before continuing");
            P.TaskManager.EnqueueDelay(C.PostLoginSceneSettleDelay * 1000);
        }
    }

    // 登出確認框的文字（Addon 115）：登出等待中每幀都要比對，表在插件存活期間不變，第一次取到就重用。
    private static string LogoutConfirmText => field ??= Svc.Data.GetExcelSheet<Addon>()?.GetRow(115).Text.ToDalamudString().GetText();

    public static bool? SelectYesLogout()
    {
        if(!Svc.ClientState.IsLoggedIn)
        {
            TraceStep("登出完成");
            return true;
        }
        var addon = Utils.GetSpecificYesno(LogoutConfirmText);
        if(addon == null || !IsAddonReady(addon)) return false;
        // 🔴 這支按完 return false 持續輪詢到登出:登出確認框關閉中三關全過,同一扇只按一次。
        if(Utils.GenericThrottle && EzThrottler.Throttle("ConfirmLogout") && DialogGuards.TryPressOnce("SelectYesno", (nint)addon, "ConfirmLogout"))
        {
            new AddonMaster.SelectYesno((nint)addon).Yes();
            return false;
        }
        return false;
    }

    public static bool? Logout()
    {
        Trace.NoteRunning(Environment.TickCount64);
        if(C.DontLogout) return null;
        var addon = Utils.GetSpecificYesno(LogoutConfirmText);
        if(addon != null) return true;
        var isLoggedIn = Svc.Condition.Any();
        if(!isLoggedIn) return true;

        if(Player.Interactable && !Player.IsAnimationLocked && Utils.GenericThrottle && EzThrottler.Throttle("InitiateLogout"))
        {
            Chat.ExecuteCommand("/logout");
            return false;
        }
        return false;
    }

    public static bool? SelectServiceAccount(int account)
    {
        if(TryGetAddonByName<AtkUnitBase>("_CharaSelectWorldServer", out _))
        {
            return true;
        }
        if(TryGetAddonMaster<AddonMaster.SelectString>(out var m) && m.IsAddonReady)
        {
            var compareTo = Svc.Data.GetExcelSheet<Lobby>()?.GetRow(11).Text.GetText();
            if(m.Text == compareTo)
            {
                // 這裡沒有節流;選項按下即關窗,同一扇 SelectString 只按一次。
                if(!DialogGuards.TryPressOnce("SelectString", (nint)m.Base, "SelectServiceAccount")) return false;
                m.Entries[account].Select();
                return true;
            }
        }
        else
        {
            Utils.RethrottleGeneric();
        }
        return false;
    }

    public static bool? ClickSelectDataCenter()
    {
        Trace.NoteRunning(Environment.TickCount64);
        if(TryGetAddonByName<AtkUnitBase>("TitleDCWorldMap", out var addon) && addon->IsVisible)
        {
            PluginLog.Verbose($"Visible");
            Utils.RethrottleGeneric();
            TraceStep("資料中心選單出現");
            return true;
        }
        if(TryGetAddonMaster<AddonMaster._TitleMenu>(out var m) && m.IsReady)
        {
            // 標題選單按下後是隱藏不是拆除,位址會留著:走 15 幀的例行逃生口,補按仍受 500ms 節流。
            if(Utils.GenericThrottle && EzThrottler.Throttle("ClickTitleMenuStart") && DialogGuards.TryPressOnce("_TitleMenu", (nint)m.Base, "ClickSelectDataCenter", escapeIsRoutine: true))
            {
                m.DataCenter();
                return false;
            }
        }
        else
        {
            Utils.RethrottleGeneric();
        }
        return false;
    }

    public static bool? ClickStart()
    {
        Trace.NoteRunning(Environment.TickCount64);
        if(TryGetAddonByName<AtkUnitBase>("_CharaSelectListMenu", out var addon) && addon->IsVisible)
        {
            PluginLog.Verbose($"Visible");
            Utils.RethrottleGeneric();
            TraceStep("選角清單出現", withStartStats: true);
            return true;
        }
        if(TryGetAddonMaster<AddonMaster._TitleMenu>(out var m) && m.IsReady)
        {
            if(Utils.GenericThrottle && EzThrottler.Throttle("ClickTitleMenuStart") && DialogGuards.TryPressOnce("_TitleMenu", (nint)m.Base, "ClickStart", escapeIsRoutine: true))
            {
                Trace.NoteStartClick(Environment.TickCount64);
                m.Start();
                return false;
            }
        }
        else
        {
            Utils.RethrottleGeneric();
        }
        return false;
    }

    public static bool? SelectDataCenter(int dc)
    {
        if(TryGetAddonMaster<AddonMaster.TitleDCWorldMap>(out var m) && m.IsAddonReady)
        {
            if(Utils.GenericThrottle && EzThrottler.Throttle("ClickDCSelect") && DialogGuards.TryPressOnce("TitleDCWorldMap", (nint)m.Base, "ClickDCSelect"))
            {
                m.Select(dc);
                return true;
            }
        }
        else
        {
            Utils.RethrottleGeneric();
        }
        return false;
    }

    public static (string Name, string World)? Expected = null;

    public static bool? SelectCharacter(string name, string world)
    {
        Expected = (name, world);
        if(TryGetAddonByName<AtkUnitBase>("SelectYesno", out _))
        {
            Utils.RethrottleGeneric();
            TraceStep("已點角色，登入確認框出現", true);
            return true;
        }
        if(TryGetAddonByName<AtkUnitBase>("SelectOk", out _))
        {
            Utils.RethrottleGeneric();
            TraceStep("點角色後出現訊息框（SelectOk）", true);
            return true;
        }
        if(TryGetAddonMaster<AddonMaster._CharaSelectListMenu>(out var m) && m.IsAddonReady && TryGetAddonMaster<AddonMaster._CharaSelectWorldServer>(out var mw))
        {
            if(m.TemporarilyLocked)
            {
                Trace.NoteLocked(Environment.TickCount64);
                return false;
            }
            // 節流沒到的幀，下面不論找不找得到角色或伺服器都只回 false（每個點擊都先過 GenericThrottle）；
            // 先看一眼節流，就不必在選角畫面每幀重建整份角色與伺服器清單。
            if(!Utils.GenericThrottleOpen) return false;
            if(mw.Worlds.Length == 0) return false;
            foreach(var c in m.Characters)
            {
                if(c.Name == name && ExcelWorldHelper.GetName(c.HomeWorld) == world)
                {
                    // 角色清單在登入前不會關:帶參數組(哪一格),同一格 15 幀內不重送。
                    if(Utils.GenericThrottle && EzThrottler.Throttle("SelectChara") && DialogGuards.TryPressOnce("_CharaSelectListMenu", (nint)m.Base, "SelectChara", $"Login{c.Index}", escapeIsRoutine: true))
                    {
                        /*if (!c.IsSelected)
                        {
                            c.Select();
                        }
                        else
                        {
                            c.Login();
                        }*/
                        c.Login();
                        Trace.NoteSelectClick();
                    }
                    return false;
                }
            }
            foreach(var w in mw.Worlds)
            {
                if(w.Name == world)
                {
                    if(Utils.GenericThrottle && EzThrottler.Throttle("SelectWorld") && DialogGuards.TryPressOnce("_CharaSelectWorldServer", (nint)mw.Base, "SelectWorld", $"World{w.Index}", escapeIsRoutine: true))
                    {
                        w.Select();
                        Trace.NoteWorldClick();
                    }
                    return false;
                }
            }
        }
        else
        {
            Utils.RethrottleGeneric();
        }
        return false;
    }

    public static bool? ConfirmLogin()
    {
        if(TryGetAddonByName<AtkUnitBase>("SelectOk", out _))
        {
            TraceStep("出現訊息框（SelectOk），沒按登入確認");
            return true;
        }
        if(TryGetAddonMaster<AddonMaster.SelectYesno>(out var m) && m.IsAddonReady)
        {
            var text = m.Text;
            if(!DialogGuards.TextIsUnstable(text) && text.ContainsAny(StringComparison.OrdinalIgnoreCase, Lang.LogInPartialText))
            {
                if(Utils.GenericThrottle && EzThrottler.Throttle("ConfirmLogin") && DialogGuards.TryPressOnce("SelectYesno", (nint)m.Base, "ConfirmLogin"))
                {
                    m.Yes();
                    TraceStep("已按登入確認");
                    return true;
                }
            }
        }
        else
        {
            Utils.RethrottleGeneric();
        }
        return false;
    }
}
