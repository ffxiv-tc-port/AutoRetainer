using Dalamud.Plugin;

namespace AutoRetainer.Modules;

/// <summary>角色收尾鎖（<see cref="SchedulerMain.CharacterPostProcessLocked"/>）的持有者看守：持鎖插件卸載或重載後，鎖不會再有人放，這裡代放。</summary>
/// <remarks>
/// 🔴 刻意不在清佇列（AbortAllTasks、介面的中止鈕）時放鎖：持鎖方（Marketbuddy）靠「AutoRetainer 在等它」互斥，
/// 對方還在鈴前跑時放鎖＝多角色模式下一次 Tick 就換角登出。清佇列時只記一行。
/// 執行緒：<see cref="OnLocked"/>／<see cref="Tick"/> 在框架執行緒；<see cref="OnActivePluginsChanged"/> 可能在任何執行緒，只寫 volatile 旗標。
/// </remarks>
internal static class PostprocessLockWatch
{
    private const long CheckIntervalMs = 1000;
    private static volatile string Holder;
    private static bool HolderLoadedAtLock;
    private static volatile bool HolderUnloadSeen;
    private static long LastCheckAt;
    private static bool Subscribed;

    internal static void Init()
    {
        if(Subscribed) return;
        Svc.PluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        Subscribed = true;
    }

    internal static void Dispose()
    {
        if(!Subscribed) return;
        Svc.PluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        Subscribed = false;
    }

    /// <summary>設鎖的那一刻呼叫（框架執行緒）。</summary>
    internal static void OnLocked(string plugin)
    {
        HolderUnloadSeen = false;
        HolderLoadedAtLock = IsPluginLoaded(plugin);
        Holder = plugin;
        LastCheckAt = 0;
        if(!HolderLoadedAtLock)
        {
            PluginLog.Information($"[PostprocessLock] {plugin} holds the character postprocess, but no loaded plugin has that internal name; the hold will not be released automatically (only by {plugin} itself or /ays reset).");
        }
    }

    /// <summary>清佇列的入口在鎖還持有時呼叫：只記一行，不清鎖。</summary>
    internal static void NoteAbortWhileLocked(string source)
    {
        if(!SchedulerMain.CharacterPostProcessLocked) return;
        PluginLog.Information($"[PostprocessLock] {source} cleared the task queue while {Holder ?? "?"} holds the character postprocess; the hold is kept until {Holder ?? "it"} finishes, unloads, or /ays reset is used.");
    }

    internal static void Tick()
    {
        var holder = Holder;
        if(holder == null) return;
        if(!SchedulerMain.CharacterPostProcessLocked)
        {
            Holder = null;
            return;
        }
        var now = Environment.TickCount64;
        if(!PostprocessLockWatchRules.IsCheckDue(now, LastCheckAt, CheckIntervalMs)) return;
        LastCheckAt = now;
        var unloadSeen = HolderUnloadSeen;
        var loadedNow = IsPluginLoaded(holder);
        if(!PostprocessLockWatchRules.ShouldRelease(true, HolderLoadedAtLock, loadedNow, unloadSeen)) return;
        SchedulerMain.CharacterPostProcessLocked = false;
        Holder = null;
        PluginLog.Information($"[PostprocessLock] {holder} is gone (loadedNow={loadedNow} unloadSeen={unloadSeen}) without finishing the character postprocess; released the hold so AutoRetainer can continue.");
        Svc.Chat.Print(string.Format(Loc.T("AutoRetainer: {0} was unloaded while AutoRetainer was waiting for its character postprocess; stopped waiting and continuing."), holder));
    }

    private static bool IsPluginLoaded(string internalName)
    {
        foreach(var x in Svc.PluginInterface.InstalledPlugins)
        {
            if(x.InternalName == internalName && x.IsLoaded) return true;
        }
        return false;
    }

    // 很快重載（卸載與再載入落在同一秒內）時每秒查一次看不到「不在」，靠這個旗標；新載入的那一份不知道有一把鎖要放。
    private static void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        try
        {
            var holder = Holder;
            if(holder == null || args.Kind == PluginListInvalidationKind.Loaded) return;
            foreach(var name in args.AffectedInternalNames)
            {
                if(name == holder)
                {
                    HolderUnloadSeen = true;
                    return;
                }
            }
        }
        catch(Exception e)
        {
            e.Log();
        }
    }
}
