using ECommons.Interop;

namespace AutoRetainer.UI.NeoUI;
public class MainSettings : NeoUIEntry
{
    public override string Path => Loc.T("General");

    public override NuiBuilder Builder { get; init; } = new NuiBuilder()
        .Section(Loc.T("Delays"))
        .Widget(100f, Loc.T("Time Desynchronization Compensation"), (x) => ImGuiEx.SliderInt(x, ref C.UnsyncCompensation.ValidateRange(-60, 0), -10, 0), Loc.T("Additional amount of seconds that will be subtracted from venture ending time to help mitigate possible issues of time desynchronization between the game and your PC."))
        .Widget(100f, Loc.T("Additional Interaction Delay, frames"), (x) => ImGuiEx.SliderInt(x, ref C.ExtraFrameDelay.ValidateRange(-10, 100), 0, 50), Loc.T("The lower this value is the faster plugin will use actions. When dealing with low FPS or high latency you may want to increase this value. If you want the plugin to operate faster you may decrease it."))
        .Widget(Loc.T("Extra Logging"), (x) => ImGui.Checkbox(x, ref C.ExtraDebug), Loc.T("This option enables excessive logging for debugging purposes. It will spam your log and cause performance issues while enabled. This option will disable itself upon plugin reload or game restart."))

            .Section(Loc.T("Operation"))
        .Widget(Loc.T("Assign + Reassign"), (x) =>
        {
            if(ImGui.RadioButton(x, C.EnableAssigningQuickExploration && !C._dontReassign))
            {
                C.EnableAssigningQuickExploration = true;
                C.DontReassign = false;
            }
        }, Loc.T("Automatically assigns enabled retainers to a Quick Venture if they have none already in progress and reassigns current venture."))
        .Widget(Loc.T("Collect"), (x) =>
        {
            if(ImGui.RadioButton(x, !C.EnableAssigningQuickExploration && C._dontReassign))
            {
                C.EnableAssigningQuickExploration = false;
                C.DontReassign = true;
            }
            // 說明要顯示實際設定的暫時鍵，而 NuiBuilder 的 help 是建構時固定的字串 ⇒ 在這裡自己畫。
            ImGuiEx.HelpMarker(CollectHelp());
        })
        .Widget(Loc.T("Reassign"), (x) =>
        {
            if(ImGui.RadioButton(Loc.T("Reassign"), !C.EnableAssigningQuickExploration && !C._dontReassign))
            {
                C.EnableAssigningQuickExploration = false;
                C.DontReassign = false;
            }
        }, Loc.T("Only reassign ventures that retainers are undertaking."))
        .Widget(Loc.T("RetainerSense"), (x) => ImGui.Checkbox(x, ref C.RetainerSense), Loc.T("AutoRetainer will automatically enable itself when the player is within interaction range of a Summoning Bell. You must remain stationary or the activation will be cancelled."))
        .Widget(200f, Loc.T("Activation Time"), (x) => ImGuiEx.SliderIntAsFloat(x, ref C.RetainerSenseThreshold, 1000, 100000));

    private static LimitedKeys CollectHelpKey;
    private static string CollectHelpHead;
    private static string CollectHelpText;

    /// <summary>「領取回報」的說明；只在暫時鍵或語言表換了才重組，其餘幀直接回快取。</summary>
    private static string CollectHelp()
    {
        var head = Loc.T("Only collect venture rewards from the retainer, and will not reassign them.");
        var key = C.TempCollectB;
        if(CollectHelpText != null && key == CollectHelpKey && ReferenceEquals(head, CollectHelpHead)) return CollectHelpText;
        var tail = key == LimitedKeys.None
            ? Loc.T("The key that applies this mode for a single visit is not set. Set it under Keybinds to use it.")
            : string.Format(Loc.T("Hold {0} when interacting with the Summoning Bell to apply this mode for that visit only. Holding it at any moment from {1} seconds before until {1} seconds after the bell opens is enough - you do not need to keep holding it. This also works when AutoRetainer opens the bell by itself. It ends when you leave the bell and does not change any settings."), TempCollectSession.KeyLabel(key), TempCollectWindow.WindowMs / 1000d)
                + "\n" + string.Format(Loc.T("Enabling AutoRetainer while you are at the Summoning Bell also counts: holding {0} at any moment from {1} seconds before until {1} seconds after you enable it applies this mode until you leave the bell."), TempCollectSession.KeyLabel(key), TempCollectWindow.WindowMs / 1000d);
        CollectHelpKey = key;
        CollectHelpHead = head;
        CollectHelpText = head + "\n" + tail;
        return CollectHelpText;
    }


}
