using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- カードのまとめ方（2026-11-27 ユーザー希望「フォルダでメディア別かアーティスト別かフォルダ別かタグ別か選べるようにして。これは新着の整理でも同様で」。
//      回答「一覧のカード」「付いたタグすべてに出す」）----
// フォルダー画面: 既定は今までどおりエクスプローラーのまま（null）。メディア別・作者別・フォルダー別・タグ別を選ぶと、今のフォルダーの中（下のフォルダーも）の
// ライブラリの作品を、そのカードでまとめる（登録したフォルダーの外・ドライブの一覧では、エクスプローラーのまま）。
// 新着の整理: 今までのメディア別・作者別・フォルダー別にタグ別を足した。
// メディア別（フォルダー画面）とタグ別は、1 つの作品が当てはまるカードすべてに入る（どれにも当てはまらなければ「その他」「タグなし」）。
// 選んだまとめ方は設定（FolderGrouping・InboxGrouping）に覚える。選ぶのは右上のグループのボタンのメニューの先頭。
public sealed partial class ShellViewModel
{
    /// <summary>フォルダー画面のカードのまとめ方（null はエクスプローラーのまま）。</summary>
    private InboxGrouping? _folderGrouping;

    /// <summary>フォルダー画面で、いまカードのまとめ方で作品を並べている（登録したフォルダーの中だけ）。</summary>
    private bool _folderCardsShown;

    /// <summary>グループに入ったときの場所（ほかのフォルダーへ移ったら、カードの一覧から）。</summary>
    private string? _cardGroupPath;

    public const string NoTagLabel = "タグなし";

    /// <summary>右上のグループのボタンのメニューに、カードのまとめ方を出すか。</summary>
    public bool ShowCardGroupingChoices => IsInboxPage || IsFolderMode;

    /// <summary>今の画面のカードのまとめ方（フォルダー画面で null はエクスプローラーのまま）。</summary>
    private InboxGrouping? CurrentCardGrouping => IsFolderMode ? _folderGrouping : _inboxGrouping;

    public bool IsCardByNone => IsFolderMode && _folderGrouping is null;
    public bool IsCardByMedia => CurrentCardGrouping == InboxGrouping.Media;
    public bool IsCardByAuthor => CurrentCardGrouping == InboxGrouping.Author;
    public bool IsCardByFolder => CurrentCardGrouping == InboxGrouping.Folder;
    public bool IsCardByTag => CurrentCardGrouping == InboxGrouping.Tag;

    /// <summary>右上のグループのボタンに出すまとめ方の名前（フォルダー画面でエクスプローラーのままなら空）。</summary>
    public string CardGroupingName => !ShowCardGroupingChoices ? "" : CurrentCardGrouping switch
    {
        InboxGrouping.Author => "作者別",
        InboxGrouping.Folder => "フォルダー別",
        InboxGrouping.Tag => "タグ別",
        InboxGrouping.Media => "メディア別",
        _ => "",
    };

    public bool HasCardGroupingName => CardGroupingName.Length > 0;

    /// <summary>カードのまとめ方を変える（value は none / media / author / folder / tag。none はフォルダー画面だけ）。</summary>
    [RelayCommand]
    private void SetCardGrouping(string? value)
    {
        InboxGrouping? next = value switch
        {
            "media" => InboxGrouping.Media,
            "author" => InboxGrouping.Author,
            "folder" => InboxGrouping.Folder,
            "tag" => InboxGrouping.Tag,
            _ => null,
        };
        if (IsFolderMode)
        {
            if (next == _folderGrouping)
                return;
            _folderGrouping = next;
            _openGroup = null;
            SaveSettings();
            RaiseCardGrouping();
            ResetShown();
            SelectedItem = null;
            ApplyFilter();
            return;
        }
        if (next is { } inbox)
            SetInboxGrouping(inbox switch { InboxGrouping.Author => "author", InboxGrouping.Folder => "folder", InboxGrouping.Tag => "tag", _ => "media" });
    }

    private void RaiseCardGrouping()
    {
        OnPropertyChanged(nameof(ShowCardGroupingChoices));
        OnPropertyChanged(nameof(IsCardByNone));
        OnPropertyChanged(nameof(IsCardByMedia));
        OnPropertyChanged(nameof(IsCardByAuthor));
        OnPropertyChanged(nameof(IsCardByFolder));
        OnPropertyChanged(nameof(IsCardByTag));
        OnPropertyChanged(nameof(CardGroupingName));
        OnPropertyChanged(nameof(HasCardGroupingName));
    }

