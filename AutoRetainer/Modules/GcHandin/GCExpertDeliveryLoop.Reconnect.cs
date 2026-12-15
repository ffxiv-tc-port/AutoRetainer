using AutoRetainer.Internal.InventoryManagement;
using AutoRetainerAPI.Configuration;
using ECommons.GameHelpers;
using ECommons.IPC;

namespace AutoRetainer.Modules.GcHandin;

/// <summary>
/// 連線中斷後的接續：登回沒做完的那個角色，從頭重跑那個角色。
/// 契約：只接續還在 <see cref="Running"/> 的執行，狀態只在記憶體；等待期間沿用 <see cref="Phase.RelogWait"/> 與換角重送，
/// 而且絕不登出任何角色。判準在 <see cref="ReconnectTracker"/>。
/// </summary>
internal static unsafe partial class GCExpertDeliveryLoop
{
    /// <summary>這一趟正在處理的角色；換角階段＝要換過去的那個。0＝整批已經做完。</summary>
    private static ulong ExpectedCID => !MultiCharacterRun ? SingleCID : BatchIndex < BatchCIDs.Count ? BatchCIDs[BatchIndex] : 0;

    /// <summary>登入的不是正在處理的角色就停下，並清掉已排的步驟。與自動接續的選項無關。
    /// 契約：每幀要在主佇列推進之前呼叫，否則停下之前可能已經在錯的角色上多跑一步。</summary>
    internal static void StopIfWrongCharacter()
    {
        if(!Running) return;
        var currentCID = Player.CID;
        var expectedCID = ExpectedCID;
        if(!ReconnectTracker.IsWrongCharacter(CurrentPhase is Phase.Relog or Phase.RelogWait, Svc.ClientState.IsLoggedIn, currentCID, expectedCID)) return;

        var lifestreamBusy = Utils.LifestreamIsBusy();
        PluginLog.Information($"[ExpertDeliveryLoop] Wrong character logged in: currentCID={currentCID} expectedCID={expectedCID} phase={CurrentPhase} currentTask={P.TaskManager.CurrentTask?.Name ?? "-"} queuedTasks={P.TaskManager.NumQueuedTasks} lifestreamBusy={lifestreamBusy} gcHandinOperation={AutoGCHandin.Operation} lastLogout={BailoutManager.DescribeLastLogout()}. Dropping all queued work.");
        P.TaskManager.Abort();
        AutoGCHandin.Operation = false;
        if(lifestreamBusy) ECommonsIPC.Lifestream.Abort();
        Stop(string.Format(Loc.T("Stopped: the logged-in character is not {0}, the one this loop was working on. The remaining steps were cancelled."), DescribeCharacter(expectedCID)));
    }

    /// <summary>處理新的登出事件與等待重新連線的停止條件。回 true＝這一幀已經處理完。
    /// 要排在抑制檢查之前：被別的插件抑制時，時限與「登入了別的角色」照樣算。</summary>
    private static bool TickReconnect()
    {
        var loggedIn = Svc.ClientState.IsLoggedIn;
        LogoutKind? newLogout = null;
        if(!loggedIn && HandledLogoutCount != BailoutManager.LogoutCount)
        {
            HandledLogoutCount = BailoutManager.LogoutCount;
            newLogout = BailoutManager.LastLogoutKind;
        }

        if(Reconnect.Waiting) return TickReconnectWait(loggedIn, newLogout);
        if(newLogout == null) return false;

        switch(Reconnect.OnLogout(C.ExpertDeliveryLoopResumeAfterDisconnect, CurrentPhase == Phase.RelogWait, newLogout.Value))
        {
            case DisconnectAction.Reconnect:
                if(ExpectedCID == 0) return false;
                BeginReconnect();
                return true;
            case DisconnectAction.LimitReached:
                PluginLog.Information($"[ExpertDeliveryLoop] [Reconnect] Connection lost again in phase {CurrentPhase}, but this run already reconnected {Reconnect.Used} time(s): {BailoutManager.DescribeLastLogout()}.");
                Stop(string.Format(Loc.T("Stopped: the connection to the game was lost again after {0} automatic reconnects, so AutoRetainer gave up. Log back in and press Start to run it again."), Reconnect.Used));
                return true;
            default:
                return false;
        }
    }

