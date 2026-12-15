namespace AutoRetainer.UI.NeoUI.Experiments;
public class Notifications : ExperimentUIEntry
{
    public override string Name => Loc.T("Notifications");

    public override void Draw()
    {
        ImGui.Checkbox(Loc.T("Display overlay notification if one of retainers has completed a venture"), ref C.NotifyEnableOverlay);
        ImGui.Checkbox(Loc.T("Do not display overlay in duty or combat"), ref C.NotifyCombatDutyNoDisplay);
        ImGui.Checkbox(Loc.T("Include other characters"), ref C.NotifyIncludeAllChara);
        ImGui.Checkbox(Loc.T("Ignore other characters that have not been enabled in MultiMode"), ref C.NotifyIgnoreNoMultiMode);
        ImGui.Checkbox(Loc.T("Display notification in game chat"), ref C.NotifyDisplayInChatX);
        ImGuiEx.Text(Loc.T("If game is inactive: (requires NotificationMaster to be installed and enabled)"));
        ImGui.Checkbox(Loc.T("Send desktop notification on retainers available"), ref C.NotifyDeskopToast);
        ImGuiEx.HelpMarker(Loc.T("Fires once on the edge where retainers first become collectable, not once per retainer and not every frame. Skipped while the game window is in the foreground - you can already see the chat line and the overlay. The balloon itself comes from NotificationMaster over IPC; without that plugin only the taskbar flash below works, and a single line is written to the log to say so."));
        ImGui.Checkbox(Loc.T("Flash taskbar"), ref C.NotifyFlashTaskbar);
        ImGuiEx.HelpMarker(Loc.T("Uses the taskbar flash built into Dalamud, so this one keeps working even without NotificationMaster installed. It stops on its own once you bring the game window back."));
        ImGui.Checkbox(Loc.T("Do not notify if AutoRetainer is enabled or MultiMode is running"), ref C.NotifyNoToastWhenRunning);
        ImGui.Separator();
        ImGui.Checkbox(Loc.T("Notify when a free company without an estate can buy land"), ref C.NotifyFCHousingEligible);
        ImGuiEx.HelpMarker(Loc.T("Once per free company: when its founding date is known, it has reached the number of days below, and it was last seen without an estate. Notifies again only after it has been seen owning an estate and then losing it. The founding date is read when you open the Status tab of the Free Company window, or that free company's profile (right-click a member, \"View Company Profile\"); the estate is checked whenever a character of that free company logs in. Both are shown on the FC Data tab. The game has further conditions of its own (FC rank, member count, and the buyer having been in the free company for 30 days)."));
        ImGui.SetNextItemWidth(100f.Scale());
        ImGui.InputInt(Loc.T("Days since founding"), ref C.FCHousingEligibleDays.ValidateRange(1, 3650), 1, 5);
        ImGui.Separator();
        ImGui.Checkbox(Loc.T("Ask Tataru to remind you when deployables return or the expert delivery loop finishes (requires TataruPraise)"), ref C.TataruPraiseOnCompletion);
        ImGuiEx.HelpMarker(Loc.T("Fires the moment the return time AutoRetainer has on record passes - not when you actually go and collect. Covers every enabled submarine, airship and retainer venture across all of your characters, not just the one you are logged in on. Submarines and airships use the 「潛艇」 praise category, retainer ventures use 「僱員」. The expert delivery loop announces once more when a whole run finishes successfully, using the 「稀有品」 category - on the last character of a multi-character run, and never when the loop stops early or is stopped by hand. Timers that had already expired are silently marked as announced when the plugin loads, so logging in never sets off a burst. Does nothing at all if TataruPraise is not installed - no error, no message."));
        ImGui.Checkbox(Loc.T("Notify when \"Run once and return\" finishes on its own"), ref C.RoundTripNotifyOnAutoEnd);
        ImGuiEx.HelpMarker(Loc.T("When Multi Mode finds nothing left to do and \"Run once and return\" turns it off by itself: an in-game notification that stays until you close it, saying whether you are back on the original character or it could not switch back. If the game window is not in the foreground, also a desktop notification (requires NotificationMaster) and a taskbar flash. Tataru also says 「注意！」, the same line as the cutscene-end reminder, if TataruPraise is installed and the option above is on. Also sent, as a warning, when AutoRetainer itself stops Multi Mode partway through (for example too many errors, a duplicate login, running out of ceruleum tanks or repair materials, a full inventory, or the scheduled shutdown) - the notification says why. Not sent when the run is cancelled - by you, by switching characters by hand, or by another plugin."));
    }
}
