using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>並べ替え（§5.3）。</summary>
public sealed partial class ShellViewModel
{
    // ---- 並べ替え（§5.3） ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortLabel), nameof(SortShortLabel))]
    public partial SortBy SortBy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortLabel), nameof(SortShortLabel), nameof(IsSortAscending))]
    public partial bool SortDescending { get; set; }

    public bool IsSortAscending => !SortDescending;

    partial void OnSortByChanged(SortBy value)
    {
        // 2026-11-27 ユーザー希望「評価と色ラベルの概念はいらないです」: 前に覚えた「評価」の並べ替えは名前にする
        if (value == SortBy.Rating)
        {
            SortBy = SortBy.Name;
            return;
        }
        OnPropertyChanged(nameof(CanArrangeCollection));
        OnSortChanged();
    }
    partial void OnSortDescendingChanged(bool value) => OnSortChanged();

    private void OnSortChanged()
    {
        if (_applyingView)
            return; // 項目の切り替え中（このあと一覧を作り直す）
        ApplyFilter();
        RememberView();
        SaveSettings();
    }

    public string SortLabel => SortLabelOf(SortBy) + (SortDescending ? "（降順）" : "（昇順）");

    /// <summary>並べ方の短い名前（作者のページの見出しの下に、そのまま出す）。</summary>
    public string SortShortLabel => (SortBy, SortDescending) switch
    {
        (SortBy.Date, true) => "新しい順",
        (SortBy.Date, false) => "古い順",
        (SortBy.Size, true) => "大きい順",
        (SortBy.Size, false) => "小さい順",
        (SortBy.Name, false) => "名前順",
        (SortBy.Manual, false) => "手で並べた順",
        _ => SortLabel,
    };

    public static string SortLabelOf(SortBy sortBy) => sortBy switch
    {
        SortBy.Date => "日付（投稿日・発行日）",
        SortBy.Added => "追加日",
        SortBy.Modified => "更新日",
        SortBy.Size => "容量",
        SortBy.Kind => "種類",
        SortBy.Rating => "評価",
        SortBy.Manual => "手で並べた順",
        _ => "名前",
    };

    [RelayCommand]
    private void SetSortBy(SortBy sortBy) => SortBy = sortBy;

    /// <summary>
    /// v0.60.0: 詳細（リスト）の列の見出しを押した。違う列ならその列で昇順に、同じ列なら向きを逆にする（エクスプローラーと同じ）。
    /// </summary>
    [RelayCommand]
    private void SortByHeader(SortBy sortBy)
    {
        if (SortBy == sortBy)
        {
            SortDescending = !SortDescending;
            return;
        }
        SortBy = sortBy;
        SortDescending = false;
    }

    [RelayCommand]
    private void SortAscending() => SortDescending = false;

    [RelayCommand]
    private void SortDescendingOrder() => SortDescending = true;

    /// <summary>
    /// 作品を並べ替える（§5.3）。rows は作品の一覧の並び（CatalogStore.WorkOrder: フォルダーが先・名前（ファイル名・フォルダー名）の Windows の比べ方）で来るので、
    /// 名前順では並べ直さず、ほかの基準では順序を保つ並べ替え（同じ値なら名前の順のまま）にする（20 万件規模で比較の回数を減らすため）。
    /// 2026-11-20 ユーザー指摘「ギャラリーの名前での並び順などがエクスプローラーの並び方と一致しない」: エクスプローラーと同じく、どの基準でもフォルダーの作品が先で、
    /// 降順は昇順をそっくり逆にする（フォルダーは後ろになり、同じ値の中も名前の逆順）。前は降順でも同じ値の中は名前の昇順で、フォルダーとファイルを混ぜていた。
    /// 日付（投稿日・発行日）のない作品は、昇順・降順とも後ろ（その中は名前の順。降順なら逆）。グループ化はこの後に安定な並べ替えで行うので、グループ内もこの順になる。
    /// 差分で入れる位置を決める比べ方（RowOrder）も同じ決まりにする。
    /// </summary>
    private List<WorkRow> Sort(IEnumerable<WorkRow> rows)
    {
        List<WorkRow> sorted;
        if (SortBy == SortBy.Date && IsPhotosPage)
            return ByTaken(rows);
        if (SortBy == SortBy.Date && IsAuthorView)
            return [.. ByPostDate(rows, r => (r.Work, r.SortDateText), SortDescending)];
        if (SortBy == SortBy.Date)
        {
            var dated = new List<WorkRow>();
            var undated = new List<WorkRow>();
            foreach (var row in rows)
                (row.SortDateText.Length == 0 ? undated : dated).Add(row);
            sorted = ByDate(dated);
            if (SortDescending)
            {
                sorted.Reverse();
                undated.Reverse();
            }
            sorted.AddRange(undated);
            return sorted;
        }
        // 作者のページは、いろいろなフォルダーの作品を一緒に並べるところ。フォルダーの作品も、ほかの作品と同じ並びに入れる（新しい順で、うしろに回さない）
        if (IsCollectionView)
            rows = ByHand(rows); // メモを行に付ける。ほかの並べ方で同じ値のときも、手で並べた順
        Func<WorkRow, int> folders = IsAuthorView || IsCollectionView ? _ => 0 : FolderRank;
        sorted = SortBy switch
        {
            SortBy.Added => [.. rows.OrderBy(folders).ThenBy(r => r.Work.CreatedAt)],
            SortBy.Modified => [.. rows.OrderBy(folders).ThenBy(r => r.Work.ModifiedAt ?? r.Work.CreatedAt)],
            SortBy.Size => [.. rows.OrderBy(folders).ThenBy(r => r.Work.SizeBytes)],
            SortBy.Kind => [.. rows.OrderBy(folders).ThenBy(r => Array.IndexOf(KindOrder, r.Kind))],
            SortBy.Rating => [.. rows.OrderBy(folders).ThenBy(r => r.Work.Rating)],
            SortBy.Manual => ByHand(rows),
            _ => [.. rows],
        };
        if (SortDescending)
            sorted.Reverse();
        return sorted;
    }

    /// <summary>
    /// 日付のある行を、フォルダーが先・日付の順に並べる（同じ日付の中は元の並びのまま。OrderBy・ThenBy と同じ結果）。
    /// 2026-12-15: 日付は作品が 21 万件あっても数千種類なので、同じ日付を集めてから日付だけを比べる（1 件ずつ比べると 0.1 秒以上かかっていた）。
    /// </summary>
    internal static List<WorkRow> ByDate(IEnumerable<WorkRow> dated)
    {
        var days = new Dictionary<(int Rank, string Date), List<WorkRow>>();
        var count = 0;
        foreach (var row in dated)
        {
            var key = (FolderRank(row), row.SortDateText);
            if (!days.TryGetValue(key, out var day))
                days[key] = day = [];
            day.Add(row);
            count++;
        }
        var sorted = new List<WorkRow>(count);
        foreach (var (_, day) in days.OrderBy(d => d.Key.Rank).ThenBy(d => d.Key.Date, StringComparer.Ordinal))
            sorted.AddRange(day);
        return sorted;
    }

    /// <summary>エクスプローラーと同じくフォルダーが先: フォルダーの作品は 0、ファイル・ファイルの束は 1。</summary>
    private static int FolderRank(WorkRow row) => WorkOrdering.FolderRank(row.Work);

    /// <summary>
    /// フォルダー画面のフォルダーの並び（2026-11-20 エクスプローラーと同じにした。昇順ならファイルより先、降順なら後ろ。Items）。
    /// 名前は Windows の比べ方（前は文字コードの自然順）。容量はフォルダーの大きさ（読んでいなければ 0 なので名前の順）、追加日・更新日はフォルダーの更新日時
    /// （ファイルの行と同じ）、日付（投稿日・発行日）は名前の日付（なければ後ろ）、種類は名前の順。同じ値なら名前の順で、降順は昇順をそっくり逆にする
    /// （前は降順でも名前以外は昇順のままで、追加日・更新日・日付・種類は名前の昇順だった）。
    /// </summary>
    private IEnumerable<FolderItem> SortFolders(IEnumerable<FolderItem> folders)
    {
        var byName = ExplorerOrder.Sort(folders, f => f.Title);
        List<FolderItem> sorted;
        if (SortBy == SortBy.Date)
        {
            var dated = byName.Where(f => FolderFormats.DateOf(f.Title) is not null).OrderBy(f => FolderFormats.DateOf(f.Title), StringComparer.Ordinal).ToList();
            var undated = byName.Where(f => FolderFormats.DateOf(f.Title) is null).ToList();
            if (SortDescending)
            {
                dated.Reverse();
                undated.Reverse();
            }
            return [.. dated, .. undated];
        }
        sorted = SortBy switch
        {
            SortBy.Size => [.. byName.OrderBy(f => f.SizeBytes)],
            SortBy.Added or SortBy.Modified => [.. byName.OrderBy(f => f.ModifiedUtc)],
            _ => byName,
        };
        if (SortDescending)
            sorted.Reverse();
        return sorted;
    }
}
