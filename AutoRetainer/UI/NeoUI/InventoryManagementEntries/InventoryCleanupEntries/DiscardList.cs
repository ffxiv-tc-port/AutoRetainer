namespace AutoRetainer.UI.NeoUI.InventoryManagementEntries.InventoryCleanupEntries;

/// <summary>
/// 丟棄清單。刻意做成**獨立**清單而不是沿用賣出清單 —— 見
/// <see cref="PluginData.InventoryManagementSettings.IMAutoDiscardList"/> 的註解。
/// </summary>
public class DiscardList : InventoryManagemenrBase
{
    public override string Name => Loc.T("Inventory Cleanup/Discard List");

    private DiscardList()
    {
        // 這一頁只建一次，選中的計畫之後會換：清單每幀現取，不在這裡抓住。
        Builder = InventoryCleanupCommon.CreateCleanupHeaderBuilder()
            .Section(Name)
            .Widget(() =>
            {
                // 警示留在列上；換行寬預留說明圖示的位置，圖示才落在警示第一行右邊、不被擠出欄外。
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - ImGui.GetFontSize() * 2f);
                ImGuiEx.Text(ImGuiColors.DalamudOrange, Loc.T("Discarding is permanent: discarded items can NOT be bought back or recovered. This list is deliberately separate from the sell lists, and is only ever processed when you press the button manually."));
                ImGui.PopTextWrapPos();
                HelpFold.Draw(Loc.T("These items will be discarded when you manually press \"Discard now\". Items on the Protection List are never discarded, even if they are also listed here."));
            })
            .Widget(() => InventoryManagementCommon.DrawListNew(InventoryCleanupCommon.SelectedPlan.IMAutoDiscardList))
            ;
    }
}
