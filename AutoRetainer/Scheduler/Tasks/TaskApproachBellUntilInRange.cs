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
/// 走不到（逾時／越走越遠）就停下、照舊放行給後面的互動步驟；停下時若已在常數門檻外（後面的步驟只認常數門檻），
/// 先轉向鈴走回門檻內（<see cref="BellApproachRules.DecideReturn"/>），回不去才放行（之後照舊等佇列逾時）。
/// 送過的 /lockon on 停下時解除：鎖定只為了走路時面向鈴。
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
    private static long ReturnStartedAt;
    private static float ReturnStartDistance;
    private static int ReturnCommandsSent;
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
        ReturnStartedAt = 0;
        ReturnCommandsSent = 0;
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
        if(ReturnStartedAt != 0) return StepReturn(now, bell.BaseId, constant, distance, limit);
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
                if(!constant)
                {
                    // 先停：轉向前繼續跑會越跑越遠。Walking 不清＝最後的停下流程照樣確認真的停了。
                    if(Walking)
                    {
                        AutomoveManager.Off();
                        LastCommandAt = now;
                    }
                    ReturnStartedAt = now;
                    ReturnStartDistance = distance;
                    return false;
                }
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

    private static bool? StepReturn(long now, uint baseId, bool constant, float distance, float limit)
    {
        switch(BellApproachRules.DecideReturn(constant, now - ReturnStartedAt, distance, ReturnStartDistance))
        {
            case BellApproachAction.Arrived:
                PluginLog.Information($"[BellRange] 放棄時已在常數門檻外，已轉向傳喚鈴走回門檻內：{ReturnStartDistance:F2} m → {distance:F2} m（常數門檻 {limit:F2} m），花 {now - ReturnStartedAt} ms；鈴 0x{baseId:X}");
                return BeginStop(now);
            case BellApproachAction.GiveUp:
                PluginLog.Information($"[BellRange] 放棄時已在常數門檻外，轉向傳喚鈴走回 {now - ReturnStartedAt} ms 仍回不到門檻內（{ReturnStartDistance:F2} m → {distance:F2} m，常數門檻 {limit:F2} m）；後面的互動步驟會等到佇列逾時。鈴 0x{baseId:X}");
                return BeginStop(now);
        }
        if(IsOccupied() || Player.IsAnimationLocked) return false;
        // 轉向兩種都送：/facetarget 轉角色、/lockon on 鎖鏡頭；走偏多半是第一次鎖定沒生效，所以再送一次。
        if(ReturnCommandsSent < 2)
        {
            if(now - LastCommandAt < 200) return false;
            LastCommandAt = now;
            Chat.ExecuteCommand(ReturnCommandsSent == 0 ? "/facetarget" : "/lockon on");
            LockonSent |= ReturnCommandsSent == 1;
            ReturnCommandsSent++;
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
        if(Walking)
        {
            var running = AutomoveManager.IsAutoRunning();
            if(running && now - StopRequestedAt <= StopWaitMs)
            {
                if(now - LastCommandAt >= 200)
                {
                    LastCommandAt = now;
                    AutomoveManager.Off();
                }
                return false;
            }
            if(running) AutomoveManager.Off();
            Walking = false;
        }
        if(LockonSent)
        {
            LockonSent = false;
            Chat.ExecuteCommand("/lockon off");
        }
        return true;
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
        var detail = $"[BellRange] 遊戲判定傳喚鈴不在互動範圍，往前走 {elapsed} ms 仍不接受（{StartDistance:F2} m → {distance:F2} m，常數門檻 {limit:F2} m）；停止往前走，改照常數門檻：門檻內就直接互動，超出則先轉向傳喚鈴走回門檻內。鈴 0x{baseId:X}，區域 {key.Item2}";
        if(repeat)
        {
            PluginLog.Debug(detail);
            return;
        }
        PluginLog.Information(detail);
        DuoLog.Information(Loc.T("Summoning bell: the game says the bell is still out of reach after walking closer, so AutoRetainer stops walking and uses its fixed distance check: it tries the bell right away if within that distance, otherwise it first walks back within it."));
    }
}
