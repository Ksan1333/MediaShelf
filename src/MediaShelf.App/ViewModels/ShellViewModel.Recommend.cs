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
/// <param name="Trip">まとまりの提案の写真。ほかの段では null。</param>
public sealed record RecommendTile(WorkRow? Row, string Name, string Badge, string? Link = null, IReadOnlyList<WorkSummary>? Trip = null)
{
    public bool HasBadge => Badge.Length > 0;
    public bool IsWork => Link is null;
    public string OpenLabel => Trip is null ? "開く" : "コレクションにする…";
    public string ToolTip => Trip is not null ? $"{Name}\n押すと、名前を確かめてコレクションにします（ファイルは動きません）" : IsWork ? Name : $"{Name}\n押すと、国立国会図書館サーチのページを開きます";
}

/// <summary>おすすめの 1 段。</summary>
public sealed record RecommendRow(string Key, string Title, string Note, IReadOnlyList<RecommendTile> Tiles);

// おすすめ（docs/design/features/recommend.md）。出すだけで、自動では何もしない。
// 「久しぶりに」「似ている作品」は毎日 1 回だけ選び、その日のうちは変えない。「続きを読む・見る」と「新刊」は、開くたびに今のもの。
public partial class ShellViewModel
{
    public const string RecommendLabel = "おすすめ";
    internal const string ContinueShelf = "continue";
    internal const string NewVolumesShelf = "new-volumes";
    internal const string MemoriesShelf = "memories";
    internal const string TripsShelf = "trips";

    /// <summary>1 段に並べる数。</summary>
    internal const int RecommendLimit = 24;

