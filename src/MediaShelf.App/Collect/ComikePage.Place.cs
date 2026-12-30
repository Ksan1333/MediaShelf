using System.IO;
using System.Windows;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 作者の詳細の中の地図（2026-12-30 ユーザー希望「地図を作者詳細に配置しておきたい」）。画面を切り替えずに、その人の机と周りが見える。
/// ホール全体と回る順は「大きい地図」で見る。
/// </summary>
public sealed partial class ComikePage
{
    /// <summary>机の奥行きの、画面での大きさ（番号が読めて、周りの列も見える）。</summary>
    const double PlaceDesk = 15;

    int placeVersion;
    ComikeEntry? placed;

    /// <summary>その日・そのホールの、場所ごとのサークル（3 万サークルから拾うので、同じホールの間は使い回す）。</summary>
    (int Day, string Hall, IReadOnlyList<ComikeCircle> From, IReadOnlyDictionary<string, ComikeEntry> At)? places;

    /// <summary>詳しい欄の地図を読んでいる間（テストで待つため）。</summary>
    internal Task PlaceTask { get; private set; } = Task.CompletedTask;

    void ShowPlaceMap() => PlaceTask = ShowPlaceMapAsync();

    /// <summary>配置図に出せるか（企業ブースと、場所の決まっていないサークルは出せない）。</summary>
    bool HasPlace(ComikeEntry entry) => files.HasData && !ComikeCompanies.IsCompany(entry.Circle) && ComikePlace.Parse(entry.Circle.Place) is not null;

    async Task ShowPlaceMapAsync()
    {
        var version = ++placeVersion;
        // 大きい地図を出している間と、サイトから絵を入れている間は要らない
        if (selected is not { } entry || Mode != View.Cuts || !HasPlace(entry))
        {
            PlacePane.Visibility = Visibility.Collapsed;
            return;
        }
        var (day, hall) = (entry.Circle.Day, entry.Circle.Hall);
        if (!maps.TryGetValue(hall, out var map))
        {
            var from = files;
            map = await Run(() => ReadMap(from, hall));
            if (version != placeVersion)
                return;
            maps[hall] = map;
        }
        PlacePane.Visibility = map is null ? Visibility.Collapsed : Visibility.Visible;
        if (map is null)
            return;
        PlaceMap.Show(map, day, PlacesOf(day, hall), entry);
        if (!ReferenceEquals(placed, entry))
            PlaceMap.ZoomTo(entry, PlaceDesk);
        placed = entry;
    }

    /// <summary>配置図を読む（読めなければ null）。</summary>
    ComikeMap? ReadMap(ComikeFiles from, string hall)
    {
        try { return comike.IsComike ? from.LoadMap(hall) : EventMap.Of(circles); }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
        {
            Dispatcher.BeginInvoke(() => status("配置図を読めません：" + ex.Message));
            return null;
        }
    }

    IReadOnlyDictionary<string, ComikeEntry> PlacesOf(int day, string hall)
    {
        if (places is { } kept && kept.Day == day && kept.Hall == hall && ReferenceEquals(kept.From, circles))
            return kept.At;
        var at = new Dictionary<string, ComikeEntry>(StringComparer.Ordinal);
        foreach (var circle in circles)
            if (circle.Day == day && circle.Hall == hall)
                at.TryAdd(circle.Place, EntryOf(circle));
        places = (day, hall, circles, at);
        return at;
    }

    /// <summary>印や「回った」が変わったので、地図の印を描き直す。</summary>
    void RefreshMaps()
    {
        Map.Refresh();
        PlaceMap.Refresh();
    }

    void OnPlaceZoomIn(object sender, RoutedEventArgs e) => PlaceMap.ZoomBy(1.5);

    void OnPlaceZoomOut(object sender, RoutedEventArgs e) => PlaceMap.ZoomBy(1 / 1.5);

    void OnPlaceFit(object sender, RoutedEventArgs e) => PlaceMap.FitAll();
}
