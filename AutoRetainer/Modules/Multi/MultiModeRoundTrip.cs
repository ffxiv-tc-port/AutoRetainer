using AutoRetainer.Internal;
using AutoRetainerAPI.Configuration;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Utility;
using ECommons.Events;
using ECommons.EzSharedDataManager;

namespace AutoRetainer.Modules.Multi;

/// <summary>
/// 「跑一輪就回來」：記住按下時的角色、開多角色模式，等多角色模式自己判斷沒有角色要處理之後，
/// 關閉多角色模式並換回那個角色。
/// </summary>
/// <remarks>
/// <para>只在框架執行緒上讀寫（主視窗按鈕、<see cref="MultiMode.Tick"/>、<see cref="Tick"/>、手動換角、IPC 經閘門）。
/// 插件更新／重載時把要回去的角色、編號、階段寫進行程級共享資料，下一個實例接續同一趟（同一個編號）；其他載入原因不接續。</para>
/// <para>「做完」＝<see cref="MultiMode.Tick"/> 走到「目前角色做完、也沒有下一個角色可換」的分支，連續 <see cref="IdleConfirmMs"/> 每幀都如此。</para>
/// <para>取消：等待中多角色模式被任何來源關掉，或手動換角（<see cref="MultiMode.Relog"/> 手動那一組）。</para>
/// <para>例外：<see cref="ActiveId"/>、<see cref="ActivePhaseCode"/>、<see cref="TryGetResult"/> 可在任何執行緒讀。</para>
/// </remarks>
internal static partial class MultiModeRoundTrip
{
    private enum Phase
    {
        Idle,
        WaitingLifestream,
        Running,
        Returning,
    }

    /// <summary><see cref="Start"/> 不能開始時的回值；正數是這一趟的編號。</summary>
    internal const int RefusedAlreadyRunning = -1;
    internal const int RefusedMultiModeOn = -2;
    internal const int RefusedNoCharacter = -3;

    private const long IdleConfirmMs = 3000;
    private const long ReturnTimeoutMs = 5 * 60 * 1000;
    private const long RelogRetryMs = 5000;
    private const long LifestreamRecheckMs = 1000;
    private const int KeepResults = 8;

    private static Phase phase = Phase.Idle;
    private static ulong returnCid;
    private static string returnLabel = "";
    private static string activeButtonLabel = "";
    private static bool nothingToDoThisFrame;
    private static long idleSince;
    private static bool relogQueued;
    private static long nextRelogAttempt;
    private static long returnDeadline;
    private static long waitStartedAt;
    private static long nextWaitCheck;
    private static string pendingSource;
    private static MultiModeChangeCause pendingCause;

    // 起點隨機：插件重載後編號不會撞到重載前的舊編號（呼叫端拿舊編號查只會得到「不知道」）。
    private static int lastId = Random.Shared.Next(1, 1 << 30);
    private static volatile int activeId;
    private static volatile string activePhaseCode = "";
    private static readonly (int Id, string Code)[] results = new (int, string)[KeepResults];
    private static int nextResultSlot;
    private static readonly object ResultLock = new();
    private static int lastNotifiedTrip;
    private static IActiveNotification lastAutoEndNotice;

    internal static bool Active => phase != Phase.Idle;

    private const string ReloadRecordKey = "AutoRetainer.RoundTripOnUnload";
    private static long[] reloadRecord;

    /// <summary><see cref="MultiMode.ReadReloadRecord"/> 呼叫（Load 內、框架執行緒）。紀錄讀完就清；任何失敗都只記一行、不接續、不擲出（擲出＝Load 後半段不跑）。</summary>
    internal static void ReadReloadRecord(PluginLoadReason reason)
    {
        try
        {
            EzSharedData.TryGet(ReloadRecordKey, out reloadRecord, CreationMode.CreateAndKeep, new long[ReloadRecordLength]);
            var valid = TryDecodeReloadRecord(reloadRecord, out var cid, out var id, out var ph, out var cause);
            if(reloadRecord != null) Array.Clear(reloadRecord);
            if(!valid) return;
            if(!ShouldResumeAfterLoad(reason is PluginLoadReason.Update or PluginLoadReason.Reload, valid))
            {
                PluginLog.Information($"[RoundTrip] 上一次卸載時「跑一輪就回來」在進行中（編號 {id}），但這次載入原因是 {reason}，不接續。");
                return;
            }
            ResumeFromRecord(cid, id, ph, cause);
        }
        catch(Exception e)
        {
            reloadRecord = null;
            SetPhase(Phase.Idle);
            activeId = 0;
            PluginLog.Information($"[RoundTrip] 讀不到「跑一輪就回來」的重載紀錄，這次不接續：{e.Message}");
        }
    }