    private static readonly (string Key, string Title, string Note)[] RecommendShelves =
    [
        (MemoriesShelf, "○年前の今日", "前後 3 日に撮った写真"),
        (ContinueShelf, "続きを読む・見る", "最後に開いた順"),
        (NewVolumesShelf, "新刊", "持っている漫画の、新しい巻"),
        (LibraryService.RarelyShelf, "久しぶりに", "お気に入りか★4以上で、90 日以上開いていないもの"),
        (LibraryService.SimilarShelf, "似ている作品", "最近開いた作品と、作者やタグが近いもの"),
        (TripsShelf, "写真のまとまり", "続けて撮った日の写真。押すとコレクションにできます"),
    ];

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
            List<string> parts = [.. RecommendShelves.Where(s => _recommendOff.Contains(s.Key)).Select(s => $"「{s.Title}」の段")];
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
        List<(NewVolume Volume, WorkSummary? Cover)> New, List<WorkSummary> Rarely, List<WorkSummary> Similar,
        (string Title, List<Photo> Items)? Memories, List<(string Name, string Badge, IReadOnlyList<WorkSummary> Works)> Trips);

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
        var saving = _progressSave; // 閉じたばかりの作品の位置を、書き終えてから読む
        var day = DateOnly.FromDateTime(_library.UtcNow().ToLocalTime());
        var (hasPhotos, places, collects) = (IsFeatureOn(Feature.Photos), PhotoPlaces, CanCollect);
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
            // 写真の段は、写真の流れと同じものから選ぶ（メディアを隠していても出す）
            var photos = hasPhotos ? _library.FindPhotos([.. works.Where(w => w.Availability != Availability.Missing && !locked(w) && Shown(w))], places) : [];
            var today = _library.RecommendDay(day, pool, opened, SeriesOf);
            List<WorkSummary> Of(string shelf) => [.. (today.GetValueOrDefault(shelf) ?? []).Select(id => pool.GetValueOrDefault(id)).OfType<WorkSummary>().Where(Shown).Take(RecommendLimit)];
            return new(hidden, [.. Recommender.Continue(pool, opened.Values).Where(c => Shown(c.Work))],
                CoversOf(volumes, pool.Values.Where(Shown)), Of(LibraryService.RarelyShelf), Of(LibraryService.SimilarShelf),
                LibraryService.PickMemories(photos, p => p.At, day, RecommendLimit), collects ? TripsOf(photos) : []);
        };
    }

    /// <summary>続けて撮った日のまとまり（多い順）。半分以上がもうコレクションに入っているものは出さない。</summary>
    private List<(string Name, string Badge, IReadOnlyList<WorkSummary> Works)> TripsOf(IReadOnlyList<Photo> photos)
    {
        var trips = PhotoDays.Trips(photos.Select(p => DateOnly.FromDateTime(p.At)));
        if (trips.Count == 0)
            return [];
        var kept = _library.ListCollectionItems().Select(i => i.WorkId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var found = new List<(string, string, IReadOnlyList<WorkSummary>)>();
        foreach (var trip in trips)
        {
            var taken = photos.Where(p => DateOnly.FromDateTime(p.At) is var day && day >= trip.From && day <= trip.To).OrderBy(p => p.At).ToList();
            if (taken.Count(p => kept.Contains(p.Work.Id)) * 2 >= taken.Count)
                continue;
            var places = taken.Where(p => p.HasPlace).Select(p => PlaceNames.Shared.Find(p.Latitude!.Value, p.Longitude!.Value)).OfType<PlaceName>().ToList();
            var place = Most(places.Select(p => p.Name), taken.Count) ?? Most(places.Select(p => p.Area), taken.Count) ?? ""; // 市町村が分かれていたら、都道府県
            var month = $"{trip.From.Year}年{trip.From.Month}月";
            found.Add(($"{month}{(place.Length > 0 ? " " + place : "")}", $"{month}\n{(place.Length > 0 ? place + " " : "")}{taken.Count:N0} 枚", [.. taken.Select(p => p.Work)]));
            if (found.Count == RecommendLimit)
                break;
        }
        return found;

        static string? Most(IEnumerable<string> names, int all) => names.GroupBy(n => n).MaxBy(g => g.Count()) is { } most && most.Count() * 2 > all ? most.Key : null;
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
            return new(row, row.DisplayName, badge);
        }
        RecommendTile VolumeTile(NewVolume volume, WorkSummary? cover)
        {
            var number = NewReleaseWatcher.Number(volume.Volume) + " 巻";
            return new(cover is null ? null : RowFor(cover), $"{volume.Title} {number}", number, volume.Link);
        }
        Dictionary<string, IReadOnlyList<RecommendTile>> tiles = new(StringComparer.Ordinal)
        {
            [ContinueShelf] = [.. reading.Select(r => TileOf(r.Work, r.Badge))],
            [NewVolumesShelf] = [.. picks.New.Select(n => VolumeTile(n.Volume, n.Cover))],
            [LibraryService.RarelyShelf] = [.. picks.Rarely.Select(w => TileOf(w, ""))],
            [LibraryService.SimilarShelf] = [.. picks.Similar.Select(w => TileOf(w, ""))],
            [MemoriesShelf] = [.. (picks.Memories?.Items ?? []).Select(p => TileOf(p.Work, $"{p.At.Year}年"))],
            [TripsShelf] = [.. picks.Trips.Select(t => new RecommendTile(RowFor(t.Works[t.Works.Count / 2]), t.Name, t.Badge, Trip: t.Works))],
        };
        List<RecommendRow> rows = [.. RecommendShelves.Where(s => tiles[s.Key].Count > 0 && !_recommendOff.Contains(s.Key))
            .Select(s => new RecommendRow(s.Key, s.Key == MemoriesShelf ? picks.Memories!.Value.Title : s.Title, s.Note, tiles[s.Key]))];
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
        if (tile is { Link: { } link })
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
        else if (tile is { Trip: { } trip })
        {
            if (await MakePhotoCollectionAsync(tile.Name, [.. trip.Select(RowFor)]))
                RefreshRecommend(); // もう提案しない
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
        // 写真のまとまりは、その写真を全部（1 枚だけだと、残りでまた提案してしまう）
        IReadOnlyList<string> ids = tile.Trip is { } trip ? [.. trip.Select(w => w.Id)] : [work.Id];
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
