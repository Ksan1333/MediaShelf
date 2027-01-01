using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>タグの絞り込みの状態（含む・除く）。</summary>
public enum TagFilterState
{
    None,
    Include,
    Exclude,
}

/// <summary>絞り込みバーの「タグ」の 1 行。クリックで 指定なし → 含む → 除く → 指定なし と切り替える。</summary>
public sealed partial class TagFilterRow(string name, int count) : ObservableObject
{
    public string Name { get; } = name;
    public int Count { get; } = count;
    public string Key { get; } = TagNames.Key(name);
    public string Header => $"{Name}（{Count}）";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIncluded), nameof(IsExcluded), nameof(ChipText), nameof(StateMark))]
    public partial TagFilterState State { get; set; }

    public bool IsIncluded => State == TagFilterState.Include;
    public bool IsExcluded => State == TagFilterState.Exclude;

    /// <summary>絞り込みバーに並べる札の文字（含むは「＋」、除くは「－」）。</summary>
    public string ChipText => (State == TagFilterState.Exclude ? "－ " : "＋ ") + Name;

    /// <summary>タグのメニューの行頭の印（含む「＋」・除く「－」）。</summary>
    public string StateMark => State switch { TagFilterState.Include => "＋", TagFilterState.Exclude => "－", _ => "" };
}

// お気に入り・タグ・絞り込みバー（§5.3）
public sealed partial class ShellViewModel
{
    /// <summary>ライブラリで使われているタグ（作品数の多い順）。絞り込みバーとタグの編集の候補に使う。</summary>
    public BulkObservableCollection<TagFilterRow> TagFilters { get; } = [];

    /// <summary>含む・除くを指定したタグ（絞り込みバーに札で並べる）。</summary>
    public IReadOnlyList<TagFilterRow> ActiveTagFilters => TagFilters.Where(t => t.State != TagFilterState.None).ToList();

    public bool HasTags => TagFilters.Count > 0;

    /// <summary>タグで絞り込んでいるか（「タグ」ボタンを強調する）。</summary>
    public bool HasTagFilter => TagFilters.Any(t => t.State != TagFilterState.None);

    /// <summary>「含む」タグが 2 つ以上のときだけ、すべて含む／どれかを含むの切り替えを出す。</summary>
    public bool ShowTagMatch => TagFilters.Count(t => t.State == TagFilterState.Include) >= 2;

    [ObservableProperty]
    public partial bool FavoritesOnly { get; set; }

    // 年齢区分ごとの表示（作品の実際の区分＝作品の値、なければフォルダーの既定で判定）
    [ObservableProperty]
    public partial bool ShowUnrated { get; set; }

    [ObservableProperty]
    public partial bool ShowGeneral { get; set; }

    [ObservableProperty]
    public partial bool ShowR15 { get; set; }

    [ObservableProperty]
    public partial bool ShowR18 { get; set; }

    /// <summary>「含む」タグを全部持つ作品（AND）か、どれかを持つ作品（OR）か。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTagMatchAny), nameof(TagMatchLabel))]
    public partial bool TagMatchAll { get; set; }

    public bool IsTagMatchAny => !TagMatchAll;
    public string TagMatchLabel => TagMatchAll ? "すべて含む" : "どれかを含む";

    /// <summary>年齢区分ボタンの文字（全部表示なら「年齢区分」）。</summary>
    public string AgeFilterLabel
    {
        get
        {
            var shown = new[] { (ShowUnrated, "未分類"), (ShowGeneral, "一般"), (ShowR15, "R15"), (ShowR18, "R18") };
            return shown.All(s => s.Item1) ? "年齢区分"
                : shown.Any(s => s.Item1) ? "年齢区分: " + string.Join("・", shown.Where(s => s.Item1).Select(s => s.Item2))
                : "年齢区分: なし";
        }
    }

    public bool IsAgeFiltered => !(ShowUnrated && ShowGeneral && ShowR15 && ShowR18);

    /// <summary>何か絞り込んでいるか（「絞り込みを解除」を出す）。</summary>
    public bool HasActiveFilter => FavoritesOnly || IsAgeFiltered || TagFilters.Any(t => t.State != TagFilterState.None) || HasMediaFilter || IsRatingFiltered || IsSpeechFiltered;

