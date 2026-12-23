using System.Collections.ObjectModel;
using System.Data.Common;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.App.ViewModels;

/// <summary>おすすめの 1 つ（作品か、新刊の巻）。</summary>
/// <param name="Row">絵に使う作品。新刊では、持っているいちばん新しい巻。</param>
/// <param name="Badge">左下の札（「12 / 42」「38:10」「13 巻」）。なければ空。</param>
/// <param name="Link">新刊のページ。作品なら null。</param>
/// <param name="News">作者の新作。ほかなら null。</param>
public sealed record RecommendTile(WorkRow? Row, string Name, string Badge, string? Link = null, ShopNewsCard? News = null)
{
    public bool HasBadge => Badge.Length > 0;
    public bool IsWork => Link is null && News is null;
    public bool HasPicture => Picture is not null;
    public System.Windows.Media.ImageSource? Picture => News?.Picture;
    public double PictureBlur => News?.Blur ?? 0;
    public string OpenLabel => IsWork ? "開く" : "ページを開く";
    public string ToolTip => IsWork ? Name : News is { } news ? $"{Name}\n{news.Note}\n押すと、店のページを開きます" : $"{Name}\n押すと、国立国会図書館サーチのページを開きます";
}

/// <summary>おすすめの 1 段。</summary>
/// <param name="Media">メディアの段なら、そのメディア（見出しに色とアイコンを出す）。</param>
public sealed record RecommendRow(string Key, string Title, string Note, IReadOnlyList<RecommendTile> Tiles, NavItem? Media = null);

// おすすめ（docs/design/features/recommend.md）。出すだけで、自動では何もしない。
// 上に「続きを読む・見る」「新刊」「作者の新作」、その下にメディアごとの段（似ている作品と久しぶりの作品。2026-12-23 ユーザー希望「おすすめを改良したい。メディア別に分けるとか」）。
// 「久しぶりに」「似ている作品」は毎日 1 回だけ選び、その日のうちは変えない。「続きを読む・見る」と「新刊」は、開くたびに今のもの。
public partial class ShellViewModel
{
    public const string RecommendLabel = "おすすめ";
    internal const string ContinueShelf = "continue";
    internal const string NewVolumesShelf = "new-volumes";
    internal const string ShopNewsShelf = "shop-news";

    internal const string RarelyBadge = "久しぶり";

    /// <summary>1 段に並べる数（2026-12-23 ユーザー指定「１０個を上限にして」）。</summary>
    internal const int RecommendLimit = 10;

    internal static string MediaShelfKey(string mediaId) => "media:" + mediaId;

    /// <summary>「この段を出さない」にした段の名前（メディアに分ける前の「久しぶりに」「似ている作品」も、選んだとおり出さない）。</summary>
    private string? RecommendShelfName(string key) => key switch
    {
        ContinueShelf => "続きを読む・見る",
        NewVolumesShelf => "新刊",
        ShopNewsShelf => ShopNewsLabel,
        LibraryService.RarelyShelf => "久しぶりに",
        LibraryService.SimilarShelf => "似ている作品",
        _ => _matchers.FirstOrDefault(m => MediaShelfKey(m.Media.Id) == key)?.Media.Name,
    };

    private readonly HashSet<string> _recommendOff = new(StringComparer.Ordinal);
    private IReadOnlySet<string> _recommendHidden = new HashSet<string>();
    private int _recommendVersion;

    public bool IsRecommendPage => SelectedNav?.IsRecommend == true;

    public ObservableCollection<RecommendRow> Recommendations { get; } = [];

    /// <summary>選び終えるまで（テスト・見本の絵）。</summary>
    internal Task RecommendLoading { get; private set; } = Task.CompletedTask;

    /// <summary>真ん中に出す文（段があれば空）。</summary>
    [ObservableProperty]
    public partial string RecommendMessage { get; private set; } = "";

    /// <summary>「出さないことにしたもの: 「新刊」の段・作品 3」（なければ空）。</summary>
    public string RecommendHiddenText
    {
        get
        {
            List<string> parts = [.. _recommendOff.Select(RecommendShelfName).OfType<string>().Select(name => $"「{name}」の段")];
            if (_recommendHidden.Count > 0)
                parts.Add($"作品 {_recommendHidden.Count:N0}");
            return parts.Count == 0 ? "" : "出さないことにしたもの: " + string.Join("・", parts);
        }
    }

    public bool HasRecommendHidden => _recommendOff.Count + _recommendHidden.Count > 0;

    /// <summary>画面を開いた・見終わった・一覧を読み直した: 並べ直す（見ていなければ何もしない）。</summary>
    private void RefreshRecommend()
    {
        if (IsRecommendPage && IsFeatureOn(Feature.Recommend))
            RecommendLoading = LoadRecommendAsync();
    }

