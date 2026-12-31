using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>作者のページのいちばん上の見出し（作品と一緒にスクロールする）。</summary>
public sealed record AuthorHeaderRow(AuthorPage Page) : GalleryRow;

/// <summary>
/// 作者のページの見出しに出すこと（1 人に 1 つ）。件数・容量・日は、検索や札で絞る前の、その人の作品の全部から。
/// 登録の内容（アカウント・タグ・メモ）は <see cref="ShellViewModel.Creators"/> から名前で引く。
/// </summary>
public sealed partial class AuthorPage(string name) : ObservableObject
{
    public string Name => name;

    [ObservableProperty]
    public partial int Count { get; internal set; }

    [ObservableProperty]
    public partial long Bytes { get; internal set; }

    /// <summary>最後の作品が届いた日時（UTC。作品がなければ null）。</summary>
    [ObservableProperty]
    public partial DateTime? LastArrived { get; internal set; }

    /// <summary>メディアごとの件数（多い順）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<AuthorMediaCount> Media { get; internal set; } = [];

    /// <summary>札で選んでいるメディア（すべてなら null）。</summary>
    [ObservableProperty]
    public partial string? OpenMedia { get; internal set; }

    /// <summary>見出しの地に、ぼかして敷く絵（いちばん新しい、絵のある作品）。</summary>
    [ObservableProperty]
    public partial WorkRow? Backdrop { get; internal set; }
}

// ---- 作者のページ（v1.15.0。2026-12-16 作り直し: ユーザー希望「あと作者別も刷新したい」）----
// 1 人の作者の作品を、見出し（AuthorHeader）の下に全部並べる。前はメディアのフォルダーのカードが並び、ダブルクリックしないと作品が出なかった。
// 今はメディアを見出しの下の札で絞る（札で選んだメディアは _openGroup。パンくず・タブ・ビューアの一覧は、グループの中を見ているときと同じ扱い）。
// 並べ方は、ほかの一覧とは別に覚える（はじめは新しい順・絵の形のまま）。
public sealed partial class ShellViewModel
{
    /// <summary>作者のページの並べ方を覚える名前（メディアの Id と重ならない）。</summary>
    internal const string AuthorPageView = "author-page";

    /// <summary>作者のページの見出し（ほかの画面では null）。</summary>
    [ObservableProperty]
    public partial AuthorPage? AuthorPage { get; private set; }

    /// <summary>この窓の作者の一覧と、登録・編集などの操作（ShellView が入れる。集めるを引き継ぐ前は null）。</summary>
    [ObservableProperty]
    internal partial CreatorDesk? Creators { get; set; }

    /// <summary>今開いている作者のページを作った作品の一覧・メディアの設定と、その人の作品。</summary>
    private (NavItem? Nav, IReadOnlyList<WorkSummary>? Works, IReadOnlyList<MediaDefinition>? Media, RegisteredAuthors? Registered, IReadOnlyList<AuthorWork> Found) _authorPageWorks = (null, null, null, null, []);

    /// <summary>同じ人とみなすフォルダーの名前のキー（その名前と、フォルダーに使えない字を直した名前）。</summary>
    internal static IReadOnlyList<string> AuthorKeysOf(string name) =>
        [.. new[] { AuthorFolders.Key(name), AuthorFolders.Key(CreatorFolders.Name(name)) }.Distinct(StringComparer.Ordinal)];

    /// <summary>その人の作品か: 「作者^名前」のフォルダーの中か、その人を作者に付けた作品か、どの作者のフォルダーにも入っていない「@tmp\名前」の中。</summary>
    private bool IsWorkOf(WorkSummary work, IReadOnlyList<string> keys) =>
        AuthorsOf(work, _registered) is { Count: > 0 } authors ? authors.Any(a => keys.Contains(a.Key))
        : TmpAuthorFolder(work.SourcePath) is { } tmp && keys.Contains(AuthorFolders.Key(tmp.Name));

    private IReadOnlyList<AuthorWork> WorksOfAuthor(string key) => WorksOfAuthor([key]);

