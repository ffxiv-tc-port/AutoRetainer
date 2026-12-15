using AutoRetainer.Internal;
using AutoRetainerAPI.Configuration;
using Dalamud.Game.ClientState.Objects.SubKinds;
using ECommons;
using ECommons.Automation.NeoTaskManager;
using ECommons.Automation.NeoTaskManager.Tasks;
using ECommons.Automation.UIInput;
using ECommons.ExcelServices;
using ECommons.ExcelServices.Sheets;
using ECommons.GameFunctions;
using ECommons.GameHelpers;
using ECommons.MathHelpers;
using ECommons.Throttlers;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using System.Reflection.Metadata.Ecma335;

namespace AutoRetainer.Modules.GcHandin;

internal static unsafe class GCContinuation
{
    public static readonly GCInfo Maelstrom = new(1002387, 1002388, new(92.751045f, 40.27537f, 75.468185f));
    public static readonly GCInfo ImmortalFlames = new(1002390, 1002391, new(-141.44354f, 4.109951f, -106.125496f));
    public static readonly GCInfo TwinAdder = new(1002393, 1002394, new(-67.464386f, -0.5018193f, -8.161054f));

    public static readonly uint VentureItem = 21072;

    public static bool DebugMode = false;
    public static bool DebugConf = false;

    /// <summary>
    /// Per-step configuration for the continuation chains, deliberately mirroring the one <see cref="ContinuePurchase"/> already uses.
    /// P.TaskManager defaults to abortOnTimeout:true and Abort() clears the ENTIRE queue, so under the default configuration ANY step of this chain timing out also discarded <see cref="EnableDeliveringIfPossible"/>.
    /// Skipping a step instead of killing the queue is safe here because every step is idempotent and self-checking.
    /// </summary>
    private static readonly TaskManagerConfiguration ContinuationConf = new(abortOnTimeout: false, timeLimitMS: 20000);

    public static void EnqueueInitiation(bool redeliver)
    {
        // 排進佇列而不是當場清：前一輪若還在佇列裡跑，當場清會吃掉它的紀錄。
        P.TaskManager.Enqueue(() => { ResetPurchaseLog(); LeftCityLogged = false; }, "ResetPurchaseLog", ContinuationConf);
        P.TaskManager.Enqueue(GCContinuation.WaitUntilNotOccupied, ContinuationConf);
        P.TaskManager.Enqueue(UnlessLeftCity(InteractWithShop, nameof(InteractWithShop)), nameof(InteractWithShop), ContinuationConf);
        P.TaskManager.Enqueue(BeginNewPurchase, ContinuationConf);
        P.TaskManager.Enqueue(GCContinuation.WaitUntilNotOccupied, ContinuationConf);
        if(redeliver)
        {
            P.TaskManager.Enqueue(UnlessLeftCity(InteractWithExchange, nameof(InteractWithExchange)), nameof(InteractWithExchange), ContinuationConf);
            P.TaskManager.Enqueue(UnlessLeftCity(SelectProvisioningMission, nameof(SelectProvisioningMission)), nameof(SelectProvisioningMission), ContinuationConf);
            P.TaskManager.Enqueue(UnlessLeftCity(() => GCContinuation.SelectSupplyListTab(2), "SelectSupplyListTab(2)"), "SelectSupplyListTab(2)", ContinuationConf);
            P.TaskManager.Enqueue(UnlessLeftCity(EnableDeliveringIfPossible, nameof(EnableDeliveringIfPossible)), nameof(EnableDeliveringIfPossible), ContinuationConf);
            // Without this the failure stays invisible: if the chain gets as far as here but the
            // supply list never becomes operable, Operation is left false and automatic delivery
            // just never resumes, with nothing said in chat. Runs as its own step so it reports the
            // outcome of the whole chain rather than of any single addon check.
            P.TaskManager.Enqueue(ReportIfDeliveringDidNotResume, "ReportIfDeliveringDidNotResume", ContinuationConf);
        }
    }

    // 同一次離開只記一行；每輪開頭與回到主城時清掉。只在框架執行緒上碰。
    private static bool LeftCityLogged;

    /// <summary>
    /// 人已不在所屬聯軍軍需官所在的主城＝這一輪換物品做不下去：回 <see langword="true"/>，呼叫端把這一步當作
    /// 已結束、不再操作任何視窗。不擲例外（擲了會讓 TaskManager 清掉整條佇列），也不把玩家帶回去。
    /// </summary>
    private static bool SkipBecauseLeftCity(string step)
    {
        if(AutoGCHandin.IsValidGCTerritory())
        {
            LeftCityLogged = false;
            return false;
        }
        if(!LeftCityLogged)
        {
            LeftCityLogged = true;
            LogSkippedBecauseLeftCity(step);
        }
        return true;
    }

