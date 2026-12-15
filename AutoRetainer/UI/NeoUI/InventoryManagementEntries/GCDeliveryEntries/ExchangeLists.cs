using AutoRetainerAPI.Configuration;
using ECommons.Configuration;
using ECommons.ExcelServices;
using Lumina.Excel.Sheets;
using System.Numerics;
using GrandCompany = ECommons.ExcelServices.GrandCompany;
using GrandCompanyRank = Lumina.Excel.Sheets.GrandCompanyRank;

namespace AutoRetainer.UI.NeoUI.InventoryManagementEntries.GCDeliveryEntries;
public sealed unsafe class ExchangeLists : InventoryManagemenrBase
{
    private ImGuiEx.RealtimeDragDrop<GCExchangeItem> DragDrop = new("GCELDD", x => x.ID);
    public override string Name { get; } = Loc.T("Grand Company Delivery/Exchange Lists");
    private GCExchangeCategoryTab? SelectedCategory = null;
    private GCExchangeCategoryTab? SelectedCategory2 = null;
    private GCExchangeRankTab? SelectedRank = null;
    private Guid SelectedPlanGuid = Guid.Empty;

    public override int DisplayPriority => -5;

    // 物品名稱逐列逐幀都要用；表在插件存活期間不變、取表語言固定是客戶端語言，所以只以物品 ID 當鍵。只在繪製執行緒上用。
    private static readonly Dictionary<uint, string> ItemNameText = [];

    internal static string GetItemNameText(GCExchangeListingMetadata meta)
    {
        if(!ItemNameText.TryGetValue(meta.ItemID, out var name))
        {
            name = meta.Data.Name.GetText();
            ItemNameText[meta.ItemID] = name;
        }
        return name;
    }

    // 以下是每幀不配置用的快取，只在繪製執行緒用。InputWithRightButtonsArea 的委派建一次，畫的那一刻從欄位取這一幀的計畫與儲存鍵。
    private GCExchangePlan DrawnSelectedPlan;
    private GCExchangePlan DrawnPlan;
    private Guid DrawnKeysFor;
    private string DrawnPlanId;
    private string DrawnFilterKey = "", DrawnOnlySelKey = "", DrawnFilter2Key = "";
    private readonly System.Action PlanSelectInput, PlanSelectButtons, PlanSettingsInput, PlanSettingsButtons, FilterInput, FilterButtons;

    private static readonly GrandCompany[] GrandCompanies = [.. Enum.GetValues<GrandCompany>().Where(x => x != GrandCompany.Unemployed)];
    private static readonly string[] GrandCompanyNames = [.. GrandCompanies.Select(x => $"{x}")];
    private static string UnavailableSuffix;
    private static readonly string[] GrandCompanyUnavailableNames = new string[GrandCompanies.Length];
    private static readonly string IconCheck = FontAwesomeIcon.Check.ToIconString();
    private static readonly string IconWarning = FontAwesomeIcon.ExclamationTriangle.ToIconString();
    private static string SealsByCapSource, SealsByCapLabel;
    private readonly string[] HeaderSources = new string[5];
    private string[] Headers = [];

    private sealed class RowTexts
    {
        internal uint Level, Seals;
        internal GCExchangeCategoryTab Category;
        internal string LevelText, SealsText, CategoryText;
    }
    private static readonly Dictionary<uint, RowTexts> RowTextCache = [];

    public ExchangeLists()
    {
        PlanSelectInput = DrawPlanSelectInput;
        PlanSelectButtons = DrawPlanSelectButtons;
        PlanSettingsInput = DrawPlanSettingsInput;
        PlanSettingsButtons = DrawPlanSettingsButtons;
        FilterInput = DrawFilterInput;
        FilterButtons = DrawFilterButtons;
    }

    // ＝FirstOrDefault(x => x.GUID == guid)，不建閉包。
    private static GCExchangePlan FindPlan(Guid guid)
    {
        foreach(var x in C.AdditionalGCExchangePlans)
        {
            if(x.GUID == guid) return x;
        }
        return null;
    }