    private sealed record RecommendPicks(IReadOnlySet<string> Hidden, List<(WorkSummary Work, OpenedWork Opened)> Reading,
        List<(NewVolume Volume, WorkSummary? Cover)> New, List<(string MediaId, List<(WorkSummary Work, bool Rarely)> Works)> Media, IReadOnlySet<string> Albums);

    private async Task LoadRecommendAsync()
    {
        var version = ++_recommendVersion;
        if (!_worksRead)
        {
            RecommendMessage = "ライブラリを読み込んでいます…";
            return; // 読み終えたら、もう一度呼ばれる
        }
        if (Recommendations.Count == 0)
            RecommendMessage = "選んでいます…";
        var roots = _roots;
        var pick = RecommendPicker();
        try
        {
            var picks = await Task.Run(pick);
            // 最後まで行ったものを外し、ページ数を札に出す。ディスクが眠っていると遅いので、待ちすぎない
            // 動画を見ている間は、ディスクの作品を開いて確かめない（見ている動画が止まる）
            var unfinished = IsAnyVideoWatched
                ? Task.FromResult<List<(WorkSummary Work, string Badge)>>([.. picks.Reading.Take(RecommendLimit).Select(r => (r.Work, PlaceText(r.Work, r.Opened, null)))])
                : Task.Run(() => Unfinished(picks.Reading, roots));
            await Task.WhenAny(unfinished, Task.Delay(TimeSpan.FromSeconds(1.5)));
            if (version != _recommendVersion)
                return;
            _recommendHidden = picks.Hidden;
            if (!unfinished.IsCompleted)
                ShowRecommendations(picks, [.. picks.Reading.Take(RecommendLimit).Select(r => (r.Work, PlaceText(r.Work, r.Opened, null)))]);
            var reading = await unfinished;
            if (version == _recommendVersion)
                ShowRecommendations(picks, reading);
        }
        catch (Exception ex) when (ex is DbException or System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (version == _recommendVersion)
                RecommendMessage = $"おすすめを読めませんでした: {ex.Message}";
        }
    }

    /// <summary>選ぶ処理（今の一覧と絞り込みを受け取っておき、裏で呼ぶ）。</summary>
    private Func<Task<RecommendPicks>> RecommendPicker()
    {
        var (works, roots, matchers, volumes) = (_allWorks, _roots, _matchers, NewVolumes);
        var (general, r15, r18, unrated) = (ShowGeneral, ShowR15, ShowR18, ShowUnrated);
        var (rarely, similar) = (!_recommendOff.Contains(LibraryService.RarelyShelf), !_recommendOff.Contains(LibraryService.SimilarShelf));
        var saving = _progressSave; // 閉じたばかりの作品の位置を、書き終えてから読む
        var day = DateOnly.FromDateTime(_library.UtcNow().ToLocalTime());
        return async () =>
        {
            await saving;
            var opened = _library.GetOpened();
            var hidden = _library.GetHiddenRecommendations();
            var locked = _library.LockedWorks((id, w) => matchers.Any(m => m.Media.Id == id && m.Contains(w)));
            var online = roots.Where(r => r.State == RootState.Online).Select(r => r.Root.Id).ToHashSet(StringComparer.Ordinal);
            // 選ぶ元: つながっていて、隠していないメディアに入り、鍵付きのコレクションに入っていないもの
            var pool = works.Where(w => w.Availability != Availability.Missing && online.Contains(w.RootId) && !w.IsInInbox && !WorkRow.IsMusicTrack(w)
                && (matchers.Count == 0 || matchers.Any(m => !m.Media.Hidden && m.Contains(w))) && !locked(w)).ToDictionary(w => w.Id, StringComparer.Ordinal);
            bool Shown(WorkSummary w) => !hidden.Contains(w.Id) && w.EffectiveAgeRating switch
            {
                AgeRating.General => general,
                AgeRating.R15 => r15,
                AgeRating.R18 => r18,
                _ => unrated,
            };
            List<(string Id, IReadOnlyDictionary<string, WorkSummary> Works)> media =
                [.. matchers.Where(m => !m.Media.Hidden).Select(m => (m.Media.Id, (IReadOnlyDictionary<string, WorkSummary>)pool.Values.Where(m.Contains).ToDictionary(w => w.Id, StringComparer.Ordinal)))];
            // 1 曲ずつの音声が並ぶフォルダーは、一覧と同じように 1 枚だけ出す（続きは、最後に聴いた曲）
            var albums = AlbumKeys(works);
            string? AlbumKeyOf(WorkSummary w) => AudioAlbum.Of(w)?.Key is { } key && albums.Contains(key) ? key : null;
            var latest = opened.Values.OrderByDescending(o => o.OpenedUtc)
                .DistinctBy(o => pool.TryGetValue(o.WorkId, out var w) && AlbumKeyOf(w) is { } key ? key : o.WorkId, StringComparer.OrdinalIgnoreCase);
            var today = _library.RecommendDay(day, media, opened, w => AlbumKeyOf(w)?.ToUpperInvariant() ?? SeriesOf(w));
            var taken = new HashSet<string>(StringComparer.Ordinal); // 2 つのメディアに入る作品は、先のメディアの段にだけ出す
            List<(WorkSummary Work, bool Rarely)> Mix((string Id, IReadOnlyDictionary<string, WorkSummary> Works) one)
            {
                List<WorkSummary> Of(string shelf, bool on) =>
                    on ? [.. (today.GetValueOrDefault($"{shelf}/{one.Id}") ?? []).Select(id => one.Works.GetValueOrDefault(id)).OfType<WorkSummary>().Where(Shown)] : [];
                var (near, old) = (Of(LibraryService.SimilarShelf, similar), Of(LibraryService.RarelyShelf, rarely));
                var mixed = Enumerable.Range(0, Math.Max(near.Count, old.Count))
                    .SelectMany(i => near.Skip(i).Take(1).Select(w => (w, false)).Concat(old.Skip(i).Take(1).Select(w => (w, true))));
                return [.. mixed.Where(m => taken.Add(m.Item1.Id)).Take(RecommendLimit)];
            }
            return new(hidden, [.. Recommender.Continue(pool, latest).Where(c => Shown(c.Work))],
                CoversOf(volumes, pool.Values.Where(Shown)), [.. media.Select(m => (m.Id, Mix(m)))], albums);
        };
    }

