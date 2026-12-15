using AutoRetainer.Modules.GcHandin;
using AutoRetainer.Modules.Voyage;
using AutoRetainer.Scheduler.Tasks;
using ECommons.Automation.UIInput;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Memory;
using AtkValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace AutoRetainer.Modules;

internal static unsafe class BailoutManager
{
    internal static bool SimulateStuckOnQuit = false;
    internal static bool SimulateStuckOnVoyagePanel = false;
    internal static long NoSelectString = long.MaxValue;
    internal static long CharaSelectStuck = long.MaxValue;
    internal static bool IsLogOnTitleEnabled = false;

    /// <summary>標題畫面自動登入的節流鍵；脫困動作之後會被推到一分鐘後，期間不要送登入。</summary>
    internal const string LoginCooldownKey = "MultiModeAfkOnTitleLogin";

    /// <summary>本次載入後的登出事件數；用來分辨「新的一次登出」。只在框架執行緒讀寫。</summary>
    internal static int LogoutCount { get; private set; }

    // 上一次登出與連線錯誤視窗的診斷狀態。位址只拿來比對是不是同一扇，從不解參考。
    private static long LastLogoutAt;
    private static int LastLogoutType;
    private static int LastLogoutCode;
    private static nint DialogueSeenAddr;
    private static long DialogueSeenAt;
    private static int DialoguePresses;

    /// <summary>訂閱 <c>IClientState.Logout</c>；插件卸載時退訂。</summary>
    internal static void OnLogout(int type, int code)
    {
        LastLogoutAt = Environment.TickCount64;
        LastLogoutType = type;
        LastLogoutCode = code;
        LogoutCount++;
        DialogueSeenAddr = 0;
    }

    /// <summary>上一次登出是一般登出（使用者或插件送的登出），不是斷線；本次載入後沒有登出事件＝false。只在框架執行緒讀。</summary>
    internal static bool LastLogoutWasNormal => LastLogoutAt != 0 && LastLogoutType == 0 && LastLogoutCode == 10000;

    /// <summary>上一次登出的種類；<see cref="LogoutCount"/> 是 0 時沒有意義。</summary>
    internal static LogoutKind LastLogoutKind => ReconnectTracker.Classify(LastLogoutType, LastLogoutCode);

    /// <summary>給使用者看的「種類/代碼」。</summary>
    internal static string LastLogoutCodeText => $"{LastLogoutType}/{LastLogoutCode}";

    internal static string DescribeLastLogout() => LastLogoutAt == 0
        ? "none since load"
        : $"type {LastLogoutType} code {LastLogoutCode}, {Environment.TickCount64 - LastLogoutAt}ms ago";

    internal static void Tick()
    {
        if(C.EnableBailout)
        {
            if(SchedulerMain.PluginEnabled || (MultiMode.Enabled && VoyageUtils.IsInVoyagePanel()))
            {
                if(!Utils.IsBusy && !VoyageScheduler.Enabled && TryGetAddonByName<AtkUnitBase>("SelectString", out var addon) && IsAddonReady(addon))
                {
                    if(Environment.TickCount64 - NoSelectString > C.BailoutTimeout * 1000)
                    {
                        // 🔴 BailoutTimeout 沒有下界(設 0 時每個 GenericThrottle 窗都可重按關閉中的窗):同一扇只送一次,
                        //    與 TrySelectSpecificEntry 共用 SelectString 那把 key。
                        if(Utils.GenericThrottle && DialogGuards.TryPressOnce("SelectString", (nint)addon, "Bailout.CloseSelectString"))
                        {
                            DuoLog.Warning($"[Bailout] Closing stuck SelectString window");
                            Callback.Fire(addon, true, -1);
                            NoSelectString = Environment.TickCount64;
                        }
                    }
                }
                else
                {
                    NoSelectString = Environment.TickCount64;
                }
            }

            if(!Svc.ClientState.IsLoggedIn && C.EnableCharaSelectBailout)
            {
                if(MultiMode.Enabled || GCExpertDeliveryLoop.WantsLoginBailout)
                {
                    // AgentLobby 取得器合法回 null；下面會讀 lobby->AgentInterface / TemporaryLocked。
                    // 拿不到就整段條件不成立 ⇒ 走 else 分支重設卡住計時，等於「這一輪不脫困」，
                    // 不會拿 null 去解參考。
                    var lobby = AgentLobby.Instance();
                    // 忙不忙排在視窗判斷之後（要走一次 Lifestream IPC），但仍在讀 lobby 之前：讀 lobby 的條件與原本相同。
                    if(lobby != null && !TryGetAddonByName<AtkUnitBase>("SelectOk", out _) && TryGetAddonByName<AtkUnitBase>("_CharaSelectReturn", out var addon) && IsAddonReady(addon) && !Utils.IsBusy && (!lobby->AgentInterface.IsAgentActive() || !lobby->TemporaryLocked))
                    {
                        if(Environment.TickCount64 - CharaSelectStuck > 10 * 1000)
                        {
                            if(Utils.GenericThrottle)
                            {
                                DuoLog.Warning($"[Bailout] Backing out of CharaSelect");
                                addon->GetComponentButtonById(4)->ClickAddonButton(addon);
                                CharaSelectStuck = Environment.TickCount64;
                                NoteLoginBailout();
                            }
                        }
                    }
                    else
                    {
                        CharaSelectStuck = Environment.TickCount64;
                    }
                }
                else
                {
                    IsLogOnTitleEnabled = false;
                    CharaSelectStuck = long.MaxValue;
                }
            }

            if(!Svc.ClientState.IsLoggedIn && C.ResolveConnectionErrors && Utils.GetRemainingSessionMiliSeconds() > 10 * 60 * 1000 && (MultiMode.Enabled || GCExpertDeliveryLoop.WantsLoginBailout))
            {
                if(TryGetAddonByName<AtkUnitBase>("Dialogue", out var addon) && IsAddonReady(addon))
                {
                    if(DialogueSeenAddr != (nint)addon)
                    {
                        DialogueSeenAddr = (nint)addon;
                        DialogueSeenAt = Environment.TickCount64;
                        DialoguePresses = 0;
                    }
                    if(EzThrottler.Throttle("ClickDialogueOk", 10000))
                    {
                        // 診斷失敗不可擋住後面的按鍵。
                        try { LogDialoguePress(addon); }
                        catch(Exception e) { PluginLog.Information($"[Bailout] 連線錯誤視窗診斷失敗：{e.GetType().Name} {e.Message}"); }
                        addon->GetComponentButtonById(4)->ClickAddonButton(addon);
                        NoteLoginBailout();
                    }
                }
                else
                {
                    DialogueSeenAddr = 0;
                }
            }
        }
    }