    private static Func<bool?> UnlessLeftCity(Func<bool?> step, string name) => () => SkipBecauseLeftCity(name) ? true : step();

    private static void LogSkippedBecauseLeftCity(string step)
    {
        try
        {
            var remaining = GetPurchaseCandidates().Count(x => x.GetAmountThatCanBePurchased() > 0);
            var bought = PurchaseLog.Count == 0 ? "什麼都沒換" : string.Join("、", PurchaseLog);
            PluginLog.Information($"[GCHandin] [SealSpend] 已離開軍需官所在的主城（目前區域 {Svc.ClientState.TerritoryType}，停在「{step}」），這輪用軍票換物品跳過；還有 {remaining} 項沒換。這輪已換：{bought}；共花 {PurchaseLogSealsSpent} 軍票，剩 {AutoGCHandin.GetSeals()}。");
        }
        catch(Exception e)
        {
            PluginLog.Information($"[GCHandin] [SealSpend] 已離開軍需官所在的主城（停在「{step}」），這輪用軍票換物品跳過；剩餘項目數算不出來：{e.Message}");
        }
        finally
        {
            ResetPurchaseLog();
        }
    }

    private static void ReportIfDeliveringDidNotResume()
    {
        if(AutoGCHandin.Operation) return;
        if(!NativeLayout.SupplyListAvailable)
        {
            UnavailableNotice.ReportSupplyList(nameof(ReportIfDeliveringDidNotResume));
            return;
        }
        DuoLog.Warning(Loc.T("Could not resume automatic expert delivery after spending seals - reopen the supply list and enable it again if you want to continue."));
    }

    public static void EnqueueDeliveryClose()
    {
        // ContinuationConf for the same reason: under the default configuration CloseSupplyList failing takes
        // CloseSelectString down with it, leaving the selection window sitting on screen with no explanation.
        P.TaskManager.Enqueue(GCContinuation.CloseSupplyList, ContinuationConf);
        P.TaskManager.Enqueue(GCContinuation.CloseSelectString, ContinuationConf);
        P.TaskManager.Enqueue(GCContinuation.WaitUntilNotOccupied, ContinuationConf);
    }

    internal static bool SetVenturesExchangeAmount(int amount)
    {
        if(TryGetAddonByName<AtkUnitBase>("ShopExchangeCurrencyDialog", out var addon) && IsAddonReady(addon))
        {
            if(EzThrottler.Throttle("GC SetMaxVenturesExchange"))
            {
                // 🔴 NodeList[8] 的上界、元素、GetComponent() 的回值,三層任一取不到就回 false —— 呼叫端把 false 當成
                //    「這次還沒設定成功」而在下一個節流窗重試,與既有的「addon 尚未 ready」同語意。
                //    🔑 這裡絕不能回 true:回 true 等於謊報「數量已設好」,後面的確認步驟會照
                //    版面上的預設值(1 個)成交,使用者拿到的委託票數量會靜默地不對。
                var numericNode = Utils.GetNodeSafe(&addon->UldManager, 8);
                var numeric = numericNode == null ? null : (AtkComponentNumericInput*)numericNode->GetComponent();
                if(numeric == null)
                {
                    PluginLog.Information("ShopExchangeCurrencyDialog NodeList[8] 的數量輸入元件取不到(版面未建好或已拆除),這一輪不設定數量");
                    return false;
                }
                var sealsPer = Utils.GetCurrentlyAvailableSharedExchangeListings().SafeSelect(VentureItem)?.Seals ?? 200u;
                var maxBySeals = sealsPer > 0 ? (int)(GetAdjustedSeals() / sealsPer) : amount;
                var set = Math.Min(amount, maxBySeals);
                if(set < 1) throw new Exception($"Venture amount is too low, is {set}, expected 1 or more");
                PluginLog.Debug($"Setting {set} ventures");
                numeric->SetValue((int)set);
                return true;
            }
        }
        return false;
    }