    public override void Draw()
    {
        foreach(var x in C.AdditionalGCExchangePlans)
        {
            if(x.GUID == Guid.Empty) x.GUID = Guid.NewGuid();
        }
        ImGuiEx.TextWrapped(Loc.T("""
            Select the items to be purchased automatically during Grand Company Expert Delivery operations.
            Purchase Logic:
            - The system will attempt to purchase the first available item from the list.
            - Purchases will continue until the quantity of that item in your inventory reaches the specified target amount.
            If no listed items are available for purchase, or they cannot fit into your inventory:
            - The system will purchase Ventures instead.
            - Venture purchases will continue until your Venture count reaches 65,000.
            Once the Venture cap is reached and no other purchases are possible:
            - Any excess Grand Company Seals will be discarded.
            """));

        var selectedPlan = FindPlan(SelectedPlanGuid);
        DrawnSelectedPlan = selectedPlan;
        ImGuiEx.InputWithRightButtonsArea("AutoRetainerGCExchangePlanSelect", PlanSelectInput, PlanSelectButtons);

        if(SelectedPlanGuid == Guid.Empty)
        {
            DrawGCEchangeList(C.DefaultGCExchangePlan);
        }
        else
        {
            if(Data != null)
            {
                if(Data.ExchangePlan == SelectedPlanGuid)
                {
                    ImGuiEx.Text(ImGuiColors.ParsedGreen, UiBuilder.IconFont, IconCheck);
                    ImGui.SameLine();
                    ImGuiEx.Text(ImGuiColors.ParsedGreen, Loc.T("Used by current character"));
                    ImGui.SameLine();
                    if(ImGui.SmallButton(Loc.T("Unassign")))
                    {
                        Data.ExchangePlan = Guid.Empty;
                    }
                }
                else
                {
                    ImGuiEx.Text(ImGuiColors.DalamudOrange, UiBuilder.IconFont, IconWarning);
                    ImGui.SameLine();
                    ImGuiEx.Text(ImGuiColors.DalamudOrange, Loc.T("Not used by current character"));
                    ImGui.SameLine();
                    if(ImGui.SmallButton(Loc.T("Assign")))
                    {
                        Data.ExchangePlan = selectedPlan.GUID;
                    }
                }
            }

            var planIndex = -1;
            for(var i = 0; i < C.AdditionalGCExchangePlans.Count; i++)
            {
                if(C.AdditionalGCExchangePlans[i].GUID == SelectedPlanGuid)
                {
                    planIndex = i;
                    break;
                }
            }
            if(planIndex == -1)
            {
                SelectedPlanGuid = Guid.Empty;
            }
            else
            {
                DrawGCEchangeList(C.AdditionalGCExchangePlans[planIndex]);
            }
        }
    }

