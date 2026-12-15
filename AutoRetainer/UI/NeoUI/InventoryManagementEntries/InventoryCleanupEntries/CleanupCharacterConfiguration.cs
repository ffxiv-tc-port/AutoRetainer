using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AutoRetainer.UI.NeoUI.InventoryManagementEntries.InventoryCleanupEntries;
public sealed unsafe class CleanupCharacterConfiguration : InventoryManagemenrBase
{
    public override string Name { get; } = Loc.T("Inventory Cleanup/Character Configuration");

    public override int DisplayPriority => -20;

    // 表頭陣列只在 Loc.T 的結果換了（換語系）時重建。
    private string[] Headers = ["~Character", ""];

    // ＝FirstOrDefault(p => p.GUID == guid)，不建閉包。
    private static InventoryManagementSettings FindPlan(Guid guid)
    {
        foreach(var p in C.AdditionalIMSettings)
        {
            if(p.GUID == guid) return p;
        }
        return null;
    }

    public override void Draw()
    {
        ImGuiEx.TextWrapped(Loc.T("Here you can assign preconfigured inventory cleanup lists to your registered characters."));
        ImGuiEx.SetNextItemFullWidth();
        UIUtils.FilteringInputTextWithHint("##search", Loc.T("Search..."), out var filter);
        var planHeader = Loc.T("Plan");
        if(Headers[1] != planHeader) Headers = ["~Character", planHeader];
        if(UIUtils.BeginDefaultTable("##ECommonsDefaultTable", Headers))
        {
            foreach(var characterData in C.OfflineData)
            {
                if(filter != "" && !characterData.NameWithWorld.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                ImGui.PushID(UIUtils.GetIdentity(characterData));
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGuiEx.TextV(UIUtils.GetNameWithWorldCensored(characterData));
                ImGui.TableNextColumn();
                var plan = characterData.InventoryCleanupPlan == Guid.Empty ? null : FindPlan(characterData.InventoryCleanupPlan);
                ImGui.SetNextItemWidth(200f.Scale());
                if(ImGui.BeginCombo("##chPlan", plan?.DisplayName ?? Loc.T("Default Plan"), ImGuiComboFlags.HeightLarge))
                {
                    if(ImGui.Selectable(Loc.T("Default Plan"), plan == null)) characterData.InventoryCleanupPlan = Guid.Empty;
                    ImGui.Separator();
                    foreach(var cleanupPlan in C.AdditionalIMSettings)
                    {
                        ImGui.PushID(cleanupPlan.ID);
                        if(ImGui.Selectable($"{cleanupPlan.DisplayName}"))
                        {
                            characterData.InventoryCleanupPlan = cleanupPlan.GUID;
                        }
                        ImGui.PopID();
                    }
                    ImGui.EndCombo();
                }
                ImGuiEx.DragDropRepopulate("CleanupPlan", plan?.GUID ?? Guid.Empty, ref characterData.InventoryCleanupPlan);

                ImGui.PopID();
            }
            ImGui.EndTable();
        }
    }
}