    internal static bool? SelectExchange()
    {
        if(TryGetAddonByName<AtkUnitBase>("ShopExchangeCurrencyDialog", out var addon) && IsAddonReady(addon) && EzThrottler.Throttle("GC SelectExchange"))
        {
            var button = addon->GetComponentButtonById(17);
            if(Utils.IsButtonEnabled(button))
            {
                // 🔴 按「交換」即關窗;同一扇只按一次(與 CleanupUI 對這扇窗按取消共用同一把 key)。
                //    被擋＝這一輪沒按到,回 false 讓下一輪再來,不回 true 謊稱這一步做完。
                if(!DialogGuards.TryPressOnce("ShopExchangeCurrencyDialog", (nint)addon, "GC SelectExchange")) return false;
                (*button).ClickAddonButton(addon);
            }
            return true;
        }
        return false;
    }

    /// <remarks>
    /// 🔴 兩處「按是」都經過 <see cref="PressYesOnce"/>:同一扇確認框在它消失前只按一次。
    /// 直接按會在窗「正在關閉中」的那幾幀踩到原生 AccessViolation,詳見 <see cref="PressYesOnce"/>。
    /// </remarks>
    internal static bool? ConfirmExchange()
    {
        {
            var x = Utils.GetSpecificYesno(x => x.RemoveWhitespaces().EqualsIgnoreCaseAny(Svc.Data.GetExcelSheet<Addon>().GetRow(2436).Text.GetText().RemoveWhitespaces(), Svc.Data.GetExcelSheet<Addon>().GetRow(11502).Text.GetText().RemoveWhitespaces()));
            if(x != null && FrameThrottler.Throttle("ConfirmCannotEquip", 4))
            {
                PressYesOnce((nint)x, "ConfirmCannotEquip");
                return false;
            }
        }
        {
            var x = Utils.GetSpecificYesno(x => Lang.IsGCSealExchangeConfirm(x));
            if(x != null && EzThrottler.Throttle("GC ConfirmExchange"))
            {
                // 被封鎖時同樣回 true:這扇窗的「是」先前已經送出去了,這一步的工作確實已經完成,
                // 回 false 會讓這一步空轉到逾時。
                PressYesOnce((nint)x, "GC ConfirmExchange");
                return true;
            }
        }
        return false;
    }

    internal static bool? SelectGCExchangeVerticalTab(int which)
    {
        if(!which.InRange(0, 3, false)) throw new ArgumentOutOfRangeException(nameof(which));
        if(TryGetAddonByName<AtkUnitBase>("GrandCompanyExchange", out var addon) && IsAddonReady(addon) && EzThrottler.Throttle("GC SelectGCExchangeVerticalTab"))
        {
            // 🔴 fail-closed：取不到按鈕就回 false（＝這一輪沒做成，下一幀重試），
            //    不能回 true（會讓流程以為分頁已經切好而繼續往下走），
            //    更不能回 null —— NeoTaskManager 的 bool? 是三態，null 是 Abort，會把整條佇列清掉。
            //    這與外層 addon 還沒就緒時走的那條 return false 是同一個語意。
            if(!Utils.TryGetRadioButtonById(addon, (uint)(37 + which), out var button)) return false;
            // 分頁鈕按下窗不關:帶參數組,同一扇窗對不同分頁各准按一次;同一分頁 15 幀內不重送。
            if(!DialogGuards.TryPressOnce("GrandCompanyExchange", (nint)addon, "GC SelectGCExchangeVerticalTab", $"VTab{which}", escapeIsRoutine: true)) return false;
            button->ClickRadioButton(addon);
            return true;
        }
        return false;
    }

    internal static bool? SelectGCExchangeHorizontalTab(int which)
    {
        if(!which.InRange(0, 4, false)) throw new ArgumentOutOfRangeException(nameof(which));
        if(TryGetAddonByName<AtkUnitBase>("GrandCompanyExchange", out var addon) && IsAddonReady(addon) && EzThrottler.Throttle("GC SelectGCExchangeHorizontalTab"))
        {
            // fail-closed：取不到就當「這一輪沒切成」重試（回 false），不是 Abort。
            if(!Utils.TryGetRadioButtonById(addon, (uint)(44 + which), out var button)) return false;
            if(!DialogGuards.TryPressOnce("GrandCompanyExchange", (nint)addon, "GC SelectGCExchangeHorizontalTab", $"HTab{which}", escapeIsRoutine: true)) return false;
            button->ClickRadioButton(addon);
            return true;
        }
        return false;
    }

    internal static GCInfo? GetGCInfo()
    {
        if(PlayerState.Instance()->GrandCompany == 1) return Maelstrom;
        if(PlayerState.Instance()->GrandCompany == 2) return TwinAdder;
        if(PlayerState.Instance()->GrandCompany == 3) return ImmortalFlames;
        return null;
    }