    private void DrawPlanSelectInput()
    {
        var selectedPlan = DrawnSelectedPlan;
        if(ImGui.BeginCombo("##selplan", selectedPlan?.DisplayName ?? Loc.T("Default Plan")))
        {
            if(ImGui.Selectable(Loc.T("Default Plan"), selectedPlan == null)) SelectedPlanGuid = Guid.Empty;
            ImGui.Separator();
            foreach(var x in C.AdditionalGCExchangePlans)
            {
                ImGui.PushID(x.ID);
                if(ImGui.Selectable(x.DisplayName)) SelectedPlanGuid = x.GUID;
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }
    }

    private void DrawPlanSelectButtons()
    {
        var selectedPlan = DrawnSelectedPlan;
        if(UIUtils.IconButton(FontAwesomeIcon.Plus))
        {
            var newPlan = new GCExchangePlan();
            C.AdditionalGCExchangePlans.Add(newPlan);
            SelectedPlanGuid = newPlan.GUID;
        }
        ImGuiEx.Tooltip(Loc.T("Add new plan"));
        ImGui.SameLine(0, 1);
        if(UIUtils.IconButton(FontAwesomeIcon.Copy))
        {
            var clone = (selectedPlan ?? C.DefaultGCExchangePlan).DSFClone();
            clone.GUID = Guid.Empty;
            Copy(EzConfig.DefaultSerializationFactory.Serialize(clone));
        }
        ImGuiEx.Tooltip(Loc.T("Copy"));
        ImGui.SameLine(0, 1);
        if(UIUtils.IconButton(FontAwesomeIcon.Paste))
        {
            try
            {
                var newPlan = EzConfig.DefaultSerializationFactory.Deserialize<GCExchangePlan>(Paste()) ?? throw new NullReferenceException();
                C.AdditionalGCExchangePlans.Add(newPlan);
                SelectedPlanGuid = newPlan.GUID;
            }
            catch(Exception e)
            {
                e.Log();
                Notify.Error(e.Message);
            }
        }
        ImGuiEx.Tooltip(Loc.T("Paste"));
        if(selectedPlan != null)
        {
            ImGui.SameLine(0, 1);
            if(UIUtils.IconButton(FontAwesomeIcon.ArrowsUpToLine, ImGuiEx.Ctrl && selectedPlan != null))
            {
                C.DefaultGCExchangePlan = selectedPlan;
                ScheduleRemovePlan(selectedPlan);
            }
            ImGuiEx.Tooltip(Loc.T(SharedText.MakePlanDefaultHint));
            ImGui.SameLine(0, 1);
            if(UIUtils.IconButton(FontAwesomeIcon.Trash, ImGuiEx.Ctrl && selectedPlan != null))
            {
                ScheduleRemovePlan(selectedPlan);
            }
            ImGuiEx.Tooltip(Loc.T("Delete this plan. Hold CTRL and click."));
        }
    }

    // 閉包只在按下時才建，放在獨立方法裡，呼叫端不必每幀配置。
    private static void ScheduleRemovePlan(GCExchangePlan plan) => new TickScheduler(() => C.AdditionalGCExchangePlans.Remove(plan));

    private static void ScheduleMoveToTop(GCExchangePlan plan, GCExchangeItem item) => new TickScheduler(() =>
    {
        plan.Items.Remove(item);
        plan.Items.Insert(0, item);
    });

    private static void ScheduleRemoveItem(GCExchangePlan plan, GCExchangeItem item) => new TickScheduler(() => plan.Items.Remove(item));

    /// <summary>每個「有角色用到的軍票上限」一列:勾起來就另設保留量,不勾沿用上面那個數字。</summary>
    private static void DrawSealReserveByCap(GCExchangePlan plan)
    {
        var source = Loc.T("Seals to keep by seal cap");
        if(SealsByCapLabel == null || source != SealsByCapSource)
        {
            SealsByCapSource = source;
            SealsByCapLabel = source + "###sealsByCap";
        }
        if(!ImGui.TreeNode(SealsByCapLabel)) return;
        try
        {
            ImGuiEx.TextWrapped(Loc.T("Characters whose seal cap matches a ticked row keep that amount instead of the number above; unticked rows use the number above. Each character's cap is read when it logs in."));
            var counts = C.OfflineData.Where(x => x.GCSealsMax > 0).GroupBy(x => x.GCSealsMax).ToDictionary(g => g.Key, g => g.Count());
            var caps = counts.Keys.Concat(plan.RemainingSealsByCap.Keys).Distinct().Order().ToList();
            if(caps.Count == 0)
            {
                ImGuiEx.TextWrapped(ImGuiColors.DalamudGrey, Loc.T("No character's seal cap is known yet - it is read when a character logs in."));
                return;
            }
            foreach(var cap in caps)
            {
                var on = plan.RemainingSealsByCap.TryGetValue(cap, out var keep);
                if(ImGui.Checkbox(string.Format(Loc.T("Cap {0} ({1} character(s))"), cap.ToString("N0"), counts.GetValueOrDefault(cap)) + $"##sealCapOn{cap}", ref on))
                {
                    if(on) plan.RemainingSealsByCap[cap] = Math.Clamp(plan.RemainingSeals, 0, cap);
                    else plan.RemainingSealsByCap.Remove(cap);
                }
                if(!on) continue;
                ImGui.SameLine();
                ImGui.SetNextItemWidth(100f.Scale());
                if(ImGui.InputInt($"##sealCapKeep{cap}", ref keep, 0, 0)) plan.RemainingSealsByCap[cap] = Math.Clamp(keep, 0, cap);
            }
        }
        finally
        {
            ImGui.TreePop();
        }
    }

    private void DrawPlanSettingsInput()
    {
        var plan = DrawnPlan;
        if(ReferenceEquals(plan, C.DefaultGCExchangePlan))
        {
            ImGui.BeginDisabled();
            var s = Loc.T("Default exchange plan can not be renamed");
            ImGui.InputText("##name", ref s, 1);
            ImGui.EndDisabled();
        }
        else
        {
            ImGui.InputTextWithHint($"##name", Loc.T("Name"), ref plan.Name, 100);
            ImGuiEx.Tooltip(Loc.T("Exchange plan name"));
        }
    }

    private void DrawPlanSettingsButtons()
    {
        var plan = DrawnPlan;
        ImGui.SetNextItemWidth(100f.Scale());
        ImGui.InputInt(Loc.T("Seals to keep"), ref plan.RemainingSeals.ValidateRange(0, 70000), 0, 0);
        ImGuiEx.HelpMarker(Loc.T("This amount of seals will be kept after purchase list is executed. However, this value will be capped to be no more than 20000 seals less than maximum possible, according to character's rank. "));
        ImGui.SameLine();
        ImGui.Checkbox(Loc.T("Finish by purchasing items"), ref plan.FinalizeByPurchasing);
        ImGuiEx.HelpMarker(Loc.T("If selected, after final exchange items will be purchased, otherwise - purchase will not be made until seals are capped again."));
    }

    private void DrawFilterInput()
    {
        ImGui.InputTextWithHint("##filter", Loc.T("Search..."), ref Ref<string>.Get(DrawnFilterKey), 100);
    }

    private void DrawFilterButtons()
    {
        ImGui.Checkbox(Loc.T("Only Selected"), ref Ref<bool>.Get(DrawnOnlySelKey));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100f.Scale());
        ImGuiEx.EnumCombo("##cat", ref SelectedCategory, names: Loc.EnumNames<GCExchangeCategoryTab>(), nullName: Loc.T("All Categories"));
        ImGuiEx.Tooltip(Loc.T("Category"));
    }

