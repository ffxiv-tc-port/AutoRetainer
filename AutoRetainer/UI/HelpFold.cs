using TcUiKit;

namespace AutoRetainer.UI;

/// <summary>
/// 頁首固定說明的收合：平常只畫說明圖示（指著看全文、點一下就地展開）。
/// 展開狀態只存記憶體、所有頁共用；鍵是說明文字本身（TcUi.FoldText 的契約）。
/// 狀態、警示不可用這個收。
/// </summary>
internal static class HelpFold
{
    private static readonly HashSet<string> Expanded = new(StringComparer.Ordinal);

    internal static void Draw(string text, bool sameLine = true) => TcUi.FoldText(text, Expanded, false, sameLine);
}