    private static void ResumeFromRecord(ulong cid, int id, int ph, int cause)
    {
        returnCid = cid;
        returnLabel = DescribeReturnCharacter(cid);
        activeButtonLabel = string.Format(Loc.T("Back to {0} when done (click to cancel)"), returnLabel) + "###RoundTrip";
        if(lastId == id) lastId = id >= int.MaxValue - 1 ? 1 : id + 1;
        activeId = id;
        idleSince = 0;
        nothingToDoThisFrame = false;
        relogQueued = false;
        nextRelogAttempt = 0;
        var now = Environment.TickCount64;
        switch(ph)
        {
            case ReloadPhaseWaitingLifestream:
                pendingSource = "跑一輪就回來（重載後接續）";
                pendingCause = (MultiModeChangeCause)cause;
                waitStartedAt = now;
                nextWaitCheck = now;
                SetPhase(Phase.WaitingLifestream);
                break;
            case ReloadPhaseRunning:
                SetPhase(Phase.Running);
                break;
            default:
                returnDeadline = now + ReturnTimeoutMs;
                SetPhase(Phase.Returning);
                break;
        }
        PluginLog.Information($"[RoundTrip] 重載前的那一趟接續（編號 {id}，階段 {activePhaseCode}，要回去的角色 {returnLabel}）；多角色模式照重載前的狀態恢復。");
        Svc.Chat.Print(string.Format(Loc.T("Run once and return: continuing after AutoRetainer was reloaded (back to {0} when done)."), returnLabel));
    }

    // Load 期間設定或角色清單讀不到也不能擲出；回 ? 只影響顯示，換回時仍以 CID 查。
    private static string DescribeReturnCharacter(ulong cid)
    {
        try
        {
            var data = OfflineDataManager.FindOfflineData(cid);
            return data == null ? "?" : Censor.Character(data.Name, data.World);
        }
        catch
        {
            return "?";
        }
    }

    /// <summary><see cref="MultiMode.WriteReloadRecord"/> 呼叫（Dispose 最前面）：進行中就記下，否則清空。</summary>
    internal static void WriteReloadRecord()
    {
        if(reloadRecord == null || reloadRecord.Length < ReloadRecordLength) return;
        var ph = phase switch
        {
            Phase.WaitingLifestream => ReloadPhaseWaitingLifestream,
            Phase.Running => ReloadPhaseRunning,
            Phase.Returning => ReloadPhaseReturning,
            _ => ReloadPhaseNone,
        };
        if(ph == ReloadPhaseNone || activeId <= 0)
        {
            Array.Clear(reloadRecord);
            return;
        }
        EncodeReloadRecord(reloadRecord, returnCid, activeId, ph, (int)pendingCause);
        PluginLog.Information($"[RoundTrip] 卸載時「跑一輪就回來」在進行中（編號 {activeId}，階段 {activePhaseCode}），已記下；更新或重載後接續。");
    }

    /// <summary>進行中那一趟的編號；沒有進行中＝0。任何執行緒可讀。</summary>
    internal static int ActiveId => activeId;

    /// <summary>沒有進行中＝空字串；"running"＝多角色模式在處理（含開始前等 Lifestream 結束）；"returning"＝已關多角色、正在換回原角色。任何執行緒可讀。</summary>
    internal static string ActivePhaseCode => activePhaseCode;

    /// <summary>進行中時主視窗按鈕的文字（含要回去的角色，已套用隱藏名字設定）。</summary>
    internal static string ActiveButtonLabel => activeButtonLabel;