    /// <summary>
    /// 作者の作品（並びは作品の一覧のまま）。作品の一覧が変わったばかりで索引がまだなければ、全部の作品から探す（索引は裏で作るので待たない）。
    /// </summary>
    private IReadOnlyList<AuthorWork> WorksOfAuthor(IReadOnlyList<string> keys)
    {
        if (!HasCurrentAuthorIndex)
        {
            var labels = new Dictionary<(string RootId, string Path), string>();
            return [.. FilterWorks(_allWorks, w => IsWorkOf(w, keys)).Select(w => AuthorWorksOf(w, _media, _roots, _registered, labels).First(a => keys.Contains(FolderAuthorKey(a.Key))).Work)];
        }
        var found = keys.SelectMany(k => new[] { k, TmpAuthorPrefix + k }).Select(k => _authorIndex!.GetValueOrDefault(k)).OfType<List<AuthorWork>>().ToList();
        return found.Count == 1 ? found[0] : [.. found.SelectMany(w => w).Order(Comparer<AuthorWork>.Create((a, b) => MediaShelf.Data.CatalogStore.WorkOrder.Compare(a.Work, b.Work)))];
    }

    /// <summary>今開いている作者のページの、絞る前の作品。</summary>
    private IReadOnlyList<AuthorWork> AuthorPageWorks()
    {
        if (!ReferenceEquals(_authorPageWorks.Nav, SelectedNav) || !ReferenceEquals(_authorPageWorks.Works, _allWorks) || !ReferenceEquals(_authorPageWorks.Media, _media) || !ReferenceEquals(_authorPageWorks.Registered, _registered))
            _authorPageWorks = (SelectedNav, _allWorks, _media, _registered, WorksOfAuthor(AuthorKeysOf(AuthorViewName)));
        return _authorPageWorks.Found;
    }

    /// <summary>ほかの画面へ移った: 前の作品の一覧を持ったままにしない。</summary>
    private void LeaveAuthorPage()
    {
        _authorPageWorks = (null, null, null, null, []);
        AuthorPage = null;
    }

    /// <summary>作者のページの作品を並べる（グループに分けない。札で選んでいれば、そのメディアだけ）。</summary>
    private void ApplyAuthorGrouping()
    {
        _effectiveGroupBy = GroupBy.None;
        var all = AuthorPageWorks();
        var labels = all.ToDictionary(w => w.Work.Id, w => w.Label, StringComparer.Ordinal);
        foreach (var row in _filtered)
            row.GroupLabel = labels.GetValueOrDefault(row.Work.Id, "");
        if (_openGroup is not null && !all.Any(w => w.Label == _openGroup))
            _openGroup = null; // なくなったメディア（覚えていたタブ・名前を変えたメディア）で絞ったままにしない
        UpdateAuthorPage(all);
        Works = [.. _filtered];
        Items = WithAlbums(_openGroup is null ? Works : [.. Works.Where(r => r.GroupLabel == _openGroup)]);
        RaiseGroupState();
    }

    /// <summary>
    /// 作者のページの「新しい順」「古い順」と、作者のカードの絵の順: 投稿日・発行日の順で、分からない作品は更新日で同じ並びに混ぜる
    /// （うしろにまとめると、日付のない動画が、新しくても最後に並ぶ）。同じ日の中は、日付の分かる作品が先で、もとの並び（名前の順）のまま
    /// （1 枚目・2 枚目が逆にならない）。分からない作品は時刻の順。
    /// 2026-12-16: 更新日だけで並べると、まとめて保存した人（新しい投稿から順に届く）で、いちばん古い投稿が先頭に来ていた（実データで 86 人中 34 人）。
    /// </summary>
    /// <param name="of">作品と、その日付（WorkRow.SortDateText・SortDateOf）。</param>
    private static IEnumerable<T> ByPostDate<T>(IEnumerable<T> items, Func<T, (WorkSummary Work, string Date)> of, bool newestFirst)
    {
        var keyed = items.Select(item =>
        {
            var (work, date) = of(item);
            return (Item: item, Day: DateGroupKey(work, date, GroupBy.Day, SortBy.Date), At: date.Length > 0 ? (DateTime?)null : work.ModifiedAt ?? work.CreatedAt);
        });
        return (newestFirst
            ? keyed.OrderByDescending(k => k.Day, StringComparer.Ordinal).ThenByDescending(k => k.At ?? DateTime.MaxValue)
            : keyed.OrderBy(k => k.Day, StringComparer.Ordinal).ThenBy(k => k.At ?? DateTime.MinValue)).Select(k => k.Item);
    }

