using AutoRetainer.Internal;
using AutoRetainer.Internal.InventoryManagement;
using AutoRetainer.Modules.Statistics;
using AutoRetainer.Modules.Voyage;
using AutoRetainer.Scheduler.Handlers;
using AutoRetainer.Scheduler.Tasks;
using AutoRetainer.Services;
using AutoRetainer.UI.MainWindow;
using AutoRetainer.UI.Overlays;
using AutoRetainer.UI.Windows;
using AutoRetainerAPI;
using AutoRetainerAPI.Configuration;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using ECommons.Automation;
using ECommons.Automation.NeoTaskManager;
using ECommons.Configuration;
using ECommons.Events;
using ECommons.ExcelServices;
using ECommons.ExcelServices.TerritoryEnumeration;
using ECommons.EzIpcManager;
using ECommons.EzSharedDataManager;
using ECommons.IPC;
using ECommons.IPC.Subscribers;
using ECommons.GameHelpers;
using ECommons.Reflection;
using ECommons.Singletons;
using ECommons.Throttlers;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using NotificationMasterAPI;
using PunishLib;
using System.Diagnostics;
using LoginOverlay = AutoRetainer.UI.Overlays.LoginOverlay;

namespace AutoRetainer;

public unsafe class AutoRetainer : IDalamudPlugin
{
    public string Name => "AutoRetainer";
    internal static AutoRetainer P;
    internal static Config C => P.config;
    private Config config;
    internal WindowSystem WindowSystem;
    internal AutoRetainerWindow AutoRetainerWindow;
    internal bool IsInteractionAutomatic = false;
    internal QuickSellItems quickSellItems;
    internal TaskManager TaskManager;
    internal TaskManager ODMTaskManager;
    /// <summary>Only <see cref="PostprocessHomeReturn"/> uses it: the main queue is held by the postprocess wait while it runs.</summary>
    internal TaskManager HomeReturnTaskManager;
    internal Memory Memory;
    internal bool WasEnabled = false;
    internal bool IsCloseActionAutomatic = false;
    internal long LastMovementAt;
    internal Vector3 LastPosition;
    internal bool IsNextToBell;
    internal bool ConditionWasEnabled = false;
    internal VenturePlanner VenturePlanner;
    internal VentureBrowser VentureBrowser;
    internal LogWindow LogWindow;
    internal AutoRetainerApi API;
    internal LoginOverlay LoginOverlay;
    internal MarketCooldownOverlay MarketCooldownOverlay;
    internal SubmarineUnlockPlanUI SubmarineUnlockPlanUI;
    internal SubmarinePointPlanUI SubmarinePointPlanUI;

    internal long Time => C.UseServerTime ? CSFramework.GetServerTime() : DateTimeOffset.Now.ToUnixTimeSeconds();

    internal RetainerListOverlay RetainerListOverlay;
    internal uint LastVentureID = 0;
    internal uint ListUpdateFrame = 0;

    internal bool LogOpcodes = false;
    internal int LastLoadedItems = 0;
    internal NotificationMasterApi NotificationMasterApi;
    internal long[] TimeLaunched;
    internal ContextMenuManager ContextMenuManager;
    public bool ReadOnly = false;

    internal static OfflineCharacterData Data => Utils.GetCurrentCharacterData();

    public AutoRetainer(IDalamudPluginInterface pi, Dalamud.Game.ISigScanner sigScanner)
    {
        // 必須在任何初始化之前、且在建構子同步路徑上：之後所有讀取點都依它的結果決定要不要停用。
        NativeLayout.Initialize(sigScanner.TryScanText);
        //PluginLoader.CheckAndLoad(pi, "https://love.puni.sh/plugins/AutoRetainer/blacklist.txt", delegate
        {
            P = this;
            ECommonsMain.Init(pi, this, Module.DalamudReflector);
            if(NativeLayout.SupplyListAvailable)
                PluginLog.Information($"[AutoRetainer] 遊戲版面推導通過：稀有品繳交清單陣列 +0x{NativeLayout.SupplyListEntriesOffset:X}");
            else
                PluginLog.Warning($"[AutoRetainer] {NativeLayout.SupplyListFailure} 自動籌備稀有品（含稀有品繳交循環）停用，其他功能照常。");
            if(NativeLayout.RetainerItemCommandAvailable)
                PluginLog.Information($"[AutoRetainer] 遊戲版面推導通過：僱員物品指令 +0x{NativeLayout.RetainerItemCommandOffset:X}");
            else if(NativeLayout.RetainerItemCommandFailure != null)
                PluginLog.Warning($"[AutoRetainer] {NativeLayout.RetainerItemCommandFailure} 存入僱員、從僱員取回、委託僱員出售停用，其他功能照常。");
            else
                PluginLog.Information("[AutoRetainer] 僱員物品指令：函式對不上，停用（之後的特徵碼警告會再說一次）");
            // 讓「呼叫了對方沒有的 IPC 方法」不再完全靜默。
            // 訂閱越早越好：事件只在 IPC **呼叫**當下才被查閱，在這裡訂閱就涵蓋往後所有呼叫。
            EzIpcFailureLog.Enable();
#if CUSTOMCS
            PluginLog.Warning($"Using custom FFXIVClientStructs");
            var gameVersion = DalamudReflector.TryGetDalamudStartInfo(out var ver) ? ver.GameVersion.ToString() : "unknown";
            InteropGenerator.Runtime.Resolver.GetInstance.Setup(Svc.SigScanner.SearchBase, gameVersion, new(Svc.PluginInterface.ConfigDirectory.FullName + "/cs.json"));
            FFXIVClientStructs.Interop.Generated.Addresses.Register();
            InteropGenerator.Runtime.Resolver.GetInstance.Resolve();
#endif
            PunishLibMain.Init(pi, Name, new AboutPlugin());
            var cnt = FFXIVInstanceMonitor.GetFFXIVCNT();
            PluginLog.Information($"FFXIV instances: {cnt}");
            if(FFXIVInstanceMonitor.AcquireLock() || cnt <= 1)
            {
                new TickScheduler(Load);
            }
            else
            {
                var shouldCreateWindow = !EzConfig.LoadConfiguration<Config>(EzConfig.DefaultSerializationFactory.DefaultConfigFileName).No2ndInstanceNotify;
                if(shouldCreateWindow)
                {
                    // 這條路不會跑 Load()，警告視窗要的譯文表在這裡先載。
                    Loc.Load(Svc.ClientState.ClientLanguage);
                    new SingletonNotifyWindow();
                }
                else
                {
                    for(var i = 0; i < 100; i++)
                    {
                        PluginLog.Fatal($"AutoRetainer's loading was skipped because it's second instance of the game and you have \"Do not warn about second game instance running from same directory\" option enabled.");
                    }
                }
            }
        }
        //);
    }

