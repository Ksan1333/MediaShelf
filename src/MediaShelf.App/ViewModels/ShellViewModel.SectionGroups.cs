using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 日時・年齢区分のグループ（2026-11-22 ユーザー希望「ギャラリーのグループ化は日時（年ごと、月ごと、日ごと）、年齢区分でできるようにしてほしく、
// そのグループは開閉可能なセクションに分けてほしい」）----
// - 日時: 並べ替えが追加日・更新日ならその日時、ほかは作品の日付（投稿日・発行日・撮影日・名前の頭の日付。並べ替えの「日付」と同じ）、
//   なければファイルの更新日（なければ追加日）。作品の日付が年だけ・年月だけなら、その細かさの見出しにする（「2024年」のまま月ごとに入る）。
//   見出しの並びは、並べ替えが日時（日付・追加日・更新日）ならその向き、ほかは新しい順。どれでもないもの（日付なし）はいちばん後ろ。
// - 年齢区分: 作品の実際の区分（手で決めた値 → AI → フォルダーの既定。カードの札と同じ）で 一般 → R15 → R18 → 未分類 の順。
// - どちらも見せ方（フォルダーにまとめる）を使わず、いつも見出しで分ける。見出しを押すと開け閉めでき、リスト表示の見出しも同じ。
//   右クリックの「すべての見出しを開く／畳む」でまとめて切り替える（ほかのグループの見出しも同じ）。
public sealed partial class ShellViewModel
{
    /// <summary>日時でまとめる基準か。</summary>
    internal static bool IsDateGroup(GroupBy groupBy) => groupBy is GroupBy.Year or GroupBy.Month or GroupBy.Day;

    /// <summary>見せ方を使わず、いつも見出しで分ける基準か（日時・年齢区分・品番）。</summary>
    internal static bool IsSectionOnlyGroup(GroupBy groupBy) => IsDateGroup(groupBy) || groupBy is GroupBy.Age or GroupBy.Product;

    /// <summary>見出しを開け閉めできる一覧か（右クリックの「すべての見出しを開く／畳む」を出す）。</summary>
    public bool CanToggleAllGroups => IsSectionGrouped && IsGalleryPage;

    /// <summary>見出しの開け閉めを変えるたびに増やす（リスト表示の見出しの開け閉めを描き直す）。</summary>
    [ObservableProperty]
    public partial int GroupToggleVersion { get; private set; }

    /// <summary>リスト表示の見出し（名前で開け閉め）が畳まれているか。</summary>
    public bool IsGroupLabelCollapsed(string? label) => label is not null && IsGroupCollapsed(label);

    /// <summary>リスト表示の見出しを押したとき: その見出しを開け閉めする（カードの見出しと同じ状態を使う）。</summary>
    [RelayCommand]
    private void ToggleGroupLabel(object? label)
    {
        if (label is not string name)
            return;
        if (!_toggledGroups.Add(name))
            _toggledGroups.Remove(name);
        GroupToggleVersion++;
        BuildRows();
    }

    /// <summary>右クリック「すべての見出しを開く」。</summary>
    [RelayCommand]
    private void ExpandAllGroups()
    {
        _toggledGroups.Clear();
        GroupToggleVersion++;
        BuildRows();
    }

    /// <summary>右クリック「すべての見出しを畳む」。</summary>
    [RelayCommand]
    private void CollapseAllGroups()
    {
        foreach (var row in Works)
            _toggledGroups.Add(row.GroupLabel);
        if (IsFolderSectioned && _folders.Count > 0)
            _toggledGroups.Add(FolderGroupLabel);
        GroupToggleVersion++;
        BuildRows();
    }

    public const string NoDateLabel = "日付なし";

    /// <summary>作品の日付の頭（「2024-01-05」「2024/1/5」「2024年1月5日」「20240105」「2024-01」「2024」）。</summary>
    [GeneratedRegex(@"^(?<y>\d{4})(?:[-/.年]?(?<m>\d{1,2})(?:[-/.月]?(?<d>\d{1,2}))?)?")]
    private static partial Regex FactDatePattern();

    /// <summary>
    /// 作品の日時の並べられる鍵（「2024」「2024-03」「2024-03-05」。細かさは基準と作品の日付の細かさの粗いほう）。日付がなければ ""。
    /// </summary>
    internal static string DateGroupKey(WorkRow row, GroupBy groupBy, SortBy sortBy) => DateGroupKey(row.Work, row.SortDateText, groupBy, sortBy);