    private void UpdateAuthorPage(IReadOnlyList<AuthorWork> works)
    {
        var page = AuthorPage is { } shown && shown.Name == AuthorViewName ? shown : new AuthorPage(AuthorViewName);
        var totals = works.Count == 0 ? null : AuthorItemSpec.Of("", page.Name, works);
        page.Count = works.Count;
        page.Bytes = totals?.Bytes ?? 0;
        page.LastArrived = totals?.LastArrived is { } at && at != default ? at : null;
        if (!page.Media.SequenceEqual(totals?.Media ?? []))
            page.Media = totals?.Media ?? [];
        page.OpenMedia = _openGroup;
        page.Backdrop = totals is { Covers: [var newest, ..] } ? RowFor(newest) : null;
        AuthorPage = page;
        StepAuthorCommand.NotifyCanExecuteChanged();
    }

    /// <summary>作者別の並びで、前（-1）・次（1）の作者のページへ。</summary>
    [RelayCommand(CanExecute = nameof(CanStepAuthor))]
    private void StepAuthor(string step)
    {
        if (Creators?.Neighbor(AuthorViewName, int.Parse(step, System.Globalization.CultureInfo.InvariantCulture)) is { } next)
            Creators.Open(next);
    }

    /// <summary>作者の一覧を読み終えた・並べ直した。</summary>
    internal void OnCreatorsArranged()
    {
        StepAuthorCommand.NotifyCanExecuteChanged();
        if (IsAuthorView)
            OnPropertyChanged(nameof(EmptyMessage));
    }

    /// <summary>作者のページに並べる作品がないとき。</summary>
    private string NoAuthorWorksText => Creators?.Book.FindByName(AuthorViewName) is { Data.Accounts.Count: > 0 }
        ? "手元には、まだ作品がありません。上の丸い印から、その人のページを開けます。" : "手元には、まだ作品がありません。";

    private bool CanStepAuthor(string step) => ShowAuthorParts && Creators?.Neighbor(AuthorViewName, int.Parse(step, System.Globalization.CultureInfo.InvariantCulture)) is not null;

    /// <summary>作者のページの札で、メディアを選ぶ（null ならすべて）。</summary>
    public void ShowAuthorMedia(string? label)
    {
        if (!IsAuthorView || _openGroup == label)
            return;
        _openGroup = label;
        ResetShown();
        SelectedItem = null;
        ApplyGrouping();
    }

    /// <summary>探していた言葉を消す（一覧は、このあと呼び出し側が作り直す）。</summary>
    private void ClearSearchText()
    {
        var switching = _switchingTab;
        _switchingTab = true; // 今の画面の一覧を作り直さない（OnSearchTextChanged）
        try
        {
            SearchText = "";
        }
        finally
        {
            _switchingTab = switching;
        }
    }

    /// <summary>作者のページを開き、メディアを選ぶ。</summary>
    public void OpenAuthorMedia(string name, string? label)
    {
        OpenAuthorByName(name);
        ShowAuthorMedia(label);
    }

    /// <summary>この名前の人のページを開いているか。</summary>
    public bool IsAuthorPageOf(string name) => IsAuthorView && AuthorKeysOf(AuthorViewName).Intersect(AuthorKeysOf(name), StringComparer.Ordinal).Any();

    /// <summary>開いたことのある作品（作者別の「最近の人」「久しぶりの人」に使う。裏で読んでよい）。</summary>
    internal IReadOnlyList<(string Path, DateTime OpenedAt)> OpenedWorks() => _library.GetOpenedWorks();

    /// <summary>グループに分けられる一覧か（作者のページは、分けずに全部を並べる）。</summary>
    public bool CanGroup => IsGalleryPage && !IsAuthorView && !IsCollectionView;

    /// <summary>作者のページで、集めるの登録と一緒に出しているか（見出しの操作・前と次の人・サイドバーの作者の一覧）。</summary>
    public bool ShowAuthorParts => IsAuthorView && ArtistsAvailable;

    /// <summary>
    /// 作者のページを見ている間に作品が増えた・減った: サイドバーの作者の一覧のために、作者の一覧も裏で作り直す
    /// （お気に入りなど、作品の中身だけが変わったときは作り直さない）。
    /// </summary>
    private void RefreshAuthorsBehindPage()
    {
        if (ShowAuthorParts && (_authorItemsWorks?.Count != _allWorks.Count || !ReferenceEquals(_authorItemsMedia, _media)) && BuildAuthors())
            RaiseAuthorsRebuilt();
    }
}
