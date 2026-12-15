namespace AutoRetainer.Modules.Multi;

// 純判斷，不碰遊戲與 Dalamud：離線探針直接編這一個檔。
/// <summary>人在房子裡、附近沒有傳喚鈴、已排入「進工坊」時，記住同一個角色連續排了幾次。只在框架執行緒用。</summary>
internal sealed class WorkshopEntryTracker
{
    /// <summary>連續這麼多次都沒走到工坊的鈴就不再等，照一般檢查剔除；沒有上限會永遠重排。</summary>
    internal const int MaxAttempts = 3;

    private ulong Cid;

    internal int Attempts { get; private set; }

    /// <summary>剛排入一次進工坊。回 true ＝ 這一次先不因「附近沒有鈴」剔除角色。</summary>
    internal bool NoteQueued(ulong cid)
    {
        if(cid != Cid)
        {
            Cid = cid;
            Attempts = 0;
        }
        return ++Attempts <= MaxAttempts;
    }

    /// <summary>真的和鈴互動到了。</summary>
    internal void NoteBellReached() => Attempts = 0;
}
