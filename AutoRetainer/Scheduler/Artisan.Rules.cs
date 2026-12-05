namespace AutoRetainer.Scheduler;

// 純判斷，不碰遊戲與 Dalamud：離線探針直接編這一個檔。本檔不可宣告帶初始式的 static 欄位（partial 跨檔初始化順序）。
internal static partial class Artisan
{
    /// <summary>這次接手檢查要不要做。被別的插件壓制時一律不做：壓制期間排程器不跑，接手只會叫停 Artisan、
    /// 重開排程，下一次檢查又看到「沒開」再來一次，替壓制方驅動的製作每輪都打斷一次。</summary>
    /// <remarks>只擋接手；「交還 Artisan」那段不受影響，壓制前就接手的那一次照舊由它收尾。</remarks>
    internal static bool TakeoverCheckAllowed(bool checkDue, bool suppressed, bool retainerPassAvailable)
        => checkDue && !suppressed && retainerPassAvailable;
}
