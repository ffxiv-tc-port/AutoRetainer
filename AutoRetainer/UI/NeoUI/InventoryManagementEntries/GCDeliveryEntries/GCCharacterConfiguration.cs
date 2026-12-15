using AutoRetainerAPI.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AutoRetainer.UI.NeoUI.InventoryManagementEntries.GCDeliveryEntries;
public sealed unsafe class GCCharacterConfiguration : InventoryManagemenrBase
{
    public override string Name { get; } = Loc.T("Grand Company Delivery/Character Configuration");

    public override int DisplayPriority => -10;

    // 表頭陣列只在 Loc.T 的結果換了（換語系）時重建。
    private string[] Headers = ["~Character", "", ""];

    // ＝FirstOrDefault(p => p.GUID == guid)，不建閉包。
    private static GCExchangePlan FindPlan(Guid guid)
    {
        foreach(var p in C.AdditionalGCExchangePlans)
        {
            if(p.GUID == guid) return p;
        }
        return null;
    }

    public override void Draw()
    {
        ImGuiEx.TextWrapped(Loc.T("Here you can assign preconfigured exchange lists to your registered characters, as well as select delivery mode."));
        ImGuiEx.SetNextItemFullWidth();
        UIUtils.FilteringInputTextWithHint("##search", Loc.T("Search..."), out var filter);
        var planHeader = Loc.T("Plan");
        var modeHeader = Loc.T("Delivery mode");
        if(Headers[1] != planHeader || Headers[2] != modeHeader) Headers = ["~Character", planHeader, modeHeader];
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
                var plan = characterData.ExchangePlan == Guid.Empty ? null : FindPlan(characterData.ExchangePlan);
                ImGui.SetNextItemWidth(200f.Scale());
                if(ImGui.BeginCombo("##chPlan", plan?.DisplayName ?? Loc.T("Default Plan"), ImGuiComboFlags.HeightLarge))
                {
                    if(ImGui.Selectable(Loc.T("Default Plan"), plan == null)) characterData.ExchangePlan = Guid.Empty;
                    ImGui.Separator();
                    foreach(var exchangePlan in C.AdditionalGCExchangePlans)
                    {
                        ImGui.PushID(exchangePlan.ID);
                        if(ImGui.Selectable($"{exchangePlan.DisplayName}"))
                        {
                            characterData.ExchangePlan = exchangePlan.GUID;
                        }
                        ImGui.PopID();
                    }
                    ImGui.EndCombo();
                }
                ImGuiEx.DragDropRepopulate(Loc.T("Plan"), plan?.GUID ?? Guid.Empty, ref characterData.ExchangePlan);

                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(150f.Scale());
                ImGuiEx.EnumCombo("##deliveryMode", ref characterData.GCDeliveryType, Loc.EnumNames<GCDeliveryType>());
                ImGuiEx.DragDropRepopulate(Loc.T("Mode"), characterData.GCDeliveryType, ref characterData.GCDeliveryType);

                ImGui.PopID();
            }
            ImGui.EndTable();
        }
    }
}