    private static string SeriesOf(WorkSummary work) => AutoGrouping.SeriesKey(work.Title) is { Length: > 0 } key ? $"{work.Kind}/{key}" : work.Id;

    private List<(WorkSummary Work, string Badge)> Unfinished(IReadOnlyList<(WorkSummary Work, OpenedWork Opened)> opened, IReadOnlyList<RootStatus> roots)
    {
        var left = new List<(WorkSummary, string)>();
        foreach (var (work, at) in opened.Take(RecommendLimit * 3))
        {
            var (pages, length) = _library.LengthOf(work, roots);
            if (at.Page + 1 >= pages || at.PositionMs >= length?.TotalMilliseconds * 0.95)
                continue;
            left.Add((work, PlaceText(work, at, pages)));
            if (left.Count == RecommendLimit)
                break;
        }
        return left;
    }

    /// <summary>続きの場所（本は「12 / 42」、動画と音声は「38:10」、2 つ目からは「3 曲目」「3 本目」）。</summary>
    private static string PlaceText(WorkSummary work, OpenedWork at, int? pages) => work.Kind switch
    {
        MediaKind.Audio when at.Page > 0 => $"{at.Page + 1} 曲目",
        MediaKind.Video when at.Page > 0 => $"{at.Page + 1} 本目",
        MediaKind.Video or MediaKind.Audio => PlayerViewModel.Clock((at.PositionMs ?? 0) / 1000.0),
        _ => pages is { } all ? $"{at.Page + 1} / {all:N0}" : $"{at.Page + 1} ページ",
    };

    /// <summary>新刊の絵にする、持っているいちばん新しい巻。</summary>
    private static List<(NewVolume Volume, WorkSummary? Cover)> CoversOf(IReadOnlyList<NewVolume> volumes, IEnumerable<WorkSummary> works)
    {
        if (volumes.Count == 0)
            return [];
        var wanted = volumes.Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        var covers = new Dictionary<string, (double Number, WorkSummary Work)>(StringComparer.Ordinal);
        foreach (var work in works.Where(w => w.Kind == MediaKind.Manga))
        {
            var mark = SeriesGrouper.Parse(work.Title);
            if (NewReleases.SearchName(mark.BaseTitle) is not { } name)
                continue;
            var key = NewReleases.FoldTitle(name);
            if (wanted.Contains(key) && (!covers.TryGetValue(key, out var known) || (mark.Number ?? 0) > known.Number))
                covers[key] = (mark.Number ?? 0, work);
        }
        return [.. volumes.Take(RecommendLimit).Select(v => (v, covers.TryGetValue(v.Key, out var cover) ? cover.Work : null))];
    }

