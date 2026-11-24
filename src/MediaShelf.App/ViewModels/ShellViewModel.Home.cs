using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>ホームの 1 段（v0.57.0。仕様 §4: お気に入り・続きから・最近使用。v0.58.0 で最近追加をなくし、お気に入りを一番上に）。</summary>
public sealed record HomeSection(string Title, string Glyph, string EmptyText, IReadOnlyList<WorkRow> Works, string? MoreText = null, string? MoreKey = null)
{
    public bool IsEmpty => Works.Count == 0;

    public bool HasMore => MoreText is not null && !IsEmpty;
}

/// <summary>ホームの上の数（押すとその画面へ）。数え終えるまでは Count が null で「…」を出す（2026-11-13）。</summary>
public sealed record HomeStat(string Label, string Glyph, int? Count, string Key)
{
    public string CountText => Count is { } count ? count.ToString("N0") : "…";
}

// ホーム（v0.57.0。仮 UI）。左の一覧で隠したメディアだけに入る作品は出さない（隠した＝見たくない）
public sealed partial class ShellViewModel
{
    /// <summary>1 段に並べる作品の数。</summary>
    public const int HomeLimit = 12;

    /// <summary>ホームの「続きから」に出した行（作り直すときに位置の言葉を消す）。</summary>
    private IReadOnlyList<WorkRow> _resumeRows = [];

    /// <summary>続きからの位置の言葉を消す（ホームを離れたとき・作り直すとき）。</summary>
    private void ClearResumeTexts()
    {
        foreach (var row in _resumeRows)
            row.ResumeText = "";
        _resumeRows = [];
    }

    private IReadOnlyList<WorkActivity> _activity = [];

    private int _homeLoad;

    private Task _homeTask = Task.CompletedTask;

