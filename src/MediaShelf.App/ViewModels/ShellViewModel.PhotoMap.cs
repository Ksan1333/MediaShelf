using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>右の一覧の 1 段。写真の行は、見えたときに作る（範囲に何万枚あってもよいように）。</summary>
public sealed class PhotoMapRow(IReadOnlyList<Photo> photos, Func<WorkSummary, WorkRow> rowOf)
{
    public const int Columns = 4;

    public IReadOnlyList<WorkRow> Rows => field ??= [.. photos.Select(p => rowOf(p.Work))];
}

/// <summary>「場所の一覧」の都道府県（日本の外は国）。</summary>
public sealed record PhotoArea(string Name, int Count, IReadOnlyList<PhotoPlace> Places);

/// <summary>「場所の一覧」の市区町村（日本の外は都市）。</summary>
public sealed record PhotoPlace(string Area, string Name, int Count);

// 写真の地図（docs/design/features/photos-timeline-map.md）。写真の流れの中のもう 1 つのタブ。
// 機能「撮影地の地図」を切っているとき（初めは切）は、地図の代わりに場所の一覧を出す（外へは何も取りに行かない）。
public partial class ShellViewModel
{
    public const string PhotoMapLabel = "写真の地図";
    private const string AllPeriods = "すべての年", AllMonths = "すべての月", OtherPlaces = "そのほかの場所";

    private sealed record Placed(Photo Photo, MapPoint Point, PlaceName Place);

    private static readonly PlaceName _nowhere = new("", OtherPlaces);

    /// <summary>場所のある写真（新しい順。まだ読んでいなければ null）と、期間で絞ったもの、右の一覧に出しているもの。</summary>
    private IReadOnlyList<Placed>? _placed;
    private IReadOnlyList<Placed> _placedInPeriod = [], _rangeShown = [];
    private int _mapVersion;

    public bool IsPhotoMapPage => SelectedNav is { IsPhotoMap: true };

    /// <summary>地図を出すか（切っていれば、場所の一覧）。</summary>
    public bool HasPhotoMap => IsFeatureOn(Feature.PhotoMap);

    /// <summary>地図の絵の取り先（アプリだけが入れる。テスト・見本では外へ取りに行かない）。</summary>
    internal static MapTiles? MapTiles { get; set; }

    /// <summary>読み終えるまで（テスト・見本の絵）。</summary>
    internal Task PhotoMapLoading { get; private set; } = Task.CompletedTask;

    /// <summary>地図に出す点が変わった（true なら、すべて入る所へ移る）。</summary>
    internal event Action<bool>? PhotoMapChanged;

    internal IReadOnlyList<MapPoint> PhotoMapPoints { get; private set; } = [];

    /// <summary>「場所のある写真 21,804 枚（場所のないもの 26,406 枚は出しません）」。</summary>
    [ObservableProperty]
    public partial string PhotoMapText { get; private set; } = "";