    private void InitFilters()
    {
        ShowUnrated = ShowGeneral = ShowR15 = ShowR18 = true;
        TagMatchAll = true;
    }

    partial void OnFavoritesOnlyChanged(bool value) => OnFiltersChanged();
    partial void OnShowUnratedChanged(bool value) => OnFiltersChanged();
    partial void OnShowGeneralChanged(bool value) => OnFiltersChanged();
    partial void OnShowR15Changed(bool value) => OnFiltersChanged();
    partial void OnShowR18Changed(bool value)
    {
        OnFiltersChanged();
        ShowDlsiteCards(); // R18 の本を、候補の数から出し入れする
        OnPropertyChanged(nameof(CanPressSiteInfo));
        WakeDlsiteLookup();
    }

    partial void OnTagMatchAllChanged(bool value) => OnFiltersChanged();

    private void OnFiltersChanged()
    {
        NotifyFilterState();
        ApplyFilter();
        RefreshShopNews();
    }

    /// <summary>絞り込みの状態（ボタンの強調・札・「絞り込みを解除」）を出し直す。</summary>
    private void NotifyFilterState()
    {
        OnPropertyChanged(nameof(HasWorkFilter));
        OnPropertyChanged(nameof(AgeFilterLabel));
        OnPropertyChanged(nameof(IsAgeFiltered));
        OnPropertyChanged(nameof(HasActiveFilter));
        OnPropertyChanged(nameof(ActiveTagFilters));
        OnPropertyChanged(nameof(HasTagFilter));
        OnPropertyChanged(nameof(ShowTagMatch));
    }

    /// <summary>
    /// お気に入り・年齢区分・タグ・拡張子の絞り込みに合うかを決める関数。
    /// v1.14.1: 条件（含む・除くタグ、拡張子）は一覧を作るたびに 1 回だけまとめる（2026-11-11 ユーザー指摘「ライブラリを開いたときとかも重い」:
    /// 作品ごとにタグの一覧（9 千件）を全部見直していて、24 万件の一覧を作るのに 9 秒かかっていた）。
    /// </summary>
    private Func<WorkRow, bool> MakeRowFilter()
    {
        var workFilter = HasWorkFilter ? MakeWorkFilter() : null; // お気に入り・年齢区分・メディア（2026-11-13: 拡張子の代わりにメディア。タグ別と同じ関数）
        var exclude = new List<string>();
        var include = new List<string>();
        foreach (var tag in TagFilters)
        {
            if (tag.State == TagFilterState.Exclude)
                exclude.Add(tag.Key);
            else if (tag.State == TagFilterState.Include)
                include.Add(tag.Key);
        }
        var matchAll = TagMatchAll;
        return row =>
        {
            if (workFilter is not null && !workFilter(row.Work))
                return false;
            if (exclude.Count == 0 && include.Count == 0)
                return true;
            var keys = row.TagKeys;
            if (exclude.Exists(keys.Contains))
                return false;
            return include.Count == 0 || (matchAll ? include.TrueForAll(keys.Contains) : include.Exists(keys.Contains));
        };
    }

