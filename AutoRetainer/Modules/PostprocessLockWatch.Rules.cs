namespace AutoRetainer.Modules;

/// <summary>角色收尾鎖代放的純判斷（離線探針直接編這一檔）。</summary>
internal static class PostprocessLockWatchRules
{
    /// <summary>持鎖的插件已經不在、鎖不會再有人放時才代放。
    /// 契約：設鎖當下沒確認對方載入中（名字對不到任何插件）＝永不代放；對方還載入著、也沒看到它卸載過＝不放（它靠「AutoRetainer 在等它」互斥）。</summary>
    internal static bool ShouldRelease(bool lockHeld, bool holderLoadedAtLock, bool holderLoadedNow, bool holderUnloadSeen)
        => lockHeld && holderLoadedAtLock && (!holderLoadedNow || holderUnloadSeen);

    /// <summary>每秒查一次：上次查的時間 0＝還沒查過＝立刻查。</summary>
    internal static bool IsCheckDue(long now, long lastCheckAt, long intervalMs)
        => lastCheckAt == 0 || now - lastCheckAt >= intervalMs;
}