    [ObservableProperty]
    public partial IReadOnlyList<HomeSection> HomeSections { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<HomeStat> HomeStats { get; private set; } = [];

    public bool IsHomePage => SelectedNav?.IsHome == true;

    /// <summary>ライブラリにまだ何もない（ホームに「フォルダーを追加」「ガイド」を大きく出す）。</summary>
    public bool IsHomeWelcome => IsHomePage && _allWorks.Count == 0;

    /// <summary>ホームの上の数を数えている処理（裏で数える）。</summary>
    private Task _homeStatsTask = Task.CompletedTask;

    /// <summary>上の数を数えたときの作品の一覧とメディアの判定（どちらも同じなら数え直さない）。</summary>
    private (IReadOnlyList<WorkSummary>? Works, object? Matchers) _homeStatsKey;

    /// <summary>ホームの読み込みが終わるまで待つ（テスト用。上の数を数え終えるまで）。</summary>
    public async Task WhenHomeLoaded()
    {
        await _homeTask;
        await _homeBuildTask;
        await _homeStatsTask;
    }

    /// <summary>アプリの起動のときにホームを開く（テストの既定は「すべて」のまま）。</summary>
    public void ShowHome() => SelectedNav = _nav.First(n => n.IsHome);

    /// <summary>使った記録を裏で読み直して、ホームを作り直す。</summary>
    private Task RefreshHomeAsync()
    {
        var load = ++_homeLoad;
        _homeTask = Load();
        return _homeTask;

        async Task Load()
        {
            // 2026-11-24 ユーザー希望「ホーム画面がどうしても重いのでキャッシュしたものを出すようにして、裏で更新する」: 前回のホームを先に出す
            if (!_activityLoaded && HomeSections.Count == 0)
                await ShowCachedHomeAsync();
            // 最初の読み込み（まだ段がない）だけ印を出す。読み直しは前の段を出したまま
            using var loading = !_activityLoaded && HomeSections.Count == 0 ? BeginLoading("ホームを読み込んでいます…") : null;
            await _progressSave; // 閉じたばかりの作品の位置を保存し終えてから読む
            IReadOnlyList<WorkActivity> activity;
            try
            {
                activity = await Task.Run(() => _library.ListActivity());
            }
            catch (System.Data.Common.DbException)
            {
                return; // 読めなければ前の記録のまま
            }
            if (load != _homeLoad)
                return;
            _activity = activity;
            _activityLoaded = true;
            if (IsHomePage)
                await BuildHomeAsync();
        }
    }

    private bool IsInShownMedia(WorkSummary work) => IsInShownMedia(_matchers, work);

    private static bool IsInShownMedia(IReadOnlyList<MediaMatcher> matchers, WorkSummary work) =>
        matchers.Count == 0 || matchers.Any(m => !m.Media.Hidden && m.Contains(work));

    /// <summary>ホームの段を作っている裏の処理（テストは WhenHomeLoaded で待つ）。</summary>
    private Task _homeBuildTask = Task.CompletedTask;

    private int _homeBuild;

    /// <summary>ホームの段に出す作品（裏で選んだもの）。</summary>
    private sealed record HomePicks(List<WorkSummary> Favorites, int FavoriteCount, List<(WorkActivity Activity, WorkSummary Work)> Resume, List<WorkSummary> Recent);

    /// <summary>ホームの段を作り直す（作品を選ぶのは裏で。終わるのを待たない）。</summary>
    private void BuildHome() => _ = BuildHomeAsync();

    /// <summary>
    /// ホームの段を作る。段に出した作品を一覧（Works・Items）にも入れ、選ぶ・右クリック・開くを一覧と同じにする。
    /// 2026-11-17 ユーザー指摘「MediaShelf が重い。特にホーム」: 段の中身（作品の行）が前と同じなら、段を差し替えない。
    /// 前は作るたびに段を新しくしていて、カード（36 枚）を全部作り直すのに 0.2 秒ほど画面が止まっていた。ライブラリを読み直すと 2 回作っていた
    /// （一覧の作り直しと、使った記録の読み直し）うえ、ほかの画面からホームへ戻るたびにも作り直していた。
    /// 全作品（28 万件）の索引も作るたびに作っていたので、一覧を 1 回だけ見て、使った記録の作品とお気に入りを拾う。
    /// 2026-11-23 ユーザー希望「ホーム画面の読み込み処理を裏側でやるようにして画面側でやらないようにして」: 全作品を見てお気に入り・続きから・最近使ったの作品を
    /// 選ぶのは裏のスレッドで行い、画面のスレッドでは選んだ作品（各段 HomeLimit 件まで）の行を作って並べるだけにする。
    /// 続けて呼ばれたら、最後の分だけを出す。
    /// </summary>
    private Task BuildHomeAsync()
    {
        var build = ++_homeBuild;
        _homeBuildTask = Run();
        return _homeBuildTask;

        async Task Run()
        {
            // 前回のホームを出している間は、使った記録を読み終えるまで作り直さない（空の「続きから」で置き換えない）
            if (!_activityLoaded && _homeFromCache)
                return;
            var works = _allWorks;
            var activity = _activity;
            var matchers = _matchers;
            var picks = await Task.Run(() => PickHome(works, activity, matchers));
            if (build != _homeBuild || !IsHomePage)
                return;
            ApplyHome(picks);
            SaveHomeCache(picks);
        }
    }

    /// <summary>裏で: 全作品を 1 回だけ見て、使った記録の作品とお気に入りを拾い、段ごとに出す作品を選ぶ。</summary>
    private static HomePicks PickHome(IReadOnlyList<WorkSummary> allWorks, IReadOnlyList<WorkActivity> activity, IReadOnlyList<MediaMatcher> matchers)
    {
        var activityIndex = new Dictionary<string, int>(activity.Count, StringComparer.Ordinal);
        for (var i = 0; i < activity.Count; i++)
            activityIndex.TryAdd(activity[i].WorkId, i);
        var usedWorks = new WorkSummary?[activity.Count];
        // v1.14.1: お気に入りを先に見る（全作品をメディアに当てはめると 24 万件で時間がかかる）
        var favorites = new List<WorkSummary>();
        foreach (var work in allWorks)
        {
            if (activityIndex.TryGetValue(work.Id, out var at))
                usedWorks[at] = work;
            if (work.IsFavorite && work.Availability != Availability.Missing && IsInShownMedia(matchers, work))
                favorites.Add(work);
        }
        var used = activity
            .Select((a, i) => (Activity: a, Work: usedWorks[i]!))
            .Where(p => p.Work is not null && IsInShownMedia(matchers, p.Work))
            .ToList();
        // 続きから: 途中まで見た動画・音声・本（1 枚の画像・ゲームは「最近使った」だけ）
        var resume = used
            .Where(p => p.Activity.IsInProgress && p.Work.Kind != MediaKind.Game && !IsImageFile(p.Work))
            .Take(HomeLimit)
            .ToList();
        var resumeIds = resume.Select(p => p.Work.Id).ToHashSet(StringComparer.Ordinal);
        var recent = used
            .Where(p => !resumeIds.Contains(p.Work.Id))
            .Take(HomeLimit)
            .Select(p => p.Work)
            .ToList();
        var favoriteTop = favorites
            .Order(WorkOrdering.Comparer) // 2026-11-20: 一覧の名前順と同じ（エクスプローラーと同じ）
            .Take(HomeLimit)
            .ToList();
        return new(favoriteTop, favorites.Count, resume, recent);
    }

    /// <summary>画面のスレッドで: 選んだ作品の行を作り、段と一覧を差し替える（中身が同じなら差し替えない）。</summary>
    private void ApplyHome(HomePicks picks)
    {
        // v0.60.0: 続きからのカードに、どこまで進んだかを出す（前に出した作品の分は消す）
        var resume = picks.Resume.Select(p => RowFor(p.Work)).ToList();
        foreach (var row in _resumeRows)
        {
            if (!resume.Contains(row))
                row.ResumeText = "";
        }
        for (var i = 0; i < resume.Count; i++)
            resume[i].ResumeText = WorkRow.FormatResume(picks.Resume[i].Work.Kind, picks.Resume[i].Activity.Page, picks.Resume[i].Activity.PositionMs);
        _resumeRows = resume;
        var recentUsed = picks.Recent.Select(RowFor).ToList();
        var favoriteRows = picks.Favorites.Select(RowFor).ToList();
        var favoriteCount = picks.FavoriteCount;

        HomeSection[] sections =
        [
            new("お気に入り", "", "作品を右クリック →「お気に入りに追加」で、ここに出ます。", favoriteRows,
                favoriteCount > HomeLimit ? $"すべて見る（{favoriteCount:N0} 件）" : "すべて見る", "favorites"),
            new("続きから", "", "途中まで観た・聴いた・読んだ作品がここに出ます。", resume),
            new("最近使った", "", "開いた作品・起動したゲームがここに出ます。", recentUsed),
        ];
        if (!SameSections(HomeSections, sections))
            HomeSections = sections;
        StartHomeStats();
        OnPropertyChanged(nameof(IsHomeWelcome));

        var rows = favoriteRows.Concat(resume).Concat(recentUsed).Distinct().ToList();
        foreach (var row in rows)
            row.GroupLabel = "";
        _folders = [];
        if (Works.SequenceEqual(rows) && Items.SequenceEqual(rows))
        {
            _filtered = rows;
            return; // 一覧も同じ（並べ直さない）
        }
        _filtered = rows;
        Works = rows;
        Items = [.. rows];
    }

    /// <summary>段の見出し・文と、並べる作品の行（同じ行のもの）が同じか。</summary>
    private static bool SameSections(IReadOnlyList<HomeSection> current, IReadOnlyList<HomeSection> next) =>
        current.Count == next.Count
        && current.Zip(next).All(p => p.First with { Works = p.Second.Works } == p.Second && p.First.Works.SequenceEqual(p.Second.Works));

    /// <summary>
    /// ホームの上の数を裏で数える（2026-11-13 ユーザー報告「ホームを開いたとき重い」: 全作品（24 万件）をメディアに当てはめて数えるのを、
    /// 画面のスレッドでホームを開くたびに 2 回していた）。数え終えるまでは「…」と読み込み中の印を出し、段（お気に入り・続きから）は先に出す。
    /// 作品とメディアの設定が前と同じなら、前に数えた数をそのまま使う。
    /// </summary>
    private void StartHomeStats()
    {
        var works = _allWorks;
        var matchers = (object)_matchers;
        if (ReferenceEquals(_homeStatsKey.Works, works) && ReferenceEquals(_homeStatsKey.Matchers, matchers) && HomeStats.Count > 0)
            return;
        _homeStatsKey = (works, matchers);
        // v0.78.0: 作品とお気に入りの数は、押すと開く「すべて」と同じ数え方（隠したメディアだけの作品は数えない。前はすべて数えていて合わなかった）
        var inAll = _nav.FirstOrDefault(n => n.Label == MediaHubLabel)?.Filter ?? (_ => false);
        var inbox = _nav.FirstOrDefault(n => n.IsInbox)?.Filter ?? (_ => false);
        var review = _nav.FirstOrDefault(n => n.Label == "要確認")?.Filter ?? (_ => false);
        // 2026-11-24: 数え終えるまでは前回の数を出す（「…」にしない）
        HomeStats = _cachedHomeStats is [var a0, var i0, var r0, var f0] ? Stats(a0, i0, r0, f0) : Stats(null, null, null, null);
        var loading = BeginLoading("ホームの数を数えています…");
        _homeStatsTask = Count();

        async Task Count()
        {
            try
            {
                var (all, inboxCount, reviewCount, favorites) = await Task.Run(() =>
                {
                    int a = 0, i = 0, r = 0, f = 0;
                    foreach (var work in works)
                    {
                        if (inAll(work))
                        {
                            a++;
                            if (work.IsFavorite)
                                f++;
                        }
                        if (inbox(work))
                            i++;
                        if (review(work))
                            r++;
                    }
                    return (a, i, r, f);
                });
                if (ReferenceEquals(_homeStatsKey.Works, works) && ReferenceEquals(_homeStatsKey.Matchers, matchers))
                {
                    HomeStats = Stats(all, inboxCount, reviewCount, favorites);
                    _cachedHomeStats = [all, inboxCount, reviewCount, favorites];
                    SaveHomeCache(null);
                }
            }
            finally
            {
                loading.Dispose();
            }
        }

        static IReadOnlyList<HomeStat> Stats(int? all, int? inbox, int? review, int? favorites) =>
        [
            new("作品", "", all, MediaHubLabel),
            new("新着の整理", "", inbox, "新着の整理"),
            new("要確認", "", review, "要確認"),
            new("お気に入り", "", favorites, "favorites"),
        ];
    }

    /// <summary>ホームの数・「すべて見る」: その画面へ移る（お気に入りは「すべて」をお気に入りだけに絞る）。</summary>
    [RelayCommand]
    private void OpenHomeLink(string? key)
    {
        if (key == "favorites")
        {
            SelectedNav = _nav.First(n => n.Label == MediaHubLabel);
            FavoritesOnly = true;
            return;
        }
        if (_nav.FirstOrDefault(n => n.Label == key) is { } nav && IsNavReachable(nav))
            SelectedNav = nav;
    }
}