    // 一定要經過 EzConfig.Set：EzConfig.Save() 存的是它自己手上的那份參考，只換這裡的欄位會讓之後的存檔寫回舊物件。
    internal void SetConfig(Config c)
    {
        config = EzConfig.Set<Config>(c);
    }

    public void Load()
    {
        Loc.Load(Svc.ClientState.ClientLanguage);
        EzConfig.Migrate<Config>();
        config = EzConfig.Init<Config>();

        //windows
        WindowSystem = new();
        VenturePlanner = new();
        VentureBrowser = new();
        LogWindow = new();
        AutoRetainerWindow = new();
        MarketCooldownOverlay = new();
        new MultiModeOverlay();
        RetainerListOverlay = new();
        LoginOverlay = new LoginOverlay();
        SubmarineUnlockPlanUI = new();
        SubmarinePointPlanUI = new();

        // 🔴 訂閱順序＝每幀的呼叫順序:這一行必須排在下面 TaskManager = new(...) 之前。
        // 守衛的解除點若排在它後面,每幀就變成「先按、後解除」。
        // 解除點掛在最前面就不會被別人的例外連累而漏掉一幀。
        Svc.Framework.Update += DialogGuardsTick;
        // Load 由 TickScheduler 在框架執行緒呼叫；監聽器下一幀才生效，所以趁載入先掛好。
        DialogGuards.WatchKnownAddons();

        // showDebug 跟隨 /autoretainer debug（C.Verbose）。
        // 🔴 切換要即時生效必須同時改 DefaultConfiguration：見 SyncTaskManagerDebugOutput()。
        // TaskTimeoutLog.Attach()：逾時時多印一行「是哪一步逾時」的 Warning，並蓋掉 ECommons 那行完全匿名的。
        // 訊息尾巴再接一段現場快照（TimeoutStateProbe），讓「開得慢」與「等錯東西」在 log 上分得出來。
        TaskManager = TaskTimeoutLog.Attach(new(new(abortOnTimeout: true, timeLimitMS: 20000, showDebug: C.Verbose)), "AutoRetainer", TimeoutStateProbe.Describe);
        Memory = new();
        Svc.PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        Svc.PluginInterface.UiBuilder.OpenMainUi += () =>
        {
            AutoRetainerWindow.IsOpen = true;
        };
        Svc.PluginInterface.UiBuilder.OpenConfigUi += () =>
        {
            S.NeoWindow.IsOpen = true;
        };
        Svc.ClientState.Logout += Logout;
        Svc.ClientState.Logout += BailoutManager.OnLogout;
        Svc.Condition.ConditionChange += ConditionChange;
        EzCmd.Add("/autoretainer", CommandHandler, Loc.T("""
            Open plugin interface
            /ays - alias for /autoretainer
            /autoretainer e|enable → Enable plugin
            /autoretainer d|disable - Disable plugin
            /autoretainer t|toggle - toggle plugin
            /autoretainer m|multi - toggle MultiMode
            /autoretainer relog Character Name@WorldName - relog to the targeted character if configured
            /autoretainer b|browser - open venture browser
            /autoretainer debug - toggle debug menu and verbose output
            /autoretainer shutdown <hours> [minutes] [seconds] - schedule a game shutdown in this amount of time
            /autoretainer itemsell - begin selling items to NPC or retainer if possible
            /autoretainer het - enter nearby own house or apartment if possible
            /autoretainer reset - reset all pending tasks
            /autoretainer deliver - deliver expert delivery items
            """));
        EzCmd.Add("/ays", CommandHandler);
        Svc.Toasts.ErrorToast += Toasts_ErrorToast;
        Svc.Toasts.Toast += Toasts_Toast;
        Svc.Framework.Update += Tick;
        quickSellItems = new();
        StatisticsManager.Init();
        AutoGCHandin.Init();
        IPC.Init();
        PostprocessLockWatch.Init();
        VoyageMain.Init();

        MultiMode.Init();
        MultiModeDtr.Init();
        NotificationMasterApi = new(Svc.PluginInterface);
        // showDebug 同上面的 TaskManager：跟隨 /autoretainer debug。
        ODMTaskManager = TaskTimeoutLog.Attach(new(new(timeLimitMS: 60 * 1000, abortOnTimeout: true, showDebug: C.Verbose)), "AutoRetainer/ODM");
        HomeReturnTaskManager = TaskTimeoutLog.Attach(new(new(timeLimitMS: 20000, abortOnTimeout: true, showDebug: C.Verbose)), "AutoRetainer/HomeReturn");

        Safety.Check();

        API = new();
        ApiTest.Init();
        FPSManager.UnlockChillFrames();
        Utils.ResetEscIgnoreByWindows();
        Svc.PluginInterface.UiBuilder.Draw += FPSLimiter.FPSLimit;
        AutoCutsceneSkipper.Init(MiniTA.ProcessCutsceneSkip);
        EzSharedData.TryGet("AutoRetainer.Started", out TimeLaunched, CreationMode.CreateAndKeep, [DateTimeOffset.Now.ToUnixTimeMilliseconds()]);
        if(!C.NightModePersistent) C.NightMode = false;
        ContextMenuManager = new();
        PluginLog.Information($"AutoRetainer v{P.GetType().Assembly.GetName().Version} is ready.");
        if(!EzSharedData.TryGet<object>("AutoRetainer.WasLoaded", out _))
        {
            if(C.MultiAutoStart || C.AutoLogin != "")
            {
                MultiMode.PerformAutoStart();
            }
            if(C.DisplayOnStart)
            {
                AutoRetainerWindow.IsOpen = true;
            }
        }
        MultiMode.ReadReloadRecord();
        // 🔴 IPCBase 預設 wrapper 是 SafeWrapper.None(例外會往外擲);我方一貫用 AnyException(靜默降級,回預設值),
        // 不然「Lifestream 沒裝」會從「回 false」變成「擲例外」。
        // ⚠️ ECommonsIPC.X 是 lazy 屬性(field ??= new()),wrapper 在**第一次存取當下**就烘死了,
        // 所以這行必須早於任何 ECommonsIPC.* 的第一次存取;下面立刻取一次 Lifestream 強制建構。
        IPCBase.DefaultWrapper = SafeWrapper.AnyException;
        _ = ECommonsIPC.Lifestream;

        SingletonServiceManager.Initialize(typeof(AutoRetainerServiceManager));

    }

