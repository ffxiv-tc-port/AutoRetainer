namespace AutoRetainer.Modules.Multi;

// 純判斷，不碰遊戲與 Dalamud：離線探針直接編這一個檔。本檔不可宣告帶初始式的 static 欄位（partial 跨檔初始化順序）。
internal static partial class MultiModeRoundTrip
{
    /// <summary>每一趟結束時記下的結果代碼；IPC 原樣交出去，改名＝破壞巨集的契約。</summary>
    internal static class ResultCode
    {
        /// <summary>做完了，人在原角色上（含本來就在），多角色模式已關。</summary>
        internal const string Returned = "returned";
        /// <summary>做完了、多角色模式已關，但期限內沒能換回原角色。</summary>
        internal const string ReturnTimeout = "return_timeout";
        /// <summary>做完了、多角色模式已關，但原角色已不在角色清單裡。</summary>
        internal const string ReturnMissing = "return_missing";
        internal const string CancelledMultiOff = "cancelled_multi_off";
        internal const string CancelledMultiOn = "cancelled_multi_on";
        internal const string CancelledRelog = "cancelled_relog";
        internal const string CancelledUser = "cancelled_user";
        internal const string CancelledStop = "cancelled_stop";
        internal const string CancelledIpc = "cancelled_ipc";
    }

    /// <summary>「多角色模式自己判斷做完而收尾」的三種結局；<see cref="None"/>＝不是自動結束（取消類、未知代碼）。</summary>
    internal enum AutoEndKind
    {
        None,
        Returned,
        ReturnTimeout,
        ReturnMissing,
    }

    /// <summary>取消類（使用者、別的插件、手動換角、多角色模式被外力開關）一律不算自動結束。</summary>
    internal static AutoEndKind ClassifyAutoEnd(string resultCode) => resultCode switch
    {
        ResultCode.Returned => AutoEndKind.Returned,
        ResultCode.ReturnTimeout => AutoEndKind.ReturnTimeout,
        ResultCode.ReturnMissing => AutoEndKind.ReturnMissing,
        _ => AutoEndKind.None,
    };

    /// <summary>
    /// 要不要為這一趟發「自動結束」通知；放行時把 <paramref name="lastNotifiedTrip"/> 記成這一趟，同一趟第二次一律回 <see cref="AutoEndKind.None"/>。
    /// 編號 ≤0（沒有進行中的一趟）不放行。
    /// </summary>
    internal static AutoEndKind TakeAutoEndNotice(int tripId, string resultCode, ref int lastNotifiedTrip)
    {
        if(tripId <= 0 || tripId == lastNotifiedTrip) return AutoEndKind.None;
        var kind = ClassifyAutoEnd(resultCode);
        if(kind != AutoEndKind.None) lastNotifiedTrip = tripId;
        return kind;
    }
}