    /// <summary>
    /// フォルダー画面をカードでまとめるときの作品（今のフォルダーとその下の、ライブラリの作品）。まとめないとき・登録したフォルダーの外なら null。
    /// </summary>
    private List<WorkRow>? FolderCardRows(string searchKey)
    {
        if (_folderGrouping is null || !_location.IsDisk || _location.Path is not { Length: > 0 } path || LibraryLocationOf(path) is not { RootId: { } rootId } place)
            return null;
        var prefix = place.Path.Length == 0 ? "" : place.Path.TrimEnd('\\') + "\\";
        var rows = new List<WorkRow>();
        foreach (var work in _allWorks)
        {
            if (work.RootId != rootId || (prefix.Length > 0 && !work.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (searchKey.Length > 0 && !SearchKeys.Normalize(System.IO.Path.GetFileName(work.SourcePath)).Contains(searchKey, StringComparison.Ordinal))
                continue;
            rows.Add(RowFor(work));
        }
        return rows;
    }

    /// <summary>フォルダー画面をカードのまとめ方で並べる（並べたら true）。</summary>
    private bool ApplyFolderCards(string searchKey)
    {
        var rows = FolderCardRows(searchKey);
        _folderCardsShown = rows is not null;
        if (rows is null)
            return false;
        _folders = [];
        _diskPending = false;
        _filtered = Sort(rows);
        UpdateBreadcrumbs();
        return true;
    }

    /// <summary>今の一覧をこのファイルのまとめ方で並べるか（フォルダー画面のカード・新着の整理のタグ別）。</summary>
    private InboxGrouping? ActiveCardGrouping =>
        IsFolderMode ? _folderCardsShown ? _folderGrouping : null
        : IsInboxPage && !IsTagJump && _inboxGrouping == InboxGrouping.Tag ? InboxGrouping.Tag : null;

    /// <summary>作品が入るカードの名前（タグ別・メディア別は当てはまるものすべて）。</summary>
    private Func<WorkRow, IEnumerable<string>> CardLabels(InboxGrouping grouping, IReadOnlyList<WorkRow> rows)
    {
        switch (grouping)
        {
            case InboxGrouping.Tag:
                return r => r.Work.Tags.Count == 0 ? [NoTagLabel] : r.Work.Tags.Distinct(StringComparer.OrdinalIgnoreCase);
            case InboxGrouping.Author:
                return r => [InboxAuthorOf(r)];
            case InboxGrouping.Folder:
            {
                var names = InboxFolderNames(rows);
                return r => [InboxFolderOf(r, names)];
            }
            default:
            {
                var medias = _nav.Where(n => n is { IsMedia: true, Filter: not null }).ToList();
                return r =>
                {
                    var hit = medias.Where(n => n.Filter!(r.Work)).Select(n => n.Label).ToList();
                    return hit.Count == 0 ? [OtherMediaLabel] : hit;
                };
            }
        }
    }

    /// <summary>カードのまとめ方で並べる: 入っていなければカードの一覧、入っていればそのカードの作品。</summary>
    private void ApplyCardGrouping(InboxGrouping grouping)
    {
        _effectiveGroupBy = GroupBy.Folder;
        var source = _filtered;
        var labelsOf = CardLabels(grouping, source);
        var groups = new Dictionary<string, List<WorkRow>>(StringComparer.Ordinal);
        foreach (var row in source)
        {
            var first = true;
            foreach (var label in labelsOf(row))
            {
                if (first)
                    row.GroupLabel = label;
                first = false;
                if (!groups.TryGetValue(label, out var list))
                    groups[label] = list = [];
                list.Add(row);
            }
        }
        if (_openGroup is { } open && _cardGroupPath != CardGroupPlace)
            _openGroup = null;
        if (_openGroup is { } inside && groups.TryGetValue(inside, out var members))
        {
            foreach (var row in members)
                row.GroupLabel = inside;
            Works = members;
            Items = [.. members];
            _cardGroupPath = CardGroupPlace;
        }
        else
        {
            _openGroup = null;
            Works = source.ToList();
            // 名前の順。「その他」「タグなし」「作者なし」はいちばん後ろ
            static bool Last(string label) => label is OtherMediaLabel or NoTagLabel or "作者なし";
            Items = [.. groups.OrderBy(g => Last(g.Key)).ThenBy(g => g.Key, GroupLabelOrder)
                .Select(g => new GroupCard(g.Key, g.Value.Count, g.Value.Sum(r => r.Work.SizeBytes), null, g.Value[0]) { Covers = [.. g.Value.Take(4)], Rows = g.Value })];
            _cardGroupPath = CardGroupPlace;
        }
        RaiseGroupState();
    }

    /// <summary>カードに入った場所（フォルダー画面はフォルダー、ほかは画面の名前）。</summary>
    private string CardGroupPlace => IsFolderMode ? _location.Path ?? "" : SelectedNav?.Label ?? "";
}