    private void Toasts_Toast(ref SeString message, ref ToastOptions options, ref bool isHandled)
    {
        if(Svc.Condition[ConditionFlag.OccupiedSummoningBell] && ProperOnLogin.PlayerPresent)
        {
            var text = message.GetText().Cleanup();
            //4330	57	33	0	False	リテイナーベンチャー「<Value>IntegerParameter(2)</Value> <Sheet(Item,IntegerParameter(1),0)/>」を依頼しました。
            //4330	57	33	0	False	Du hast deinen Gehilfen mit der Beschaffung von <SheetDe(Item,1,IntegerParameter(1),IntegerParameter(3),3,1)/> ( <Value>IntegerParameter(2)</Value>) beauftragt.
            //4330	57	33	0	False	Vous avez confié la tâche “<SheetFr(Item,12,IntegerParameter(1),2,1)/> ( <Value>IntegerParameter(2)</Value>)” à votre servant.
            // 台服:向僱員下達了「<Value>IntegerParameter(2)</Value>級 <Sheet(Item,IntegerParameter(1),0)/>」的探險委託。
            // 前綴讀遊戲自己的 LogMessage 表(第一個巨集之前的固定文字),客戶端跑哪個語言就拿到哪個語言。
            // 🔴 讀不到時 Lang.LogMessageOpening 回的是字面備援而不是空字串 —— 空前綴會讓每一則 toast 都命中。
            if(text.StartsWithAny(Lang.LogMessageOpening(4330, "向僱員下達了").Cleanup())
                && Utils.TryGetCurrentRetainer(out var ret)
                && C.OfflineData.TryGetFirst(x => x.CID == Svc.PlayerState.ContentId, out var offlineData)
                && offlineData.RetainerData.TryGetFirst(x => x.Name == ret, out var offlineRetainerData))
            {
                offlineRetainerData.VentureBeginsAt = P.Time;
                DebugLog($"Recorded venture start time = {offlineRetainerData.VentureBeginsAt}");
            }
            //4578	57	33	0	False	Gil earned from market sales has been entrusted to your retainer.<If(Equal(IntegerParameter(1),1))>
            //The amount earned exceeded your retainer's gil limit. Excess gil has been discarded.<Else/></If>
            var gilEntrusted = Svc.Data.GetExcelSheet<LogMessage>().GetRowOrDefault(4578)?.Text.GetText(true).Cleanup() ?? "市場中出售物品的貨款已經匯入僱員的帳戶。";
            if(gilEntrusted.Length > 0 && text.StartsWith(gilEntrusted))
            {
                TaskWithdrawGil.forceCheck = true;
                DebugLog($"Forcing to check for gil");
            }
        }
    }

    /// <summary>
    /// 讓常駐 TaskManager 的除錯輸出跟上 <see cref="Config.Verbose"/>
    /// （<c>/autoretainer debug</c>）當下的值。
    /// </summary>
    /// <remarks>
    /// 🔴 <b>改 <see cref="Config.Verbose"/> 的地方都要呼叫這支</b>，否則切換只會在下次載入才生效。
    /// 🔴 只能寫 true/false，<b>不可以寫 null</b> —— Tick 開頭的 <c>AssertNotNull()</c> 會擲例外。
    /// </remarks>
    internal void SyncTaskManagerDebugOutput()
    {
        var verbose = C.Verbose;
        // 每個都可能還沒建好（Load() 途中被呼叫、或第二實例根本沒跑 Load）。
        if(TaskManager != null) TaskManager.DefaultConfiguration.ShowDebug = verbose;
        if(ODMTaskManager != null) ODMTaskManager.DefaultConfiguration.ShowDebug = verbose;
        if(HomeReturnTaskManager != null) HomeReturnTaskManager.DefaultConfiguration.ShowDebug = verbose;
    }

