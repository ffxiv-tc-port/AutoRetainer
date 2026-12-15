using AutoRetainer.UI.NeoUI.InventoryManagementEntries.InventoryCleanupEntries;
using ECommons.Configuration;
using ECommons.ExcelServices;
using ECommons.MathHelpers;
using Lumina.Excel.Sheets;
using System.Runtime.CompilerServices;
using Action = System.Action;

namespace AutoRetainer.UI.NeoUI.InventoryManagementEntries;
public static unsafe class InventoryManagementCommon
{
    private static HashSet<uint> SelectedCategories = [];
    private static bool? Tradeable = null;
    private static HashSet<ItemRarity> Rarities = [];
    private static int ItemLevelMin = 0;
    private static int ItemLevelMax = 999;
    private static List<Item> SelectedItems = [];
    private static string ItemSearch = "";
    private static bool Modified = false;
    public static void DrawListNew(List<uint> list, Action<uint> additionalButtons = null)
    {
        if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.Copy, Loc.T("Copy to Clipboard")))
        {
            Copy(EzConfig.DefaultSerializationFactory.Serialize(list, false));
        }
        ImGui.SameLine();
        if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.Paste, Loc.T("Merge with Clipboard"), ImGuiEx.Ctrl))
        {
            try
            {
                var result = EzConfig.DefaultSerializationFactory.Deserialize<List<uint>>(Paste());
                if(result != null)
                {
                    foreach(var x in result)
                    {
                        if(ExcelItemHelper.Get(x) != null && !list.Contains(x))
                        {
                            list.Add(x);
                        }
                    }
                }
            }
            catch(Exception e)
            {
                Notify.Error(e.Message);
                e.Log();
            }
        }
        ImGuiEx.Tooltip(Loc.T("Hold CTRL and click"));
        ImGuiEx.TreeNodeCollapsingHeader(Loc.T("Mass addition/removal"), () =>
        {
            ImGui.SetNextItemWidth(200f.Scale());
            if(ImGui.BeginCombo(Loc.T("Select Categories"), SelectedCategories.Count != 0 ? string.Format(Loc.T("{0} selected"), SelectedCategories.Count) : Loc.T("None selected"), ImGuiComboFlags.HeightLarge))
            {
                if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.Plus, Loc.T("All")))
                {
                    SelectedCategories.Clear();
                    SelectedCategories.UnionWith(Svc.Data.GetExcelSheet<ItemUICategory>().Where(x => x.Name != "").Select(x => x.RowId));
                    Modified = true;
                }
                ImGui.SameLine();
                if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.Minus, Loc.T("None")))
                {
                    SelectedCategories.Clear();
                    Modified = true;
                }
                ImGui.SameLine();
                if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.Hammer, Loc.T("+Main/offhand")))
                {
                    SelectedCategories.Add(Utils.WeaponsUICategories);
                    Modified = true;
                }
                ImGui.SameLine();
                if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.User, Loc.T("+Armor")))
                {
                    SelectedCategories.Add(Utils.ArmorsUICategories);
                    Modified = true;
                }
                ImGui.Separator();
                foreach(var x in Svc.Data.GetExcelSheet<ItemUICategory>())
                {
                    if(x.Name == "") continue;
                    Modified |= ImGuiEx.CollectionCheckbox($"{x.Name}##{x.RowId}", x.RowId, SelectedCategories);
                }
                ImGui.EndCombo();
            }

            if(SelectedCategories.Count > 0)
            {
                ImGui.SetNextItemWidth(200f.Scale());
                Modified |= ImGui.InputText(Loc.T("Filter by name"), ref ItemSearch, 100);
                ImGui.SetNextItemWidth(200f.Scale());
                if(ImGui.BeginCombo(Loc.T("Select rarity"), Rarities.Any() ? $"{Rarities.Print()}" : Loc.T("Any rarity"), ImGuiComboFlags.HeightLarge))
                {
                    foreach(var r in Enum.GetValues<ItemRarity>())
                    {
                        Modified |= ImGuiEx.CollectionCheckbox(r.ToString(), r, Rarities);
                    }
                    ImGui.EndCombo();
                }
                ImGui.SetNextItemWidth(200f.Scale());
                Modified |= ImGui.InputInt(Loc.T("Minimum item level"), ref ItemLevelMin);
                ImGui.SetNextItemWidth(200f.Scale());
                Modified |= ImGui.InputInt(Loc.T("Maximum item level"), ref ItemLevelMax);
                Modified |= ImGuiEx.Checkbox(Loc.T("Tradeable"), ref Tradeable);

                if(Modified)
                {
                    Modified = false;
                    SelectedItems = Svc.Data.GetExcelSheet<Item>().Where(x =>
                    x.LevelItem.RowId.InRange((uint)ItemLevelMin, (uint)ItemLevelMax, true)
                    && (Tradeable == null || x.IsUntradable == !Tradeable)
                    && x.ItemUICategory.RowId.EqualsAny(SelectedCategories)
                    && (Rarities.Count == 0 || ((ItemRarity)x.Rarity).EqualsAny(Rarities))
                    && (ItemSearch == "" || x.Name.ToString().Contains(ItemSearch, StringComparison.OrdinalIgnoreCase))
                    ).ToList();
                }
                if(ImGuiEx.CollapsingHeader(string.Format(Loc.T("Selected {0} items, among which {1} already present in list"), SelectedItems.Count, SelectedItems.Count(x => list.Contains(x.RowId))) + "###counter"))
                {
                    var actions = new List<Action>();
                    foreach(var x in SelectedItems)
                    {
                        actions.Add(() =>
                        {
                            if(ThreadLoadImageHandler.TryGetIconTextureWrap(x.Icon, false, out var tex))
                            {
                                ImGui.Image(tex.Handle, new(ImGuiHelpers.GetButtonSize("X").Y));
                                Tooltip();
                                ImGui.SameLine();
                            }
                            ImGuiEx.Text(list.Contains(x.RowId) ? ImGuiColors.DalamudGrey3 : null, x.Name.ToString());
                            Tooltip();

                            void Tooltip()
                            {
                                if(!list.Contains(x.RowId))
                                {
                                    if(ImGuiEx.HoveredAndClicked(Loc.T("Click to add this single item to list immediately")))
                                    {
                                        list.Add(x.RowId);
                                    }
                                }
                                else
                                {
                                    if(ImGuiEx.HoveredAndClicked(Loc.T("Right click to remove this single item from list immediately"), ImGuiMouseButton.Right))
                                    {
                                        list.Remove(x.RowId);
                                    }
                                }
                            }
                        });
                    }
                    var draw = ImGuiEx.Pagination("AutoRetainerIMItemPicker", [.. actions], 100, 10);
                    ImGuiEx.EzTableColumns("cols", draw, Math.Max(1, (int)ImGui.GetContentRegionAvail().X / 150));
                }
                if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.PlusSquare, Loc.T("Add these items to list"), ImGuiEx.Ctrl))
                {
                    foreach(var x in SelectedItems)
                    {
                        if(!list.Contains(x.RowId)) list.Add(x.RowId);
                    }
                }
                ImGuiEx.Tooltip(Loc.T("Hold CTRL and click"));
                if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.MinusSquare, Loc.T("Remove these items to list"), ImGuiEx.Ctrl))
                {
                    foreach(var x in SelectedItems)
                    {
                        list.Remove(x.RowId);
                    }
                }
                ImGuiEx.Tooltip(Loc.T("Hold CTRL and click"));
            }
        });

        var view = GetListView(list);
        CurrentAdditionalButtons = additionalButtons;
        try
        {
            foreach(var cat in view.Categories)
            {
                if(ImGui.BeginTable("IMList", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
                {
                    Action postTableAction = null;
                    ImGui.TableSetupColumn("###1");
                    ImGui.TableSetupColumn(cat.Header, ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("###2");
                    ImGui.TableHeadersRow();

                    var pages = ImGuiEx.Pagination(cat.PaginationId, cat.Actions, out var paginator, 300, 10);
                    if(paginator != null)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        var curpos = ImGui.GetCursorPos();
                        ImGuiEx.TextV("");
                        postTableAction = DrawPaginatorAt(paginator, curpos);
                    }
                    foreach(var x in pages) x();
                    ImGui.EndTable();
                    postTableAction?.Invoke();
                }
            }
        }
        finally
        {
            CurrentAdditionalButtons = null;
        }
    }

    /// <summary>
    /// 清單下方分類表格要畫的東西，依清單內容快取：分組、標題字串與每一列的繪製動作只在清單內容（筆數或任一項）變了才重建，
    /// 畫面開著時不再每幀為每一項配置閉包與字串。分組與列的順序和每幀重建時相同（照清單順序、分類依第一次出現排）。
    /// </summary>
    private sealed class ListView
    {
        public uint[] Snapshot = [];
        public List<CategoryView> Categories = [];
    }

    private sealed class CategoryView
    {
        public string Header;
        public string PaginationId;
        public Action[] Actions;
    }

    private static readonly ConditionalWeakTable<List<uint>, ListView> ListViews = new();

    /// <summary>列上的額外按鈕每幀由呼叫端傳入（常是新的委派），快取的列動作在畫的當下讀這裡，只在 <see cref="DrawListNew"/> 期間有值。</summary>
    private static Action<uint> CurrentAdditionalButtons;

    /// <summary>拆成方法是為了讓閉包只在真的有分頁時才配置（寫在迴圈裡會讓每個分類每幀都配一個）。</summary>
    private static Action DrawPaginatorAt(Action paginator, Vector2 curpos)
    {
        return () =>
        {
            var cur = ImGui.GetCursorPos();
            ImGui.SetCursorPos(curpos);
            paginator();
            ImGui.SetCursorPos(cur);
        };
    }

    private static ListView GetListView(List<uint> list)
    {
        if(ListViews.TryGetValue(list, out var view) && SnapshotMatches(view.Snapshot, list)) return view;
        view = BuildListView(list);
        ListViews.AddOrUpdate(list, view);
        return view;
    }

    private static bool SnapshotMatches(uint[] snapshot, List<uint> list)
    {
        if(snapshot.Length != list.Count) return false;
        for(var i = 0; i < snapshot.Length; i++)
        {
            if(snapshot[i] != list[i]) return false;
        }
        return true;
    }

    private static ListView BuildListView(List<uint> list)
    {
        Dictionary<uint, List<Item>> itemsByCategories = [];
        foreach(var x in list)
        {
            var data = ExcelItemHelper.Get(x);
            if(data != null)
            {
                if(!itemsByCategories.TryGetValue(data.Value.ItemUICategory.RowId, out var lst))
                {
                    itemsByCategories[data.Value.ItemUICategory.RowId] = [];
                    lst = itemsByCategories[data.Value.ItemUICategory.RowId];
                }
                lst.Add(data.Value);
            }
        }
        var view = new ListView { Snapshot = [.. list] };
        foreach(var cat in itemsByCategories)
        {
            var actions = new Action[cat.Value.Count];
            for(var i = 0; i < actions.Length; i++) actions[i] = BuildRowAction(list, cat.Value[i]);
            view.Categories.Add(new()
            {
                Header = $"{Svc.Data.GetExcelSheet<ItemUICategory>().GetRow(cat.Key).Name}###name",
                PaginationId = $"IMList.{cat.Key}",
                Actions = actions,
            });
        }
        return view;
    }

    private static Action BuildRowAction(List<uint> list, Item item)
    {
        var rowId = item.RowId;
        var icon = item.Icon;
        var id = rowId.ToString();
        var name = $"{item.Name}";
        return () =>
        {
            ImGui.PushID(id);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if(ThreadLoadImageHandler.TryGetIconTextureWrap(icon, false, out var tex))
            {
                ImGui.Image(tex.Handle, new(ImGuiHelpers.GetButtonSize("X").Y));
            }
            ImGui.TableNextColumn();
            ImGuiEx.TextV(name);
            ImGui.TableNextColumn();
            if(ImGuiEx.IconButton(FontAwesomeIcon.Trash))
            {
                new TickScheduler(() => list.Remove(rowId));
                InventoryCleanupCommon.SelectedPlan.IMAutoVendorHardIgnoreStack.Remove(rowId);
            }
            CurrentAdditionalButtons?.Invoke(rowId);
            ImGui.PopID();
        };
    }

    private static void DrawListOfItems(List<uint> ItemList)
    {
        Dictionary<uint, List<Item>> ListByCategories = [];
        foreach(var x in ItemList)
        {
            var data = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(x);
            if(data != null)
            {
                if(!ListByCategories.TryGetValue(data.Value.ItemUICategory.RowId, out var list))
                {
                    list = [];
                    ListByCategories[data.Value.ItemUICategory.RowId] = list;
                }
                list.Add(data.Value);
            }
        }
        foreach(var x in ListByCategories)
        {
            ImGui.Selectable($"{Svc.Data.GetExcelSheet<ItemUICategory>().GetRowOrDefault(x.Key)?.Name.GetText() ?? x.Key.ToString()}", true);
            foreach(var data in x.Value)
            {
                if(ThreadLoadImageHandler.TryGetIconTextureWrap(data.Icon, false, out var tex))
                {
                    ImGui.Image(tex.Handle, new(ImGuiHelpers.GetButtonSize("X").Y));
                    ImGui.SameLine();
                }
                ImGuiEx.Text($"{data.GetName()}");
                if(ImGuiEx.HoveredAndClicked())
                {
                    new TickScheduler(() => ItemList.Remove(x.Key));
                }
            }
        }
    }
}
