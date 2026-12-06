using AutoRetainer.Scheduler.Handlers;
using Dalamud.Game.ClientState.Conditions;
using ECommons.Automation.NeoTaskManager;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AutoRetainer.Modules;

/// <summary>
/// 別的插件壓制 AutoRetainer 時，已排進、走到傳喚鈴前的僱員任務鏈不再卡在僱員對話裡等逾時：
/// 中止整條鏈，改排「離開傳喚鈴」的收尾，並寫一行原因。判斷規則在 <see cref="SuppressionChainAbortRules"/>。
/// </summary>
/// <remarks>
/// 收尾期間（<see cref="CleanupActive"/>）MiniTA 照常點 Talk，其餘自動確認仍照壓制停著；
/// 收尾排在主佇列裡，所以 TextAdvance／YesAlready 的讓位鎖照舊持有。
/// </remarks>
internal static unsafe class SuppressionChainAbort
{
    private const int LeaveTimeoutMs = 30_000;

    private static bool wasSuppressed;
    private static bool armed;

    /// <summary>離開傳喚鈴的收尾正在佇列裡跑。只在框架執行緒讀寫。</summary>
    internal static bool CleanupActive { get; private set; }

    private static bool OtherProtocolOwnsQueue =>
        GCExpertDeliveryLoop.Running || SchedulerMain.CharacterPostProcessLocked || SchedulerMain.RetainerPostProcessLocked ||
        PostprocessHomeReturn.IsRunning;

    /// <summary>每幀呼叫（框架執行緒），排在 MiniTA 之前。</summary>
    internal static void Tick()
    {
        var suppressed = IPC.Suppressed;
        var busy = P.TaskManager.IsBusy;
        // 佇列被別人清空（中止鈕、/ays reset、急停）時收尾也跟著結束。
        if(CleanupActive && !busy) CleanupActive = false;

        armed = SuppressionChainAbortRules.NextArmed(wasSuppressed, suppressed, busy, armed);
        wasSuppressed = suppressed;
        if(!SuppressionChainAbortRules.ShouldAbort(armed, suppressed, busy,
               Svc.Condition[ConditionFlag.OccupiedSummoningBell], OtherProtocolOwnsQueue)) return;

        armed = false;
        var current = P.TaskManager.CurrentTask?.Name ?? "-";
        var queued = P.TaskManager.NumQueuedTasks;
        P.TaskManager.Abort();
        CleanupActive = true;
        P.TaskManager.Enqueue(LeaveBell, "SuppressionChainAbort.LeaveBell", new TaskManagerConfiguration(timeLimitMS: LeaveTimeoutMs, abortOnTimeout: false));
        P.TaskManager.Enqueue(Finish, "SuppressionChainAbort.Finish");
        PluginLog.Information($"[SuppressionAbort] 別的插件壓制了 AutoRetainer（{DescribeSuppressors()}），中止已排進的僱員任務（目前：{current}，佇列還有 {queued} 步），改為離開傳喚鈴；壓制解除後照原本的設定再接手。");
    }

    private static string DescribeSuppressors()
    {
        var owners = SuppressionLeases.Snapshot().Select(x => x.Owner).ToList();
        if(IPC.ManualSuppressed) owners.Add("AutoRetainer.SetSuppressed");
        return owners.Count == 0 ? "來源不明" : string.Join("、", owners);
    }

    /// <summary>每幀看畫面上開著什麼就退一層，直到不再站在傳喚鈴前。各步驟沿用正式流程的處理函式（各自有節流與一扇窗只按一次）。</summary>
    private static bool? LeaveBell()
    {
        if(!Svc.Condition[ConditionFlag.OccupiedSummoningBell]) return true;
        // Talk 交給 MiniTA（收尾期間它照常點，而且有 TextAdvance 讓位與一扇窗只按一次的守衛）。
        if(TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible) return false;
        if(Utils.GetSpecificYesno(Lang.WillBeUnableToProcessBuyback) != null)
        {
            RetainerHandlers.ConfirmCantBuyback();
            return false;
        }
        if(TryGetAddonByName<AtkUnitBase>("Bank", out var bank) && IsAddonReady(bank))
        {
            RetainerHandlers.ProcessBankOrCancel(true);
            return false;
        }
        if(TryGetAddonByName<AtkUnitBase>("RetainerList", out var list) && IsAddonReady(list))
        {
            RetainerListHandlers.CloseRetainerList();
            return false;
        }
        if(TryGetAddonByName<AtkUnitBase>("RetainerTaskSupply", out _) ||
           (TryGetAddonByName<AtkUnitBase>("SelectString", out var menu) && IsAddonReady(menu)))
        {
            RetainerHandlers.SelectQuit();
            return false;
        }
        if(RetainerAgentActive() && Utils.GenericThrottle) RetainerHandlers.CloseAgentRetainer();
        return false;
    }

    private static bool RetainerAgentActive()
    {
        var framework = CSFramework.Instance();
        if(framework == null || framework->UIModule == null) return false;
        var agentModule = framework->UIModule->GetAgentModule();
        if(agentModule == null) return false;
        var agent = agentModule->GetAgentByInternalId(AgentId.Retainer);
        return agent != null && agent->IsAgentActive();
    }

    private static void Finish()
    {
        CleanupActive = false;
        if(!Svc.Condition[ConditionFlag.OccupiedSummoningBell])
        {
            PluginLog.Information("[SuppressionAbort] 已離開傳喚鈴，讓位給壓制方。");
            return;
        }
        PluginLog.Warning($"[SuppressionAbort] {LeaveTimeoutMs / 1000} 秒內沒能離開傳喚鈴（畫面上可能有收尾不認得的視窗），停在原地；請手動關掉僱員視窗。");
    }
}
