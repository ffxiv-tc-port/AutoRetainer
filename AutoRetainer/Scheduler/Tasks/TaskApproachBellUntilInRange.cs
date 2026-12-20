using AutoRetainer.Internal;
using AutoRetainer.Modules;
using ECommons.Automation;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace AutoRetainer.Scheduler.Tasks;

/// <summary>
/// 選好傳喚鈴之後、互動之前：常數門檻說構得到、遊戲 <c>CheckInteractRange</c> 卻說不行時，
/// 用 /lockon＋/automove 往鈴再走幾步，直到遊戲接受。
/// </summary>
/// <remarks>
/// 契約：只在框架執行緒（任務佇列）跑；鈴每幀從目前目標重取，不跨幀留物件。
/// 只管 EventObj；Housing 鈴與問不到遊戲時維持常數判法（不走、直接放行）。
/// 走不到（逾時／越走越遠）就停下、照舊放行給後面的互動步驟，結果不比修改前差。
/// 自動前進一律經 <see cref="AutomoveManager"/>，佇列被中止時由它負責關掉。
/// </remarks>
internal static unsafe class TaskApproachBellUntilInRange
{
    private const long StopWaitMs = 1_000;
    private const long NoticeRepeatMs = 30 * 60 * 1000;

    private static long StartedAt;
    private static long StopRequestedAt;
    private static long LastCommandAt;
    private static float StartDistance;
    private static bool LockonSent;
    private static bool Walking;
    private static bool UnavailableNoticeShown;
    private static (ulong Cid, uint Territory, uint BaseId) LastNoticeKey;
    private static long LastNoticeAt = long.MinValue / 2;

    internal static void Enqueue()
    {
        P.TaskManager.Enqueue(Reset, "ApproachBellUntilInRange.Reset");
        P.TaskManager.Enqueue(Step, "ApproachBellUntilInRange");
    }

    private static bool? Reset()
    {
        StartedAt = 0;
        StopRequestedAt = 0;
        LastCommandAt = 0;
        LockonSent = false;
        Walking = false;
        return true;
    }

    private static bool? Step()
    {
        var now = Environment.TickCount64;
        // 一旦決定停下就只管停，不因下一幀遊戲答案翻轉又重新起步。
        if(StopRequestedAt != 0) return StopWalking(now);

        var player = Svc.Objects.LocalPlayer;
        var bell = Svc.Targets.Target;
        if(player == null || bell == null || bell.ObjectKind != ObjectKind.EventObj || !Utils.ObjectNameEqualsAny(bell, Lang.BellName)) return BeginStop(now);

        var game = InteractRangeDiag.AskGame(player, bell);
        if(game == null)
        {
            NoteUnavailable();
            return BeginStop(now);
        }

        var distance = Vector3.Distance(bell.Position, player.Position);
        var limit = Utils.GetValidInteractionDistance(bell);
        var constant = distance < limit && bell.IsTargetable;
        var started = StartedAt != 0;
        var action = BellApproachRules.Decide(game.Value, constant, Walking, started ? now - StartedAt : 0, distance, started ? StartDistance : distance);
        switch(action)
        {
            case BellApproachAction.Pass:
                return BeginStop(now);
            case BellApproachAction.Arrived:
                PluginLog.Information($"[BellRange] 遊戲判定傳喚鈴不在互動範圍，已往前走到遊戲接受：{StartDistance:F2} m → {distance:F2} m（常數門檻 {limit:F2} m），花 {now - StartedAt} ms；鈴 0x{bell.BaseId:X}，區域 {Svc.ClientState.TerritoryType}");
                return BeginStop(now);
            case BellApproachAction.GiveUp:
                NoteGaveUp(bell.BaseId, distance, limit, now - StartedAt);
                return BeginStop(now);
        }

        if(!started)
        {
            StartedAt = now;
            StartDistance = distance;
        }
        if(IsOccupied() || Player.IsAnimationLocked) return false;
        if(!LockonSent)
        {
            if(now - LastCommandAt < 200) return false;
            LastCommandAt = now;
            Chat.ExecuteCommand("/lockon on");
            LockonSent = true;
            return false;
        }
        AutomoveManager.On();
        Walking = true;
        return false;
    }

    private static bool? BeginStop(long now)
    {
        StopRequestedAt = now;
        return StopWalking(now);
    }

    /// <summary>沒開過自動前進＝立刻放行；開過就等它真的停（最多 <see cref="StopWaitMs"/>），免得邊跑邊互動。</summary>
    private static bool? StopWalking(long now)
    {
        if(!Walking) return true;
        var running = AutomoveManager.IsAutoRunning();
        if(!running || now - StopRequestedAt > StopWaitMs)
        {
            if(running) AutomoveManager.Off();
            Walking = false;
            return true;
        }
        if(now - LastCommandAt >= 200)
        {
            LastCommandAt = now;
            AutomoveManager.Off();
        }
        return false;
    }

    private static void NoteUnavailable()
    {
        if(UnavailableNoticeShown) return;
        UnavailableNoticeShown = true;
        // 單例暫時還沒建立不提示使用者（下一次就問得到）；函式沒解析到＝改版後對不上，整次載入都退回常數。
        if(EventFramework.MemberFunctionPointers.CheckInteractRange is null)
            DuoLog.Information(Loc.T("Summoning bell: could not ask the game whether the bell is within interaction range (the game function was not found after an update), so AutoRetainer falls back to its fixed distance check for this session."));
        else
            PluginLog.Information("[BellRange] 遊戲的 EventFramework 還沒建立，這一次改用常數門檻判斷傳喚鈴距離");
    }

    private static void NoteGaveUp(uint baseId, float distance, float limit, long elapsed)
    {
        var key = (Svc.PlayerState.ContentId, (uint)Svc.ClientState.TerritoryType, baseId);
        var now = Environment.TickCount64;
        var repeat = key == LastNoticeKey && now - LastNoticeAt < NoticeRepeatMs;
        LastNoticeKey = key;
        LastNoticeAt = now;
        var detail = $"[BellRange] 遊戲判定傳喚鈴不在互動範圍，往前走 {elapsed} ms 仍不接受（{StartDistance:F2} m → {distance:F2} m，常數門檻 {limit:F2} m）；改照常數門檻直接互動。鈴 0x{baseId:X}，區域 {key.Item2}";
        if(repeat)
        {
            PluginLog.Debug(detail);
            return;
        }
        PluginLog.Information(detail);
        DuoLog.Information(Loc.T("Summoning bell: the game says the bell is still out of reach after walking closer, so AutoRetainer will try to use it at the current distance as before."));
    }
}