    private void DrawAddItemsCombo(GCExchangePlan plan)
    {
        ref string getFilter2() => ref Ref<string>.Get(DrawnFilter2Key);
        ImGuiEx.InputWithRightButtonsArea("AutoRetainerGCExchangeAddItemsFilter", () =>
        {
            ImGui.InputTextWithHint("##filter2", Loc.T("Search..."), ref getFilter2(), 100);
        }, () =>
        {
            ImGui.SetNextItemWidth(100f.Scale());
            ImGuiEx.EnumCombo("##cat2", ref SelectedCategory2, names: Loc.EnumNames<GCExchangeCategoryTab>(), nullName: Loc.T("All Categories"));
            ImGuiEx.Tooltip(Loc.T("Category"));
        });
        // 迴圈裡只會新增這一列的物品，而每一列的鍵都不同，所以在迴圈外取一次與逐列重取結果相同。
        var cont = plan.Items.Select(s => s.ItemID).ToArray();
        foreach(var x in Utils.SharedGCExchangeListings)
        {
            if(getFilter2().Length > 0
                && !GetItemNameText(x.Value).Contains(getFilter2(), StringComparison.OrdinalIgnoreCase)
                && !x.Value.Category.ToString().Equals(getFilter2(), StringComparison.OrdinalIgnoreCase)
                && !Utils.GCRanks[x.Value.MinPurchaseRank].Equals(getFilter2(), StringComparison.OrdinalIgnoreCase)
                ) continue;
            if(SelectedCategory2 != null && x.Value.Category != SelectedCategory2.Value) continue;
            if(ThreadLoadImageHandler.TryGetIconTextureWrap(x.Value.Data.Icon, false, out var t))
            {
                ImGui.Image(t.Handle, new(ImGui.GetTextLineHeight()));
                ImGui.SameLine();
            }
            if(ImGui.Selectable(x.Value.Data.GetName() + $"##{x.Key}", cont.Contains(x.Key), ImGuiSelectableFlags.DontClosePopups))
            {
                plan.Items.Add(new(x.Key, 0));
            }
        }
        ImGui.EndCombo();
    }