    private void ShowRecommendations(RecommendPicks picks, IReadOnlyList<(WorkSummary Work, string Badge)> reading)
    {
        RecommendTile TileOf(WorkSummary work, string badge)
        {
            var row = RowFor(work);
            return new(row, AudioAlbum.Of(work) is { } album && picks.Albums.Contains(album.Key) ? album.Title : row.DisplayName, badge);
        }
        RecommendTile VolumeTile(NewVolume volume, WorkSummary? cover)
        {
            var number = NewReleaseWatcher.Number(volume.Volume) + " 巻";
            return new(cover is null ? null : RowFor(cover), $"{volume.Title} {number}", number, volume.Link);
        }
        List<RecommendRow> rows =
        [
            new(ContinueShelf, "続きを読む・見る", "最後に開いた順", [.. reading.Select(r => TileOf(r.Work, r.Badge))]),
            new(NewVolumesShelf, "新刊", "持っている漫画の、新しい巻", [.. picks.New.Select(n => VolumeTile(n.Volume, n.Cover))]),
            new(ShopNewsShelf, ShopNewsLabel, "登録した作者の店に、新しく並んだ品", [.. ShopNews.Take(RecommendLimit).Select(c => new RecommendTile(null, c.Title, c.IsNew ? "新しい" : "", News: c))]),
        ];
        foreach (var (id, works) in picks.Media)
            if (ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == id) is { } media)
                rows.Add(new(MediaShelfKey(id), media.Label, "似ている作品と、久しぶりの作品", [.. works.Select(w => TileOf(w.Work, w.Rarely ? RarelyBadge : ""))], media));
        rows.RemoveAll(r => r.Tiles.Count == 0 || _recommendOff.Contains(r.Key));
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == Recommendations.Count)
                Recommendations.Add(rows[i]);
            else if (Recommendations[i].Key != rows[i].Key || Recommendations[i].Title != rows[i].Title || !Recommendations[i].Tiles.SequenceEqual(rows[i].Tiles))
                Recommendations[i] = rows[i]; // 変わっていない段は、そのまま（横に送った位置も残る）
        }
        while (Recommendations.Count > rows.Count)
            Recommendations.RemoveAt(Recommendations.Count - 1);
        RecommendMessage = rows.Count > 0 ? "" : HasRecommendHidden ? "今、出すものがありません。" : "まだありません。作品を開く・お気に入りに入れる・★を付けると、ここに出ます。";
        OnPropertyChanged(nameof(RecommendHiddenText));
        OnPropertyChanged(nameof(HasRecommendHidden));
    }

    /// <summary>画面書き出し用: サムネイルを先に読む。</summary>
    internal void LoadRecommendThumbnails() => LoadThumbnailsNow([.. Recommendations.SelectMany(r => r.Tiles).Select(t => t.Row).OfType<WorkRow>()]);

    [RelayCommand]
    private async Task OpenRecommendedAsync(RecommendTile? tile)
    {
        if (tile?.News is { } news)
            OpenShopItem(news);
        else if (tile is { Link: { } link })
        {
            try
            {
                Process.Start(new ProcessStartInfo(link) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                StatusText = $"ページを開けませんでした: {e.Message}";
            }
        }
        else if (tile?.Row is { } row)
            await OpenItemAsync(row);
    }

    /// <summary>作品の「これを出さない」。</summary>
    [RelayCommand]
    private async Task HideRecommendedAsync(RecommendTile? tile)
    {
        if (tile is not { IsWork: true, Row.Work: { } work })
            return;
        var name = UndoName(tile.Name);
        IReadOnlyList<string> ids = AlbumOf(work) is { } album ? [.. album.Tracks.Select(t => t.Id)] : [work.Id]; // フォルダーの 1 枚なら、どの曲も出さない
        await Task.Run(() => _library.HideRecommendations(ids, hide: true));
        PushUndo(new UndoStep($"「{name}」をおすすめに出さない", $"「{name}」を、またおすすめに出します", async () =>
        {
            await Task.Run(() => _library.HideRecommendations(ids, hide: false));
            RefreshRecommend();
            return null;
        }));
        StatusText = $"「{name}」を、おすすめに出さないようにしました。Ctrl+Z で元に戻せます";
        RefreshRecommend();
    }

    /// <summary>段の「この段を出さない」。</summary>
    [RelayCommand]
    private void HideRecommendShelf(RecommendRow? row)
    {
        if (row is null || !_recommendOff.Add(row.Key))
            return;
        SaveSettings();
        PushUndo(new UndoStep($"「{row.Title}」の段を出さない", $"「{row.Title}」の段を、また出します", () =>
        {
            _recommendOff.Remove(row.Key);
            SaveSettings();
            RefreshRecommend();
            return Task.FromResult<string?>(null);
        }));
        StatusText = $"「{row.Title}」の段を出さないようにしました。Ctrl+Z で元に戻せます";
        RefreshRecommend();
    }

    /// <summary>「すべて出す」: 出さないことにした段と作品を、また出す。</summary>
    [RelayCommand]
    private async Task ShowAllRecommendedAsync()
    {
        var hidden = _recommendHidden.ToList();
        _recommendOff.Clear();
        SaveSettings();
        await Task.Run(() => _library.HideRecommendations(hidden, hide: false));
        StatusText = "出さないことにしていた段と作品を、また出します";
        RefreshRecommend();
    }
}