    /// <summary>読み込んだ作品からタグの一覧を作り直す（含む・除くの指定は名前で引き継ぐ）。</summary>
    private void RefreshTagFilters()
    {
        var states = TagFilters.Where(t => t.State != TagFilterState.None).ToDictionary(t => t.Key, t => t.State);
        var counts = CurrentTagIndex.Counts;
        var rows = new List<TagFilterRow>(counts.Count);
        foreach (var (name, count) in counts)
        {
            var row = new TagFilterRow(name, count);
            if (states.Count > 0 && states.TryGetValue(row.Key, out var state))
                row.State = state;
            rows.Add(row);
        }
        TagFilters.ReplaceAll(rows); // 2026-11-19: 1 万個を 1 つずつ足さず、まとめて入れ替える（知らせは 1 回）
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(ActiveTagFilters));
        OnPropertyChanged(nameof(HasActiveFilter));
        OnPropertyChanged(nameof(HasTagFilter));
        OnPropertyChanged(nameof(ShowTagMatch));
    }

    /// <summary>タグの行をクリック: 指定なし → 含む → 除く → 指定なし。</summary>
    [RelayCommand]
    private void CycleTagFilter(TagFilterRow? tag)
    {
        if (tag is null)
            return;
        tag.State = tag.State switch
        {
            TagFilterState.None => TagFilterState.Include,
            TagFilterState.Include => TagFilterState.Exclude,
            _ => TagFilterState.None,
        };
        OnFiltersChanged();
    }

    /// <summary>絞り込みバーの札の × で、そのタグの指定を外す。</summary>
    [RelayCommand]
    private void RemoveTagFilter(TagFilterRow? tag)
    {
        if (tag is null)
            return;
        tag.State = TagFilterState.None;
        OnFiltersChanged();
    }

    /// <summary>タグの含む・除くの指定をすべて外す（一覧は作り直さない。画面を移ったとき）。</summary>
    private void ClearTagFilterStates()
    {
        if (!HasTagFilter)
            return;
        foreach (var tag in TagFilters)
            tag.State = TagFilterState.None;
        OnPropertyChanged(nameof(ActiveTagFilters));
        OnPropertyChanged(nameof(HasTagFilter));
        OnPropertyChanged(nameof(HasActiveFilter));
        OnPropertyChanged(nameof(ShowTagMatch));
        NotifyRatingFilterState();
    }

    [RelayCommand]
    private void ToggleTagMatch() => TagMatchAll = !TagMatchAll;

    [RelayCommand]
    private void ToggleFavoritesOnly() => FavoritesOnly = !FavoritesOnly;

    [RelayCommand]
    private void ClearFilters()
    {
        foreach (var tag in TagFilters)
            tag.State = TagFilterState.None;
        FavoritesOnly = false;
        SpeechFilter = SpeechFilter.All;
        ClearRatingFilters();
        ClearMediaFilters();
        ShowUnrated = ShowGeneral = ShowR15 = ShowR18 = true;
        OnFiltersChanged();
    }

    /// <summary>タグを含む絞り込みにする（スナップショット・テスト用）。</summary>
    public void IncludeTag(string name)
    {
        if (TagFilters.FirstOrDefault(t => t.Key == TagNames.Key(name)) is { } tag)
        {
            tag.State = TagFilterState.Include;
            OnFiltersChanged();
        }
    }

    /// <summary>右クリックの「お気に入りに追加／外す」。複数選択中は選択中の作品すべて（すべてお気に入りなら外す）。</summary>
    [RelayCommand]
    private async Task ToggleFavoriteAsync(WorkRow? row)
    {
        var targets = TargetsOf(row);
        if (targets.Count == 0)
            return;
        var works = targets.Select(t => t.Work).ToList();
        var favorite = !works.All(IsFavoriteShown);
        // 保存と一覧の読み直しを待たずに、帯の表示だけ先に変える
        // （2026-11-13 ユーザー希望「ビュワーでお気に入りしたら即時見た目も反映されてほしい（見かけだけでもいい）」）
        var token = ++_favoritePendingVersion;
        foreach (var work in works)
            _favoritePending[work.Id] = (favorite, token);
        OnPropertyChanged(nameof(ActionFavoriteText));
        OnPropertyChanged(nameof(ActionIsFavorite));
        try
        {
            await Task.Run(() => _library.SetFavorite(works, favorite));
            var label = targets.Count > 1 ? $"{targets.Count:N0} 件" : $"「{targets[0].Title}」";
            StatusText = favorite ? $"{label}をお気に入りに追加しました" : $"{label}をお気に入りから外しました";
            await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
        }
        finally
        {
            foreach (var work in works)
                if (_favoritePending.TryGetValue(work.Id, out var pending) && pending.Token == token)
                    _favoritePending.Remove(work.Id);
            OnPropertyChanged(nameof(ActionFavoriteText));
            OnPropertyChanged(nameof(ActionIsFavorite));
        }
    }

    /// <summary>お気に入りを押して、まだ一覧に反映していない作品（作品の ID → 押したあとの値）。</summary>
    private readonly Dictionary<string, (bool Favorite, int Token)> _favoritePending = new(StringComparer.Ordinal);

    private int _favoritePendingVersion;

    /// <summary>見せるお気に入りの状態（押したばかりなら押したあとの値）。</summary>
    private bool IsFavoriteShown(WorkSummary work) =>
        _favoritePending.TryGetValue(work.Id, out var pending) ? pending.Favorite : work.IsFavorite;

    /// <summary>
    /// 右クリックの「タグを編集…」。名前から読み取った候補と、使われているタグを候補に出す。
    /// 複数選択中は、全部に付いているタグと一部に付いているタグを分けて出し、まとめて変える（§5.3 一括編集）。
    /// </summary>
    [RelayCommand]
    private async Task EditTagsAsync(WorkRow? row)
    {
        var targets = TargetsOf(row);
        if (targets.Count == 0)
            return;
        var works = targets.Select(t => t.Work).ToList();
        var keySets = works.Select(w => w.Tags.Select(TagNames.Key).ToHashSet()).ToList();
        var allTags = works.SelectMany(w => w.Tags).DistinctBy(TagNames.Key).ToList();
        var common = allTags.Where(t => keySets.All(s => s.Contains(TagNames.Key(t)))).ToList();
        var partial = allTags.Except(common).ToList();
        var heading = targets.Count > 1 ? $"{targets.Count:N0} 件の作品のタグ" : $"「{targets[0].Title}」のタグ";
        var request = new TagEditRequest(heading, common, partial,
            works.SelectMany(w => w.TagCandidates).DistinctBy(TagNames.Key).ToList(),
            TagFilters.Select(t => new TagCount(t.Name, t.Count)).ToList());
        if (_dialogs.EditTags(request) is not { } result)
            return;
        var error = await Task.Run(() => _library.SetTagsForWorks(works, result.All, result.KeepPartial));
        if (error is not null)
        {
            StatusText = $"{heading}を保存できませんでした: {error}";
            return;
        }
        StatusText = targets.Count > 1
            ? $"{targets.Count:N0} 件の作品のタグを変更しました"
            : result.All.Count == 0 ? $"「{targets[0].Title}」のタグをすべて外しました" : $"「{targets[0].Title}」のタグ: {string.Join("、", result.All)}";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
    }

    // ---- タグの管理画面（§5.3 表記揺れの正規化と別名の統合） ----

    /// <summary>タグの管理画面の一覧（作品数の多い順）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleTagItems), nameof(TagCountText), nameof(HasMoreTags))]
    public partial IReadOnlyList<TagItem> TagItems { get; private set; }

    /// <summary>タグの管理画面の検索（名前と別名）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleTagItems), nameof(HasMoreTags))]
    public partial string TagSearchText { get; set; }

    partial void OnTagSearchTextChanged(string value) => _tagShownLimit = ShownPageSize;

    /// <summary>v0.69.0: カードは絵を読むので、作品の一覧と同じく 200 枚ずつ並べる。</summary>
    private int _tagShownLimit = ShownPageSize;

    public IReadOnlyList<TagItem> VisibleTagItems
    {
        get
        {
            var matching = MatchingTagItems;
            var shown = matching.Take(_tagShownLimit);
            // 2026-11-24: 一番目にランダムのタグ（20 件以上）。本来の場所にも出す
            return RandomTagItem(matching) is { } random ? [random with { IsRandom = true }, .. shown] : shown.ToList();
        }
    }

    public bool HasMoreTags => MatchingTagItems.Count > _tagShownLimit;

    [RelayCommand]
    private void ShowMoreTags()
    {
        _tagShownLimit += ShownPageSize;
        OnPropertyChanged(nameof(VisibleTagItems));
        OnPropertyChanged(nameof(HasMoreTags));
    }

    private IReadOnlyList<TagItem> MatchingTagItems
    {
        get
        {
            var typed = TagNames.Key(TagSearchText ?? "");
            var chosen = ChosenTagItems;
            return typed.Length == 0 ? chosen
                : chosen.Where(t => TagNames.Key(t.Name).Contains(typed, StringComparison.Ordinal)
                    || t.Info.Aliases.Any(a => TagNames.Key(a).Contains(typed, StringComparison.Ordinal))).ToList();
        }
    }

    public string TagCountText => $"{ChosenTagItems.Count:N0} 個";

    // ---- タグ別に出すのは AI のタグと自分で付けたタグだけ（2026-11-12 ユーザー希望「タグ別では AI タグと自分で設定したタグのみを表示してほしい」）----
    // 走査のときに名前・フォルダーから自動で付けたタグ（実データで 1 万 1 千個のうち 6 千個ほど）は出さない。作品のタグ・絞り込みには今までどおり使える。
    // 付け方ごとの数は裏で読む（2 秒ほど）。読み終えるまでは前に読んだ数で、まだ一度も読んでいなければすべて出す。

    /// <summary>タグの付け方ごとの数（まだ読んでいなければ null）。</summary>
    private TagOriginCounts? _tagOrigins;

    private int _tagOriginsVersion;

    /// <summary>
    /// タグ別に出すタグ: 左のツリーで選んだまとまり（すべて・AI タグ・自分で付けたタグ・フォルダータグ）のタグ。
    /// 2026-11-13 ユーザー希望「タグ画面も同じような画面でタグ一覧を出したい。AIタグなのかフォルダタグなのかでフォルダ分けしてる感じ」で、
    /// 自動で付けたタグも「フォルダータグ」のまとまりに出すようにした（前は AI のタグと自分で付けたタグだけを出していた）。
    /// </summary>
    private IReadOnlyList<TagItem> ChosenTagItems => TagGroup == AllTagsGroup && !HasCommonTags ? BaseTagItems : BaseTagItems.Where(t => InTagGroup(t, TagGroup)).ToList();

    partial void OnTagItemsChanged(IReadOnlyList<TagItem> value)
    {
        if (HasWorkFilter && IsTagsPage)
            RefreshFilteredTags(); // 2026-11-13: 絞り込んでいれば数え直す（数え終えるまでは前の数）
        RebuildTagTree();
        _tagOriginsStale = true;
        RefreshTagOriginsIfShown();
    }

    private bool _tagOriginsStale;

    /// <summary>付け方ごとの数は、タグを見ているときだけ読み直す（お気に入りを 1 つ変えるたびに数百万行を数えない）。最初の 1 回は先に読んでおく。</summary>
    private void RefreshTagOriginsIfShown()
    {
        if (_tagOriginsStale && (_tagOrigins is null || IsTagsPage || IsTagView))
            _ = RefreshTagOriginsAsync();
    }

    /// <summary>タグの付け方ごとの数を裏で読み直し、タグ別の一覧を出し直す（タグを読み直すたび）。</summary>
    private async Task RefreshTagOriginsAsync()
    {
        if (_library is null)
            return;
        var version = ++_tagOriginsVersion;
        _tagOriginsStale = false;
        TagOriginCounts origins;
        try
        {
            origins = await Task.Run(_library.GetTagOriginCounts);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException or InvalidOperationException)
        {
            return; // 読めなければ前のまま（まだなければすべて出す）
        }
        if (version != _tagOriginsVersion)
            return;
        _tagOrigins = origins;
        RebuildTagTree();
        OnPropertyChanged(nameof(VisibleTagItems));
        OnPropertyChanged(nameof(TagCountText));
        OnPropertyChanged(nameof(HasMoreTags));
    }

    /// <summary>タグ別の一覧を出し終えるまで待つ（テスト用）。</summary>
    public Task WaitTagOriginsAsync() => RefreshTagOriginsAsync();

    /// <summary>タグの付け方ごとの数をその場で読む（画面の書き出し用。UI のスレッドで待つと止まるので、裏で読まずに読む）。</summary>
    public void LoadTagOriginsNow()
    {
        ++_tagOriginsVersion;
        _tagOriginsStale = false;
        _tagOrigins = _library.GetTagOriginCounts();
        RebuildTagTree();
        OnPropertyChanged(nameof(VisibleTagItems));
        OnPropertyChanged(nameof(TagCountText));
        OnPropertyChanged(nameof(HasMoreTags));
    }

    /// <summary>
    /// v0.69.0（2026-11-05 ユーザー希望「タグはブロックフォルダとして出してほしい」、決定「代表の画像＋名前＋件数」）: タグの画面はフォルダーのカード。
    /// カードの絵は、そのタグが付いた最初の作品（一覧の並び）。年齢区分のぼかしは作品のカードと同じ。
    /// </summary>
    /// <summary>今の作品の一覧のタグの数え上げ（全部を読み直したときは裏で作ってある。v1.14.1）。</summary>
    private WorkTagIndex CurrentTagIndex =>
        Volatile.Read(ref _tagIndex) is { } index && ReferenceEquals(index.Works, _allWorks) ? index : _tagIndex = WorkTagIndex.Build(_allWorks);

    private WorkTagIndex? _tagIndex;

    /// <summary>タグに、今の一覧の作品から数えた件数を付ける（一覧に出ない・見つからない作品は数えない）。</summary>
    private IReadOnlyList<TagInfo> CountTags(IEnumerable<TagInfo> tags) =>
        LibraryService.WithCounts(tags, CurrentTagIndex.Counts.ToDictionary(c => TagNames.Key(c.Name), c => c.Count, StringComparer.Ordinal));

    private List<TagItem> MakeTagItems(IEnumerable<TagInfo> tags)
    {
        var covers = CurrentTagIndex.Covers;
        // 2026-11-19: 表紙の行は、カードが描かれて初めて読まれたときに作る（前は 1 万個のタグすべての表紙の行を、一覧を読むたびに作っていた）
        return tags.Select(t => covers.TryGetValue(TagNames.Key(t.Name), out var work)
            ? new TagItem(t) { CoverSource = () => RowFor(work) }
            : new TagItem(t)).ToList();
    }

    /// <summary>タグの「作品を見る」: そのタグの画面（タグ別の中。ShellViewModel.TagView.cs）を開く。</summary>
    [RelayCommand]
    private void ShowTagWorks(TagItem? tag)
    {
        if (tag is not null)
            OpenTagView(tag.Name);
    }

    [RelayCommand]
    private async Task RenameTagAsync(TagItem? tag)
    {
        if (tag is null)
            return;
        var info = tag.Info;
        var others = TagItems.Where(t => t.Info.Id != info.Id).ToList();
        string? Validate(string name)
        {
            if (TagNames.Validate(name) is { } error)
                return error;
            var key = TagNames.Key(name);
            if (others.FirstOrDefault(t => TagNames.Key(t.Name) == key || t.Info.Aliases.Any(a => TagNames.Key(a) == key)) is { } other)
                return $"「{other.Name}」と同じ名前になります。まとめるときは「統合」を使ってください";
            return TagNames.Clean(name) == info.Name ? "今と同じ名前です" : null;
        }
        var name = _dialogs.PromptText($"タグ「{info.Name}」の名前を変更",
            $"{info.Count:N0} 件の作品の表示が変わります。ファイル名は変えません。", info.Name, "変更", [], Validate);
        if (name is null)
            return;
        var result = await Task.Run(() => _library.RenameTag(info, name));
        if (result is null)
            MovePlace(TagViewPrefix + info.Name, TagViewPrefix + TagNames.Clean(name));
        StatusText = result is null ? $"タグ「{info.Name}」を「{TagNames.Clean(name)}」に変更しました" : $"タグの名前を変更できませんでした: {result}";
        await MergeTaggedAsync(info);
    }

    [RelayCommand]
    private async Task MergeTagAsync(TagItem? tag)
    {
        if (tag is null)
            return;
        var info = tag.Info;
        var targets = TagItems.Where(t => t.Info.Id != info.Id).Select(t => t.Name).ToList();
        string? Validate(string name)
        {
            var key = TagNames.Key(name);
            if (key.Length == 0)
                return "統合先のタグを選んでください";
            if (key == TagNames.Key(info.Name))
                return "同じタグには統合できません";
            return targets.Any(t => TagNames.Key(t) == key) ? null : "統合先には、今あるタグの名前を入力してください";
        }
        var target = _dialogs.PromptText($"タグ「{info.Name}」をほかのタグに統合",
            $"「{info.Name}」の付いた {info.Count:N0} 件の作品に統合先のタグを付け、「{info.Name}」は統合先の別名になります。" +
            "あとで「" + info.Name + "」と入力しても統合先のタグが付きます。",
            "", "統合", targets, Validate);
        if (target is null)
            return;
        var result = await Task.Run(() => _library.MergeTag(info, target));
        if (result is null)
            MovePlace(TagViewPrefix + info.Name, TagViewPrefix + TagNames.Clean(target));
        StatusText = result is null ? $"タグ「{info.Name}」を「{TagNames.Clean(target)}」に統合しました" : $"タグを統合できませんでした: {result}";
        await MergeTaggedAsync(info);
    }

    [RelayCommand]
    private async Task DeleteTagAsync(TagItem? tag)
    {
        if (tag is null)
            return;
        var info = tag.Info;
        var details = info.Aliases.Count > 0 ? [$"別名も消えます: {string.Join("、", info.Aliases)}"] : Array.Empty<string>();
        if (!_dialogs.Confirm("タグを削除", $"タグ「{info.Name}」を {info.Count:N0} 件の作品から外して削除します。作品とファイルはそのままです。", details, "削除"))
            return;
        await Task.Run(() => _library.DeleteTag(info));
        if (_places.Exists(p => p.Page == TagViewPrefix + info.Name))
            ChangePlaces([.. _places.Where(p => p.Page != TagViewPrefix + info.Name)]);
        StatusText = $"タグ「{info.Name}」を削除しました";
        await MergeTaggedAsync(info);
    }

    [RelayCommand]
    private async Task RemoveTagAliasesAsync(TagItem? tag)
    {
        if (tag is not { HasAliases: true })
            return;
        var info = tag.Info;
        if (!_dialogs.Confirm("別名を外す", $"タグ「{info.Name}」の別名を外します。外した名前で付けると、別のタグになります。", info.Aliases, "外す"))
            return;
        await Task.Run(() => _library.RemoveTagAliases(info));
        StatusText = $"タグ「{info.Name}」の別名を外しました";
        await MergeAsync(new WorksChange { Tags = true }); // 作品のタグは変わらない。タグの一覧だけを出し直す
    }

    /// <summary>
    /// タグの名前の変更・統合・削除のあと: そのタグの付いていた作品とタグの一覧だけを読み直す
    /// （2026-11-17 ユーザー指摘「MediaShelf が重い」。前はライブラリ全体を読み直していた）。
    /// </summary>
    private Task MergeTaggedAsync(TagInfo info)
    {
        var key = TagNames.Key(info.Name);
        var matches = new Dictionary<string, bool>(StringComparer.Ordinal); // タグの書き方ごとに 1 度だけキーを作る（裏の 1 つのスレッドで選ぶ）
        bool Matches(string tag)
        {
            if (!matches.TryGetValue(tag, out var match))
                matches[tag] = match = TagNames.Key(tag) == key;
            return match;
        }
        return MergeAsync(new WorksChange { Select = w => w.Tags.Any(Matches), Tags = true });
    }
}

