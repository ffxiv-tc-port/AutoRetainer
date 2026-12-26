namespace AutoRetainer.Modules;

/// <summary>
/// 合併存檔的計時：第一次要求起最晚 <c>maxDelayMs</c> 到期一次；期間任何一次實際存檔都會清掉要求。
/// 到期時刻從第一次要求起算、後續要求不延後，連續要求不會讓存檔無限期拖下去。
/// 純邏輯、無相依（離線探針直接編這個檔）；只在框架執行緒呼叫。
/// </summary>
internal sealed class DeferredSaveGate(long maxDelayMs)
{
    private long Due;

    internal bool Pending => Due != 0;

    internal void Request(long nowMs)
    {
        if(Due == 0) Due = nowMs + maxDelayMs;
    }

    internal void Clear() => Due = 0;

    /// <summary>到期就清掉並回 true（呼叫端負責存檔）；先清再存，存檔擲例外也不會每幀重試。</summary>
    internal bool TakeDue(long nowMs)
    {
        if(Due == 0 || nowMs < Due) return false;
        Due = 0;
        return true;
    }
}