    /// <param name="date">作品の日付（WorkRow.SortDateText・SortDateOf）。</param>
    private static string DateGroupKey(WorkSummary work, string date, GroupBy groupBy, SortBy sortBy)
    {
        var precision = groupBy switch { GroupBy.Year => 1, GroupBy.Month => 2, _ => 3 };
        DateTime? stamp = sortBy switch
        {
            SortBy.Added => work.CreatedAt,
            SortBy.Modified => work.ModifiedAt ?? work.CreatedAt,
            _ => null,
        };
        if (stamp is null && FactDatePattern().Match(date) is { Success: true } match
            && int.TryParse(match.Groups["y"].Value, out var year) && year is >= 1900 and <= 2999)
        {
            var month = match.Groups["m"].Success && int.TryParse(match.Groups["m"].Value, out var m) && m is >= 1 and <= 12 ? m : 0;
            var day = month > 0 && match.Groups["d"].Success && int.TryParse(match.Groups["d"].Value, out var d) && d >= 1 && d <= DateTime.DaysInMonth(year, month) ? d : 0;
            return precision == 1 || month == 0 ? $"{year:D4}"
                : precision == 2 || day == 0 ? $"{year:D4}-{month:D2}"
                : $"{year:D4}-{month:D2}-{day:D2}";
        }
        stamp ??= work.ModifiedAt ?? work.CreatedAt;
        if (stamp is not { } value || value == default)
            return "";
        var local = value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
        return precision switch
        {
            1 => local.ToString("yyyy", CultureInfo.InvariantCulture),
            2 => local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            _ => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>日時の鍵の見出し（「2024年」「2024年3月」「2024年3月5日（火）」）。</summary>
    public static string DateGroupLabel(string key)
    {
        if (key.Length == 0)
            return NoDateLabel;
        var parts = key.Split('-');
        var year = int.Parse(parts[0], CultureInfo.InvariantCulture);
        if (parts.Length == 1)
            return $"{year}年";
        var month = int.Parse(parts[1], CultureInfo.InvariantCulture);
        if (parts.Length == 2)
            return $"{year}年{month}月";
        var day = int.Parse(parts[2], CultureInfo.InvariantCulture);
        var week = new DateTime(year, month, day).ToString("ddd", CultureInfo.GetCultureInfo("ja-JP"));
        return $"{year}年{month}月{day}日（{week}）";
    }

    /// <summary>年齢区分の見出しの並び（一般 → R15 → R18 → 未分類）。</summary>
    /// <summary>品番の頭と、その見出し（2 本以上ある頭だけ）。</summary>
    private IReadOnlyDictionary<string, string> _productLabels = new Dictionary<string, string>();

    private static int AgeGroupRank(AgeRating rating) => rating switch
    {
        AgeRating.General => 0,
        AgeRating.R15 => 1,
        AgeRating.R18 => 2,
        _ => 3,
    };

    /// <summary>日時・年齢区分の見出し（差分で反映するときに前と比べる。ApplyGrouping と同じ決め方）。</summary>
    private string SectionGroupLabel(WorkRow row, GroupBy groupBy) =>
        groupBy == GroupBy.Product ? ProductGroups.LabelOf(row.Work, _productLabels)
        : groupBy == GroupBy.Age ? AgeLabels.For(row.EffectiveAgeRating) : DateGroupLabel(DateGroupKey(row.Work, row.SortDateText, groupBy, SortBy));

    /// <summary>見出しの並びを日時の向きにするか（並べ替えが日時ならその向き、ほかは新しい順）。</summary>
    private bool DateGroupsDescending => SortBy is SortBy.Date or SortBy.Added or SortBy.Modified ? SortDescending : true;

    /// <summary>
    /// 日時・年齢区分の見出しを付け、見出しの順に並べる。見出しの中は今の並び（並べ替えの結果）のまま。
    /// </summary>
    private List<WorkRow> GroupBySections(IReadOnlyList<WorkRow> rows, GroupBy groupBy)
    {
        if (groupBy == GroupBy.Product)
        {
            _productLabels = ProductGroups.LabelsOf(rows.Select(r => r.Work));
            foreach (var row in rows)
                row.GroupLabel = ProductGroups.LabelOf(row.Work, _productLabels);
            return [.. rows.OrderBy(r => r.GroupLabel switch { ProductGroups.None => 2, ProductGroups.Rest => 1, _ => 0 }).ThenBy(r => r.GroupLabel, StringComparer.OrdinalIgnoreCase)];
        }
        if (groupBy == GroupBy.Age)
        {
            var byAge = new List<WorkRow>[4];
            foreach (var row in rows)
            {
                var rating = row.EffectiveAgeRating;
                row.GroupLabel = AgeLabels.For(rating);
                (byAge[AgeGroupRank(rating)] ??= []).Add(row);
            }
            return [.. byAge.Where(g => g is not null).SelectMany(g => g)];
        }
        var groups = new Dictionary<string, List<WorkRow>>(StringComparer.Ordinal);
        var sortBy = SortBy;
        foreach (var row in rows)
        {
            var key = DateGroupKey(row.Work, row.SortDateText, groupBy, sortBy);
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = [];
            list.Add(row);
        }
        var desc = DateGroupsDescending;
        var ordered = new List<WorkRow>(rows.Count);
        foreach (var (key, list) in groups
            .OrderBy(g => g.Key.Length == 0) // 日付なしはいつも後ろ
            .ThenBy(g => g.Key, desc ? Comparer<string>.Create((a, b) => string.CompareOrdinal(b, a)) : StringComparer.Ordinal))
        {
            var label = DateGroupLabel(key);
            foreach (var row in list)
                row.GroupLabel = label;
            ordered.AddRange(list);
        }
        return ordered;
    }
}