    /// <summary>1 枚もないときの文（あれば空）。</summary>
    [ObservableProperty]
    public partial string PhotoMapMessage { get; private set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<PhotoArea> PhotoAreas { get; private set; } = [];

    [ObservableProperty]
    public partial string PhotoRangeTitle { get; private set; } = "";

    /// <summary>「312 枚・2019〜2024年」。</summary>
    [ObservableProperty]
    public partial string PhotoRangeText { get; private set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<PhotoMapRow> PhotoRangeRows { get; private set; } = [];

    public bool CanCollectRange => CanCollect && _rangeShown.Count > 0;

    // ---- 期間 ----

    [ObservableProperty]
    public partial IReadOnlyList<string> PhotoMapYears { get; private set; } = [AllPeriods];

    public IReadOnlyList<string> PhotoMapMonths { get; } = [AllMonths, .. Enumerable.Range(1, 12).Select(m => $"{m}月")];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPickPhotoMonth))]
    public partial string PhotoMapYear { get; set; } = AllPeriods;

    [ObservableProperty]
    public partial string PhotoMapMonth { get; set; } = AllMonths;

    /// <summary>月は、年を選んでから。</summary>
    public bool CanPickPhotoMonth => PhotoMapYear is not (null or AllPeriods);

    partial void OnPhotoMapYearChanged(string value)
    {
        if (!CanPickPhotoMonth && PhotoMapMonth != AllMonths)
            PhotoMapMonth = AllMonths; // こちらで並べ直す
        else
            ApplyPhotoPeriod(fit: true);
    }

    partial void OnPhotoMapMonthChanged(string value) => ApplyPhotoPeriod(fit: true);

    // ---- 読む ----

    private void RefreshPhotoMap()
    {
        if (IsPhotoMapPage)
            PhotoMapLoading = LoadPhotoMapAsync();
    }

    private async Task LoadPhotoMapAsync()
    {
        var version = ++_mapVersion;
        if (_placed is null)
            PhotoMapText = "数えています…";
        if (!_worksRead)
            return; // 読み終えたら、もう一度呼ばれる
        var (works, places) = (_allWorks, PhotoPlaces);
        var (general, r15, r18, unrated) = (ShowGeneral, ShowR15, ShowR18, ShowUnrated);
        try
        {
            var (placed, left) = await Task.Run(() =>
            {
                var photos = _library.FindPhotos(works, places).Where(p => p.Work.EffectiveAgeRating switch
                {
                    AgeRating.General => general,
                    AgeRating.R15 => r15,
                    AgeRating.R18 => r18,
                    _ => unrated,
                }).ToList();
                IReadOnlyList<Placed> found = [.. photos.Where(p => p.HasPlace).AsParallel().AsOrdered().Select(p =>
                    new Placed(p, MapMath.ToMap(p.Latitude!.Value, p.Longitude!.Value), PlaceNames.Shared.Find(p.Latitude.Value, p.Longitude.Value) ?? _nowhere))];
                return (found, photos.Count - found.Count);
            });
            if (version != _mapVersion || !IsPhotoMapPage)
                return;
            var (first, same) = (_placed is null, _placed is { } old && old.SequenceEqual(placed));
            _placed = placed;
            PhotoMapText = $"場所のある写真 {placed.Count:N0} 枚" + (left > 0 ? $"（場所のないもの {left:N0} 枚は出しません）" : "");
            PhotoMapMessage = placed.Count > 0 ? "" : IsReadingPhotoFacts ? "写真を調べています。分かったものから出ます。" : "撮った場所の記録がある写真が、まだ見つかっていません。";
            if (same)
                return; // 見ている所も、右の一覧もそのまま
            PhotoMapYears = [AllPeriods, .. placed.Select(p => p.Photo.At.Year).Distinct().OrderDescending().Select(y => $"{y}年")];
            if (!PhotoMapYears.Contains(PhotoMapYear))
                PhotoMapYear = AllPeriods; // 並べ直しも、ここから呼ばれる
            ApplyPhotoPeriod(fit: first);
        }
        catch (Exception ex) when (ex is DbException or IOException)
        {
            if (version == _mapVersion)
                PhotoMapText = $"写真の記録を読めませんでした: {ex.Message}";
        }
    }

    private void ApplyPhotoPeriod(bool fit)
    {
        if (_placed is not { } placed)
            return;
        var year = CanPickPhotoMonth ? int.Parse(PhotoMapYear.TrimEnd('年'), System.Globalization.CultureInfo.InvariantCulture) : 0;
        var month = Math.Max(PhotoMapMonths.ToList().IndexOf(PhotoMapMonth), 0);
        _placedInPeriod = year == 0 ? placed : [.. placed.Where(p => p.Photo.At.Year == year && (month == 0 || p.Photo.At.Month == month))];
        PhotoMapPoints = [.. _placedInPeriod.Select(p => p.Point)];
        PhotoAreas = [.. _placedInPeriod.GroupBy(p => p.Place.Area).OrderBy(g => g.Key.Length == 0).ThenByDescending(g => g.Count()).Select(g =>
            new PhotoArea(g.Key, g.Count(), [.. g.GroupBy(p => p.Place.Name).OrderByDescending(n => n.Count()).Select(n => new PhotoPlace(g.Key, n.Key, n.Count()))]))];
        ShowPhotoRange(_placedInPeriod, picked: false);
        PhotoMapChanged?.Invoke(fit); // 地図があれば、見えている範囲に絞り直す
    }

    // ---- 右の一覧 ----

    /// <summary>地図の、見えている範囲（picked なら、押した丸）の写真を右に出す。</summary>
    /// <param name="items">PhotoMapPoints の番号。</param>
    internal void ShowPhotoRange(IReadOnlyList<int> items, bool picked) =>
        ShowPhotoRange([.. items.Order().Select(i => _placedInPeriod[i])], picked);

    /// <summary>「場所の一覧」の市区町村を押した。</summary>
    [RelayCommand]
    private void ShowPhotoPlace(PhotoPlace? place)
    {
        if (place is not null)
            ShowPhotoRange([.. _placedInPeriod.Where(p => p.Place.Area == place.Area && p.Place.Name == place.Name)], picked: true);
    }

    private void ShowPhotoRange(IReadOnlyList<Placed> photos, bool picked)
    {
        _rangeShown = photos;
        OnPropertyChanged(nameof(CanCollectRange));
        PhotoRangeRows = [.. photos.Select(p => p.Photo).Chunk(PhotoMapRow.Columns).Select(c => new PhotoMapRow(c, RowFor))];
        if (photos.Count == 0)
        {
            (PhotoRangeTitle, PhotoRangeText) = (HasPhotoMap ? "この範囲の写真" : "写真", "ありません");
            return;
        }
        // 1 つの場所だけ（か、押した丸のほとんどがそこ）なら、その名前
        var place = photos.GroupBy(p => p.Place).MaxBy(g => g.Count())!;
        PhotoRangeTitle = place.Count() == photos.Count || picked && place.Count() * 2 > photos.Count
            ? place.Key.Text.Trim() + (place.Count() == photos.Count ? "" : "のあたり")
            : picked ? "選んだ所の写真" : HasPhotoMap ? "この範囲の写真" : "すべての場所";
        var (from, to) = (photos.Min(p => p.Photo.At.Year), photos.Max(p => p.Photo.At.Year));
        PhotoRangeText = $"{photos.Count:N0} 枚・{(from == to ? "" : $"{from}〜")}{to}年";
    }

    /// <summary>「この範囲をコレクションにする」。</summary>
    [RelayCommand]
    private async Task CollectRangeAsync()
    {
        if (!CanCollectRange)
            return;
        var name = PhotoRangeTitle is "この範囲の写真" or "選んだ所の写真" or "すべての場所" ? "地図で選んだ写真" : $"{PhotoRangeTitle}の写真";
        await MakePhotoCollectionAsync(name, [.. _rangeShown.Select(p => RowFor(p.Photo.Work))]);
    }

    /// <summary>右の一覧の写真を開く。前後の送りも、右の一覧の並び（多いときは前後 500 枚ずつ）。</summary>
    [RelayCommand]
    private async Task OpenMapPhotoAsync(WorkRow? row)
    {
        if (row is null)
            return;
        var at = Math.Max(_rangeShown.ToList().FindIndex(p => p.Photo.Work.Id == row.Work.Id), 0);
        List<WorkRow> rows = [.. _rangeShown.Skip(Math.Max(at - 500, 0)).Take(1001).Select(p => RowFor(p.Photo.Work))];
        await OpenWithListAsync(row, rows, PhotoRangeTitle);
    }

    /// <summary>画面書き出し用: サムネイルを先に読む。</summary>
    internal void LoadPhotoMapThumbnails() => LoadThumbnailsNow([.. PhotoRangeRows.Take(12).SelectMany(r => r.Rows)]);
}