/// <summary>タグの管理画面の 1 行。</summary>
public sealed record TagItem(TagInfo Info)
{
    private readonly WorkRow? _cover;
    private readonly LazyCover? _lazyCover;

    /// <summary>カードの絵にする作品（v0.69.0。そのタグの作品がなければ null）。</summary>
    public WorkRow? Cover
    {
        get => _lazyCover is { } lazy ? lazy.Value : _cover;
        init => _cover = value;
    }

    /// <summary>カードの絵にする作品を、初めて読まれたときに作る（2026-11-19。画面のスレッドで読む）。</summary>
    public Func<WorkRow?>? CoverSource
    {
        init => _lazyCover = value is null ? null : new LazyCover(value);
    }

    /// <summary>1 度だけ作る表紙（record の比べ方を変えないよう、参照で比べる入れ物にする）。</summary>
    private sealed class LazyCover(Func<WorkRow?> make)
    {
        private Func<WorkRow?>? _make = make;
        private WorkRow? _value;

        public WorkRow? Value
        {
            get
            {
                if (_make is { } m)
                {
                    _value = m();
                    _make = null;
                }
                return _value;
            }
        }
    }

    public string Name => Info.Name;
    public string CountText => $"{Info.Count:N0} 件";

    /// <summary>タグ別の一番目に出す、ランダムに選んだタグのカード（2026-11-24）。</summary>
    public bool IsRandom { get; init; }
    public bool HasAliases => Info.Aliases.Count > 0;
    public string AliasText => HasAliases ? "別名: " + string.Join("、", Info.Aliases) : "";

    /// <summary>カードの 2 行目（v0.69.0）: 件数と別名。</summary>
    public string CardSubtitle => (IsRandom ? "ランダム · " : "") + (HasAliases ? $"{CountText} · {AliasText}" : CountText);
}