    internal static bool CanStart(out string reason) => CanStart(out reason, out _);

    private static bool CanStart(out string reason, out int refusal)
    {
        if(Active)
        {
            reason = Loc.T("Already running.");
            refusal = RefusedAlreadyRunning;
            return false;
        }
        if(MultiMode.Enabled)
        {
            reason = Loc.T("Multi Mode is already on. Turn it off first, then press this on the character you want to come back to.");
            refusal = RefusedMultiModeOn;
            return false;
        }
        if(!ProperOnLogin.PlayerPresent || OfflineDataManager.FindOfflineData(Svc.PlayerState.ContentId) == null)
        {
            reason = Loc.T("Log in to the character you want to come back to first (it must be on AutoRetainer's character list).");
            refusal = RefusedNoCharacter;
            return false;
        }
        reason = null;
        refusal = 0;
        return true;
    }

    internal static void Start() => Start("主視窗的「跑一輪就回來」", MultiModeChangeCause.User);

    /// <returns>開始了＝這一趟的編號（正數）；不能開始＝<see cref="RefusedAlreadyRunning"/> 等負數。</returns>
    internal static int Start(string source, MultiModeChangeCause cause)
    {
        if(!CanStart(out var why, out var refusal))
        {
            PluginLog.Information($"[RoundTrip] 沒有開始（{source}）：{why}");
            return refusal;
        }
        var data = OfflineDataManager.FindOfflineData(Svc.PlayerState.ContentId);
        returnCid = data.CID;
        returnLabel = Censor.Character(data.Name, data.World);
        activeButtonLabel = string.Format(Loc.T("Back to {0} when done (click to cancel)"), returnLabel) + "###RoundTrip";
        lastId = lastId >= int.MaxValue - 1 ? 1 : lastId + 1;
        activeId = lastId;
        // 兩邊同時移動角色會互搶（換角登出逾時、Lifestream 移動失敗）：先等它跑完。
        if(Utils.LifestreamIsBusy())
        {
            var now = Environment.TickCount64;
            pendingSource = source;
            pendingCause = cause;
            waitStartedAt = now;
            nextWaitCheck = now + LifestreamRecheckMs;
            SetPhase(Phase.WaitingLifestream);
            PluginLog.Information($"[RoundTrip] Lifestream 正在忙，等它結束再開始（最多 {LifestreamWaitMaxMs / 1000} 秒；{source}，編號 {lastId}）");
            Svc.Chat.Print(string.Format(Loc.T("Run once and return: Lifestream is busy, waiting for it to finish before starting (up to {0} seconds)."), LifestreamWaitMaxMs / 1000));
            return lastId;
        }
        BeginRunning(source, cause, 0);
        return lastId;
    }

    private static void BeginRunning(string source, MultiModeChangeCause cause, long waitedMs)
    {
        SetPhase(Phase.Running);
        idleSince = 0;
        nothingToDoThisFrame = false;
        var waited = waitedMs > 0 ? $"，先等了 Lifestream {waitedMs}ms" : "";
        PluginLog.Information($"[RoundTrip] 開始：多角色模式處理完到期的僱員與航行器後，關閉多角色模式並換回 {returnLabel}（{source}，編號 {activeId}{waited}）");
        MultiMode.SetEnabled(true, source, cause);
        MultiMode.OnMultiModeEnabled();
    }

    /// <param name="stoppedByAutoRetainer">只有 <see cref="TickRunning"/> 會給：多角色模式是 AutoRetainer 自己停下的（要通知）；<paramref name="stopSource"/> 是當時 <c>SetEnabled</c> 的來源字串。</param>
    internal static void Cancel(string why, string resultCode, bool stoppedByAutoRetainer = false, string stopSource = null)
    {
        if(phase == Phase.Idle) return;
        var id = End(resultCode, stoppedByAutoRetainer, stopSource);
        PluginLog.Information($"[RoundTrip] 取消（{why}，編號 {id}）：不會換回 {returnLabel}；多角色模式目前{(MultiMode.Enabled ? "開啟" : "關閉")}");
    }

