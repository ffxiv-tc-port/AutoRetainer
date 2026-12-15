namespace AutoRetainer.UI.Windows;
public class SingletonNotifyWindow : NotifyWindow
{
    private bool IAmIdiot = false;
    private WindowSystem ws;
    public SingletonNotifyWindow() : base(Loc.T("AutoRetainer - warning!") + "###AutoRetainer - warning!")
    {
        IsOpen = true;
        ws = new();
        Svc.PluginInterface.UiBuilder.Draw += ws.Draw;
        ws.AddWindow(this);
    }

    public override void OnClose()
    {
        Svc.PluginInterface.UiBuilder.Draw -= ws.Draw;
    }

    public override void DrawContent()
    {
        ImGuiEx.Text(Loc.T("AutoRetainer has detected that another instance of the plugin is running \nwith the same data path configuration."));
        ImGuiEx.Text(Loc.T("Plugin load has been halted in order to prevent data loss."));
        if(ImGui.Button(Loc.T("Close this window without loading AutoRetainer")))
        {
            IsOpen = false;
        }
        if(ImGui.Button(Loc.T("Learn how to properly run 2 or more game instances")))
        {
            ShellStart("https://github.com/PunishXIV/AutoRetainer/issues/62");
        }
        ImGui.Separator();
        ImGui.Checkbox(Loc.T("I agree that I may lose all AutoRetainer data"), ref IAmIdiot);
        if(!IAmIdiot) ImGui.BeginDisabled();
        if(ImGui.Button(Loc.T("Load AutoRetainer")))
        {
            IsOpen = false;
            new TickScheduler(P.Load);
        }
        if(!IAmIdiot) ImGui.EndDisabled();
    }
}
