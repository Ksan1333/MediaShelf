using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- 日付の列（2026-12-16 ユーザー希望「スクロールバーをダウンロードのように日別で分けるタイプと、スクロールバーで分けるタイプにしてほしい。全ての画面で」）----
// 日付の順（日付・追加日・更新日の並べ替えか、日時のグループ）に並んだ一覧で、右端のスクロールバーの代わりに日付の列を出す。
// 名前の順などには日付の区切りがないので、いつもスクロールバー。どちらにするかは全部の画面で同じ（設定の「表示」・表示のメニュー・列の右クリック）。
public sealed partial class ShellViewModel
{
    /// <summary>日付の列にするか（切ると、いつもスクロールバー）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlainScrollBar))]
    public partial bool DateRail { get; set; } = true;

    public bool PlainScrollBar => !DateRail;

    /// <summary>並んでいるものが変わった（日付の列を作り直す）。</summary>
    internal event Action? RailChanged;

    partial void OnDateRailChanged(bool value)
    {
        SaveSettings();
        RailChanged?.Invoke();
    }

    [RelayCommand]
    private void SetScrollStyle(string? style) => DateRail = style != "bar";

    [RelayCommand]
    private void ToggleDateRail() => DateRail = !DateRail;

    /// <summary>今の一覧の並びと、日付の列の行（日付の順でなければ、行は空）。</summary>
    internal (IReadOnlyList<GalleryItem> Items, IReadOnlyList<RailMark> Marks) RailOfItems()
    {
        var grouped = IsSectionGrouped;
        if (grouped ? !IsDateGroup(_effectiveGroupBy) : SortBy is not (SortBy.Date or SortBy.Added or SortBy.Modified))
            return ([], []);
        IReadOnlyList<GalleryItem> items = grouped ? ShownInSections() : Items;
        return (items, RailMark.Build(grouped ? DaysOfSections(items) : DaysOfItems(items), DateOnly.FromDateTime(DateTime.Now)));
    }

    /// <summary>見出しで分けた一覧に出ているもの（畳んだ見出しの中は除く）。</summary>
    private List<GalleryItem> ShownInSections()
    {
        var items = new List<GalleryItem>(Works.Count);
        if (IsFolderSectioned && !IsGroupCollapsed(FolderGroupLabel))
            items.AddRange(_folders);
        var (label, collapsed) = ((string?)null, false);
        foreach (var row in Works)
        {
            if (row.GroupLabel != label)
                (label, collapsed) = (row.GroupLabel, IsGroupCollapsed(row.GroupLabel));
            if (!collapsed)
                items.Add(row);
        }
        return items;
    }

    /// <summary>日時の見出しで分けているとき: 見出しごと（細かさも見出しと同じ）。</summary>
    private IEnumerable<(string Part, int Day, object Target)> DaysOfSections(IReadOnlyList<GalleryItem> items)
    {
        var (label, day) = ((string?)null, 0);
        foreach (var item in items)
        {
            if (item is not WorkRow row)
            {
                yield return (FolderGroupLabel, RailMark.Whole, item); // 日付の順ではないので、まとめて 1 行
                continue;
            }
            if (row.GroupLabel != label)
                (label, day) = (row.GroupLabel, DayNumber(DateGroupKey(row.Work, row.SortDateText, _effectiveGroupBy, SortBy)));
            yield return ("", day, row);
        }
    }

    private IEnumerable<(string Part, int Day, object Target)> DaysOfItems(IReadOnlyList<GalleryItem> items)
    {
        // 同じ日付・同じ時刻のあたりが続くので、前と同じなら調べ直さない（20 万件でも、並べるたびに作れるように）
        var (text, textDay) = ("", 0);
        var (hourStart, stampDay) = (DateTime.MinValue, 0);
        var sortBy = SortBy;
        foreach (var item in items)
        {
            switch (item is GroupCard { IsAlbum: true, FolderKey: null, Rows: [var track, ..] } ? track : item)
            {
                case WorkRow row when sortBy == SortBy.Date:
                    var date = row.SortDateText;
                    if (date.Length == 0)
                    {
                        // 作者のページは更新日で混ぜる（ByPostDate）。ほかは、うしろにまとまっている
                        yield return IsAuthorView ? ("", DayNumber(DateGroupKey(row, GroupBy.Day, sortBy)), row) : (NoDateLabel, 0, row);
                        break;
                    }
                    if (date != text)
                        (text, textDay) = (date, FactDatePattern().IsMatch(date) ? DayNumber(DateGroupKey(row.Work, date, GroupBy.Day, sortBy)) : -1);
                    yield return (PartOf(row), textDay, row);
                    break;
                case WorkRow row:
                    yield return (PartOf(row), DayOfStamp(StampOf(row)), row);
                    break;
                case FolderItem folder:
                    yield return (FolderGroupLabel, sortBy == SortBy.Date ? DayNumber(FolderFormats.DateOf(folder.Title)) : DayOfStamp(folder.ModifiedUtc), folder);
                    break;
                case GroupCard { FolderKey: not null } card:
                    yield return (FolderGroupLabel, sortBy == SortBy.Date ? DayNumber(FolderFormats.DateOf(card.Title))
                        : card.Rows.Count == 0 ? 0 : DayOfStamp(card.Rows.Max(StampOf)), card);
                    break;
                default:
                    yield return ("ほか", 0, item);
                    break;
            }
        }

        string PartOf(WorkRow row) => IsAuthorView ? "" : FolderRank(row) == 0 ? "まとまり" : "ファイル";

        DateTime? StampOf(WorkRow row) => sortBy == SortBy.Added ? row.Work.CreatedAt : row.Work.ModifiedAt ?? row.Work.CreatedAt;

        int DayOfStamp(DateTime? stamp)
        {
            if (stamp is not { } value || value == default)
                return 0;
            if (hourStart.Kind == value.Kind && value >= hourStart && value - hourStart < TimeSpan.FromHours(1))
                return stampDay;
            // 1 時間ごとに区切って覚える（日の境目をまたがない）
            var local = value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
            (hourStart, stampDay) = (value - TimeSpan.FromTicks(local.TimeOfDay.Ticks % TimeSpan.TicksPerHour), RailMark.DayOf(local));
            return stampDay;
        }
    }

    /// <summary>「2024-03-05」「2024-03」「2024」を 20240305・20240300・20240000 に（なければ 0）。</summary>
    private static int DayNumber(string? key)
    {
        if (key is not { Length: >= 4 })
            return 0;
        return Part(0, 4) * 10000 + (key.Length >= 7 ? Part(5, 2) * 100 : 0) + (key.Length >= 10 ? Part(8, 2) : 0);

        int Part(int at, int length) => int.Parse(key.AsSpan(at, length), NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
