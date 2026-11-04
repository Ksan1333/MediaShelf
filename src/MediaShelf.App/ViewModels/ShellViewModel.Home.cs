using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>ホームの 1 段（v0.57.0。仕様 §4: 続きから・最近追加・お気に入り・最近使用）。</summary>
public sealed record HomeSection(string Title, string Glyph, string EmptyText, IReadOnlyList<WorkRow> Works, string? MoreText = null, string? MoreKey = null)
{
    public bool IsEmpty => Works.Count == 0;

    public bool HasMore => MoreText is not null && !IsEmpty;
}

/// <summary>ホームの上の数（押すとその画面へ）。</summary>
public sealed record HomeStat(string Label, string Glyph, int Count, string Key)
{
    public string CountText => Count.ToString("N0");
}

// ホーム（v0.57.0。仮 UI）。左の一覧で隠したメディアだけに入る作品は出さない（隠した＝見たくない）
public sealed partial class ShellViewModel
{
    /// <summary>1 段に並べる作品の数。</summary>
    public const int HomeLimit = 12;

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

    /// <summary>ホームの読み込みが終わるまで待つ（テスト用）。</summary>
    public Task WhenHomeLoaded() => _homeTask;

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
        var resume = used
            .Where(p => p.Activity.IsInProgress && p.Work!.Kind != MediaKind.Game && !IsImageFile(p.Work))
            .Take(HomeLimit)
            .Select(p => RowFor(p.Work!))
            .ToList();
        var recentUsed = used
            .Where(p => !resume.Any(r => r.Work.Id == p.Work!.Id))
            .Take(HomeLimit)
            .Select(p => RowFor(p.Work!))
            .ToList();
        var shown = _allWorks.Where(w => w.Availability != Availability.Missing && IsInShownMedia(w)).ToList();
        var added = shown
            .OrderByDescending(w => w.CreatedAt)
            .ThenBy(w => w.Title, NaturalStringComparer.Instance)
            .Take(HomeLimit)
            .Select(RowFor)
            .ToList();
        var favorites = shown.Where(w => w.IsFavorite).ToList();
        var favoriteRows = favorites
            .OrderBy(w => w.Title, NaturalStringComparer.Instance)
            .Take(HomeLimit)
            .Select(RowFor)
            .ToList();

        HomeSections =
        [
            new("続きから", "", "途中まで観た・聴いた・読んだ作品がここに出ます。", resume),
            new("最近追加", "", "フォルダーを追加して走査すると、新しく見つけた作品がここに出ます。", added),
            new("お気に入り", "", "作品を右クリック →「お気に入りに追加」で、ここに出ます。", favoriteRows,
                favorites.Count > HomeLimit ? $"すべて見る（{favorites.Count:N0} 件）" : "すべて見る", "favorites"),
            new("最近使った", "", "開いた作品・起動したゲームがここに出ます。", recentUsed),
        ];
        HomeStats =
        [
            new("作品", "", _allWorks.Count, "すべて"),
            new("受信箱", "", CountOf(n => n.IsInbox), "受信箱"),
            new("要確認", "", CountOf(n => n.Label == "要確認"), "要確認"),
            new("お気に入り", "", _allWorks.Count(w => w.IsFavorite), "favorites"),
        ];
        OnPropertyChanged(nameof(IsHomeWelcome));

        var rows = resume.Concat(added).Concat(favoriteRows).Concat(recentUsed).Distinct().ToList();
        foreach (var row in rows)
            row.GroupLabel = "";
        _folders = [];
        _filtered = rows;
        Works = rows;
        Items = [.. rows];

        int CountOf(Func<NavItem, bool> pick) => _nav.FirstOrDefault(pick)?.Filter is { } filter ? _allWorks.Count(filter) : 0;
    }

    /// <summary>ホームの数・「すべて見る」: その画面へ移る（お気に入りは「すべて」をお気に入りだけに絞る）。</summary>
    [RelayCommand]
    private void OpenHomeLink(string? key)
    {
        if (key == "favorites")
        {
            SelectedNav = _nav.First(n => n.Label == "すべて");
            FavoritesOnly = true;
            return;
        }
        if (_nav.FirstOrDefault(n => n.Label == key) is { } nav && IsNavShown(nav))
            SelectedNav = nav;
    }
}
