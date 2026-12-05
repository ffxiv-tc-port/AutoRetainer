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

    /// <summary>
    /// 要通知的結局：三種「多角色模式自己判斷做完而收尾」，加上「跑一輪途中 AutoRetainer 自己停下多角色模式」（<see cref="SelfStopped"/>）。
    /// <see cref="None"/>＝不通知（使用者、別的插件、手動換角、多角色模式被外力開關、未知代碼）。
    /// </summary>
    internal enum AutoEndKind
    {
        None,
        Returned,
        ReturnTimeout,
        ReturnMissing,
        SelfStopped,
    }

    /// <summary>AutoRetainer 自己停下多角色模式的原因；<see cref="Unknown"/>＝來源字串沒對到下面任何一條（通知改說「原因請看記錄」）。</summary>
    internal enum SelfStopReason
    {
        Unknown,
        DuplicateLogin,
        TooManyErrors,
        ScheduledShutdown,
        InventoryFull,
        NoRepairMaterials,
        NoFuel,
        OtherDataCenter,
    }

    /// <summary>跑一輪就回來自己收尾時傳給 <c>MultiMode.SetEnabled</c> 的來源字串都以此開頭。</summary>
    internal const string RoundTripSourcePrefix = "跑一輪就回來";

    /// <param name="stoppedByAutoRetainer">只對 <see cref="ResultCode.CancelledMultiOff"/> 有意義：關掉多角色模式的是 AutoRetainer 自己（見 <see cref="IsAutoRetainerSelfStop"/>）。</param>
    internal static AutoEndKind ClassifyAutoEnd(string resultCode, bool stoppedByAutoRetainer = false) => resultCode switch
    {
        ResultCode.Returned => AutoEndKind.Returned,
        ResultCode.ReturnTimeout => AutoEndKind.ReturnTimeout,
        ResultCode.ReturnMissing => AutoEndKind.ReturnMissing,
        ResultCode.CancelledMultiOff when stoppedByAutoRetainer => AutoEndKind.SelfStopped,
        _ => AutoEndKind.None,
    };

    /// <summary>最後一次開關變更是「關閉、來源是 AutoRetainer、而且不是跑一輪就回來自己的收尾」。</summary>
    internal static bool IsAutoRetainerSelfStop(bool lastChangeEnabled, bool causeIsAutoRetainer, string source)
        => !lastChangeEnabled && causeIsAutoRetainer && !(source ?? "").StartsWith(RoundTripSourcePrefix, StringComparison.Ordinal);

    /// <summary>來源字串逐字對到 <c>MultiMode.SetEnabled(false, …, AutoRetainer)</c> 的呼叫點；對不到＝<see cref="SelfStopReason.Unknown"/>，不把字串原樣給使用者看。</summary>
    internal static SelfStopReason ClassifySelfStopSource(string source) => source switch
    {
        "偵測到重複登入同一角色" => SelfStopReason.DuplicateLogin,
        "短時間內錯誤過多（Fatal error）" => SelfStopReason.TooManyErrors,
        "排程關機時間到" => SelfStopReason.ScheduledShutdown,
        "潛水艇：背包已滿（設定為停止）" => SelfStopReason.InventoryFull,
        "潛水艇：修理材料不足（設定為停止）" => SelfStopReason.NoRepairMaterials,
        "潛水艇：燃料不足（設定為停止）" => SelfStopReason.NoFuel,
        "未登入時的錯誤訊息：角色正在其他資料中心遊玩、無法操作" => SelfStopReason.OtherDataCenter,
        _ => SelfStopReason.Unknown,
    };

    /// <summary>開始前等 Lifestream 的上限；到了照樣開始。</summary>
    internal const long LifestreamWaitMaxMs = 60_000;

    /// <summary>開始前 Lifestream 忙時的三種決定。</summary>
    internal enum StartWait
    {
        Go,
        Wait,
        GoAfterTimeout,
    }

    /// <param name="waitedMs">從按下開始到現在已經等了多久。</param>
    internal static StartWait DecideStartWait(bool lifestreamBusy, long waitedMs)
        => !lifestreamBusy ? StartWait.Go : waitedMs >= LifestreamWaitMaxMs ? StartWait.GoAfterTimeout : StartWait.Wait;

    /// <summary>
    /// 要不要為這一趟發通知；放行時把 <paramref name="lastNotifiedTrip"/> 記成這一趟，同一趟第二次一律回 <see cref="AutoEndKind.None"/>。
    /// 編號 ≤0（沒有進行中的一趟）不放行。
    /// </summary>
    internal static AutoEndKind TakeAutoEndNotice(int tripId, string resultCode, ref int lastNotifiedTrip, bool stoppedByAutoRetainer = false)
    {
        if(tripId <= 0 || tripId == lastNotifiedTrip) return AutoEndKind.None;
        var kind = ClassifyAutoEnd(resultCode, stoppedByAutoRetainer);
        if(kind != AutoEndKind.None) lastNotifiedTrip = tripId;
        return kind;
    }

    /// <summary>重載紀錄（行程級共享資料，<c>long[ReloadRecordLength]</c>）：[0]＝要回去的角色 CID（ulong 原樣轉 long）、[1]＝這一趟的編號、
    /// [2]＝階段（ReloadPhase*）、[3]＝開始的來源種類（MultiModeChangeCause 的整數值，等 Lifestream 那一段開始時用）。全 0＝沒有紀錄。
    /// 只用 BCL 型別：新版插件在新的 AssemblyLoadContext，插件自己的型別轉不回來。</summary>
    internal const int ReloadRecordLength = 4;
    internal const int ReloadPhaseNone = 0;
    internal const int ReloadPhaseWaitingLifestream = 1;
    internal const int ReloadPhaseRunning = 2;
    internal const int ReloadPhaseReturning = 3;

    internal static void EncodeReloadRecord(long[] record, ulong cid, int tripId, int phase, int cause)
    {
        if(record == null || record.Length < ReloadRecordLength) return;
        record[0] = unchecked((long)cid);
        record[1] = tripId;
        record[2] = phase;
        record[3] = cause;
    }

    /// <summary>格式不對（長度、CID 0、編號 ≤0 或超出 int、階段不認得）一律回 false＝不接續。</summary>
    internal static bool TryDecodeReloadRecord(long[] record, out ulong cid, out int tripId, out int phase, out int cause)
    {
        cid = 0;
        tripId = 0;
        phase = ReloadPhaseNone;
        cause = 0;
        if(record == null || record.Length < ReloadRecordLength) return false;
        if(record[0] == 0 || record[1] <= 0 || record[1] > int.MaxValue) return false;
        if(record[2] is not (ReloadPhaseWaitingLifestream or ReloadPhaseRunning or ReloadPhaseReturning)) return false;
        if(record[3] < int.MinValue || record[3] > int.MaxValue) return false;
        cid = unchecked((ulong)record[0]);
        tripId = (int)record[1];
        phase = (int)record[2];
        cause = (int)record[3];
        return true;
    }

    /// <summary>載入時要不要接續上一個實例那一趟：只認更新與重載（與多角色模式的恢復同一個條件），而且紀錄格式正確。</summary>
    internal static bool ShouldResumeAfterLoad(bool updateOrReload, bool recordValid) => updateOrReload && recordValid;

    /// <summary>跑一輪進行中、多角色模式關著：重載後多角色模式還在等恢復＝先等，不當成被關掉。</summary>
    internal static bool TreatMultiOffAsCancel(bool multiModeEnabled, bool multiModeRestorePending) => !multiModeEnabled && !multiModeRestorePending;
}