    private void CommandHandler(string command, string arguments)
    {
        if(arguments.EqualsIgnoreCase("debug"))
        {
            config.Verbose = !config.Verbose;
            SyncTaskManagerDebugOutput();
            DuoLog.Information($"Debug mode {(config.Verbose ? "enabled" : "disabled")}");
            S.NeoWindow.Reload();
        }
        else if(arguments.EqualsIgnoreCaseAny("e", "enable"))
        {
            SchedulerMain.EnablePlugin(PluginEnableReason.Auto);
        }
        else if(arguments.EqualsIgnoreCaseAny("d", "disable"))
        {
            SchedulerMain.DisablePlugin();
        }
        else if(arguments.EqualsIgnoreCaseAny("t", "toggle"))
        {
            Svc.Commands.ProcessCommand(SchedulerMain.PluginEnabled ? "/ays d" : "/ays e");
        }
        else if(arguments.EqualsIgnoreCaseAny("m", "multi"))
        {
            MultiMode.SetEnabled(!MultiMode.Enabled, "指令 /ays multi", MultiModeChangeCause.User);
            MultiMode.OnMultiModeEnabled();
        }
        else if(arguments.StartsWithAny(StringComparison.OrdinalIgnoreCase, "m ", "multi "))
        {
            var arg2 = arguments.Split(" ")[1];
            if(arg2.EqualsIgnoreCaseAny("d", "disable"))
            {
                if(MultiMode.Enabled) MultiMode.SetEnabled(false, "指令 /ays multi disable", MultiModeChangeCause.User);
            }
            else if(arg2.EqualsIgnoreCaseAny("e", "enable"))
            {
                if(!MultiMode.Enabled)
                {
                    MultiMode.SetEnabled(true, "指令 /ays multi enable", MultiModeChangeCause.User);
                    MultiMode.OnMultiModeEnabled();
                }
            }
        }
        else if(arguments.EqualsIgnoreCaseAny("n", "night"))
        {
            C.NightMode = !C.NightMode;
            DuoLog.Information($"Night mode {(C.NightMode ? "enabled" : "disabled")}");
            if(C.NightMode)
            {
                if(!MultiMode.Enabled)
                {
                    MultiMode.SetEnabled(true, "指令 /ays night", MultiModeChangeCause.User);
                    MultiMode.OnMultiModeEnabled();
                }
            }
        }
        else if(arguments.StartsWithAny(StringComparison.OrdinalIgnoreCase, "n ", "night "))
        {
            var arg2 = arguments.Split(" ")[1];
            if(arg2.EqualsIgnoreCaseAny("d", "disable"))
            {
                C.NightMode = false;
            }
            else if(arg2.EqualsIgnoreCaseAny("e", "enable"))
            {
                C.NightMode = true;
                if(!MultiMode.Enabled)
                {
                    MultiMode.SetEnabled(true, "指令 /ays night enable", MultiModeChangeCause.User);
                    MultiMode.OnMultiModeEnabled();
                }
            }
            else if(arg2.EqualsIgnoreCaseAny("s", "set"))
            {
                C.NightMode = true;
            }
            DuoLog.Information($"Night mode {(C.NightMode ? "enabled" : "disabled")}");
        }
        else if(arguments.EqualsIgnoreCaseAny("s", "settings"))
        {
            S.NeoWindow.IsOpen = true;
        }
        else if(arguments.EqualsIgnoreCaseAny("b", "browser"))
        {
            VentureBrowser.IsOpen = !VentureBrowser.IsOpen;
        }
        else if(arguments.EqualsIgnoreCaseAny("l", "log"))
        {
            LogWindow.IsOpen = !LogWindow.IsOpen;
        }
        else if(arguments.StartsWith("relog "))
        {
            var target = C.OfflineData.Where(x => $"{x.Name}@{x.World}" == arguments[6..]).FirstOrDefault();
            if(target != null)
            {
                MultiMode.Relog(target, out _, RelogReason.Command);
            }
            else
            {
                Notify.Error($"Could not find target character");
            }
        }
        else if(arguments.EqualsIgnoreCase("het"))
        {
            TaskNeoHET.ResetEntranceTimeouts();
            TaskNeoHET.Enqueue(() => DuoLog.Error("Failed to find suitable house"));
        }
        else if(arguments.EqualsIgnoreCase("wet"))
        {
            TaskNeoHET.ResetEntranceTimeouts();
            if(TaskNeoHET.GetWorkshopEntrance() != null)
            {
                TaskNeoHET.TryEnterWorkshop(() => DuoLog.Error("Failed to enter workshop"));
            }
            else
            {
                TaskNeoHET.Enqueue(() => DuoLog.Error("Failed to find suitable house"), true);
            }
        }
        else if(arguments.EqualsIgnoreCaseAny("itemsell"))
        {
            if(!IsOccupied() && !P.TaskManager.IsBusy)
            {
                if(NpcSaleManager.GetValidNPC() != null && Data.GetIMSettings().IMEnableNpcSell)
                {
                    NpcSaleManager.EnqueueIfItemsPresent(true);
                }
                else if(Data.GetIMSettings().IMEnableAutoVendor && Utils.GetReachableRetainerBell(true) != null && Player.IsInHomeWorld)
                {
                    P.SkipNextEnable = true;
                    TaskInteractWithNearestBell.Enqueue(true);
                    P.TaskManager.Enqueue(() => TryGetAddonMaster<AddonMaster.RetainerList>(out var m) && m.IsAddonReady, "CommandItemSell.WaitRetainerList");
                    P.TaskManager.Enqueue(() =>
                    {
                        P.TaskManager.BeginStack();
                        Safe(Utils.EnqueueVendorItemsByRetainer);
                        P.TaskManager.InsertStack();
                    }, "CommandItemSell.EnqueueVendorItemsByRetainer");
                    P.TaskManager.Enqueue(RetainerListHandlers.CloseRetainerList);
                }
            }
            else
            {
                DuoLog.Error($"No valid housing NPC or retainer bell were found, or AutoRetainer is busy, or sale function is disabled");
            }
        }
        else if(arguments.StartsWith("shutdown"))
        {
            var str = arguments.Split((char[])[' ', ',', ':', '-', '/', '.'], StringSplitOptions.RemoveEmptyEntries);
            if(str.Length <= 1)
            {
                Shutdown.ShutdownAt = 0;
                Shutdown.ForceShutdownAt = 0;
                Svc.Chat.Print("Shutdown timer cleared");
            }
            else
            {
                try
                {
                    var time = new TimeSpan();
                    time = time.Add(TimeSpan.FromHours(int.Parse(str[1])));
                    if(str.Length > 2) time = time.Add(TimeSpan.FromMinutes(int.Parse(str[2])));
                    if(str.Length > 3) time = time.Add(TimeSpan.FromSeconds(int.Parse(str[3])));
                    if(time.TotalSeconds < 10)
                    {
                        DuoLog.Error("Timer can't be less than 10 seconds");
                    }
                    else
                    {
                        Svc.Chat.Print($"Shutting down in {time}");
                        Shutdown.ShutdownAt = Environment.TickCount64 + (long)time.TotalMilliseconds;
                        Shutdown.ForceShutdownAt = Environment.TickCount64 + (long)time.TotalMilliseconds + 10 * 60 * 1000;
                    }
                }
                catch(Exception e)
                {
                    DuoLog.Error($"{e.Message}");
                    PluginLog.Error($"{e.StackTrace}");
                }
            }
        }
        else if(arguments.StartsWith("modifySoftVendorList"))
        {
            var s = C.DefaultIMSettings;
            if(s != null && int.TryParse(arguments.Split(" ")[1], out var num))
            {
                if(num > 0)
                {
                    var id = (uint)num;
                    if(!s.IMAutoVendorSoft.Contains(id))
                    {
                        s.IMAutoVendorSoft.Add(id);
                        PluginLog.Warning($"External addition to soft vendor list: {ExcelItemHelper.GetName(id)}");
                    }
                }
                else if(num < 0)
                {
                    var id = (uint)-num;
                    if(s.IMAutoVendorSoft.Contains(id))
                    {
                        s.IMAutoVendorSoft.Remove(id);
                        PluginLog.Warning($"External removal from soft vendor list: {ExcelItemHelper.GetName(id)}");
                    }
                }
            }
        }
        else if(arguments.EqualsIgnoreCase("reset"))
        {
            P.TaskManager.Abort();
            SchedulerMain.CharacterPostProcessLocked = false;
            Notify.Success("Reset completed");
        }
        else if(arguments.EqualsIgnoreCase("deliver"))
        {
            TaskDeliverItems.Enqueue();
        }
        else if(arguments.StartsWith("set"))
        {
            try
            {
                var field = arguments.Split(" ")[1];
                var value = arguments.Split(" ")[2];
                DuoLog.Information($"Attempting to set {field}={value}");
                if(C.GetFoP(field).GetType() == typeof(bool))
                {
                    C.SetFoP(field, bool.Parse(value));
                    DuoLog.Information($"Set bool {field}={value}");
                }
                else if(C.GetFoP(field).GetType() == typeof(int))
                {
                    C.SetFoP(field, int.Parse(value));
                    DuoLog.Information($"Set int {field}={value}");
                }
                else if(C.GetFoP(field).GetType() == typeof(uint))
                {
                    C.SetFoP(field, uint.Parse(value));
                    DuoLog.Information($"Set uint {field}={value}");
                }
                else if(C.GetFoP(field).GetType() == typeof(float))
                {
                    C.SetFoP(field, float.Parse(value));
                    DuoLog.Information($"Set float {field}={value}");
                }
                else if(C.GetFoP(field).GetType() == typeof(double))
                {
                    C.SetFoP(field, double.Parse(value));
                    DuoLog.Information($"Set double {field}={value}");
                }
                else if(C.GetFoP(field).GetType() == typeof(nint))
                {
                    C.SetFoP(field, nint.Parse(value));
                    DuoLog.Information($"Set nint {field}={value}");
                }
                else if(C.GetFoP(field).GetType() == typeof(long))
                {
                    C.SetFoP(field, long.Parse(value));
                    DuoLog.Information($"Set long {field}={value}");
                }
                else if(C.GetFoP(field).GetType() == typeof(ulong))
                {
                    C.SetFoP(field, ulong.Parse(value));
                    DuoLog.Information($"Set ulong {field}={value}");
                }
                else if(C.GetFoP(field).GetType() == typeof(string))
                {
                    C.SetFoP(field, value);
                    DuoLog.Information($"Set string {field}={value}");
                }
                else if(C.GetFoP(field).GetType().IsEnum)
                {
                    C.SetFoP(field, int.Parse(value));
                    DuoLog.Information($"Set enum {field}={value}");
                }
            }
            catch(Exception e)
            {
                e.LogDuo();
            }
        }
        else
        {
            AutoRetainerWindow.IsOpen = !AutoRetainerWindow.IsOpen;
        }
    }