    private static void DrawActionsPopup(GCExchangePlan plan)
    {
        if(ImGui.Selectable(Loc.T("Fill weapons and armor purchases optimally for extra FC points")))
        {
            List<GCExchangeItem> items = [];
            var qualifyingItems = Utils.SharedGCExchangeListings.Where(x => (x.Value.Category == GCExchangeCategoryTab.Weapons || x.Value.Category == GCExchangeCategoryTab.Armor) && x.Value.Data.GetRarity() == ItemRarity.Green).ToDictionary();
            plan.Items.RemoveAll(x => qualifyingItems.ContainsKey(x.ItemID));
            foreach(var item in qualifyingItems)
            {
                items.Add(new(item.Key, 0));
            }
            items = items.OrderByDescending(x => (double)Svc.Data.GetExcelSheet<GCSupplyDutyReward>().GetRow(x.Data.Value.LevelItem.RowId).SealsExpertDelivery / (double)Utils.SharedGCExchangeListings[x.ItemID].Seals).ToList();
            foreach(var x in items)
            {
                plan.Items.Add(x);
                x.Quantity = Utils.SharedGCExchangeListings[x.ItemID].Data.IsUnique ? 1 : 999;
            }
        }
        ImGuiEx.Tooltip(Loc.T("Select this option to fill in your plan with all purchaseable weapons and gear items. By doing so, weapons and items will be purchased and handed right back to the Grand Company, maximizing amount of generated Free Company points. All these items will be placed at the end of the list and only purchased if nothing else is available."));
        if(ImGui.Selectable(Loc.T("Add all missing items")))
        {
            foreach(var x in Utils.SharedGCExchangeListings)
            {
                if(!plan.Items.Any(i => i.ItemID == x.Key))
                {
                    plan.Items.Add(new(x.Key, 0));
                }
            }
        }
        if(ImGui.Selectable(Loc.T("Reset quantities to 0")))
        {
            plan.Items.Each(x => x.Quantity = 0);
            plan.Items.Each(x => x.QuantitySingleTime = 0);
        }
        if(ImGui.Selectable(Loc.T("Remove 0-quantity items")))
        {
            plan.Items.RemoveAll(x => x.Quantity == 0 && x.QuantitySingleTime == 0);
        }
        if(ImGuiEx.Selectable(Loc.T("Clear the list (Hold CTRL and click)"), enabled: ImGuiEx.Ctrl))
        {
            plan.Items.Clear();
        }
        ImGui.EndPopup();
    }

    private string[] GetHeaders()
    {
        var item = Loc.T("Item");
        var price = Loc.T("Price");
        var category = Loc.T("Category");
        var keep = Loc.T("Keep");
        var oneTime = Loc.T("One-Time");
        if(Headers.Length == 0 || item != HeaderSources[0] || price != HeaderSources[1] || category != HeaderSources[2] || keep != HeaderSources[3] || oneTime != HeaderSources[4])
        {
            HeaderSources[0] = item;
            HeaderSources[1] = price;
            HeaderSources[2] = category;
            HeaderSources[3] = keep;
            HeaderSources[4] = oneTime;
            Headers = ["##dragDrop", "~" + item, "GC", "Lv", price, category, keep, oneTime, "##controls"];
        }
        return Headers;
    }

