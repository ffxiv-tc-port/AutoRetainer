namespace AutoRetainer.Scheduler.Tasks;

/// <summary>
/// 換角每一步的計時（只給診斷 log 用）。純計時，不碰遊戲與 Dalamud：離線探針直接編這個檔。只在框架執行緒上用。
/// 契約：<see cref="Arm"/> 在排入換角時呼叫；第一次真正執行到換角任務時 <see cref="NoteRunning"/>；
/// 每一步完成時 <see cref="Mark"/>；登入完成或放棄時 <see cref="End"/>。
/// </summary>
internal sealed class CharacterSwitchTrace
{
    /// <summary>超過這麼久還沒走完的換角視為中途被中止，之後的步驟不再計時（選角那一步的任務上限約 16.7 分鐘）。</summary>
    internal const long StaleMs = 30 * 60 * 1000;

    /// <summary>本次插件載入以來第幾次換角（1 起）。</summary>
    internal int Seq { get; private set; }
    /// <summary>目標角色在角色清單中的位置（1 起）；0＝清單裡找不到。刻意不記名字。</summary>
    internal int CharIndex { get; private set; }
    internal int SelectClicks { get; private set; }
    internal int WorldClicks { get; private set; }
    /// <summary>標題畫面實際按下「開始」的次數；<see cref="Arm"/> 歸零，換角結束後仍保留給連線錯誤診斷讀。</summary>
    internal int StartClicks { get; private set; }
    /// <summary>本次換角第一次按「開始」的時刻；0＝還沒按過。</summary>
    internal long FirstStartClickAt { get; private set; }
    /// <summary>最近一次 <see cref="Arm"/> 的時刻；<see cref="End"/> 不清。0＝本次載入沒有換角。</summary>
    internal long LastArmedAt { get; private set; }
    /// <summary>選角清單暫時鎖住（伺服器還沒回應）累計的毫秒數。</summary>
    internal long LockedMs { get; private set; }
    /// <summary>排入後等前面的任務（例如角色收尾）多久才輪到換角任務；還沒輪到＝0。</summary>
    internal long QueueWaitMs => runAt == 0 ? 0 : runAt - armedAt;

    private long armedAt;
    private long runAt;
    private long lastAt;
    private long lockedLast;
    private bool firstMarkDone;

    internal bool Armed => armedAt != 0;

    internal void Arm(long now, int charIndex)
    {
        Seq++;
        CharIndex = charIndex;
        armedAt = now;
        lastAt = now;
        runAt = 0;
        lockedLast = 0;
        LockedMs = 0;
        SelectClicks = 0;
        WorldClicks = 0;
        StartClicks = 0;
        FirstStartClickAt = 0;
        LastArmedAt = now;
        firstMarkDone = false;
    }

    internal void NoteRunning(long now)
    {
        if(!Live(now) || runAt != 0) return;
        runAt = now;
        lastAt = now;
    }

    internal void NoteLocked(long now)
    {
        if(!Live(now)) return;
        if(lockedLast != 0 && now - lockedLast < 1000) LockedMs += now - lockedLast;
        lockedLast = now;
    }

    internal void NoteSelectClick() => SelectClicks++;
    internal void NoteWorldClick() => WorldClicks++;

    internal void NoteStartClick(long now)
    {
        if(StartClicks++ == 0) FirstStartClickAt = now;
    }

    /// <returns>false＝沒有進行中的換角（沒排入、已結束或逾期），呼叫端不要記。</returns>
    /// <param name="first">這是本次換角第一個記下的步驟（呼叫端順便印 <see cref="QueueWaitMs"/>）。</param>
    internal bool Mark(long now, out long sincePrev, out long sinceStart, out bool first)
    {
        sincePrev = sinceStart = 0;
        first = false;
        if(!Live(now)) return false;
        sincePrev = now - lastAt;
        sinceStart = now - armedAt;
        lastAt = now;
        first = !firstMarkDone;
        firstMarkDone = true;
        return true;
    }

    internal void End() => armedAt = 0;

    private bool Live(long now)
    {
        if(armedAt == 0) return false;
        if(now - armedAt <= StaleMs) return true;
        armedAt = 0;
        return false;
    }
}
