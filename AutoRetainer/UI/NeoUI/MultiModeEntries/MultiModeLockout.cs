using ECommons.ExcelServices;

namespace AutoRetainer.UI.NeoUI.MultiModeEntries;
public class MultiModeLockout : NeoUIEntry
{
    public override string Path => Loc.T("Multi Mode/Region Lock");

    private int Num = 12;

    // 地區清單來自遊戲表（插件存活期間不變），建一次；按鈕文字只在 Loc.T 的結果換了（換語系）時重組。只在繪製執行緒用。
    private ExcelWorldHelper.Region[] Regions;
    private string LabelsFormat;
    private string[] Labels;

    public override void Draw()
    {
        ImGuiEx.TextV(Loc.T("For"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150f.Scale());
        ImGui.InputInt(Loc.T("hours..."), ref Num.ValidateRange(1, 10000));
        // 用 AllRegions() 而不是 Enum.GetValues<ExcelWorldHelper.Region>()——後者只有
        // JP/NA/EU/OC 四個具名列舉值,會漏掉台服(WorldDCGroupType.Region=8,無具名值),
        // 導致台服使用者完全沒有「鎖台服」的按鈕可按。
        Regions ??= ExcelWorldHelper.AllRegions();
        var format = Loc.T("...do not log into {0} region");
        if(Labels == null || format != LabelsFormat)
        {
            LabelsFormat = format;
            Labels = new string[Regions.Length];
            for(var i = 0; i < Regions.Length; i++) Labels[i] = string.Format(format, Regions[i].GetRegionDisplayName());
        }
        for(var i = 0; i < Regions.Length; i++)
        {
            if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.Lock, Labels[i]))
            {
                C.LockoutTime[Regions[i]] = DateTimeOffset.Now.ToUnixTimeSeconds() + Num * 60 * 60;
            }
        }
        if(ImGuiEx.IconButtonWithText(FontAwesomeIcon.Unlock, Loc.T("Remove all locks")))
        {
            C.LockoutTime.Clear();
        }
    }
}