    /// <summary>只取消編號相符的那一趟；不動多角色模式，跟主視窗的取消一樣。</summary>
    internal static bool CancelIfActive(int id, string why)
    {
        if(id <= 0 || phase == Phase.Idle || activeId != id) return false;
        Cancel(why, ResultCode.CancelledIpc);
        return true;
    }

    /// <summary>已結束的那一趟的結果；進行中、編號不認得（重載前的、或已被較新的擠掉）回 false。任何執行緒可呼叫。</summary>
    internal static bool TryGetResult(int id, out string code)
    {
        lock(ResultLock)
        {
            foreach(var x in results)
            {
                if(x.Id == id && id > 0)
                {
                    code = x.Code;
                    return true;
                }
            }
        }
        code = null;
        return false;
    }

    /// <summary><see cref="MultiMode.Tick"/> 判定「這一幀沒有任何角色要處理」時呼叫。</summary>
    internal static void NotifyNothingToDo()
    {
        if(phase == Phase.Running) nothingToDoThisFrame = true;
    }

    /// <summary>每幀在 <see cref="MultiMode.Tick"/> 之後呼叫一次。</summary>
    internal static void Tick()
    {
        var nothingToDo = nothingToDoThisFrame;
        nothingToDoThisFrame = false;
        if(phase == Phase.Running) TickRunning(nothingToDo);
        else if(phase == Phase.Returning) TickReturning();
        else if(phase == Phase.WaitingLifestream) TickWaitingLifestream();
    }

    private static void TickWaitingLifestream()
    {
        // 等的期間多角色模式被別人打開：和開始前就開著一樣，不接手。
        if(MultiMode.Enabled)
        {
            Cancel("等 Lifestream 期間多角色模式被開啟", ResultCode.CancelledMultiOn);
            return;
        }
        var now = Environment.TickCount64;
        if(now < nextWaitCheck) return;
        nextWaitCheck = now + LifestreamRecheckMs;
        var waited = now - waitStartedAt;
        switch(DecideStartWait(Utils.LifestreamIsBusy(), waited))
        {
            case StartWait.Wait:
                return;
            case StartWait.GoAfterTimeout:
                PluginLog.Information($"[RoundTrip] 等了 {waited}ms Lifestream 仍在忙，照樣開始（編號 {activeId}）");
                Svc.Chat.Print(string.Format(Loc.T("Run once and return: Lifestream was still busy after {0} seconds, starting anyway."), LifestreamWaitMaxMs / 1000));
                break;
        }
        BeginRunning(pendingSource, pendingCause, waited);
    }

    private static void TickRunning(bool nothingToDo)
    {
        if(!MultiMode.Enabled)
        {
            if(!TreatMultiOffAsCancel(false, MultiMode.RestoreAfterReloadPending)) return;
            // 在發現被關的這一幀就判來源：之後再有人開關一次，最後一筆就不是這次的關閉了。
            var known = MultiMode.TryGetLastChangeDetail(out var lastEnabled, out var cause, out var source);
            var selfStop = known && IsAutoRetainerSelfStop(lastEnabled, cause == MultiModeChangeCause.AutoRetainer, source);
            Cancel(selfStop ? $"多角色模式被 AutoRetainer 自己停下（{source}）" : "多角色模式被關閉", ResultCode.CancelledMultiOff, selfStop, selfStop ? source : null);
            return;
        }
        if(!nothingToDo)
        {
            idleSince = 0;
            return;
        }
        var now = Environment.TickCount64;
        if(idleSince == 0) idleSince = now;
        if(now - idleSince < IdleConfirmMs) return;

        if(IsOnReturnCharacter())
        {
            MultiMode.SetEnabled(false, "跑一輪就回來：做完了，人已在原角色", MultiModeChangeCause.AutoRetainer);
            Finish($"沒有角色要處理了，人本來就在 {returnLabel}，多角色模式已關閉", Loc.T("Run once and return: all done and already on {0}. Multi Mode is off."));
            return;
        }
        MultiMode.SetEnabled(false, "跑一輪就回來：做完了，換回原角色", MultiModeChangeCause.AutoRetainer);
        SetPhase(Phase.Returning);
        relogQueued = false;
        nextRelogAttempt = 0;
        returnDeadline = now + ReturnTimeoutMs;
        PluginLog.Information($"[RoundTrip] 沒有角色要處理了，已關閉多角色模式，換回 {returnLabel}");
    }