    /// <summary>軍銜是否足以籌備稀有品。門檻 6 沿用上游 PunishXIV/AutoRetainer，台服沒有另外實測。</summary>
    public static bool IsGCRankSufficientForExpertExchange()
    {
        return AutoGCHandin.GetRank() >= 6;
    }

    internal static bool? InteractWithExchange()
    {
        return InteractWithDataID(GetGCInfo().Value.ExchangeDataID);
    }

    internal static bool? InteractWithShop()
    {
        return InteractWithDataID(GetGCInfo().Value.ShopDataID);
    }

    private static bool? InteractWithDataID(uint dataID)
    {
        if(Svc.Targets.Target != null)
        {
            if(Player.IsAnimationLocked) return false;
            var t = Svc.Targets.Target;
            if(t.IsTargetable && t.BaseId == dataID && Vector3.Distance(Player.Object.Position, t.Position) < 10f && !IsOccupied() && EzThrottler.Throttle("GCInteract"))
            {
                TargetSystem.Instance()->InteractWithObject(Svc.Targets.Target.Struct(), false);
                return true;
            }
        }
        else
        {
            foreach(var t in Svc.Objects)
            {
                if(t.IsTargetable && t.BaseId == dataID && Vector3.Distance(Player.Object.Position, t.Position) < 10f && !IsOccupied() && EzThrottler.Throttle("GCSetTarget"))
                {
                    Svc.Targets.Target = t;
                    return false;
                }
            }
        }
        return false;
    }

    internal static bool? WaitUntilNotOccupied()
    {
        return !IsOccupied();
    }