    private static RowTexts GetRowTexts(GCExchangeListingMetadata meta)
    {
        if(!RowTextCache.TryGetValue(meta.ItemID, out var t))
        {
            t = new();
            RowTextCache[meta.ItemID] = t;
        }
        var level = meta.Data.LevelItem.RowId;
        if(t.LevelText == null || t.Level != level)
        {
            t.Level = level;
            t.LevelText = $"{level}";
        }
        if(t.SealsText == null || t.Seals != meta.Seals)
        {
            t.Seals = meta.Seals;
            t.SealsText = $"{meta.Seals}";
        }
        if(t.CategoryText == null || t.Category != meta.Category)
        {
            t.Category = meta.Category;
            t.CategoryText = $"{meta.Category}";
        }
        return t;
    }

    private static string GetCompanyTooltip(int index, bool unavailable)
    {
        if(!unavailable) return GrandCompanyNames[index];
        var suffix = Loc.T(" (unavailable)");
        if(suffix != UnavailableSuffix)
        {
            UnavailableSuffix = suffix;
            Array.Clear(GrandCompanyUnavailableNames);
        }
        return GrandCompanyUnavailableNames[index] ??= GrandCompanyNames[index] + suffix;
    }

    public void DrawGCEchangeList(GCExchangePlan plan)
    {
        if(DrawnPlanId == null || DrawnKeysFor != plan.GUID)
        {
            DrawnKeysFor = plan.GUID;
            DrawnPlanId = plan.ID;
            DrawnFilterKey = $"{DrawnPlanId}filter";
            DrawnOnlySelKey = $"{DrawnPlanId}onlySel";
            DrawnFilter2Key = $"{DrawnPlanId}filter2";
        }
        DrawnPlan = plan;

        ImGui.PushID(DrawnPlanId);
        plan.Validate();

        ImGuiEx.InputWithRightButtonsArea("GCPlanSettings", PlanSettingsInput, PlanSettingsButtons);
        DrawSealReserveByCap(plan);

        ImGuiEx.SetNextItemFullWidth();
        if(ImGui.BeginCombo("##Add Items", Loc.T("Add Items"), ImGuiComboFlags.HeightLarge))
        {
            DrawAddItemsCombo(plan);
        }
        if(ImGui.BeginPopup("Ex"))
        {
            DrawActionsPopup(plan);
        }
        if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.AngleDoubleDown, Loc.T("Actions")))
        {
            ImGui.OpenPopup("Ex");
        }
        ImGui.SameLine();
        ImGuiEx.InputWithRightButtonsArea("Fltr2", FilterInput, FilterButtons);



        DragDrop.Begin();
        if(UIUtils.BeginDefaultTable("GCDeliveryList", GetHeaders()))
        {
            for(var i = 0; i < plan.Items.Count; i++)
            {
                var currentItem = plan.Items[i];
                var meta = Utils.SharedGCExchangeListings[currentItem.ItemID];
                if(Ref<bool>.Get(DrawnOnlySelKey) && currentItem.Quantity == 0) continue;
                var filter = Ref<string>.Get(DrawnFilterKey);
                if(filter.Length > 0
                    && !GetItemNameText(meta).Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !meta.Category.ToString().Equals(filter, StringComparison.OrdinalIgnoreCase)
                    && !Utils.GCRanks[meta.MinPurchaseRank].Equals(filter, StringComparison.OrdinalIgnoreCase)
                    ) continue;
                if(SelectedCategory != null && meta.Category != SelectedCategory.Value) continue;
                var texts = GetRowTexts(meta);
                ImGui.PushID(currentItem.ID);
                ImGui.TableNextRow();
                DragDrop.SetRowColor(currentItem);
                ImGui.TableNextColumn();
                DragDrop.NextRow();
                if(UIUtils.IconButton(FontAwesomeIcon.AngleDoubleUp))
                {
                    ScheduleMoveToTop(plan, currentItem);
                }
                ImGui.SameLine(0, 1);
                ImGuiEx.Tooltip(Loc.T("Move to the top"));
                DragDrop.DrawButtonDummy(currentItem, plan.Items, i);
                ImGui.TableNextColumn();
                if(ThreadLoadImageHandler.TryGetIconTextureWrap(meta.Data.Icon, false, out var t))
                {
                    ImGui.Image(t.Handle, new(ImGui.GetFrameHeight()));
                    ImGui.SameLine();
                }
                ImGuiEx.TextV(GetItemNameText(meta));
                ImGui.TableNextColumn();
                for(var ci = 0; ci < GrandCompanies.Length; ci++)
                {
                    var c = GrandCompanies[ci];
                    if(ThreadLoadImageHandler.TryGetIconTextureWrap(60870 + (int)c, false, out var ctex))
                    {
                        var trans = !meta.Companies.Contains(c);
                        if(trans) ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.2f);
                        ImGui.Image(ctex.Handle, new(ImGui.GetFrameHeight()));
                        if(trans) ImGui.PopStyleVar();
                        ImGuiEx.Tooltip(GetCompanyTooltip(ci, trans));
                        ImGui.SameLine(0, 1);
                    }
                }
                ImGui.TableNextColumn();
                ImGuiEx.TextV(texts.LevelText);
                ImGui.TableNextColumn();
                if(Svc.Data.GetExcelSheet<GrandCompanyRank>().TryGetRow(meta.MinPurchaseRank, out var rank) && ThreadLoadImageHandler.TryGetIconTextureWrap(rank.IconFlames, false, out var tex))
                {
                    ImGui.Image(tex.Handle, new(ImGui.GetFrameHeight()));
                    var rankName = Utils.GCRanks[meta.MinPurchaseRank];
                    ImGuiEx.Tooltip(rankName);
                    if(ImGuiEx.HoveredAndClicked()) Ref<string>.Get(DrawnFilterKey) = rankName;
                    ImGui.SameLine();
                }
                ImGuiEx.TextV(texts.SealsText);
                ImGui.TableNextColumn();
                ImGuiEx.TextV(texts.CategoryText);
                if(ImGuiEx.HoveredAndClicked()) Ref<string>.Get(DrawnFilterKey) = meta.Category.ToString();
                ImGui.TableNextColumn();
                if(currentItem.Data.Value.IsUnique)
                {
                    ImGuiEx.Checkbox(Loc.T("Unique"), ref currentItem.Quantity);
                }
                else
                {
                    ImGui.SetNextItemWidth(100f.Scale());
                    ImGui.InputInt("##qty", ref currentItem.Quantity.ValidateRange(0, int.MaxValue), 0, 0);
                }
                ImGuiEx.Tooltip(Loc.T("Select amount of items to keep in your inventory"));
                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(100f.Scale());
                ImGui.InputInt("##qtyonetime", ref currentItem.QuantitySingleTime.ValidateRange(0, currentItem.Data.Value.IsUnique ? 1 : int.MaxValue), 0, 0);
                ImGuiEx.Tooltip(Loc.T("Select amount of items to purchase once. Whenever purchase is made on any character using this plan, an amount will be subtracted from this value. Once it reaches 0, it will back to \"Keep\" amount."));
                ImGui.TableNextColumn();
                if(UIUtils.IconButton(FontAwesomeIcon.Clone))
                {
                    plan.Items.Insert(i + 1, currentItem.JSONClone());
                }
                ImGuiEx.Tooltip(Loc.T("Duplicate this listing."));
                ImGui.SameLine(0, 1);
                if(UIUtils.IconButton(FontAwesomeIcon.Trash))
                {
                    ScheduleRemoveItem(plan, currentItem);
                }
                ImGuiEx.Tooltip(Loc.T("Deletes item from the list if there are multiple copies of it or sets it's amount to 0 if there is only one copy"));
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        DragDrop.End();
        ImGui.PopID();
    }
}