    private static void TickReturning()
    {
        if(MultiMode.Enabled)
        {
            Cancel("多角色模式又被開啟", ResultCode.CancelledMultiOn);
            return;
        }
        if(IsOnReturnCharacter())
        {
            Finish($"已換回 {returnLabel}，多角色模式已關閉", Loc.T("Run once and return: done, back on {0}. Multi Mode is off."));
            return;
        }
        var now = Environment.TickCount64;
        // 別的插件壓著 AutoRetainer 時不換角，也不讓等待時間耗掉期限。
        if(IPC.Suppressed)
        {
            returnDeadline = now + ReturnTimeoutMs;
            return;
        }
        if(now > returnDeadline)
        {
            End(ResultCode.ReturnTimeout);
            PluginLog.Warning($"[RoundTrip] {ReturnTimeoutMs / 60000} 分鐘內沒能換回 {returnLabel}，放棄；多角色模式維持關閉");
            Svc.Chat.Print(string.Format(Loc.T("Run once and return: could not get back to {0} in time. Multi Mode stays off."), returnLabel));
            return;
        }
        if(relogQueued)
        {
            if(P.TaskManager.IsBusy) return;
            // 換角任務已經結束卻不在原角色上（被中止或登入失敗）：隔一段時間再送一次。
            relogQueued = false;
            nextRelogAttempt = now + RelogRetryMs;
            return;
        }
        if(now < nextRelogAttempt) return;
        var data = OfflineDataManager.FindOfflineData(returnCid);
        if(data == null)
        {
            End(ResultCode.ReturnMissing);
            PluginLog.Warning($"[RoundTrip] {returnLabel} 已不在角色清單裡，無法換回；多角色模式維持關閉");
            Svc.Chat.Print(string.Format(Loc.T("Run once and return: {0} is no longer on the character list, so it could not switch back. Multi Mode stays off."), returnLabel));
            return;
        }
        if(MultiMode.Relog(data, out var error, RelogReason.RoundTripReturn))
        {
            relogQueued = true;
            PluginLog.Information($"[RoundTrip] 已排入換回 {returnLabel}");
        }
        else
        {
            nextRelogAttempt = now + RelogRetryMs;
            PluginLog.Debug($"[RoundTrip] 換角暫時送不出去，{RelogRetryMs / 1000} 秒後再試：{error}");
        }
    }

    private static void Finish(string logText, string chatFormat)
    {
        End(ResultCode.Returned);
        PluginLog.Information($"[RoundTrip] {logText}");
        Svc.Chat.Print(string.Format(chatFormat, returnLabel));
    }

    /// <summary>每條結束路徑都經過這裡：先記結果再清編號，讀的一方看到編號歸零時結果一定已經查得到。</summary>
    private static int End(string resultCode, bool stoppedByAutoRetainer = false, string stopSource = null)
    {
        var id = activeId;
        lock(ResultLock)
        {
            results[nextResultSlot] = (id, resultCode);
            nextResultSlot = (nextResultSlot + 1) % KeepResults;
        }
        SetPhase(Phase.Idle);
        activeId = 0;
        NotifyAutoEnd(id, resultCode, stoppedByAutoRetainer, stopSource);
        return id;
    }