    /// <summary>
    /// 每幀要搶在主佇列之前做的事:解除那些「窗已經不在了」的按下記號(<see cref="DialogGuards.Tick"/>),
    /// 以及登入到別的角色時停下稀有品繳交循環(<see cref="GCExpertDeliveryLoop.StopIfWrongCharacter"/>)。
    /// </summary>
    /// <remarks>
    /// 🔴 刻意獨立成一個處理器、而且在 <see cref="Load"/> 的<b>最前面</b>訂閱(排在
    /// <c>TaskManager = new(...)</c> 之前),理由寫在訂閱處:<see cref="Tick"/> 自己排在 NeoTaskManager 的 Tick 後面,
    /// 解除點放進 <see cref="Tick"/> 等於「先按、後解除」。
    /// </remarks>
    private void DialogGuardsTick(object _)
    {
        DialogGuards.Tick();
        GCExpertDeliveryLoop.StopIfWrongCharacter();
    }

    private readonly TradeDeclineGate TradeGate = new();

    private void Tick(object _)
    {
        // DialogGuards.Tick() 刻意不在這裡:它在 Load() 最前面獨立訂閱(DialogGuardsTick),所以下面每一個模組 Tick
        //    看到的都已經是「這一幀掃過、該解除的都解除了」的守衛狀態。
        MultiModeDtr.Tick();
        MultiMode.TickRestoreAfterReload();
        MultiMode.TickDeferredAutoStart();
        // 🔴 必須在下面兩個消費端(SchedulerMain.Tick 與僱員感知自動開鈴)之前、而且**無條件**跑,
        //    這樣兩邊看到的是同一幀的同一個答案,而且「開始讓路／恢復」兩個邊緣都各印得到一行。
        SchedulerMain.UpdateRetainerAutomationDeferral();
        // 在 SchedulerMain.Tick 之前：同一幀排入的僱員就看得到剛鎖定的暫時只領取。
        TempCollectSession.Tick();
        // 必須在 MiniTA.Tick 之前：同一幀它就要看到收尾開始了。
        SuppressionChainAbort.Tick();
        if(!IPC.Suppressed)
        {
            if(SchedulerMain.PluginEnabled && Svc.Objects.LocalPlayer != null)
            {
                SchedulerMain.Tick();
                if(!C.SelectedRetainers.ContainsKey(Svc.PlayerState.ContentId))
                {
                    C.SelectedRetainers[Svc.PlayerState.ContentId] = [];
                }
            }
        }
        MiniTA.Tick();
        OfflineDataManager.Tick();
        EntrustCapacityForecast.SafeTick();
        AutoGCHandin.Tick();
        ArmoryStow.Tick();
        // ⚠️ 必須在 AutoGCHandin.Tick() 之後:循環會等 AutoGCHandin.Operation 落回 false 來判斷
        // 「這一輪繳完了」,先跑的話看到的是上一幀的舊值。
        GCExpertDeliveryLoop.Tick();
        MultiMode.Tick();
        // 必須緊接在 MultiMode.Tick() 之後：它讀的是 MultiMode.Tick 這一幀留下的「沒事做」記號。
        MultiModeRoundTrip.Tick();
        NotificationHandler.Tick();
        // 「返航/探險時間到」的邊緣偵測。刻意跟 NotificationHandler 放在一起、而且無條件跑：
        // 它看的是 C.OfflineData 裡的絕對時間戳，所以不限當前角色，也不需要排程器啟用。
        TataruPraiseWatcher.Tick();
        NewYesAlreadyManager.Tick();
        AutoBuyFuelManager.Tick();
        Artisan.ArtisanTick();
        FPSManager.Tick();
        PriorityManager.Tick();
        TextAdvanceManager.Tick();
        Shutdown.Tick();
        BailoutManager.Tick();
        // Both of these recover from an aborted task queue, so they must be driven from the framework
        // update rather than from the queue they are watching.
        AutomoveManager.Tick();
        WorkshopBellApproach.Tick();
        PostprocessHomeReturn.Tick();
        PostprocessLockWatch.Tick();
        RetainerBulkOperation.Tick();
        // 僱員開著時每幀都會進來：只要探險 ID，不建整份僱員清單。查到的那一筆名字就等於 name。
        if(Svc.Condition[ConditionFlag.OccupiedSummoningBell] && Utils.TryGetCurrentRetainer(out var name) && GameRetainerManager.TryGetVentureIdByName(name, out var ventureId))
        {
            if(ventureId != 0 && ventureId != LastVentureID)
            {
                LastVentureID = ventureId;
                PluginLog.Debug($"Retainer {name} current venture={LastVentureID}");
            }
        }
        else
        {
            if(LastVentureID != 0)
            {
                LastVentureID = 0;
                PluginLog.Debug($"Last venture ID reset");
            }
        }
        if(SchedulerMain.PluginEnabled || MultiMode.Enabled || TaskManager.IsBusy)
        {
            if(Svc.ClientState.TerritoryType == Prisons.Mordion_Gaol)
            {
                Process.GetCurrentProcess().Kill();
            }
            if(Svc.Condition[ConditionFlag.OccupiedSummoningBell])
            {
                if(!ConditionWasEnabled)
                {
                    ConditionWasEnabled = true;
                    DebugLog($"ConditionWasEnabled = true");
                }
            }
        }
        IsNextToBell = false;
        if(C.RetainerSense && Svc.Objects.LocalPlayer != null && Svc.Objects.LocalPlayer.HomeWorld.RowId == Svc.Objects.LocalPlayer.CurrentWorld.RowId)
        {
            // ⚠️ !SchedulerMain.RetainerAutomationDeferred:稀有品繳交循環在跑的時候不要自己去點鈴。
            //    這條路徑不看 SchedulerMain.PluginEnabled,所以光是擋住 SchedulerMain.Tick() 擋不到它 ——
            //    它會把 TaskInteractWithNearestBell 直接排進循環正在用的那條共用佇列。
            if(!IPC.Suppressed && !IsOccupied() && !C.OldRetainerSense && !TaskManager.IsBusy && !Utils.MultiModeOrArtisan && !Svc.Condition[ConditionFlag.InCombat] && !Svc.Condition[ConditionFlag.BoundByDuty] && !SchedulerMain.RetainerAutomationDeferred && SchedulerMain.RetainerPassAvailable && Utils.IsAnyRetainersCompletedVenture())
            {
                var bell = Utils.GetReachableRetainerBell(true);
                if(bell == null || LastPosition != Svc.Objects.LocalPlayer.Position)
                {
                    LastPosition = Svc.Objects.LocalPlayer.Position;
                    LastMovementAt = Environment.TickCount64;
                }
                if(bell != null)
                {
                    IsNextToBell = true;
                }
                if(Environment.TickCount64 - LastMovementAt > C.RetainerSenseThreshold)
                {
                    if(bell != null)
                    {
                        IsNextToBell = true;
                        if(EzThrottler.Throttle("RetainerSense", 30000))
                        {
                            TaskInteractWithNearestBell.Enqueue();
                            TaskManager.Enqueue(() => { SchedulerMain.EnablePlugin(PluginEnableReason.Auto); return true; });
                        }
                    }
                }
            }
        }
        // 先看有沒有交易視窗（幾乎永遠沒有）再問忙不忙：問 Lifestream 忙不忙要走一次 IPC。
        // Lifestream 忙碌期間 Trade 歸它拒絕（它也按、守衛互不相通），所以這裡只看自己的忙碌，不用 Utils.IsBusy。
        if(TryGetAddonByName<AtkUnitBase>("Trade", out var trade))
        {
            var verdict = TradeGate.Evaluate((nint)trade, IsAddonReady(trade), P.TaskManager.IsBusy || AutoGCHandin.Operation, Utils.LifestreamIsBusy, out var firstYield);
            if(verdict == TradeDeclineGate.Verdict.YieldToLifestream)
            {
                if(firstYield) PluginLog.Information("[Trade] Lifestream 忙碌中，交易交給 Lifestream 拒絕");
            }
            // 🔴 同一扇 Trade 只拒絕一次(窗消失後下一扇才會再被拒絕):拒絕之後 Trade「正在關閉中」的那幾幀
            //    GetAddonByName 仍拿得到實例,再送就是攔不到的原生 AccessViolation。
            else if(verdict == TradeDeclineGate.Verdict.Decline && DialogGuards.TryPressOnce("Trade", (nint)trade, "DeclineTrade"))
            {
                PluginLog.Information($"[Trade] 忙碌中，拒絕交易請求（taskManagerBusy={P.TaskManager.IsBusy} gcHandinOperation={AutoGCHandin.Operation}）");
                Callback.Fire(trade, true, -1);
            }
        }
        else
        {
            TradeGate.Reset();
        }
        // IPC 端點 AutoRetainer.IsBusy 讀的每幀快照(見 Modules/IPC.cs 的 UpdateIsBusySnapshot)。
        // 放在 Tick 的最後、而且無條件跑:上面每一個模組這一幀的變動都已經發生完。
        // 這支只讀三個布林,不碰原生記憶體,所以不另外包 try。
        IPC.UpdateIsBusySnapshot();
    }