    private static void NoteLoginBailout()
    {
        EzThrottler.Throttle(LoginCooldownKey, 60000, true);
        // 這個旗標只給多角色模式用；繳交循環自己重送換角，不留下它，以免之後開多角色模式時被當成「在標題等登入」。
        if(MultiMode.Enabled) IsLogOnTitleEnabled = true;
    }

    private static void LogDialoguePress(AtkUnitBase* addon)
    {
        DialoguePresses++;
        var now = Environment.TickCount64;
        string cause;
        if(LastLogoutAt == 0)
        {
            cause = "本次載入後沒有登出事件";
        }
        else
        {
            var kind = LastLogoutWasNormal
                ? "一般登出、之後沒有斷線事件＝標題畫面登入階段出錯（推斷）"
                : "非一般登出（斷線等）";
            cause = $"上一次登出事件 type {LastLogoutType}／code {LastLogoutCode}、{(now - LastLogoutAt) / 1000.0:F1} 秒前＝{kind}";
        }
        PluginLog.Information($"[Bailout] 連線錯誤視窗（Dialogue）按下確定：同一扇第 {DialoguePresses} 次、視窗出現後 {(now - DialogueSeenAt) / 1000.0:F1} 秒；視窗文字：{ReadDialogueText(addon)}；前因：{cause}；{TaskChangeCharacter.DescribeStartClicks()}");
    }

    /// <summary>同一幀內讀：先掃文字節點（節點自有 NodeText），沒有再收帶 Managed 旗標的字串型 AtkValues；都沒有回「讀不到」。</summary>
    private static string ReadDialogueText(AtkUnitBase* addon)
    {
        var parts = new List<string>();
        var uld = &addon->UldManager;
        for(var i = 0; i < uld->NodeListCount; i++)
        {
            if(Utils.TryGetNodeText(uld, i, out var s) && !string.IsNullOrWhiteSpace(s)) parts.Add($"[節點{i}]{s}");
        }
        if(parts.Count == 0 && addon->AtkValues != null)
        {
            for(var i = 0; i < addon->AtkValuesCount; i++)
            {
                var v = addon->AtkValues[i];
                // 非 Managed 的字串指向遊戲的暫存緩衝區，可能已釋放；讀到未對應頁＝攔不到的 AVE，一律不讀。
                if((v.Type & AtkValueType.Managed) == 0) continue;
                if(AtkValueGuard.BaseType(v.Type) is not (AtkValueType.String or AtkValueType.String8) || v.String.Value == null) continue;
                var s = MemoryHelper.ReadSeStringNullTerminated((nint)v.String.Value).TextValue;
                if(!string.IsNullOrWhiteSpace(s)) parts.Add($"[值{i}]{s}");
            }
        }
        if(parts.Count == 0) return "讀不到";
        var text = string.Join(" | ", parts).ReplaceLineEndings(" ");
        return text.Length > 400 ? text[..400] + "…" : text;
    }
}
