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
            // 最初の読み込み（まだ段がない）だけ印を出す。読み直しは前の段を出したまま
            using var loading = _activity.Count == 0 ? BeginLoading("ホームを読み込んでいます…") : null;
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
            if (IsHomePage)
                BuildHome();
        }
    }

    private bool IsInShownMedia(WorkSummary work) => _matchers.Count == 0 || _matchers.Any(m => !m.Media.Hidden && m.Contains(work));

    /// <summary>ホームの段を作る。段に出した作品を一覧（Works・Items）にも入れ、選ぶ・右クリック・開くを一覧と同じにする。</summary>
    private void BuildHome()
    {
        var byId = new Dictionary<string, WorkSummary>(_allWorks.Count);
        foreach (var work in _allWorks)
            byId[work.Id] = work;
        var used = _activity
            .Select(a => (Activity: a, Work: byId.GetValueOrDefault(a.WorkId)))
            .Where(p => p.Work is not null && IsInShownMedia(p.Work))
            .ToList();
        // 続きから: 途中まで見た動画・音声・本（1 枚の画像・ゲームは「最近使った」だけ）
        var resumePairs = used
            .Where(p => p.Activity.IsInProgress && p.Work!.Kind != MediaKind.Game && !IsImageFile(p.Work))
            .Take(HomeLimit)
            .ToList();
        // v0.60.0: 続きからのカードに、どこまで進んだかを出す（前に出した作品の分は消す）
        ClearResumeTexts();
        var resume = resumePairs.Select(p =>
        {
            var row = RowFor(p.Work!);
            row.ResumeText = WorkRow.FormatResume(p.Work!.Kind, p.Activity.Page, p.Activity.PositionMs);
            return row;
        }).ToList();
        _resumeRows = resume;
        var recentUsed = used
            .Where(p => !resume.Any(r => r.Work.Id == p.Work!.Id))
            .Take(HomeLimit)
            .Select(p => RowFor(p.Work!))
            .ToList();
        // v1.14.1: お気に入りを先に見る（全作品をメディアに当てはめると 24 万件で時間がかかる）
        var favorites = _allWorks.Where(w => w.IsFavorite && w.Availability != Availability.Missing && IsInShownMedia(w)).ToList();
        var favoriteRows = favorites
            .OrderBy(w => w.Title, NaturalStringComparer.Instance)
            .Take(HomeLimit)
            .Select(RowFor)
            .ToList();

        HomeSections =
        [
            new("お気に入り", "", "作品を右クリック →「お気に入りに追加」で、ここに出ます。", favoriteRows,
                favorites.Count > HomeLimit ? $"すべて見る（{favorites.Count:N0} 件）" : "すべて見る", "favorites"),
            new("続きから", "", "途中まで観た・聴いた・読んだ作品がここに出ます。", resume),
            new("最近使った", "", "開いた作品・起動したゲームがここに出ます。", recentUsed),
        ];
        StartHomeStats();
        OnPropertyChanged(nameof(IsHomeWelcome));

        var rows = favoriteRows.Concat(resume).Concat(recentUsed).Distinct().ToList();
        foreach (var row in rows)
            row.GroupLabel = "";
        _folders = [];
        _filtered = rows;
        Works = rows;
        Items = [.. rows];
    }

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
        HomeStats = Stats(null, null, null, null);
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
                    HomeStats = Stats(all, inboxCount, reviewCount, favorites);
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