    private static void BeginReconnect()
    {
        var now = Environment.TickCount64;
        var target = ExpectedCID;
        var lifestreamBusy = Utils.LifestreamIsBusy();
        Reconnect.BeginWait(now);
        PluginLog.Information($"[ExpertDeliveryLoop] [Reconnect] Connection lost in phase {CurrentPhase} ({BailoutManager.DescribeLastLogout()}); waiting to log back in to CID {target}, reconnect {Reconnect.Used}/{ReconnectTracker.MaxPerRun}. Dropping queued work: taskManagerBusy={P.TaskManager.IsBusy} lifestreamBusy={lifestreamBusy} retainerIndex={RetainerIndex} retrievedTotal={RetrievedTotal} handinRounds={HandinRounds} loopStowed={LoopStowed.Count} stowBatch={StowBatch?.MovedItems.Count ?? 0}.");

        // 斷線前排的步驟與導航都屬於舊畫面，登入後不可以接著跑。
        P.TaskManager.Abort();
        if(lifestreamBusy) ECommonsIPC.Lifestream.Abort();

        // 已經搬進兵裝庫的記著，接回後還在原位的才算數；未登入時讀不到容器，現在不驗。
        if(StowBatch != null)
        {
            LoopStowed.AddRange(StowBatch.MovedItems);
            StowBatch = null;
        }
        // 換角階段的份數屬於已經做完的上一個角色，不扣。
        if(CurrentPhase != Phase.Relog && DeferredByThisCharacter > 0)
        {
            DeferredBlockedCopies -= DeferredByThisCharacter;
            DeferredBlockedCharacters--;
            DeferredByThisCharacter = 0;
        }

        RelogTargetCID = target;
        RelogRetry.Reset();
        RelogSuppressedSince = 0;
        RelogHeartbeatAt = now;
        SetPhase(Phase.RelogWait);

        var text = string.Format(Loc.T("The connection to the game was lost. Waiting to log back in to {0} and start that character over (automatic reconnect {1} of {2}). Press Stop in the expert delivery loop to cancel."),
            DescribeCharacter(target), Reconnect.Used, ReconnectTracker.MaxPerRun);
        var missing = DescribeMissingReconnectSettings();
        if(missing != null) text += " " + string.Format(Loc.T(SharedText.ReconnectSettingsOff), missing);
        DuoLog.Warning(text);
        // 標題畫面看不到聊天視窗，另跳一則通知。
        Notify.Warning(text);
    }

    private static bool TickReconnectWait(bool loggedIn, LogoutKind? newLogout)
    {
        if(!C.ExpertDeliveryLoopResumeAfterDisconnect)
        {
            Stop(Loc.T("Stopped: continuing after a lost connection was turned off while waiting to reconnect."));
            return true;
        }

        var now = Environment.TickCount64;
        var currentCID = Player.CID;
        var available = Player.Available;
        var action = Reconnect.Advance(now, loggedIn, available, currentCID, RelogTargetCID, newLogout);
        if(action == ReconnectWaitAction.Continue) return false;

        PluginLog.Information($"[ExpertDeliveryLoop] [Reconnect] Giving up after {Reconnect.Elapsed(now)}ms: {action} isLoggedIn={loggedIn} playerAvailable={available} currentCID={currentCID} targetCID={RelogTargetCID} loginsSent={RelogRetry.Sent} suppressed={IPC.Suppressed} lastLogout={BailoutManager.DescribeLastLogout()}.");
        var target = DescribeCharacter(RelogTargetCID);
        Stop(action switch
        {
            ReconnectWaitAction.OtherCharacterByUser => string.Format(Loc.T("Stopped: you logged in to a different character while AutoRetainer was waiting to reconnect to {0}, so it left you there."), target),
            ReconnectWaitAction.OtherCharacterUnclear => string.Format(Loc.T("Stopped: a character other than {0} is logged in after the reconnect. It cannot be told whether you chose it, so AutoRetainer left it as it is."), target),
            ReconnectWaitAction.LoggedOutAgain => string.Format(Loc.T("Stopped: {0} was logged out again right after the reconnect, and not because of a lost connection."), target),
            _ => string.Format(Loc.T("Stopped: could not reconnect to {0} within {1} minutes - {2}."), target, ReconnectTracker.WaitLimitMs / 60000,
                IPC.Suppressed ? Loc.T("another plugin has suppressed AutoRetainer") : DescribeSwitchFailure(loggedIn, currentCID, Utils.IsBusy, Utils.IsInventoryStateReadable())),
        });
        return true;
    }

    /// <summary>登回目標角色之後重跑這個角色；清單、名單、指標都由 <see cref="TryBeginCharacter"/> 重設。</summary>
    private static void RestartCharacterAfterReconnect(OfflineCharacterData data)
    {
        Reconnect.EndWait();
        DuoLog.Information(string.Format(Loc.T("Reconnected: starting {0} over from the beginning (automatic reconnect {1} of {2})."),
            Censor.Character(data.Name, data.World), Reconnect.Used, ReconnectTracker.MaxPerRun));

        var stowed = LoopStowed.ToList();
        BeginCharacterOrStop(data);
        if(!Running || !ArmoryBufferEnabledForCharacter) return;
        foreach(var m in stowed)
        {
            if(ArmoryStow.IsAt(m.Dst, m.DstSlot, m.ItemId)) LoopStowed.Add(m);
        }
        if(stowed.Count > 0) PluginLog.Information($"[ExpertDeliveryLoop] [Reconnect] Gear this loop had put in the armoury before the connection was lost: {stowed.Count} recorded, {LoopStowed.Count} still in place and counted for the next handin.");
    }

    private static string DescribeCharacter(ulong cid)
        => C.OfflineData.TryGetFirst(x => x.CID == cid, out var data) ? Censor.Character(data.Name, data.World) : $"CID {cid}";

    /// <summary>自動重新登入要靠、但目前關著的設定（附所在頁面）；都開著＝null。</summary>
    internal static string DescribeMissingReconnectSettings()
    {
        if(C.EnableBailout && C.EnableCharaSelectBailout && C.ResolveConnectionErrors) return null;
        List<string> missing = [];
        if(!C.ResolveConnectionErrors) missing.Add($"{Loc.T("Multi Mode/Common Settings")} > {Loc.T("Auto-close and retry logging in on connection errors")}");
        if(!C.EnableBailout) missing.Add($"{Loc.T("Advanced/Expert Settings")} > {Loc.T("Enable bailout module")}");
        if(!C.EnableCharaSelectBailout) missing.Add(Loc.T("EnableCharaSelectBailout in the configuration file"));
        return string.Join(", ", missing);
    }
}
