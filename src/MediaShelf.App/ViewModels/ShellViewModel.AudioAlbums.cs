using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.App.ViewModels;

// 1 曲ずつの音声の作品が並ぶフォルダーを、1 枚のカードにする（2026-12-24 ユーザー決定「フォルダーごとに 1 枚のカードにします」）。
// 見せ方だけで、作品はまとめない。曲ごとのタグ・お気に入り・続きの位置は、そのまま曲に残る。
// - フォルダーの階層: フォルダーのカードがそのまま作品のカードになる（中の曲を並べるのは右クリックから）
// - 平らな一覧（グループなし・検索・作者のページ・タグ）: 並んでいる曲のうち、最初の曲の場所に 1 枚だけ出す
public sealed partial class ShellViewModel
{
    /// <summary>平らな一覧に、曲をまとめたカードが混ざっている（フォルダーの階層は、カードがあるのがふつうなので数えない）。</summary>
    private bool _hasAlbumCards;

    /// <summary>作品と同じフォルダーの曲（1 曲だけなら null）。</summary>
    internal AlbumTracks? AlbumOf(WorkSummary work)
    {
        if (IsLoose(work) || AudioAlbum.Of(work) is not { } album)
            return null;
        var tracks = _allWorks.Where(w => w.Kind == MediaKind.Audio && w.RootId == album.RootId && album.IsSame(AudioAlbum.Of(w)))
            .OrderBy(w => w.SourcePath, NaturalStringComparer.Instance).ToList();
        return tracks.Count > 1 || tracks.Count == 1 && tracks[0].Id != work.Id ? new(album, tracks) : null;
    }

    /// <summary>曲が 2 つ以上並ぶフォルダーの鍵（裏で呼べる）。</summary>
    private static HashSet<string> AlbumKeys(IReadOnlyList<WorkSummary> works) =>
        works.Where(w => w.Kind == MediaKind.Audio).Select(w => AudioAlbum.Of(w)?.Key).OfType<string>().GroupBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>曲が 2 つ以上あって、ほかの作品が混ざっていないフォルダーか。</summary>
    private static bool IsAlbum(string folderKey, List<WorkRow> rows) =>
        rows.Count > 1 && rows.TrueForAll(r => string.Equals(AudioAlbum.Of(r.Work)?.Key, folderKey, StringComparison.OrdinalIgnoreCase));

    private static GroupCard AlbumCard(string label, List<WorkRow> rows, string? folderKey) =>
        new(label, rows.Count, rows.Sum(r => r.Work.SizeBytes), MediaKind.Audio, rows.Find(r => r.Work.ThumbnailMode == ThumbnailMode.Image) ?? rows[0]) { FolderKey = folderKey, Rows = rows, IsAlbum = true };

    /// <summary>平らな一覧の曲を、フォルダーごとに 1 枚のカードにする。</summary>
    private List<GalleryItem> WithAlbums(IReadOnlyList<WorkRow> rows)
    {
        _hasAlbumCards = false;
        return MergeAlbums<GalleryItem>(rows, row => row, tracks =>
        {
            _hasAlbumCards = true;
            return AlbumCard(AudioAlbum.Of(tracks[0].Work)!.Title, tracks, null);
        });
    }