    internal static bool? SelectProvisioningMission()
    {
        if(TryGetAddonByName<AddonSelectString>("SelectString", out var addon) && IsAddonReady(&addon->AtkUnitBase))
        {
            if(EzThrottler.Throttle("SelectProvisioningMission") && Utils.TrySelectSpecificEntry(Svc.Data.GetExcelSheet<QuestDialogueText>(name: "custom/000/ComDefGrandCompanyOfficer_00073").GetRow(69).Value.GetText()))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool? SelectSupplyListTab(int which)
    {
        if(!which.InRange(0, 3, false)) throw new ArgumentOutOfRangeException(nameof(which));
        if(TryGetAddonByName<AtkUnitBase>("GrandCompanySupplyList", out var addon) && IsAddonReady(addon) && EzThrottler.Throttle("GC SelectGCExpertDelivery"))
        {
            // fail-closed：取不到就當「這一輪沒切成」重試（回 false），不是 Abort。
            if(!Utils.TryGetRadioButtonById(addon, (uint)(11 + which), out var button)) return false;
            if(!DialogGuards.TryPressOnce("GrandCompanySupplyList", (nint)addon, "GC SelectSupplyListTab", $"Tab{which}", escapeIsRoutine: true)) return false;
            button->ClickRadioButton(addon);
            return true;
        }
        return false;
    }

    internal static bool? EnableDeliveringIfPossible()
    {
        // 不可用時當作「這一步做完了」往下走，由下一步說明原因；回 false 只會空等到逾時。
        if(!NativeLayout.SupplyListAvailable) return true;
        if(TryGetAddonByName<AtkUnitBase>("GrandCompanySupplyList", out var addon) && IsAddonReady(addon) && EzThrottler.Throttle("GC EnableDeliveringIfPossible"))
        {
            if(AutoGCHandin.Overlay.DrawConditions() && AutoGCHandin.Overlay.Allowed)
            {
                AutoGCHandin.Operation = true;
                return true;
            }
        }
        return false;
    }

    public static int GetTab(this GCExchangeCategoryTab cat)
    {
        return cat switch
        {
            GCExchangeCategoryTab.Materiel => 2,
            GCExchangeCategoryTab.Weapons => 0,
            GCExchangeCategoryTab.Armor => 1,
            GCExchangeCategoryTab.Materials => 3,
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    internal static bool? CloseSupplyList()
    {
        if(TryGetAddonByName<AtkUnitBase>("GrandCompanySupplyList", out var addon) && IsAddonReady(addon) && EzThrottler.Throttle("GC CloseSupplyList"))
        {
            // 🔴 關窗即關;同一扇只送一次(關閉中的窗三關全過,再送就是 AVE)。
            if(!DialogGuards.TryPressOnce("GrandCompanySupplyList", (nint)addon, "GC CloseSupplyList")) return false;
            Callback.Fire(addon, true, -1);
            return true;
        }
        return false;
    }

    internal static bool? CloseSelectString()
    {
        if(TryGetAddonByName<AtkUnitBase>("SelectString", out var addon) && IsAddonReady(addon) && EzThrottler.Throttle("GC CloseSelectString"))
        {
            if(!DialogGuards.TryPressOnce("SelectString", (nint)addon, "GC CloseSelectString")) return false;
            Callback.Fire(addon, true, -1);
            return true;
        }
        return false;
    }

    internal static bool? CloseExchange()
    {
        if(TryGetAddonByName<AtkUnitBase>("GrandCompanyExchange", out var addon) && IsAddonReady(addon) && EzThrottler.Throttle("GC GrandCompanyExchange"))
        {
            if(!DialogGuards.TryPressOnce("GrandCompanyExchange", (nint)addon, "GC CloseExchange")) return false;
            Callback.Fire(addon, true, -1);
            return true;
        }
        return false;
    }

    public static uint GetAdjustedSeals()
    {
        var plan = Utils.GetGCExchangePlanWithOverrides();
        var max = AutoGCHandin.GetMaxSeals();
        return (uint)Math.Max(0, AutoGCHandin.GetSeals() - Math.Min(plan.GetRemainingSeals(max), max - 20000));
    }

    public static uint GetAdjustedMaxSeals()
    {
        var max = AutoGCHandin.GetMaxSeals();
        return (uint)(max - Utils.GetGCExchangePlanWithOverrides().GetRemainingSeals(max));
    }

    internal static bool? OpenSeals()
    {

        if(TryGetAddonByName<AtkUnitBase>("GrandCompanyExchange", out var addon) && IsAddonReady(addon) && AutoGCHandin.IsValidGCTerritory())
        {
            // 清單只讀一次：Items 每次存取都重建整份，放在迴圈條件裡等於每一列重建兩次。
            var items = new ReaderGrandCompanyExchange(addon).Items;
            for(var i = 0; i < items.Count; i++)
            {
                var itemInfo = items[i];
                if(itemInfo.ItemID == 21072)
                {
                    var currentRank = AutoGCHandin.GetRank();
                    if(currentRank >= itemInfo.RankReq && GetAdjustedSeals() >= itemInfo.Seals)
                    {
                        // 兌換窗按下不關(開出 ShopExchangeCurrencyDialog):帶參數組。
                        if(FrameThrottler.Throttle("GCCont.OpenItem", 20)
                            && DialogGuards.TryPressOnce("GrandCompanyExchange", (nint)addon, "GC OpenSeals", $"Open{i}", escapeIsRoutine: true))
                        {
                            Callback.Fire(addon, true, 0, i, 1, Callback.ZeroAtkValue, currentRank >= itemInfo.RankReq, itemInfo.OpenCurrencyExchange, itemInfo.ItemID, itemInfo.IconID, itemInfo.Seals);
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    public static uint GetAmountThatCanBePurchased(this GCExchangeItem item, bool potential = false)
    {
        var meta = Utils.GetCurrentlyAvailableSharedExchangeListings().SafeSelect(item.ItemID);
        if(meta == null) return 0;
        if(AutoGCHandin.GetRank() < meta.MinPurchaseRank) return 0;
        var potentialSeals = GetAdjustedMaxSeals() - 5000;
        if(GetAdjustedSeals() < meta.Seals)
        {
            if(potential)
            {
                var maxSeals = potentialSeals; //buffer
                if(maxSeals < meta.Seals) return 0;
            }
            else
            {
                return 0;
            }
        }

        var cnt = InventoryManager.Instance()->GetInventoryItemCount(meta.ItemID);

        var targetQuantity = item.QuantitySingleTime == 0 ? item.Quantity - cnt : item.QuantitySingleTime;
        if(targetQuantity <= 0) return 0;
        if(meta.ItemID == VentureItem)
        {
            var canBuy = (uint)(65000 - InventoryManager.Instance()->GetInventoryItemCount(VentureItem));
            canBuy = Math.Min(canBuy, (potential ? potentialSeals : GetAdjustedSeals()) / meta.Seals);
            return (uint)Math.Min(canBuy, targetQuantity);
        }

        var canFit = Utils.GetAmountThatCanFit(Utils.PlayerInvetories, meta.ItemID, false);
        if(canFit == 0)
        {
            if(!potential)
            {
                return 0;
            }
            else
            {
                if(!DoesInventoryHaveDeliverableItem())
                {
                    return 0;
                }
            }
        }
        canFit = Math.Min(canFit, (uint)targetQuantity);
        canFit = Math.Min(canFit, 99);
        canFit = Math.Min(canFit, meta.Data.StackSize);
        canFit = Math.Min(canFit, (potential ? potentialSeals : GetAdjustedSeals()) / meta.Seals);
        if(meta.Data.IsUnique)
        {
            canFit = Math.Min(canFit, 1);
            if(cnt > 0) return 0;
        }
        return canFit;
    }

    /// <remarks>
    /// 讀不到的容器／格位一律跳過，也就是**只可能少報不可能多報**。呼叫端都拿 <c>false</c>
    /// 去走「不做事」（不兌換／不出發），少報一律讓判斷倒向「不做事」。
    /// ⚠️ 解參考 null 在 .NET Core 是 corrupted-state exception，try/catch 攔不到，只能靠事前檢查。
    /// </remarks>
    /// <param name="types">要掃的容器；<see langword="null"/>＝只掃背包（預設）。</param>
    public static bool DoesInventoryHaveDeliverableItem(InventoryType[] types = null)
    {
        types ??= Utils.PlayerInvetories;
        foreach(var x in types)
        {
            var inv = InventoryManager.Instance()->GetInventoryContainer(x);
            if(inv == null) continue;
            for(var i = 0; i < inv->GetSize(); i++)
            {
                var item = inv->GetInventorySlot(i);
                if(item == null) continue;
                if(item->ItemId == 0 || Data.GetIMSettings().IMProtectList.Contains(item->ItemId)) continue;
                // ⚠️ data 必須在 ItemId == 0 的早退之後才取值：ExcelItemHelper.Get 對未知 ID 回 null，
                // 不判空就讀 data.Value 會丟 InvalidOperationException。
                var data = ExcelItemHelper.Get(item->ItemId);
                if(data == null) continue;
                if(!data.Value.ItemUICategory.RowId.EqualsAny([.. Utils.ArmorsUICategories, .. Utils.WeaponsUICategories])) continue;
                if(!data.Value.GetRarity().EqualsAny(ItemRarity.Green, ItemRarity.Pink, ItemRarity.Blue)) continue;
                if(data.Value.Desynth == 0) continue;
                return true;
            }
        }
        return false;
    }

    public static bool PurchaseItem(this GCExchangeItem item)
    {
        if(SkipBecauseLeftCity(nameof(PurchaseItem))) return true;
        var meta = Utils.GetCurrentlyAvailableSharedExchangeListings()[item.ItemID];
        var amount = item.GetAmountThatCanBePurchased();
        if(TryGetAddonByName<AtkUnitBase>("GrandCompanyExchange", out var addon) && IsAddonReady(addon) && AutoGCHandin.IsValidGCTerritory())
        {
            var reader = new ReaderGrandCompanyExchange(addon);
            if(reader.RankTab != meta.Rank)
            {
                if(Utils.GenericThrottle)
                {
                    if(CleanupUI()) return false;
                    SelectGCExchangeVerticalTab((int)meta.Rank);
                }
                return false;
            }
            else
            {
                var items = reader.Items;
                for(var i = 0; i < items.Count; i++)
                {
                    var itemInfo = items[i];
                    if(itemInfo.ItemID == meta.ItemID)
                    {
                        var canPurchase = AutoGCHandin.GetRank() >= itemInfo.RankReq;
                        var adjustedAmount = itemInfo.Stackable ? amount : 1;
                        var currentSealsCount = AutoGCHandin.GetSeals();
                        if(itemInfo.ItemID == VentureItem)
                        {
                            if(Utils.GenericThrottle && EzThrottler.Throttle("GCBuy"))
                            {
                                if(CleanupUI()) return false;
                                // 兌換窗按下不關(開出兌換數量框/確認框):帶參數組,同一列 15 幀內不重送。
                                if(!DialogGuards.TryPressOnce("GrandCompanyExchange", (nint)addon, "GC PurchaseItem", $"Buy{i}", escapeIsRoutine: true)) return false;
                                if(!DebugConf)
                                {
                                    Callback.Fire(addon, true, 0, i, 1, Callback.ZeroAtkValue, canPurchase, itemInfo.OpenCurrencyExchange, itemInfo.ItemID, itemInfo.IconID, itemInfo.Seals);
                                }
                                else
                                {
                                    DuoLog.Information($"Purchasing {i}'th item {itemInfo.Name} (venture)");
                                }
                                ContinuePurchase(meta, amount, currentSealsCount, item);
                                return true;
                            }
                        }
                        else
                        {
                            if(Utils.GenericThrottle && EzThrottler.Throttle("GCBuy"))
                            {
                                if(CleanupUI()) return false;
                                if(!DialogGuards.TryPressOnce("GrandCompanyExchange", (nint)addon, "GC PurchaseItem", $"Buy{i}", escapeIsRoutine: true)) return false;
                                if(!DebugConf)
                                {
                                    Callback.Fire(addon, true, 0, i, adjustedAmount, Callback.ZeroAtkValue, canPurchase, itemInfo.OpenCurrencyExchange, Callback.ZeroAtkValue, Callback.ZeroAtkValue, Callback.ZeroAtkValue);
                                }
                                else
                                {
                                    DuoLog.Information($"Purchasing {i}'th item {itemInfo.Name}");
                                }
                                ContinuePurchase(meta, amount, currentSealsCount, item);
                                return true;
                            }
                        }
                        return false;
                    }
                }
                if(Utils.GenericThrottle)
                {
                    if(CleanupUI()) return false;
                    SelectGCExchangeHorizontalTab(meta.Category.GetTab());
                }
            }
        }
        return false;
    }

    public static void ContinuePurchase(this GCExchangeListingMetadata listing, uint itemCount, uint sealsCount, GCExchangeItem exchangeItem)
    {
        TaskManagerConfiguration conf = new(abortOnTimeout: false, timeLimitMS: 5000);
        List<TaskManagerTask> tasks = [];
        if(listing.ItemID == VentureItem)
        {
            // 跳過時回 true＝「這一步結束」，不是「數量已設好」：後面兩步也同樣跳過，不會照預設數量成交。
            tasks.Add(new(() => SkipBecauseLeftCity("GCPurchase.SetVenturesAmount") || SetVenturesExchangeAmount((int)itemCount), "GCPurchase.SetVenturesAmount", conf));
            tasks.Add(new(UnlessLeftCity(SelectExchange, nameof(SelectExchange)), nameof(SelectExchange), conf));
        }
        tasks.Add(new(UnlessLeftCity(ConfirmExchange, nameof(ConfirmExchange)), nameof(ConfirmExchange), conf));
        tasks.Add(new(() => SkipBecauseLeftCity("GCPurchase.WaitSealsSpent") || AutoGCHandin.GetSeals() < sealsCount, "GCPurchase.WaitSealsSpent", conf));
        tasks.Add(new(() =>
        {
            var newSeals = AutoGCHandin.GetSeals();
            var spent = sealsCount > newSeals ? sealsCount - newSeals : 0u;
            var purchased = listing.Seals > 0 ? spent / listing.Seals : 0u;
            exchangeItem.QuantitySingleTime = (int)Math.Max(0, exchangeItem.QuantitySingleTime - purchased);
            NotePurchase(listing.ItemID, purchased, spent);
        }, "GCPurchase.UpdateRemainingQuantity", conf));
        tasks.Add(new FrameDelayTask(4));
        tasks.Add(new(BeginNewPurchase));
        P.TaskManager.InsertMulti([.. tasks]);
    }

    public static void BeginNewPurchase()
    {
        if(SkipBecauseLeftCity(nameof(BeginNewPurchase))) return;
        var next = GetNextPurchaseListing();
        if(next != null)
        {
            P.TaskManager.Insert(next.PurchaseItem);
        }
        else
        {
            LogPurchaseSummary();
            P.TaskManager.Insert(CloseExchange);
        }
    }

    // 診斷：一次兌換（EnqueueInitiation 到 CloseExchange）買了什麼。只在框架執行緒上碰。
    private static readonly List<string> PurchaseLog = [];
    private static uint PurchaseLogSealsSpent;
    /// <summary>單調遞增、不歸零；稀有品繳交循環取差值，把這一輪中途花掉的軍票加回軍票增量。</summary>
    internal static long SealsSpentTotal;

    private static void NotePurchase(uint itemId, uint purchased, uint spent)
    {
        PurchaseLog.Add($"{ExcelItemHelper.GetName(itemId)}(id {itemId})×{purchased}/{spent} 軍票");
        PurchaseLogSealsSpent += spent;
        SealsSpentTotal += spent;
    }

    private static void LogPurchaseSummary()
    {
        try
        {
            var bought = PurchaseLog.Count == 0 ? "什麼都沒買" : string.Join("、", PurchaseLog);
            // 解釋「為什麼停在這裡」：第一個「現在買不起、但軍票夠時買得起」的項目會讓 GetNextPurchaseListing 提早回 null。
            var blockedBy = "無";
            List<GCExchangeItem> items = [.. Utils.GetGCExchangePlanWithOverrides().Items, new(VentureItem, 65000)];
            foreach(var l in items)
            {
                if(l.GetAmountThatCanBePurchased() == 0 && l.GetAmountThatCanBePurchased(true) > 0)
                {
                    blockedBy = $"{ExcelItemHelper.GetName(l.ItemID)}(id {l.ItemID})";
                    break;
                }
            }
            PluginLog.Information($"[GCHandin] [SealSpend] 這次兌換：{bought}；共花 {PurchaseLogSealsSpent} 軍票，剩 {AutoGCHandin.GetSeals()}/{AutoGCHandin.GetMaxSeals()}（計畫保留 {Utils.GetGCExchangePlanWithOverrides().GetRemainingSeals(AutoGCHandin.GetMaxSeals())}，可動用 {GetAdjustedSeals()}）；探險幣 {InventoryManager.Instance()->GetInventoryItemCount(VentureItem)}；卡在 {blockedBy}；本趟軍票上限中斷第 {AutoGCHandin.SealCapPauses} 次。");
        }
        catch(Exception e)
        {
            PluginLog.Information($"[GCHandin] [SealSpend] 診斷失敗（不影響兌換）：{e.Message}");
        }
        finally
        {
            ResetPurchaseLog();
        }
    }

    // 兌換被手動停止或中途中止時不會走到 LogPurchaseSummary，下一輪開頭也要清。
    private static void ResetPurchaseLog()
    {
        PurchaseLog.Clear();
        PurchaseLogSealsSpent = 0;
    }

    private static List<GCExchangeItem> GetPurchaseCandidates() => [.. Utils.GetGCExchangePlanWithOverrides().Items, new(VentureItem, 65000)];

    public static GCExchangeItem GetNextPurchaseListing()
    {
        List<GCExchangeItem> items = [.. Utils.GetGCExchangePlanWithOverrides().Items, new(VentureItem, 65000)];
        foreach(var l in items)
        {
            var amt = l.GetAmountThatCanBePurchased();
            if(amt > 0)
            {
                return l;
            }
            else if(l.GetAmountThatCanBePurchased(true) > 0)
            {
                return null;
            }
        }
        return null;
    }

    // 「這扇窗已經按過了」的記號集中在 Helpers/DialogGuards.cs(以窗名為 key,不分按的是取消還是「是」,
    // 也不分是哪個模組按的),解除點在 DialogGuards.Tick。
    // 🔴 守衛的機制只在那裡有一份;不要在這裡再長一份副本。

    /// <remarks>
    /// 🔴 兩處「按取消」都經過 <see cref="DialogGuards.TryCancelDialogOnce"/>:窗被按下之後有
    /// 「正在關閉中」的幾幀,此時再送一次 callback 就是攔不到的原生 AccessViolation。
    /// 呼叫端的 <see cref="Utils.GenericThrottle"/> 不是防護(它記的是「上次動作在哪一幀」,不是「這扇窗已經按過」)。
    /// 記號在 <see cref="DialogGuards"/>。回 <see langword="true"/> 代表「這一輪呼叫端不要再往下走」——
    /// 涵蓋「剛按了取消」與「按過了、窗還在關閉中」兩種情形,兩者對呼叫端的意義相同(畫面上還有擋路的窗)。
    /// </remarks>
    public static bool CleanupUI()
    {
        if(DialogGuards.TryCancelDialogOnce("SelectYesno")) return true;
        if(DialogGuards.TryCancelDialogOnce("ShopExchangeCurrencyDialog")) return true;
        return false;
    }

    /// <summary>
    /// 按下某一扇 SelectYesno 的「是」,但同一扇窗只按一次 —— 與 <see cref="DialogGuards.TryCancelDialogOnce"/>
    /// 同一套機制,差別只在按的是「是」而不是取消。
    /// </summary>
    /// <remarks>
    /// 🔴 危險形狀與取消那邊完全相同(見 <see cref="CleanupUI"/>)。
    /// 不在這裡再檢查一次 <c>IsReady</c>：呼叫端是用 Utils.GetSpecificYesno 取得這扇窗的，那裡已經驗過。
    /// </remarks>
    private static void PressYesOnce(nint addon, string label)
    {
        if(!DialogGuards.TryPressOnce("SelectYesno", addon, label)) return;
        new AddonMaster.SelectYesno(addon).Yes();
    }
}