    /// <summary>自動結束或 AutoRetainer 自己停下（<see cref="ClassifyAutoEnd"/>）時發一次遊戲內通知＋語音，遊戲不在前景再加系統匣與工作列；其他取消不通知。</summary>
    private static void NotifyAutoEnd(int id, string resultCode, bool stoppedByAutoRetainer, string stopSource)
    {
        var kind = TakeAutoEndNotice(id, resultCode, ref lastNotifiedTrip, stoppedByAutoRetainer);
        if(kind == AutoEndKind.None) return;
        if(!C.RoundTripNotifyOnAutoEnd)
        {
            PluginLog.Debug($"[RoundTrip] 自動結束通知已在設定關閉（{resultCode}，編號 {id}）");
            return;
        }
        var text = kind switch
        {
            AutoEndKind.Returned => string.Format(Loc.T("Run once and return finished: back on {0}, Multi Mode is off."), returnLabel),
            AutoEndKind.ReturnTimeout => string.Format(Loc.T("Run once and return: could not get back to {0} within {1} minutes. Multi Mode is off."), returnLabel, ReturnTimeoutMs / 60000),
            AutoEndKind.SelfStopped => string.Format(Loc.T("Run once and return: AutoRetainer stopped Multi Mode by itself (reason: {1}), so it did not switch back to {0}."), returnLabel, SelfStopReasonText(ClassifySelfStopSource(stopSource))),
            _ => string.Format(Loc.T("Run once and return: {0} is no longer on the character list, so it could not switch back. Multi Mode is off."), returnLabel),
        };
        try
        {
            // 永不過期的通知只留最新一張：每一趟疊一張的話，回來時畫面上是一整排。
            lastAutoEndNotice?.DismissNow();
        }
        catch(Exception e)
        {
            PluginLog.Information($"[RoundTrip] 上一張自動結束通知關不掉，略過：{e.Message}");
        }
        lastAutoEndNotice = null;
        try
        {
            // 不會自己消失：跑完時人多半不在電腦前，回來還要看得到。
            lastAutoEndNotice = Svc.NotificationManager.AddNotification(new Notification
            {
                Title = "AutoRetainer",
                Content = text,
                Type = kind == AutoEndKind.Returned ? NotificationType.Success : NotificationType.Warning,
                InitialDuration = TimeSpan.MaxValue,
                ShowIndeterminateIfNoExpiry = false,
                Minimized = false,
            });
        }
        catch(Exception e)
        {
            PluginLog.Warning($"[RoundTrip] 遊戲內通知送不出去：{e.Message}");
        }
        TataruPraiseIPC.TrySpeak(TataruPraiseIPC.TextAttention, $"跑一輪就回來自動結束（{resultCode}）");
        if(!Util.ApplicationIsActivated())
        {
            try
            {
                // 系統匣要 NotificationMaster（沒裝回 false、不擲）；工作列閃爍是 Dalamud 內建。
                P.NotificationMasterApi.DisplayTrayNotification("AutoRetainer", text);
                Util.FlashWindow();
            }
            catch(Exception e)
            {
                PluginLog.Information($"[RoundTrip] Windows 通知送不出去，略過：{e.Message}");
            }
        }
        PluginLog.Information($"[RoundTrip] 已發自動結束通知（{kind}，{resultCode}，編號 {id}）");
    }

    // 固定字串、不帶原始來源：來源字串是給 log 看的，日後可能夾角色名。
    private static string SelfStopReasonText(SelfStopReason reason) => reason switch
    {
        SelfStopReason.DuplicateLogin => Loc.T("the same character was detected logging in twice"),
        SelfStopReason.TooManyErrors => Loc.T("too many errors in a short time"),
        SelfStopReason.ScheduledShutdown => Loc.T("the scheduled shutdown time was reached"),
        SelfStopReason.InventoryFull => Loc.T("inventory full while handling submarines or airships"),
        SelfStopReason.NoRepairMaterials => Loc.T("out of repair materials for submarines or airships"),
        SelfStopReason.NoFuel => Loc.T("not enough ceruleum tanks"),
        SelfStopReason.OtherDataCenter => Loc.T("the character is visiting another data center"),
        _ => Loc.T("see dalamud.log"),
    };

    private static void SetPhase(Phase p)
    {
        phase = p;
        activePhaseCode = p switch
        {
            Phase.Running or Phase.WaitingLifestream => "running",
            Phase.Returning => "returning",
            _ => "",
        };
    }

    private static bool IsOnReturnCharacter() => ProperOnLogin.PlayerPresent && Svc.PlayerState.ContentId == returnCid;
}