    /// <summary>同じフォルダーの曲を、最初の曲の場所で 1 つにまとめた並び。</summary>
    private List<T> MergeAlbums<T>(IReadOnlyList<WorkRow> rows, Func<WorkRow, T> one, Func<List<WorkRow>, T> merged)
    {
        if (IsFolderMode || IsInboxPage || IsCollectionView || !rows.Any(r => r.Kind == MediaKind.Audio))
            return [.. rows.Select(one)];
        var albums = new Dictionary<string, List<WorkRow>>(StringComparer.OrdinalIgnoreCase);
        var keys = new string?[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind != MediaKind.Audio || AudioAlbum.Of(rows[i].Work) is not { } album)
                continue;
            keys[i] = album.Key;
            (albums.TryGetValue(album.Key, out var tracks) ? tracks : albums[album.Key] = []).Add(rows[i]);
        }
        var items = new List<T>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            if (keys[i] is not { } key || albums[key] is not { Count: > 1 } tracks)
                items.Add(one(rows[i]));
            else if (ReferenceEquals(tracks[0], rows[i]))
                items.Add(merged(tracks));
        }
        return items;
    }

    // ---- ビューアの左の一覧 ----

    private readonly Dictionary<string, WorkRow> _albumRows = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>ビューアの左の一覧の元になる並び（ギャラリーと同じ。曲をまとめたカードは 1 行）。</summary>
    private List<WorkRow> ViewerSource => IsFolderMode ? [.. ViewedSource]
        : IsTreeView ? [.. Items.SelectMany(i => i is GroupCard { IsAlbum: true } card ? [AlbumRow(card.Rows)] : i is WorkRow row ? (IEnumerable<WorkRow>)[row] : [])]
        : IsSectionGrouped ? [.. ShownWorks] : MergeAlbums(ShownWorks, row => row, AlbumRow);

    /// <summary>フォルダーの曲をまとめた 1 行。曲が変わらなければ、同じ行を使い回す。</summary>
    private WorkRow AlbumRow(IReadOnlyList<WorkRow> tracks)
    {
        var lead = tracks.OrderBy(t => t.Work.SourcePath, NaturalStringComparer.Instance).First();
        var album = AudioAlbum.Of(lead.Work)!;
        if (!_albumRows.TryGetValue(album.Key, out var row) || !ReferenceEquals(row.Work, lead.Work) || !row.Album!.Value.Tracks.SequenceEqual(tracks))
        {
            var cover = _albumCovers.GetValueOrDefault(album.Key) ?? lead;
            var follows = false;
            _albumRows[album.Key] = row = new(lead.Work, lead.RootName, RootState.Online, FollowCover, _thumbnailBudget) { Album = (album.Title, [.. tracks]), GroupLabel = lead.GroupLabel };

            void FollowCover(WorkRow shown)
            {
                if (!follows)
                {
                    follows = true;
                    cover.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(WorkRow.Thumbnail))
                            shown.SetThumbnail(cover.LoadedThumbnail);
                    };
                }
                if (cover.Thumbnail is { } loaded)
                    shown.SetThumbnail(loaded);
            }
        }
        ApplyBlur(row);
        return row;
    }

    /// <summary>row が、今見ている作品か（1 曲ずつの音声が並ぶフォルダーは、どの曲の行でも）。</summary>
    private bool IsViewing(WorkRow row) => ViewedRow() is { } viewed
        && (row.Shows(viewed.Work.Id) || IsContentsOpen && AlbumOf(viewed.Work)?.Contains(row.Work.Id) == true);

    /// <summary>ids を外すと見るものがなくなる、見ている作品（なくならなければ null。フォルダーの曲は、すべて外すとき）。</summary>
    private WorkRow? ViewedIn(IReadOnlySet<string> ids) =>
        ActionWork is not { } shown ? null
        : IsContentsOpen && AlbumOf(shown.Work) is { } album ? album.Tracks.All(t => ids.Contains(t.Id)) ? shown : null
        : ids.Contains(shown.Work.Id) ? shown : null;

    /// <summary>作品を見せている項目（まとめたカードの中なら、そのカード）。</summary>
    private List<GalleryItem> AlbumItemsOf(IEnumerable<WorkRow> rows)
    {
        var wanted = rows.ToHashSet<WorkRow>(ReferenceEqualityComparer.Instance);
        return wanted.Count == 0 ? [] : [.. Items.Where(i => i is WorkRow row ? wanted.Contains(row) : i is GroupCard card && card.Rows.Any(wanted.Contains))];
    }

    /// <summary>選んだカードの中の曲と、一緒に選んだ作品（並びの順）。</summary>
    private List<WorkRow> WorksInAlbumSelection(IReadOnlyList<GroupCard> cards)
    {
        var picked = cards.SelectMany(c => c.Rows).Concat(Items.OfType<WorkRow>().Where(r => r.IsSelected)).ToHashSet<WorkRow>(ReferenceEqualityComparer.Instance);
        return [.. Works.Where(picked.Contains)];
    }

    /// <summary>右クリックの「中の曲を並べる」（フォルダーの階層だけ。1 曲ずつ選ぶ・移すとき）。</summary>
    public bool CardCanListTracks => _menuCard is GroupCard { IsAlbum: true, FolderKey: not null };

    [RelayCommand]
    private void ListAlbumTracks()
    {
        if (_menuCard is GroupCard { IsAlbum: true, FolderKey: { } key })
            OpenGroup(key);
    }

    // ---- 表紙 ----

    private readonly Dictionary<string, WorkRow?> _albumCovers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>表紙を調べたときの作品の一覧。変わったら調べ直す（あとから足した・消した画像に合わせる）。</summary>
    private IReadOnlyList<WorkSummary> _albumCoverWorks = [];
    private readonly HashSet<string> _freshAlbumCovers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>表紙を探し終わるまで（テスト・見本の絵）。</summary>
    internal Task AlbumCoversLoading { get; private set; } = Task.CompletedTask;

    /// <summary>表紙のファイルがないカードへ、フォルダーの中の画像の作品を表紙に付ける（なければ、曲に埋め込んだ絵のまま）。</summary>
    private void FindAlbumCovers(IReadOnlyList<GalleryItem> items)
    {
        var bare = items.OfType<GroupCard>().Where(c => c.IsAlbum && c.Cover?.Work.ThumbnailMode != ThumbnailMode.Image).Select(c => (Card: c, Album: AudioAlbum.Of(c.Rows[0].Work)!)).ToList();
        if (bare.Count > 0)
            AlbumCoversLoading = SetAlbumCoversAsync(bare);
    }

    private async Task SetAlbumCoversAsync(List<(GroupCard Card, AudioAlbum Album)> cards)
    {
        var works = _allWorks;
        if (!ReferenceEquals(works, _albumCoverWorks))
        {
            _albumCoverWorks = works;
            _freshAlbumCovers.Clear();
        }
        var own = cards.Select(c => c.Card.Cover).ToList();
        Show(); // 前に見つけた表紙は、調べ直す前に出す（一覧を作り直すたびに、絵がちらつかない）
        var missing = cards.Select(c => c.Album).Where(a => !_freshAlbumCovers.Contains(a.Key)).DistinctBy(a => a.Key, StringComparer.OrdinalIgnoreCase).ToList();
        if (missing.Count == 0)
            return;
        var found = await Task.Run(() => AlbumPictures(works, missing));
        if (!ReferenceEquals(works, _albumCoverWorks))
            return; // 調べている間に一覧が変わった（新しい一覧で調べ直している）
        foreach (var album in missing)
        {
            _albumCovers[album.Key] = found.TryGetValue(album.Key, out var picture) ? RowFor(picture) : null;
            _freshAlbumCovers.Add(album.Key);
        }
        Show();

        void Show()
        {
            foreach (var ((card, album), first) in cards.Zip(own))
                card.Cover = _albumCovers.GetValueOrDefault(album.Key) ?? first;
        }
    }

    /// <summary>フォルダーごとの、表紙にする画像（選び方は、フォルダーで 1 作品のものと同じ）。</summary>
    internal static Dictionary<string, WorkSummary> AlbumPictures(IReadOnlyList<WorkSummary> works, IReadOnlyList<AudioAlbum> albums)
    {
        var places = albums.Select(a => (a.Key, a.RootId, Prefix: a.Folder + "\\")).ToList();
        var found = new Dictionary<string, List<WorkSummary>>(StringComparer.OrdinalIgnoreCase);
        foreach (var work in works)
        {
            if (work.Kind != MediaKind.Image || work.ThumbnailPath is null)
                continue;
            foreach (var (key, rootId, prefix) in places)
                if (work.RootId == rootId && work.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    (found.TryGetValue(key, out var pictures) ? pictures : found[key] = []).Add(work);
        }
        var covers = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, _, prefix) in places)
            if (found.TryGetValue(key, out var pictures)
                && WorkDetector.AudioCoverOf(pictures.OrderBy(w => w.SourcePath, NaturalStringComparer.Instance), w => w.SourcePath[prefix.Length..]) is { } cover)
                covers[key] = cover;
        return covers;
    }

    // ---- 再生 ----

    /// <summary>フォルダーの階層で見えている作品と、曲をまとめたカードの中の曲（次の作品・前の作品で、カードからカードへ進む）。</summary>
    private List<WorkRow> TracksInView => [.. Items.SelectMany(i => i is GroupCard { IsAlbum: true } card ? card.Rows : i is WorkRow row ? [row] : [])];

    /// <summary>最後に聴いた曲と、その位置（どれも聴いていなければ null）。</summary>
    private (WorkSummary Track, long PositionMs)? LastHeardIn(AlbumTracks album) =>
        album.Tracks.Select(t => (Track: t, Progress: _library.GetProgress(t))).Where(t => t.Progress is not null).OrderByDescending(t => t.Progress!.UpdatedAt)
            .Select(t => ((WorkSummary, long)?)(t.Track, t.Progress!.PositionMs ?? 0)).FirstOrDefault();

    /// <summary>
    /// フォルダーの曲を続けて流す。track を渡せばその曲から（なければ、最後に聴いた曲の続きか、最初の曲から）。位置は曲ごとに覚える。
    /// </summary>
    private async Task PlayAlbumAsync(AlbumTracks album, WorkSummary? track, bool fromStart, long? at = null)
    {
        await _variantSave;
        await _progressSave;
        var roots = _roots;
        var request = ++_playerOpen;
        var (items, from, position, error) = await Task.Run(() =>
        {
            var (entries, reason) = _library.ListAlbum(album, roots);
            if (entries is null)
                return (null, null, 0, reason);
            var last = track is not null ? (track, _library.GetProgress(track)?.PositionMs ?? 0) : fromStart ? null : LastHeardIn(album);
            var path = last is { } heard ? _library.FullPathOf(heard.Track, roots) : null;
            var playlist = LibraryService.AlbumPlaylist(entries, _library.GetPreferredVariant(album.Lead), path);
            return ((IReadOnlyList<PlaylistItem>?)playlist, path, last?.PositionMs ?? 0, playlist.Count == 0 ? "フォルダーの中に音声がありません" : null);
        });
        if (request != _playerOpen)
            return; // あとから別の作品を開いた
        if (error is not null || items is null)
        {
            StatusText = $"「{album.Album.Title}」を再生できません: {error}";
            return;
        }
        var index = Math.Max(0, items.ToList().FindIndex(i => string.Equals(i.Path, from, StringComparison.OrdinalIgnoreCase)));
        var start = fromStart ? 0 : (at ?? position) / 1000.0;
        if (StartPlayer(RowFor(album.Lead), items, index, start, _ => 0, workAt: TrackFinder(album)))
            Note(start > 0 || index > 0 ? $"「{album.Album.Title}」を {index + 1} 曲目の {PlayerViewModel.Clock(start)} から再生します{(at is null ? "（続きから）" : "")}" : $"「{album.Album.Title}」を再生します");
    }

    /// <summary>曲の場所から、その曲の作品を引く。</summary>
    private Func<string, WorkSummary?> TrackFinder(AlbumTracks album)
    {
        var byPath = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in album.Tracks)
            if (_library.FullPathOf(track, _roots) is { } path)
                byPath[path] = track;
        return byPath.GetValueOrDefault;
    }

    /// <summary>「続きから再生」に添える文。</summary>
    private string? AlbumResumeText(AlbumTracks album, WorkSummary? track, IReadOnlyList<PlaylistItem> playlist, IReadOnlyList<RootStatus> roots)
    {
        if ((track is null ? LastHeardIn(album) : (track, _library.GetProgress(track)?.PositionMs ?? 0)) is not { } last || track is not null && last.PositionMs < 1000)
            return null;
        var path = _library.FullPathOf(last.Track, roots);
        var index = playlist.ToList().FindIndex(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? null : ResumeText(new WorkProgress(index, last.PositionMs, default), playlist);
    }
}
