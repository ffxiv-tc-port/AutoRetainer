namespace AutoRetainer.Modules;

/// <summary>自動前進歸屬的純判斷（離線探針直接編這一檔）。</summary>
internal static class AutomoveRules
{
    /// <summary>ECommons <c>NeoTasks.ApproachObjectViaAutomove</c> 的任務名前綴；它自己送 /automove on、不經 <see cref="AutomoveManager"/>。</summary>
    internal const string NeoApproachTaskPrefix = "ApproachObjectViaAutomove(";

    internal static bool IsNeoApproachTask(string taskName)
        => taskName != null && taskName.StartsWith(NeoApproachTaskPrefix, StringComparison.Ordinal);

    /// <summary>主佇列目前正在跑 NeoTasks 的走近步驟、而自動前進開著＝這個自動前進是我們開的。</summary>
    internal static bool ShouldAdoptAutorun(string currentTaskName, bool autoRunning)
        => autoRunning && IsNeoApproachTask(currentTaskName);
}