    private void Toasts_ErrorToast(ref Dalamud.Game.Text.SeStringHandling.SeString message, ref bool isHandled)
    {
        if(!Svc.ClientState.IsLoggedIn)
        {
            //5800	60	8	0	False	Unable to execute command. Character is currently visiting the <Highlight>StringParameter(1)</Highlight> data center.
            //5800	60	8	0	False	他のデータセンター<Highlight>StringParameter(1)</Highlight>へ遊びに行っているため操作できません。
            //5800	60	8	0	False	Der Vorgang kann nicht ausgeführt werden, da der Charakter gerade das Datenzentrum <Highlight>StringParameter(1)</Highlight> bereist.
            //5800	60	8	0	False	Impossible d'exécuter cette commande. Le personnage se trouve dans un autre centre de traitement de données (<Highlight>StringParameter(1)</Highlight>).
            //5800	60	8	0	False	由於正前往<Highlight>StringParameter(1)</Highlight>遊玩，無法操作。（台服）
            if(Lang.IsUnableToVisitWorld(message.ToString()))
            {

                MultiMode.SetEnabled(false, "未登入時的錯誤訊息：角色正在其他資料中心遊玩、無法操作", MultiModeChangeCause.AutoRetainer);
            }
        }
    }

    public void Dispose()
    {
        //if (PluginLoader.IsLoaded)
        {
            // 排在最前面：後面任何一步都不該影響「卸載當下多角色模式開著沒」的紀錄。
            Safe(MultiMode.WriteReloadRecord);
            StopOwnWorkOnUnload();
            Safe(() => FFXIVInstanceMonitor.ReleaseLock());
            Safe(() => quickSellItems.Disable());
            Safe(() => quickSellItems.Dispose());
            Safe(() => Svc.PluginInterface.UiBuilder.Draw -= FPSLimiter.FPSLimit);
            Safe(() => Svc.PluginInterface.UiBuilder.Draw -= WindowSystem.Draw);
            Safe(() => Svc.ClientState.Logout -= Logout);
            Safe(() => Svc.ClientState.Logout -= BailoutManager.OnLogout);
            Safe(() => Svc.Condition.ConditionChange -= ConditionChange);
            Safe(() => Svc.Framework.Update -= Tick);
            Safe(() => Svc.Framework.Update -= DialogGuardsTick);
            Safe(() => DialogGuards.ForceTeardown());
            Safe(() => Svc.Toasts.ErrorToast -= Toasts_ErrorToast);
            Safe(() => Svc.Toasts.Toast -= Toasts_Toast);
            Safe(() => NewYesAlreadyManager.Unlock());
            Safe(() => TextAdvanceManager.UnlockTA());
            Safe(() => StatisticsManager.Shutdown());
            Safe(() => Memory.Dispose());
            Safe(() => IPC.Shutdown());
            Safe(() => API.Dispose());
            Safe(() => FPSManager.ForceRestore());
            Safe(() => PriorityManager.RestorePriority());
            Safe(() => VoyageMain.Shutdown());
            Safe(() => MultiModeDtr.Dispose());
            Safe(() => ContextMenuManager.Dispose());
            Safe(() => EzIpcFailureLog.Disable());
            Safe(() => Services.Lifestream.LifestreamHousePath.Dispose());
            Safe(() => PostprocessLockWatch.Dispose());
            Safe(OfflineDataManager.FlushDeferredSaveNow);
            PunishLibMain.Dispose();
            ECommonsMain.Dispose();
        }
        //PluginLoader.Dispose();
    }

