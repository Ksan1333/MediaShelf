using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Games;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>作品をアプリの中で開く（本・再生の並び・中身の一覧）、続きからとしおり、ゲームの起動と展開。</summary>
public sealed partial class LibraryService
{
    /// <summary>
    /// マンガをページの並びとして開く。ZIP / CBZ はその中の画像、PDF は PDFium で描画したページ、フォルダーは中の画像ファイル（自然順）。
    /// アプリ内で読めない作品（PDF など）は null と理由を返す。開いたものは呼び出し側が Dispose する。
    /// </summary>
    public (IPageSource? Source, string? Error) OpenBook(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        try
        {
            return OpenPages(work, roots);
        }
        catch (ReadingException ex)
        {
            return (null, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"読めません: {ex.Message}");
        }
    }

    /// <summary><see cref="OpenBook"/> と同じ。壊れている・使用中なら投げる。</summary>
    private (IPageSource? Source, string? Error) OpenPages(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(work, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        if (work.Unit == WorkUnit.File)
        {
            var path = Path.Combine(rootPath, work.SourcePath);
            WaitForRewriting(path);
            // 待つ間に、まとめた zip を作品のフォルダーにほどいた
            if (!File.Exists(path) && Latest(work) is { Unit: WorkUnit.Folder } now)
                return OpenPages(now, roots);
            return FileClassifier.Classify(work.SourcePath) switch
            {
                // ZIP・RAR・7z（2026-11-28。ADR 0009）
                FileCategory.Archive => (BookArchive.Open(path), null),
                FileCategory.Pdf => (PdfPageSource.Open(path), null),
                _ => (null, "この形式はまだアプリ内で開けません"),
            };
        }
        // 巻を 1 つずつ入れたフォルダー（ADR 0024）は、まとめた zip と同じ 1 冊として開く
        if (IsVolumeFolder(work))
        {
            var folder = Path.Combine(rootPath, work.SourcePath);
            WaitForRewriting(folder);
            return Directory.Exists(folder) ? (NestedArchivePageSource.OpenFiles(VolumeBundles.VolumeFiles(folder)), null)
                : (null, "フォルダーが見つかりません。再走査してください");
        }
        // ファンサイトの投稿は、画像・ZIP の中・動画を並びのまま 1 つのページの並びにする（2026-11-13。PostPageSource）
        if (IsPost(work) && PostPageFiles(work) is { Count: > 0 } postFiles
            && postFiles.Any(p => FileClassifier.Classify(p) is FileCategory.Archive or FileCategory.Video))
            return (PostPageSource.Open(postFiles.Select(p => Path.Combine(rootPath, p)).ToList()), null);
        var images = AssetPaths(work)
            .Where(p => FileClassifier.Classify(p) == FileCategory.Image)
            .Order(NaturalStringComparer.Instance)
            .ToList();
        return images.Count == 0
            ? (null, "フォルダーの中に画像がありません")
            : (new FilePageSource(images.Select(p => Path.Combine(rootPath, p)).ToList()), null);
    }

    /// <summary>巻を 1 つずつの zip で入れた作品のフォルダーか（ADR 0024）。</summary>
    public static bool IsVolumeFolder(WorkSummary work) => work.Unit == WorkUnit.Folder && work.Reason == WorkDetector.VolumeFolderReason;

    /// <summary>
    /// 動画・音声を再生する順の一覧。ファイルの作品はそのファイル 1 つ。フォルダーの作品は:
    /// 音声の作品 = 中の音声をパスの自然順。動画の作品 = 中の動画を浅い階層から自然順に、続けて音声
    /// （ブラウザで開く形式の作品の「直下の動画 → data の動画 → data の音声」。2026-10-29 ユーザー決定）。
    /// 同じ曲の別形式（mp3/ と wav/、曲.mp3 と 曲.wav）は 1 つにまとめて mp3 を流す（§5.6、2026-10-29 ユーザー決定）。
    /// 音声で同じ曲の別版のフォルダー（SEあり / SEなし）があれば、最初のフォルダーだけを流す（PlaylistOrder.FirstVariant）。
    /// </summary>
    public (IReadOnlyList<PlaylistItem>? Items, string? Error) OpenPlaylist(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(work, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        if (work.Unit == WorkUnit.File)
        {
            var path = Path.Combine(rootPath, work.SourcePath);
            if (!File.Exists(path))
                return (null, "ファイルが見つかりません。再走査してください");
            if (FileClassifier.Classify(path) == FileCategory.Archive && !ArchiveFormats.IsZip(path))
                return (null, $"{ArchiveFormats.Label(path)} の中の音声はアプリでは再生できません（既定のアプリで開いてください）");
            return FileClassifier.Classify(path) == FileCategory.Archive
                ? ZipPlaylist(path, store.GetPreferredVariant(work.Id))
                : ([new PlaylistItem(path, Path.GetFileName(work.SourcePath))], null);
        }
        var assets = AssetPaths(work).ToList();
        var audio = PlaylistOrder.PreferMp3(assets.Where(p => FileClassifier.Classify(p) == FileCategory.Audio))
            .Order(NaturalStringComparer.Instance);
        var paths = work.Kind == MediaKind.Audio
            ? audio
            : assets.Where(p => FileClassifier.Classify(p) == FileCategory.Video)
                .OrderBy(p => p.Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(p => p, NaturalStringComparer.Instance)
                .Concat(audio);
        var container = ContainerOf(work);
        var folder = container.Length == 0 ? "" : container + Path.DirectorySeparatorChar;
        var relative = paths.Select(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? p[folder.Length..] : p).ToList();
        var keep = work.Kind == MediaKind.Audio ? PlaylistOrder.FirstVariant(relative, store.GetPreferredVariant(work.Id)) : Enumerable.Range(0, relative.Count).ToList();
        var absolute = paths.ToList();
        var items = keep
            .Select(i => new PlaylistItem(Path.Combine(rootPath, absolute[i]),
                // 日本語のフォントでは「\」が「¥」に見えるので、区切りは「 / 」で見せる
                relative[i].Replace(Path.DirectorySeparatorChar.ToString(), " / ", StringComparison.Ordinal)))
            .ToList();
        return items.Count == 0
            ? (null, work.Kind == MediaKind.Audio ? "フォルダーの中に音声がありません" : "フォルダーの中に動画がありません")
            : (items, null);
    }

    /// <summary>
    /// 音声の ZIP の曲（中央ディレクトリだけを読む。展開しない）。並べ方と mp3 の優先はフォルダーの作品と同じ。
    /// 全部の曲が 1 つのフォルダー（「作品名/」）に入っていれば、曲名からそのフォルダーを省く。空のファイルは飛ばす。
    /// </summary>
    private static (IReadOnlyList<PlaylistItem>? Items, string? Error) ZipPlaylist(string zipPath, string? preferred)
    {
        List<string> entries;
        try
        {
            using var archive = ZipNames.OpenRead(zipPath);
            entries = archive.Entries
                .Where(e => !ZipNames.IsDirectory(e) && e.Length > 0 && FileClassifier.Classify(e.Name) == FileCategory.Audio)
                .Select(e => e.FullName)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return (null, "ZIP を読めません（壊れているか、ほかのアプリが使っています）");
        }

        // 区切りを \ にそろえて、フォルダーの作品と同じ規則で並べる
        var byPath = entries.DistinctBy(e => e.Replace('/', '\\'), StringComparer.OrdinalIgnoreCase).ToDictionary(e => e.Replace('/', '\\'), e => e, StringComparer.OrdinalIgnoreCase);
        var paths = PlaylistOrder.PreferMp3(byPath.Keys).Order(NaturalStringComparer.Instance).ToList();
        if (paths.Count == 0)
            return (null, "ZIP の中に音声がありません");
        var top = paths[0].IndexOf('\\') is var slash and > 0 ? paths[0][..(slash + 1)] : null;
        var common = top is not null && paths.All(p => p.StartsWith(top, StringComparison.OrdinalIgnoreCase)) ? top.Length : 0;
        var relative = paths.Select(p => p[common..]).ToList();
        return (PlaylistOrder.FirstVariant(relative, preferred).Select(i => new PlaylistItem(ZipMedia.Url(zipPath, byPath[paths[i]]),
            relative[i].Replace("\\", " / ", StringComparison.Ordinal))).ToList(), null);
    }

    /// <summary>
    /// 作品の中身の一覧（DLsite のようなフォルダーの画面用）。フォルダーの作品は走査で記録したファイル、
    /// 書庫（ZIP・RAR・7z）は中の目録（展開しない。全部が 1 つのフォルダーに入っていればそのフォルダーを省く）、ファイルの作品はそのファイル。
    /// </summary>
    public (IReadOnlyList<ContentEntry>? Entries, string? Error) ListContents(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(work, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        var path = Path.Combine(rootPath, work.SourcePath);
        if (work.Unit == WorkUnit.File && FileClassifier.Classify(path) == FileCategory.Archive)
            return ArchiveContents(path);
        if (work.Unit == WorkUnit.File)
            return File.Exists(path)
                ? ([new ContentEntry(Path.GetFileName(path), new FileInfo(path).Length, path)], null)
                : (null, "ファイルが見つかりません。再走査してください");

        var container = ContainerOf(work);
        var folder = container.Length == 0 ? "" : container + Path.DirectorySeparatorChar;
        var entries = AssetPaths(work)
            .Where(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            .Select(p => (Relative: p[folder.Length..], Full: Path.Combine(rootPath, p)))
            .Select(p => new ContentEntry(p.Relative, File.Exists(p.Full) ? new FileInfo(p.Full).Length : 0, p.Full))
            .ToList();
        return entries.Count == 0 ? (null, "フォルダーの中にファイルがありません") : (entries, null);
    }

    /// <summary>1 曲ずつの作品が並ぶフォルダーの中身: 曲と、フォルダーの中（下も）の画像・台本・字幕・PDF。</summary>
    internal (IReadOnlyList<ContentEntry>? Entries, string? Error) ListAlbum(AlbumTracks album, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(album.Lead, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        var folder = Path.Combine(rootPath, album.Album.Folder);
        var entries = new List<ContentEntry>();
        foreach (var track in album.Tracks)
        {
            var file = new FileInfo(Path.Combine(rootPath, track.SourcePath));
            if (file.Exists)
                entries.Add(new(Path.GetRelativePath(folder, file.FullName), file.Length, file.FullName));
        }
        if (entries.Count == 0)
            return (null, "曲のファイルが見つかりません。再走査してください");
        try
        {
            var beside = new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 }).Take(5000)
                .Where(f => FileClassifier.Classify(f.Name) is FileCategory.Image or FileCategory.Pdf || ViewModels.WorkContentsViewModel.IsTextFile(f.Name)).ToList();
            if (beside.Count > MostBeside)
            {
                var names = album.Tracks.Select(t => Path.GetFileNameWithoutExtension(t.SourcePath)).ToList();
                beside = [.. beside.Where(f => names.Exists(n => f.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase)))];
            }
            entries.AddRange(beside.Select(f => new ContentEntry(Path.GetRelativePath(folder, f.FullName), f.Length, f.FullName)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 曲だけ並べる
        }
        return (entries, null);
    }

    /// <summary>
    /// フォルダーの曲の並び。版の選び方はフォルダーで 1 作品のものと同じ。track（流したい曲）がその版になければ、その曲と同じフォルダーの曲にする。
    /// </summary>
    internal static IReadOnlyList<PlaylistItem> AlbumPlaylist(IReadOnlyList<ContentEntry> entries, string? preferred, string? track = null)
    {
        var audio = entries.Where(e => e.Category == FileCategory.Audio).DistinctBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(e => e.RelativePath, e => e.FullPath, StringComparer.OrdinalIgnoreCase);
        var names = PlaylistOrder.PreferMp3(audio.Keys).Order(NaturalStringComparer.Instance).ToList();
        List<string> kept = [.. PlaylistOrder.FirstVariant(names, preferred).Select(i => names[i])];
        if (track is not null && !kept.Exists(n => string.Equals(audio[n], track, StringComparison.OrdinalIgnoreCase))
            && audio.FirstOrDefault(a => string.Equals(a.Value, track, StringComparison.OrdinalIgnoreCase)).Key is { } wanted)
        {
            var place = Path.GetDirectoryName(wanted);
            kept = [.. audio.Keys.Where(n => string.Equals(Path.GetDirectoryName(n), place, StringComparison.OrdinalIgnoreCase)).Order(NaturalStringComparer.Instance)];
        }
        return [.. kept.Select(n => new PlaylistItem(audio[n], n.Replace(Path.DirectorySeparatorChar.ToString(), " / ", StringComparison.Ordinal)))];
    }

    /// <summary>隣のファイルがこれより多ければ、曲と同じ名前のものだけにする（いろいろなものを入れたフォルダー）。</summary>
    private const int MostBeside = 200;

    /// <summary>曲と同じフォルダーにある、画像・台本・字幕・PDF。</summary>
    public static IReadOnlyList<ContentEntry> FilesBeside(string track)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(track);
            var found = new DirectoryInfo(Path.GetDirectoryName(track)!).EnumerateFiles()
                .Where(f => FileClassifier.Classify(f.Name) is FileCategory.Image or FileCategory.Pdf || ViewModels.WorkContentsViewModel.IsTextFile(f.Name))
                .Take(5000).ToList();
            if (found.Count > MostBeside)
                found = [.. found.Where(f => f.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))];
            return [.. found.Select(f => new ContentEntry(f.Name, f.Length, f.FullName))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>書庫（ZIP・RAR・7z）の中の目録（2026-11-28 から RAR・7z も。ADR 0009）。</summary>
    private static (IReadOnlyList<ContentEntry>? Entries, string? Error) ArchiveContents(string archivePath)
    {
        var label = ArchiveFormats.Label(archivePath);
        try
        {
            using var archive = ArchiveReader.Open(archivePath);
            var files = archive.Items
                .Select(e => (Relative: e.FullName.Replace('/', '\\'), e.FullName, e.Length))
                .DistinctBy(e => e.Relative, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
                return (null, $"{label} の中にファイルがありません");
            var top = files[0].Relative.IndexOf('\\') is var slash and > 0 ? files[0].Relative[..(slash + 1)] : null;
            var common = top is not null && files.All(f => f.Relative.StartsWith(top, StringComparison.OrdinalIgnoreCase)) ? top.Length : 0;
            return (files.Select(f => new ContentEntry(f.Relative[common..], f.Length, archivePath, f.FullName)).ToList(), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return (null, $"{label} を読めません（壊れているか、ほかのアプリが使っています）");
        }
    }

    /// <summary>中身の画面のプレビュー用に、ファイル（書庫の中なら展開せずにその項目）を読む。maxBytes より大きければ null。</summary>
    public static byte[]? ReadContent(ContentEntry entry, long maxBytes)
    {
        if (entry.SizeBytes > maxBytes)
            return null;
        try
        {
            if (entry.ZipEntry is null)
                return File.ReadAllBytes(entry.FullPath);
            using var archive = ArchiveReader.Open(entry.FullPath);
            if (archive.Items.FirstOrDefault(i => i.FullName == entry.ZipEntry) is not { } item || item.Length > maxBytes || item.Encrypted)
                return null;
            using var stream = archive.OpenItem(item);
            using var buffer = new MemoryStream((int)item.Length);
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// ブラウザで開く形式の作品の HTML（作品名、なければ index、なければ直下の最初の HTML）のフルパス。
    /// ユーザーが「ブラウザで開く」を選んだときだけ使う（走査・再生では開かない）。
    /// </summary>
    public string? BrowserPageOf(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (work.Unit != WorkUnit.Folder || RootPathOf(work, roots) is not { } rootPath)
            return null;
        var name = Path.GetFileName(work.SourcePath);
        return AssetPaths(work)
            .Where(p => WorkDetector.IsBrowserPage(p) && string.Equals(Path.GetDirectoryName(p), work.SourcePath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => Path.GetFileNameWithoutExtension(p) switch
            {
                var stem when stem.Equals(name, StringComparison.OrdinalIgnoreCase) => 0,
                var stem when stem.Equals("index", StringComparison.OrdinalIgnoreCase) => 1,
                _ => 2,
            })
            .ThenBy(p => p, NaturalStringComparer.Instance)
            .Select(p => Path.Combine(rootPath, p))
            .FirstOrDefault();
    }

    // ---- ゲーム（P2-4。§5.8） ----

    /// <summary>ゲームの作品フォルダーの中の主 EXE の候補（作品フォルダーからの相対パス。インストーラー等は除く）。</summary>
    public IReadOnlyList<string> GameCandidatesOf(WorkSummary work)
    {
        if (work.Unit != WorkUnit.Folder)
            return [];
        var folder = work.SourcePath.Length == 0 ? "" : work.SourcePath + Path.DirectorySeparatorChar;
        return GameCandidates.From(AssetPaths(work)
            .Where(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[folder.Length..]));
    }

    public GameSettings? GetGameSettings(WorkSummary work) => store.GetGameSettings(work.Id);

    public void SaveGameSettings(WorkSummary work, GameSettings settings) => store.SaveGameSettings(work.Id, settings);

    /// <summary>裏の作業の列の置き場。</summary>
    public MediaShelf.Core.Jobs.IJobStore Jobs => store;

    public void AddViewEvent(ViewEvent view) => store.AddViewEvent(view);

    public int CountViewEvents() => store.CountViewEvents();

    public ViewStats GetViewStats(DateOnly from, DateOnly to, IReadOnlySet<string> skip) => store.GetViewStats(from, to, skip);

    public ViewTotals GetViewTotals(DateOnly from, DateOnly to, IReadOnlySet<string> skip) => store.GetViewTotals(from, to, skip);

    public IReadOnlyList<string> GetWorksViewedOn(DateOnly day, IReadOnlySet<string> skip) => store.GetWorksViewedOn(day, skip);

    public DateOnly? GetFirstViewDay() => store.GetFirstViewDay();

    public void ClearViewEvents() => store.ClearViewEvents();

    public void AddPlayTime(WorkSummary work, TimeSpan played) => store.AddPlayTime(work.Id, played);

    public WorkProgress? GetProgress(WorkSummary work) => store.GetProgress(work.Id);

    /// <summary>開いたことのある作品の場所と、最後に開いた日時。</summary>
    public IReadOnlyList<(string Path, DateTime OpenedAt)> GetOpenedWorks() => store.GetOpenedWorks();

    /// <param name="unlessAfter">この後にほか（スマホ）で書かれた記録があれば、そちらを残す。</param>
    public void SaveProgress(WorkSummary work, int? page, long? positionMs, DateTime? at = null, DateTime? unlessAfter = null) =>
        store.SaveProgress(work.Id, page, positionMs, at, unlessAfter);

    // ---- ZIP のゲームの展開（v0.38.0。§5.8・2026-10-30 ユーザー決定: ZIP の隣に展開し、展開後はフォルダーのゲームとして扱う） ----

    /// <summary>書庫のままのゲーム（「未展開」と出すもの。ZIP・RAR・7z）。</summary>
    public static bool IsArchiveGame(WorkSummary work) =>
        work.Kind == MediaKind.Game && work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Archive;

    /// <summary>ZIP のままのゲーム（アプリで展開できるもの）。RAR・7z のゲームはアプリでは展開せず、既定のアプリで開く（2026-11-28。ADR 0009）。</summary>
    public static bool IsZipGame(WorkSummary work) => IsArchiveGame(work) && ArchiveFormats.IsZip(work.SourcePath);

    /// <summary>展開の計画を作って確かめる（ファイルは変えない）。</summary>
    public ExtractPlan PlanExtract(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (!IsZipGame(work))
            return new ExtractPlan(work.SourcePath, "", [], [], null, "ZIP のゲームではありません");
        if (FullPathOf(work, roots) is not { } zip)
            return new ExtractPlan(work.SourcePath, "", [], [], null, "ドライブが接続されていません");
        long? free = null;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(zip)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // 空きを調べられないドライブは、書き込みの失敗で止める
        }
        return ZipExtractor.Plan(zip, free);
    }

    /// <summary>
    /// 展開して、ルートを再走査する。展開したフォルダーがゲームとして見つかれば、お気に入り・タグ・手で付けた年齢区分を引き継ぎ、
    /// 元の ZIP はごみ箱へ移す（v0.39.0）。移せなければ（保管フォルダーなど）ZIP の作品をライブラリから解除する（ファイルは残す）。
    /// </summary>
    public ExtractResult ExtractZipGame(WorkSummary work, ExtractPlan plan, IReadOnlyList<RootStatus> roots,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        if (ZipExtractor.Execute(plan, journal, progress, cancellationToken) is { } error)
            return new ExtractResult(error, null);
        var root = roots.FirstOrDefault(r => r.Root.Id == work.RootId);
        // 展開したフォルダーだけを読む（前は、1 本ごとに登録したフォルダー全部を走査していた）
        if (root?.CurrentPath is null || ScanWorkFolder(root, Path.GetRelativePath(root.CurrentPath, plan.Destination)) is null)
            return new ExtractResult(null, null);
        var key = CatalogStore.PathKey(Path.GetRelativePath(root.CurrentPath, plan.Destination));
        // 2026-11-17: 展開したフォルダーの作品だけを読む（前はライブラリ全体を読んでいた）
        var folder = WorksUnderFolder(work.RootId, Path.GetRelativePath(root.CurrentPath, plan.Destination))
            .FirstOrDefault(w => w.Kind == MediaKind.Game && CatalogStore.PathKey(w.SourcePath) == key);
        if (folder is null)
            return new ExtractResult(null, null);
        if (work.IsFavorite)
            store.SetFavorite([folder.Id], true);
        if (work.Tags.Count > 0)
            store.SetWorkTags(folder.Id, folder.Tags.Union(work.Tags, StringComparer.OrdinalIgnoreCase).ToList());
        if (work.AgeRatingIsManual && !folder.AgeRatingIsManual)
            store.SetAgeRatingManually(folder.Id, work.AgeRating);
        // 元の ZIP はごみ箱へ（2026-10-30 ユーザー決定: 展開した後は削除してよい）。保管フォルダーなどで消せなければ解除だけにする
        var deletePlan = PlanDelete(work, roots);
        var deleteError = deletePlan.IsValid ? Delete(work, deletePlan) : deletePlan.Error;
        if (deleteError is not null)
            store.ExcludeWorks([work.Id]);
        return new ExtractResult(null, ListWorks([folder.Id]).FirstOrDefault() ?? folder, deleteError is null, deleteError);
    }

    /// <summary>既定で流す別版のフォルダー（v0.28.0）。</summary>
    public string? GetPreferredVariant(WorkSummary work) => store.GetPreferredVariant(work.Id);

    public void SetPreferredVariant(WorkSummary work, string? variant) => store.SetPreferredVariant(work.Id, variant);

    /// <summary>片側だけの音を、両方から出す作品か（読めなければ false）。</summary>
    public bool GetBothSides(WorkSummary work)
    {
        try
        {
            return store.GetBothSides(work.Id);
        }
        catch (System.Data.Common.DbException)
        {
            return false;
        }
    }

    public void SetBothSides(WorkSummary work, bool on)
    {
        try
        {
            store.SetBothSides(work.Id, on);
        }
        catch (System.Data.Common.DbException)
        {
            // 覚えられなくても、今の再生には効いている
        }
    }

    public IReadOnlyList<int> GetBookmarks(WorkSummary work) => store.GetBookmarks(work.Id);

    public void SetBookmark(WorkSummary work, int page, bool on) => store.SetBookmark(work.Id, page, on);
}
