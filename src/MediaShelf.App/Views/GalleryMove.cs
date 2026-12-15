using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// カード表示のキー操作（2026-12-15）: 矢印・Home / End・PageUp / PageDown を押したときに選ぶ項目を決める。エクスプローラーのアイコンの表示と同じく、
/// ←→ は行の端で前後の行へ続き、↑↓ は同じ列の上下へ動く（短い行では右端）。見出しは飛ばす。段組みは <see cref="MasonryPanel.Neighbor"/>。
/// </summary>
public static class GalleryMove
{
    /// <param name="rows">今並べている行。</param>
    /// <param name="from">今の項目（行の中になければ null を返す）。</param>
    /// <param name="page">PageUp / PageDown で動かす行の数。</param>
    /// <param name="column">↑↓ を続けて押している間の列（短い行を通っても元の列に戻る）。-1 なら今の項目の列。</param>
    public static GalleryItem? InRows(IReadOnlyList<GalleryRow> rows, GalleryItem? from, Key key, int page, ref int column)
    {
        if (key is Key.Home or Key.End)
        {
            column = -1;
            var edge = key == Key.Home ? Step(rows, -1, 1) : Step(rows, rows.Count, -1);
            return edge < 0 ? null : Cards(rows, edge)[key == Key.Home ? 0 : ^1];
        }
        var (row, at) = Find(rows, from);
        if (row < 0)
            return null;
        var cards = Cards(rows, row);
        if (key is Key.Left or Key.Right)
        {
            column = -1;
            var next = at + (key == Key.Left ? -1 : 1);
            if (next >= 0 && next < cards.Count)
                return cards[next];
            var beside = Step(rows, row, key == Key.Left ? -1 : 1);
            return beside < 0 ? from : Cards(rows, beside)[key == Key.Left ? ^1 : 0];
        }
        if (column < 0)
            column = at;
        var down = key is Key.Down or Key.PageDown ? 1 : -1;
        var to = row;
        for (var left = key is Key.PageUp or Key.PageDown ? Math.Max(1, page) : 1; left > 0 && Step(rows, to, down) is >= 0 and var found; left--)
            to = found;
        return to == row ? from : Cards(rows, to)[Math.Min(column, Cards(rows, to).Count - 1)];
    }

    /// <summary>項目のある行と、その中の位置（なければ -1）。</summary>
    public static (int Row, int At) Find(IReadOnlyList<GalleryRow> rows, GalleryItem? item)
    {
        if (item is not null)
            for (var i = 0; i < rows.Count; i++)
                if (rows[i] is CardRow card)
                    for (var j = 0; j < card.Items.Count; j++)
                        if (ReferenceEquals(card.Items[j], item))
                            return (i, j);
        return (-1, -1);
    }

    private static IReadOnlyList<GalleryItem> Cards(IReadOnlyList<GalleryRow> rows, int row) => ((CardRow)rows[row]).Items;

    /// <summary>row の次（前）の、カードのある行。なければ -1。</summary>
    private static int Step(IReadOnlyList<GalleryRow> rows, int row, int by)
    {
        for (var i = row + by; i >= 0 && i < rows.Count; i += by)
            if (rows[i] is CardRow { Items.Count: > 0 })
                return i;
        return -1;
    }
}