    /// <summary>
    /// 卸載時收掉自己開的、會在退訂 Tick 之後失控的東西：稀有品繳交循環、我們開的 /automove（玩家自己開的不碰）。
    /// 只在框架執行緒且非 Dalamud 卸載期動手：卸載期 Dispose 可能就地跑在別的執行緒，那時不送聊天指令、不叫別的插件。
    /// </summary>
    private static void StopOwnWorkOnUnload()
    {
        if(Svc.Framework.IsFrameworkUnloading || !Svc.Framework.IsInFrameworkUpdateThread) return;
        Safe(() => GCExpertDeliveryLoop.Stop(Loc.T("Stopped: AutoRetainer was unloaded.")));
        Safe(() => PostprocessHomeReturn.Cancel("plugin unload"));
        Safe(() => AutomoveManager.StopIfOurs("plugin unload"));
    }

    /// <remarks>
    /// 🔴 <c>API.GetOfflineCharacterData</c> 會回 <c>null</c>（查無此 CID，或 IpcFrameworkGate 逾時），所以判空後跳過、不做事。
    /// ⚠️ <c>GetAdditionalRetainerData</c> 逾時同樣回 <c>null</c>，而且那條路<b>特別危險</b>：
    /// 拿一份全預設值物件照既有契約寫回去會把僱員真正的設定蓋掉，
    /// 所以也是判空後跳過。
    /// </remarks>
    private void AddVenture(string name, uint ventureId)
    {
        if(!API.Ready) return;
        var ocd = API.GetOfflineCharacterData(Player.CID);
        if(ocd == null)
        {
            LogMissingOfflineCharacterData(nameof(AddVenture));
            return;
        }
        if(ocd.RetainerData.TryGetFirst(x => x.Name == name, out var rdata))
        {
            var adata = API.GetAdditionalRetainerData(Player.CID, rdata.Name);
            if(adata == null)
            {
                // 提供端（Modules/IPC.cs 的 GetARD）逾時時回 null，而且明講「不要寫回」——
                // 拿一份預設值寫回去會把這名僱員真正的設定蓋掉。
                LogMissingOfflineCharacterData(nameof(AddVenture));
                return;
            }
            if(adata.VenturePlan.List.TryGetFirst(x => x.ID == ventureId, out var v))
            {
                v.Num += 1;
            }
            else
            {
                adata.VenturePlan.List.Add(new(ventureId, 1));
            }
            API.WriteAdditionalRetainerData(Player.CID, rdata.Name, adata);
        }
    }

    /// <remarks>同 <see cref="AddVenture"/>：查無離線資料時列舉出空序列，而不是擲 NullReferenceException。</remarks>
    private IEnumerable<string> ListRetainers()
    {
        if(!API.Ready) yield break;
        var ocd = API.GetOfflineCharacterData(Player.CID);
        if(ocd == null)
        {
            LogMissingOfflineCharacterData(nameof(ListRetainers));
            yield break;
        }
        foreach(var x in ocd.RetainerData)
        {
            yield return x.Name;
        }
    }

    /// <remarks>
    /// 自帶節流，<b>刻意不用</b> <c>ECommons.Throttlers.EzThrottler</c>：那是整個外掛共用的
    /// 靜態 <c>Dictionary</c> 而且零同步，從非 framework 執行緒進來會弄壞字典本身。
    /// 這裡只用一個 <c>long</c> ＋ <c>Interlocked.CompareExchange</c>，多執行緒同時進來也只有一條印得出來。
    /// 寫 Information：要使用者回報的診斷。
    /// </remarks>
    private static long LastMissingOfflineCharacterDataLogTick;

    private static void LogMissingOfflineCharacterData(string caller)
    {
        var now = Environment.TickCount64;
        var last = System.Threading.Volatile.Read(ref LastMissingOfflineCharacterDataLogTick);
        if(last != 0 && now - last < 60000) return;
        if(System.Threading.Interlocked.CompareExchange(ref LastMissingOfflineCharacterDataLogTick, now, last) != last) return;
        PluginLog.Information($"[AutoRetainer] {caller}：查無目前角色的離線資料（AutoRetainer 還沒替這個角色建立資料，或資料查詢逾時），已跳過這次操作。");
    }

    internal HashSet<string> GetSelectedRetainers(ulong cid)
    {
        if(!config.SelectedRetainers.ContainsKey(cid))
        {
            config.SelectedRetainers.Add(cid, []);
        }
        return config.SelectedRetainers[cid];
    }

    internal static string LastLogMsg = string.Empty;
    internal static void DebugLog(string message)
    {
        //if (LastLogMsg != message)
        {
            PluginLog.Debug(message);
        }
    }

    public bool SkipNextEnable = false;

    private void ConditionChange(ConditionFlag flag, bool value)
    {
        if(flag == ConditionFlag.LoggingOut && value)
        {
            if(Player.Available)
            {
                PluginLog.Verbose($"Writing logout offline data...");
                OfflineDataManager.WriteOfflineData(true, true, deferSave: true);
            }
        }
        if(flag == ConditionFlag.OccupiedSummoningBell)
        {
            TempCollectSession.OnBellOccupiedChanged(value);
            SchedulerMain.EntrustBellSession++;
            // 開鈴只延後存檔；關鈴寫的是剛派出的探險結果，照舊立刻存。
            OfflineDataManager.WriteOfflineData(true, true, deferSave: value);
            if(!value)
            {
                ConditionWasEnabled = false;
                DebugLog("ConditionWasEnabled = false;");
            }
            // 外部整輪取回自己開的鈴：這一次開鈴不套用開鈴行為、不啟用排程器（只吃開鈴那一次）。
            if(!SkipNextEnable && !(value && RetainerBellRound.ConsumeOpenBellSuppression()))
            {
                if(Svc.Targets.Target.IsRetainerBell())
                {
                    if(value)
                    {
                        if(Utils.MultiModeOrArtisan)
                        {
                            WasEnabled = false;
                            if(IsInteractionAutomatic)
                            {
                                IsInteractionAutomatic = false;
                                SchedulerMain.EnablePlugin(MultiMode.Enabled ? PluginEnableReason.MultiMode : PluginEnableReason.Artisan);
                            }
                        }
                        else
                        {
                            var bellBehavior = Utils.IsAnyRetainersCompletedVenture() ? C.OpenBellBehaviorWithVentures : C.OpenBellBehaviorNoVentures;
                            // CSFramework.Instance() 是 isPointer:true 的靜態位址，會合法回 null。
                            // 讀不到就當作「視窗非作用中」＝不取消開鈴動作，維持原本的行為
                            // （抑制鍵是額外的覆寫，拿不到狀態時不要擅自覆寫）。
                            var framework = CSFramework.Instance();
                            if(bellBehavior != OpenBellBehavior.Pause_AutoRetainer && IsKeyPressed(C.Suppress) && framework != null && !framework->WindowInactive)
                            {
                                bellBehavior = OpenBellBehavior.Do_nothing;
                                Notify.Info($"Open bell action cancelled");
                            }
                            if(SchedulerMain.PluginEnabled && bellBehavior == OpenBellBehavior.Pause_AutoRetainer)
                            {
                                WasEnabled = true;
                                SchedulerMain.DisablePlugin();
                            }
                            if(IsInteractionAutomatic)
                            {
                                IsInteractionAutomatic = false;
                                SchedulerMain.EnablePlugin(PluginEnableReason.Auto);
                            }
                            else
                            {
                                if(bellBehavior == OpenBellBehavior.Enable_AutoRetainer)
                                {
                                    SchedulerMain.EnablePlugin(PluginEnableReason.Access);
                                }
                                else if(bellBehavior == OpenBellBehavior.Disable_AutoRetainer)
                                {
                                    SchedulerMain.DisablePlugin();
                                }
                            }
                        }
                    }
                }
                else
                {
                    if(Svc.Targets.Target.IsRetainerBell() || Svc.Targets.PreviousTarget.IsRetainerBell())
                    {
                        if(WasEnabled)
                        {
                            DebugLog($"Enabling plugin because WasEnabled is true");
                            SchedulerMain.EnablePlugin(PluginEnableReason.Auto);
                            WasEnabled = false;
                        }
                        else if(!IsCloseActionAutomatic && C.AutoDisable && !Utils.MultiModeOrArtisan)
                        {
                            DebugLog($"Disabling plugin because AutoDisable is on");
                            SchedulerMain.DisablePlugin();
                        }
                    }
                }
            }
            SkipNextEnable = false;
            IsCloseActionAutomatic = false;
        }
        if(flag == ConditionFlag.Gathering)
        {
            VentureBrowser.Reset();
            OfflineDataManager.WriteOfflineData(true, true);
        }
    }

    private void Logout(int _, int __)
    {
        SchedulerMain.DisablePlugin();

        // 這個佇列裝的是「僱員名字」，而僱員名字只在該角色底下唯一。多角模式換角是走登出的，
        // 沒清乾淨的殘留項目會在下一個角色被按名字比對到（同名僱員在不同角色底下是可能的）。
        SchedulerMain.ClearPendingEntrustVendorPass("logout");
        TaskNeoHET.ResetEntranceTimeouts();
        LowGearArmoryStow.OnLogout();

        if(!P.TaskManager.IsBusy)
        {
            MultiMode.LastLogin = 0;
        }

    }
}
