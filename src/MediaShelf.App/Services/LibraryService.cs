using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.App.ViewModels;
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

public enum RootState
{
    Online,
    /// <summary>ボリュームが接続されていない。データは消さない。</summary>
    Offline,
    /// <summary>ボリュームはあるがフォルダーが見つからない。</summary>
    Missing,
}

public sealed record RootStatus(RootRecord Root, RootState State, string? CurrentPath);

public sealed record AddRootResult(RootRecord? Root, string? Error);

/// <summary>中の登録を上の登録にまとめ直した記録（v0.62.0）。Prefix は上の登録から見た中の登録の場所。</summary>
public sealed record RootMerge(string ChildRootId, string Prefix);

/// <summary>
/// フォルダーを足したときの登録の結果（v0.62.0）。Root は足したフォルダーを含む登録、RelativePath はその中の場所、
/// IsNew は新しく登録したか（走査が要る）、Merged はまとめ直した中の登録。
/// </summary>
public sealed record RegisterFolderResult(RootRecord? Root, string RelativePath, bool IsNew, IReadOnlyList<RootMerge> Merged, string? Error)
{
    public static RegisterFolderResult Fail(string error) => new(null, "", false, [], error);
}

/// <summary>バックアップ先への反映の結果（済んだ・待っている・失敗した反映の数と、バックアップ先で消した数）。</summary>
public sealed record BackupRunResult(int Done, int Waiting, int Failed, int Deleted, bool Cancelled = false);

/// <summary>バックアップ先を揃える計画（v0.75.0）。Error があれば揃えられない（未接続など）。</summary>
public sealed record BackupSyncPreview(BackupPair Pair, string? SourceFolder, string? BackupFolder, string? Error, BackupSyncPlan? Plan, long? FreeBytes);

/// <summary>バックアップ先を揃えた結果（写したファイルの数・写せなかった数・削除予定にした数）。</summary>
public sealed record BackupSyncResult(int Copied, int Failed, int Scheduled, IReadOnlyList<string> Errors, bool Cancelled = false);

/// <summary>完全バックアップの計画（v1.2.0）。行えないときは Error。</summary>
public sealed record MirrorPreview(MirrorPair Pair, string? SourceFolder, string? TargetFolder, string? Error, BackupSyncPlan? Plan, long? FreeBytes);

/// <summary>完全バックアップの結果。Copied は写したファイルの数、Replaced は置き換えた数、Recycled はごみ箱へ移した数。</summary>
public sealed record MirrorResult(int Copied, int Replaced, int Recycled, int Failed, IReadOnlyList<string> Errors, bool Cancelled = false);

/// <summary>再生する 1 つのファイル。Title は作品の中での名前（フォルダーの作品では「mp3 / 01 はじまり」など）。</summary>
public sealed record PlaylistItem(string Path, string Title)
{
    /// <summary>入っているフォルダー（「SEあり / mp3」。直下なら空）。曲の一覧の見出しに使う。</summary>
    public string Group => Title.LastIndexOf(" / ", StringComparison.Ordinal) is var i and >= 0 ? Title[..i] : "";

    /// <summary>フォルダーを除いた曲名。</summary>
    public string Name => Title.LastIndexOf(" / ", StringComparison.Ordinal) is var i and >= 0 ? Title[(i + 3)..] : Title;
}

/// <summary>
/// 作品の中の 1 つのファイル（作品の中身の画面で使う）。RelativePath は作品の中でのパス（区切りは \）。
/// ZIP の中のものは ZipEntry に中での名前が入り、FullPath は ZIP のパス。
/// </summary>
public sealed record ContentEntry(string RelativePath, long SizeBytes, string FullPath, string? ZipEntry = null)
{
    /// <summary>再生に渡す場所（ZIP の中は展開せずに読む mediashelf-zip://）。</summary>
    public string MediaPath => ZipEntry is null ? FullPath : ZipMedia.Url(FullPath, ZipEntry);

    public FileCategory Category => FileClassifier.Classify(RelativePath);
}

/// <summary>
/// ZIP のゲームの展開の結果。Folder は展開してできたゲームの作品（見つからなければ null。ZIP の作品はそのまま）。
/// ZipRecycled は元の ZIP をごみ箱へ移したか。移せなかったとき（保管フォルダーなど）は KeptReason に理由があり、ZIP は解除だけしている。
/// </summary>
public sealed record ExtractResult(string? Error, WorkSummary? Folder, bool ZipRecycled = false, string? KeptReason = null);

/// <summary>ルート登録・走査・作品一覧・作品のファイル操作をまとめる。UI に依存しない（非GUIテスト可能）。</summary>
public sealed class LibraryService(CatalogStore store, IVolumeCatalog volumes, DirectoryWalker walker,
    IRecycleBin? recycleBin = null, OperationJournal? journal = null)
{
    /// <summary>ルートの登録を外す（v0.59.0。ファイルには触れない。CatalogStore.RemoveRoot）。</summary>
    public void RemoveRoot(string rootId) => store.RemoveRoot(rootId);

    public AddRootResult AddRoot(string folderPath)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return new AddRootResult(null, "フォルダーが見つかりません");
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return new AddRootResult(null, "このドライブは登録できません（ネットワークドライブ等は未対応）");

        // ルートの重複・入れ子は作品の二重登録になるので拒否する
        var key = CatalogStore.PathKey(relative);
        foreach (var existing in store.GetRoots().Where(r => r.VolumeId == volume.VolumeId))
        {
            var existingKey = CatalogStore.PathKey(existing.RelativeRoot);
            if (IsSameOrUnder(key, existingKey) || IsSameOrUnder(existingKey, key))
                return new AddRootResult(null, $"登録済みのルート「{existing.DisplayName}」と重なっています");
        }

        var name = relative.Length == 0 ? volume.MountPath : Path.GetFileName(fullPath);
        return new AddRootResult(store.AddRoot(volume, relative, name), null);
    }

    /// <summary>
    /// フォルダーを足したときの登録（v0.62.0。2026-11-04 ユーザー決定: 「登録したフォルダー」は画面に出さず、メディア・受信箱・R18 で
    /// 足したフォルダーを裏で登録する）。
    /// - 登録したフォルダーの中なら、その登録を返す（新しく登録しない）。
    /// - 中に登録したフォルダーがあれば、足したフォルダーを登録し、中の登録をまとめ直す（作品・タグ・お気に入りは同じ作品のまま）。
    ///   中の登録のバックアップ先も、上の登録の中のフォルダーのバックアップ先として移す（v0.63.0）。
    /// addToBuiltinMedia が false なら基本メディアの対象フォルダーに入れない（メディアの対象として足すとき）。
    /// </summary>
    public RegisterFolderResult RegisterFolder(string folderPath, bool addToBuiltinMedia)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return RegisterFolderResult.Fail("フォルダーが見つかりません");
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return RegisterFolderResult.Fail("このドライブのフォルダーは足せません（ネットワークドライブ等は未対応）");
        var key = CatalogStore.PathKey(relative);
        var sameVolume = store.GetRoots().Where(r => r.VolumeId == volume.VolumeId).ToList();
        if (sameVolume.FirstOrDefault(r => IsSameOrUnder(key, CatalogStore.PathKey(r.RelativeRoot))) is { } containing)
        {
            var inside = Path.GetRelativePath(Path.Combine(volume.MountPath, containing.RelativeRoot), fullPath);
            return new RegisterFolderResult(containing, inside == "." ? "" : inside, false, [], null);
        }
        var children = sameVolume.Where(r => IsSameOrUnder(CatalogStore.PathKey(r.RelativeRoot), key)).ToList();
        var name = relative.Length == 0 ? volume.MountPath : Path.GetFileName(fullPath);
        var root = store.AddRoot(volume, relative, name, addToBuiltinMedia);
        var merged = new List<RootMerge>();
        foreach (var child in children)
        {
            var prefix = Path.GetRelativePath(Path.Combine(volume.MountPath, relative), Path.Combine(volume.MountPath, child.RelativeRoot));
            prefix = prefix == "." ? "" : prefix;
            store.MergeRootInto(child.Id, root.Id, prefix);
            merged.Add(new RootMerge(child.Id, prefix));
        }
        return new RegisterFolderResult(root, "", true, merged, null);
    }

    /// <summary>各ルートの現在の場所を、ボリューム GUID から求める（ドライブ文字の変更に追従する）。</summary>
    public IReadOnlyList<RootStatus> GetRoots()
    {
        var mounted = volumes.GetMountedVolumes().ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
        var result = new List<RootStatus>();
        foreach (var root in store.GetRoots())
        {
            if (!mounted.TryGetValue(root.VolumeId, out var volume))
            {
                result.Add(new RootStatus(root, RootState.Offline, null));
                continue;
            }
            if (!string.Equals(volume.MountPath, root.LastMountPath, StringComparison.OrdinalIgnoreCase))
                store.UpdateVolumeMount(volume);

            var path = Path.Combine(volume.MountPath, root.RelativeRoot);
            result.Add(new RootStatus(root, Directory.Exists(path) ? RootState.Online : RootState.Missing, path));
        }
        return result;
    }

    /// <summary>ルートを走査して DB に反映する。オフライン・見つからないルートは何もしない（作品は消さない）。</summary>
    public ScanSummary? ScanRoot(RootStatus root, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (root.State != RootState.Online || root.CurrentPath is null)
            return null;

        // 2026-11-08 ユーザー指摘「名前を変更したときにすぐ反映されない。再走査しろと言われる」: 読み終えてから DB に書くまでの間に名前を変える・移す・消すと、
        // 古い一覧を書き戻して古い名前の作品が戻っていた。その間にファイルを変えたら読み直す。何度も重なったら、最後は読む間も変更を待ってもらう
        for (var attempt = 0; attempt < ScanRereads; attempt++)
        {
            var seen = Volatile.Read(ref _fileChanges);
            var read = ReadForScan(root, progress, cancellationToken);
            lock (_fileChangeGate)
            {
                if (seen == Volatile.Read(ref _fileChanges))
                    return ApplyScanRead(root, read);
            }
        }
        lock (_fileChangeGate)
            return ApplyScanRead(root, ReadForScan(root, progress, cancellationToken));
    }

    /// <summary>走査で読み直してよい回数（超えたら読む間も名前の変更・移動・削除を待ってもらう）。</summary>
    private const int ScanRereads = 3;

    /// <summary>作品のファイルを変える操作と、走査の DB への書き込みを重ねない。</summary>
    private readonly Lock _fileChangeGate = new();

    /// <summary>作品のファイルを変えた回数（走査の読み始めと比べる）。</summary>
    private long _fileChanges;

    /// <summary>作品のファイルを変える操作を行う。走査の書き込みの間は待つので、DB が使用中で失敗しない。</summary>
    private T ChangingFiles<T>(Func<T> change)
    {
        lock (_fileChangeGate)
        {
            try
            {
                return change();
            }
            finally
            {
                Interlocked.Increment(ref _fileChanges);
            }
        }
    }

    /// <summary>
    /// ファイルを変えたあとの DB の更新。ここで失敗するとファイルと DB が食い違うので、DB が使用中（AI のタグの保存など）なら空くまで待ってやりなおす。
    /// SQLite は 1 回で 30 秒ほど待つ。
    /// </summary>
    private static void RetryWhileBusy(Action update)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                update();
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 3)
            {
            }
        }
    }

    private sealed record ScanRead(DateTime Started, ScanTree Tree, IReadOnlyList<WorkCandidate> Candidates, List<string> Unreadable);

    /// <summary>走査の前半: フォルダーを読んで作品を見つける（DB は変えない）。</summary>
    private ScanRead ReadForScan(RootStatus root, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var tree = walker.Walk(root.CurrentPath!, progress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // 音楽フォルダー（受け継ぐ）の中の音声は、1 曲ずつの作品にする
        var policies = GetFolderPolicies();
        var candidates = WorkDetector.Detect(tree.Root, CreateNameParser(), path => policies.Resolve(root.Root.Id, path).IsMusic,
            FormatTemplates(root.Root.Id, policies),
            path => policies.Resolve(root.Root.Id, path) is { Grouping: { } grouping, GroupingFrom: { } from } ? new GroupingAt(grouping, from) : null,
            ScanFormats.From(store.GetMediaDefinitions()));
        var unreadable = tree.Issues
            .Where(i => i.Code == ScanIssueCodes.DirectoryUnreadable)
            .Select(i => i.RelativePath)
            .ToList();
        return new ScanRead(started, tree, candidates, unreadable);
    }

    /// <summary>走査の後半: 読んだ結果を DB に書く。</summary>
    private ScanSummary ApplyScanRead(RootStatus root, ScanRead read)
    {
        // バックアップ先のあるルートは、走査の前に知っていたファイルを覚えておく（新しく入ったものだけを写すため）
        var known = store.GetBackupPairs().Any(p => p.RootId == root.Root.Id) ? store.GetAssetPathKeys(root.Root.Id) : null;
        var summary = store.ApplyScan(root.Root.Id, read.Candidates, read.Tree.Issues, read.Started, read.Unreadable, PresentPaths(read.Tree.Root));
        if (AutoTagging)
            ApplyAutoTags(root.Root.Id);
        if (known is { Count: > 0 })
            summary = summary with { BackupQueued = EnqueueNewFilesForBackup(root.Root.Id, read.Candidates.Where(c => !IsNewlyShown(c)).ToList(), known) };
        return summary;
    }

    /// <summary>走査で見つけたファイル・フォルダーのパス（作品にならなくなったが、まだあるものを見分ける。v0.56.0）。</summary>
    private static List<string> PresentPaths(ScannedDirectory root)
    {
        var paths = new List<string>();
        var stack = new Stack<ScannedDirectory>([root]);
        while (stack.TryPop(out var dir))
        {
            if (dir.RelativePath.Length > 0)
                paths.Add(dir.RelativePath);
            paths.AddRange(dir.Files.Select(f => f.RelativePath));
            foreach (var sub in dir.Directories)
                stack.Push(sub);
        }
        return paths;
    }

    /// <summary>
    /// 走査で新しく見つけたファイル（アプリを通さずに保管先へ入れたもの）を、バックアップへ写す予定に積む
    /// （v0.50.0。2026-10-30 ユーザー決定: 新しいファイルは走査のたびに自動でバックアップへ写す。つながっていなければ待つ）。
    /// はじめての走査（known が空）では積まない（ライブラリ全体を写さない）。写すのは反映と同じくコピー → 照合で、上書きしない。
    /// </summary>
    private int EnqueueNewFilesForBackup(string rootId, IReadOnlyList<WorkCandidate> candidates, HashSet<string> known)
    {
        var fresh = candidates
            .SelectMany(c => c.Assets)
            .Select(a => a.RelativePath)
            .Where(p => !known.Contains(CatalogStore.PathKey(p)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var pairs = store.GetBackupPairs();
        fresh = fresh.Where(p => PairFor(pairs, rootId, p) is not null).ToList(); // v0.63.0: バックアップ先のあるフォルダーの中だけ
        if (fresh.Count > 0)
            store.EnqueueBackupTasks("copy", fresh.Select(p => (rootId, p, rootId, p)).ToList());
        return fresh.Count;
    }

    /// <summary>
    /// メディアの拡張子に新しく入れた形式（v0.56.0。拡張子の前に点なし。html は HTML5 ゲーム）。この形式で新しく作品になったファイルは、
    /// 前からライブラリにあったものなので、バックアップへ写す予定に積まない（入れた直後の走査だけ。アプリが入れて、走査のあとで空にする）。
    /// </summary>
    public IReadOnlySet<string> NewlyShownExtensions { get; set; } = new HashSet<string>();

    private bool IsNewlyShown(WorkCandidate candidate) =>
        NewlyShownExtensions.Count > 0
        && (candidate.Reason == WorkDetector.HtmlGameReason ? NewlyShownExtensions.Contains("html")
            : candidate.Unit == WorkUnit.File && MediaExtensions.OfPath(candidate.SourcePath) is { } extension && NewlyShownExtensions.Contains(extension));

    /// <summary>走査のときに自動のタグを付ける（v0.40.0。設定で切れる。アプリは設定の値を入れる）。</summary>
    public bool AutoTagging { get; set; }

    /// <summary>ルートの作品に自動のタグを付ける（一度付けた名前は付け直さない）。付けた数を返す。</summary>
    public int ApplyAutoTags(string? rootId = null) =>
        store.ApplyAutoTags(ListWorks()
            .Where(w => rootId is null || w.RootId == rootId)
            .ToDictionary(w => w.Id, w => AutoTags.For(w)));

    /// <summary>
    /// AI が読み取ったタグを付ける（v0.51.0。v0.68.0 から「AI:」なし・信頼率つき）。作品ごとに覚え、手で外したものは付け直さない。付けた数を返す。
    /// </summary>
    public int ApplyAiTags(IReadOnlyDictionary<string, IReadOnlyList<(string Name, double Score)>> tagsByWork) => store.ApplyAiTags(tagsByWork);

    /// <summary>作品の AI のタグの信頼率（タグのキー → 0〜1。前の版で付けた分は null）。v0.68.0</summary>
    public IReadOnlyDictionary<string, double?> GetAiTagScores(string workId) => store.GetAiTagScores(workId);

    // ---- メディアの定義（v0.54.0） ----

    public IReadOnlyList<MediaDefinition> GetMediaDefinitions() => store.GetMediaDefinitions();

    public void UpdateMediaDefinition(string id, string name, string icon, bool hidden) => store.UpdateMediaDefinition(id, name, icon, hidden);

    public void SetMediaOrder(IReadOnlyList<string> ids) => store.SetMediaOrder(ids);

    public MediaDefinition AddMediaDefinition(string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false) =>
        store.AddMediaDefinition(name, icon, openAs, extensions, folders, grouping, readAiPrompt);

    public void SaveMediaDefinition(string id, string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false) =>
        store.SaveMediaDefinition(id, name, icon, openAs, extensions, folders, grouping, readAiPrompt);

    public bool DeleteMediaDefinition(string id) => store.DeleteMediaDefinition(id);

    /// <summary>AI が足したタグをまとめて外す（ids が null ならすべての作品）。覚えも消すので、もう一度付ければ付く。</summary>
    public int RemoveAiTags(IReadOnlyCollection<string>? ids = null) => store.RemoveAiTags(ids);

    /// <summary>AI のタグを付けた作品（付けた覚えのある作品。手で外しても残る。「AI のタグを外す」で消える）。v0.54.0</summary>
    public IReadOnlySet<string> GetAiTaggedWorkIds() => store.GetAiTaggedWorkIds();

    /// <summary>作品の一覧。フォルダー設定（扱い・既定の年齢区分）を受け継いだ結果を付ける。</summary>
    /// <summary>作品の一覧。ids を渡すとその作品だけを読む。</summary>
    public IReadOnlyList<WorkSummary> ListWorks(IReadOnlyCollection<string>? ids = null)
    {
        var policies = GetFolderPolicies();
        return store.ListWorks(ids).Select(w => w with { Policy = policies.Resolve(w.RootId, w.SourcePath) }).ToList();
    }

    // ---- アプリ内で開く（P2） ----

    /// <summary>作品の本体のフルパス（ドライブが接続されていなければ null）。</summary>
    public string? FullPathOf(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        RootPathOf(work, roots) is { } rootPath ? Path.Combine(rootPath, work.SourcePath) : null;

    /// <summary>
    /// マンガをページの並びとして開く。ZIP / CBZ はその中の画像、PDF は PDFium で描画したページ、フォルダーは中の画像ファイル（自然順）。
    /// アプリ内で読めない作品（PDF など）は null と理由を返す。開いたものは呼び出し側が Dispose する。
    /// </summary>
    public (IPageSource? Source, string? Error) OpenBook(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(work, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        try
        {
            if (work.Unit == WorkUnit.File)
            {
                var path = Path.Combine(rootPath, work.SourcePath);
                return FileClassifier.Classify(work.SourcePath) switch
                {
                    FileCategory.Archive => (ZipPageSource.Open(path), null),
                    FileCategory.Pdf => (PdfPageSource.Open(path), null),
                    _ => (null, "この形式はまだアプリ内で開けません"),
                };
            }
            var images = AssetPaths(work)
                .Where(p => FileClassifier.Classify(p) == FileCategory.Image)
                .Order(NaturalStringComparer.Instance)
                .ToList();
            return images.Count == 0
                ? (null, "フォルダーの中に画像がありません")
                : (new FilePageSource(images.Select(p => Path.Combine(rootPath, p)).ToList()), null);
        }
        catch (ReadingException ex)
        {
            return (null, ex.Message);
        }
    }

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
            return FileClassifier.Classify(path) == FileCategory.Archive
                ? ZipPlaylist(path, store.GetPreferredVariant(work.Id))
                : ([new PlaylistItem(path, Path.GetFileNameWithoutExtension(work.SourcePath))], null);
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
                Path.ChangeExtension(relative[i], null).Replace(Path.DirectorySeparatorChar.ToString(), " / ", StringComparison.Ordinal)))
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
            Path.ChangeExtension(relative[i], null).Replace("\\", " / ", StringComparison.Ordinal))).ToList(), null);
    }

    /// <summary>
    /// 作品の中身の一覧（DLsite のようなフォルダーの画面用）。フォルダーの作品は走査で記録したファイル、
    /// ZIP は中の目録（展開しない。全部が 1 つのフォルダーに入っていればそのフォルダーを省く）、ファイルの作品はそのファイル。
    /// </summary>
    public (IReadOnlyList<ContentEntry>? Entries, string? Error) ListContents(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (RootPathOf(work, roots) is not { } rootPath)
            return (null, "ドライブが接続されていません");
        var path = Path.Combine(rootPath, work.SourcePath);
        if (work.Unit == WorkUnit.File && FileClassifier.Classify(path) == FileCategory.Archive)
            return ZipContents(path);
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

    private static (IReadOnlyList<ContentEntry>? Entries, string? Error) ZipContents(string zipPath)
    {
        try
        {
            using var archive = ZipNames.OpenRead(zipPath);
            var files = archive.Entries
                .Where(e => !ZipNames.IsDirectory(e))
                .Select(e => (Relative: e.FullName.Replace('/', '\\'), e.FullName, e.Length))
                .DistinctBy(e => e.Relative, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
                return (null, "ZIP の中にファイルがありません");
            var top = files[0].Relative.IndexOf('\\') is var slash and > 0 ? files[0].Relative[..(slash + 1)] : null;
            var common = top is not null && files.All(f => f.Relative.StartsWith(top, StringComparison.OrdinalIgnoreCase)) ? top.Length : 0;
            return (files.Select(f => new ContentEntry(f.Relative[common..], f.Length, zipPath, f.FullName)).ToList(), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return (null, "ZIP を読めません（壊れているか、ほかのアプリが使っています）");
        }
    }

    /// <summary>中身の画面のプレビュー用に、ファイル（ZIP の中なら展開せずにその項目）を読む。maxBytes より大きければ null。</summary>
    public static byte[]? ReadContent(ContentEntry entry, long maxBytes)
    {
        if (entry.SizeBytes > maxBytes)
            return null;
        try
        {
            if (entry.ZipEntry is null)
                return File.ReadAllBytes(entry.FullPath);
            using var archive = ZipNames.OpenRead(entry.FullPath);
            if (archive.GetEntry(entry.ZipEntry) is not { } zipEntry || zipEntry.Length > maxBytes)
                return null;
            using var stream = zipEntry.Open();
            using var buffer = new MemoryStream((int)zipEntry.Length);
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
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

    public void AddPlayTime(WorkSummary work, TimeSpan played) => store.AddPlayTime(work.Id, played);

    public WorkProgress? GetProgress(WorkSummary work) => store.GetProgress(work.Id);

    /// <summary>最後に使った作品（v0.57.0。ホームの「続きから」「最近使った」）。</summary>
    public IReadOnlyList<WorkActivity> ListActivity(int limit = 200) => store.ListActivity(limit);

    public void SaveProgress(WorkSummary work, int? page, long? positionMs) => store.SaveProgress(work.Id, page, positionMs);

    // ---- ZIP のゲームの展開（v0.38.0。§5.8・2026-10-30 ユーザー決定: ZIP の隣に展開し、展開後はフォルダーのゲームとして扱う） ----

    /// <summary>ZIP のままのゲーム（「未展開」と出すもの）。</summary>
    public static bool IsZipGame(WorkSummary work) =>
        work.Kind == MediaKind.Game && work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Archive;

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
        if (root?.CurrentPath is null || ScanRoot(root) is null)
            return new ExtractResult(null, null);
        var key = CatalogStore.PathKey(Path.GetRelativePath(root.CurrentPath, plan.Destination));
        var folder = ListWorks().FirstOrDefault(w => w.RootId == work.RootId && w.Kind == MediaKind.Game
            && CatalogStore.PathKey(w.SourcePath) == key);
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

    // ---- お気に入り・タグ（§5.3） ----

    public void SetFavorite(IReadOnlyCollection<WorkSummary> works, bool favorite) =>
        store.SetFavorite(works.Select(w => w.Id).ToList(), favorite);

    /// <summary>受信箱の「残す」: 確認した日時を記録する（null で受信箱に戻す）。ファイルは変えない。</summary>
    public void SetReviewed(IReadOnlyCollection<WorkSummary> works, DateTime? reviewedAt) =>
        store.SetReviewed(works.Select(w => w.Id).ToList(), reviewedAt);

    /// <summary>作品のタグを置き換える。使えない名前があれば、何も変えずに理由を返す。</summary>
    public string? SetWorkTags(WorkSummary work, IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            if (TagNames.Validate(name) is { } error)
                return $"「{name}」: {error}";
        }
        store.SetWorkTags(work.Id, names);
        return null;
    }

    /// <summary>
    /// 複数の作品のタグをまとめて変える（§5.3 一括編集）。各作品のタグ = all ＋（その作品のタグのうち keepPartial にあるもの）。
    /// 使えない名前があれば、何も変えずに理由を返す。
    /// </summary>
    public string? SetTagsForWorks(IReadOnlyCollection<WorkSummary> works, IReadOnlyList<string> all, IReadOnlyList<string> keepPartial)
    {
        foreach (var name in all)
        {
            if (TagNames.Validate(name) is { } error)
                return $"「{name}」: {error}";
        }
        var keep = keepPartial.Select(TagNames.Key).ToHashSet(StringComparer.Ordinal);
        store.SetWorkTags(works.ToDictionary(
            w => w.Id,
            w => (IReadOnlyList<string>)all.Concat(w.Tags.Where(t => keep.Contains(TagNames.Key(t)))).ToList()));
        return null;
    }

    public IReadOnlyList<(string Name, int Count)> GetTags() => store.GetTags();

    public IReadOnlyList<TagInfo> GetTagInfos() => store.GetTagInfos();

    /// <summary>タグの名前を変える。ほかのタグ（とその別名）と同じ名前になるときは、統合を使うよう理由を返す。</summary>
    public string? RenameTag(TagInfo tag, string newName)
    {
        if (TagNames.Validate(newName) is { } error)
            return error;
        var key = TagNames.Key(newName);
        if (store.GetTagInfos().FirstOrDefault(t => t.Id != tag.Id
                && (TagNames.Key(t.Name) == key || t.Aliases.Any(a => TagNames.Key(a) == key))) is { } other)
            return $"「{other.Name}」と同じ名前になります。まとめるときは「統合」を使ってください";
        store.RenameTag(tag.Id, newName);
        return null;
    }

    /// <summary>タグ source を、名前 targetName の既存のタグに統合する。統合先がなければ理由を返す。</summary>
    public string? MergeTag(TagInfo source, string targetName)
    {
        var key = TagNames.Key(targetName);
        var target = store.GetTagInfos().FirstOrDefault(t => TagNames.Key(t.Name) == key);
        if (target is null)
            return "統合先には、今あるタグの名前を入力してください";
        if (target.Id == source.Id)
            return "同じタグには統合できません";
        store.MergeTag(source.Id, target.Id);
        return null;
    }

    public void DeleteTag(TagInfo tag) => store.DeleteTag(tag.Id);

    public void RemoveTagAliases(TagInfo tag) => store.RemoveTagAliases(tag.Id);

    // ---- フォルダー設定・年齢区分（§5.1 / §5.9） ----

    public FolderPolicyResolver GetFolderPolicies() => new(store.GetFolderSettings());

    /// <summary>形式・音楽フォルダーを付けたあと、まだ走査し終えていないルートの ID（v0.52.0）。</summary>
    public IReadOnlyList<string> GetRootsNeedingRescan() => store.GetRootsScannedBeforeFormatChange();

    /// <summary>フォルダーに設定を付ける（null の項目は親から受け継ぐ）。</summary>
    public void SetFolderSetting(FolderSetting setting) => store.SetFolderSetting(setting);

    /// <summary>作品に年齢区分を直接付ける。null ならフォルダーの既定に戻す。</summary>
    public void SetWorkAgeRating(WorkSummary work, AgeRating? rating) => store.SetAgeRatingManually(work.Id, rating);

    /// <summary>複数の作品の年齢区分をまとめて変える（null はフォルダーの既定に戻す）。</summary>
    public void SetWorkAgeRatings(IReadOnlyCollection<WorkSummary> works, AgeRating? rating) =>
        store.SetAgeRatingManually(works.Select(w => w.Id).ToList(), rating);

    /// <summary>保管フォルダーの作品なら、変更できない理由。DB の今の設定で判定する（一覧を読んだ後に変わっても見逃さない）。</summary>
    public string? KeptReason(WorkSummary work)
    {
        var policy = GetFolderPolicies().Resolve(work.RootId, work.SourcePath);
        if (policy.Handling != FolderHandling.Keep)
            return null;
        var from = string.IsNullOrEmpty(policy.HandlingFrom) ? "ルート" : $"「{policy.HandlingFrom}」";
        return $"保管フォルダーの作品は変更しません（{from}が保管に設定されています）";
    }

    /// <summary>DB のパターン設定（無効にした組み込み・ユーザー定義）からパーサーを作る。</summary>
    private NameParser CreateNameParser()
    {
        var (disabled, user) = store.GetNamingPatterns();
        return new NameParser(disabled, user.Select(p => new UserPattern(p.Id, p.Name, p.Regex, p.Enabled)));
    }

    public void SetPatternEnabled(string patternId, bool enabled) => store.SetBuiltinPatternEnabled(patternId, enabled);

    /// <summary>無効にした組み込みパターンの ID。</summary>
    public IReadOnlySet<string> GetDisabledPatterns() => store.GetNamingPatterns().DisabledBuiltins.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>ユーザー定義パターンを登録する。正規表現が不正ならエラー文を返す。</summary>
    public string? AddUserPattern(string name, string regex)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "名前を入力してください";
        if (!NameParser.TryCompile(regex, out _, out var error))
            return "正規表現が不正です: " + error;
        store.AddUserPattern(name.Trim(), regex);
        return null;
    }

    /// <summary>作品を開くときのフルパス。ルートがオンラインでなければ null。</summary>
    public static string? ResolveWorkPath(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        var root = roots.FirstOrDefault(r => r.Root.Id == work.RootId);
        // ファイルの束（v0.44.0）は束の名前のファイルが無いので、束のあるフォルダー
        return root is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, ContainerOf(work)) : null;
    }

    // ---- 入れる先へ移す（§5.10 / §5.11。v0.79.0 の受信箱の「入れる先」。v0.81.0 で移動先プリセット・移動の計画を消した） ----

    /// <summary>移せない理由（保管フォルダーの作品・ゲーム）。移せるなら null。</summary>
    public string? MoveBlockReason(WorkSummary work) =>
        KeptReason(work) ?? (work.Kind == MediaKind.Game ? "ゲームはアプリで移しません（§5.8）" : null);

    /// <summary>
    /// 入れる先へ移すときの移し方を作って検査する（§5.11 ①②。ファイルは変えない）。newFolder は「新しいフォルダーを作って入れる」の名前
    /// （入れる先の中に作る。名前に使えない文字は止める）。
    /// </summary>
    public MovePreview PreviewMoveTo(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots, string? newFolder = null)
    {
        if (MoveBlockReason(work) is { } blocked)
            return MovePreview.Invalid(blocked);
        var root = roots.FirstOrDefault(r => r.Root.Id == rootId);
        var folder = root is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, relativePath) : null;
        return MovePlanner.Plan(RootPathOf(work, roots), work.SourcePath, work.Unit, AssetPaths(work), folder, newFolder,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>移す処理の部品（テストで空き容量・同じドライブかを差し替える）。</summary>
    public IMoveEnvironment MoveEnvironment { get; init; } = FileSystemMoveEnvironment.Instance;

    /// <summary>テスト用: 別ドライブへのコピーで 1 ファイルを書き終えるたびに呼ぶ。</summary>
    public Action<string>? AfterFileCopied { get; init; }

    /// <summary>
    /// 作品を入れる先のフォルダー（ルートと相対パス。newFolder があればその中に作るフォルダー）へすぐ移す（§5.11 ③〜⑥）。
    /// 直前に検査し（保管・ゲーム・衝突・ドライブ）、ジャーナルに残して移し、成功したら DB を移動先のルート・パスに付け替える
    /// （作品 ID・タグ・手動の値は保つ）。上書きはしない。busy は再生中・表示中の作品（延期する）。結果の Error が null なら成功。
    /// </summary>
    public MoveResult MoveWorkTo(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots,
        bool busy = false, IProgress<long>? progress = null, CancellationToken cancellationToken = default, string? newFolder = null) =>
        ChangingFiles(() => MoveWorkToCore(work, rootId, relativePath, roots, busy, progress, newFolder, cancellationToken));

    private MoveResult MoveWorkToCore(WorkSummary work, string rootId, string relativePath, IReadOnlyList<RootStatus> roots,
        bool busy, IProgress<long>? progress, string? newFolder, CancellationToken cancellationToken)
    {
        if (journal is null)
            return new MoveResult("ファイル操作の記録先が設定されていません");
        if (busy)
            return new MoveResult("再生中・表示中のため延期しました（閉じてからもう一度実行してください）");
        var preview = PreviewMoveTo(work, rootId, relativePath, roots, newFolder);
        if (!preview.IsValid)
            return new MoveResult(preview.Error);
        var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
        var result = executor.Execute(preview.Moves, progress, cancellationToken);
        if (!result.Succeeded)
            return result;

        var sourceRoot = RootPathOf(work, roots)!;
        var targetRoot = roots.First(r => r.Root.Id == rootId).CurrentPath!;
        var moves = preview.Moves.Select(m => (Path.GetRelativePath(sourceRoot, m.From), Path.GetRelativePath(targetRoot, m.To))).ToList();
        // ファイルの束は束の名前のファイルが無いので、移した先のフォルダーと束の名前から作る
        var newSource = work.Unit == WorkUnit.Group
            ? Path.Combine(Path.GetDirectoryName(moves[0].Item2) ?? "", Path.GetFileName(work.SourcePath))
            : moves[0].Item2;
        var parsed = CreateNameParser().Parse(newSource, work.Unit);
        var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
        try
        {
            RetryWhileBusy(() => store.RelocateWork(work.Id, WithGroupPath(work, moves, newSource), title, parsed.Facts, rootId));
            RetryWhileBusy(() => EnqueueBackup(work.RootId, rootId, moves));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return new MoveResult(null, $"移動しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}");
        }
        return result;
    }

    /// <summary>中断した操作（ジャーナルが途中で終わっているもの）。</summary>
    public IReadOnlyList<InterruptedOperation> FindInterrupted() => journal is null ? [] : JournalRecovery.Find(journal);

    /// <summary>中断した操作の途中のコピーを消して片付ける。</summary>
    public string? CleanUpInterrupted(InterruptedOperation operation) =>
        journal is null ? "ファイル操作の記録先が設定されていません" : JournalRecovery.CleanUp(operation, journal);

    /// <summary>中断した操作を確かめたことにする（ファイルには触れない）。</summary>
    public void ResolveInterrupted(InterruptedOperation operation)
    {
        if (journal is not null)
            JournalRecovery.Resolve(operation, journal);
    }

    // ---- バックアップ（D:）連動（§5.12。P4-2） ----

    /// <summary>今の時刻（テストで期限を進める）。</summary>
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <summary>保管先で削除したものを、バックアップ先で何日後に消すか（既定 7 日。設定で変える）。</summary>
    public int BackupDeleteAfterDays { get; set; } = 7;

    /// <summary>期限が来たバックアップ先のコピーを、ごみ箱を通さずに完全に削除するか（設定で許可したときだけ）。</summary>
    public bool BackupPermanentDelete { get; set; }

    public IReadOnlyList<BackupPair> GetBackupPairs() => store.GetBackupPairs();

    /// <summary>
    /// ルートのバックアップ先を登録する。フォルダーはあらかじめ作っておく（アプリは作らない）。
    /// ライブラリのルートや、ほかのルートのバックアップ先と重なるフォルダーは拒否する（二重に操作しないため）。
    /// </summary>
    public string? SetBackupPair(RootRecord root, string folderPath) => SetBackupPair(root, "", folderPath);

    /// <summary>バックアップ先を登録する（v0.63.0: 登録の中のバックアップ元のフォルダー sourcePath ごと。"" は登録の全体）。</summary>
    public string? SetBackupPair(RootRecord root, string sourcePath, string folderPath)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return "フォルダーが見つかりません";
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return "このドライブはバックアップ先にできません（ネットワークドライブ等は未対応）";
        var key = CatalogStore.PathKey(relative);
        foreach (var existing in store.GetRoots().Where(r => r.VolumeId == volume.VolumeId))
        {
            var existingKey = CatalogStore.PathKey(existing.RelativeRoot);
            if (IsSameOrUnder(key, existingKey) || IsSameOrUnder(existingKey, key))
                return $"ライブラリのルート「{existing.DisplayName}」と重なっています（バックアップ先はライブラリの外にしてください）";
        }
        var roots = store.GetRoots().ToDictionary(r => r.Id);
        var sourceKey = CatalogStore.PathKey(sourcePath);
        foreach (var pair in store.GetBackupPairs().Where(p => !(p.RootId == root.Id && CatalogStore.PathKey(p.SourcePath) == sourceKey) && p.VolumeId == volume.VolumeId))
        {
            var pairKey = CatalogStore.PathKey(pair.RelativePath);
            if (IsSameOrUnder(key, pairKey) || IsSameOrUnder(pairKey, key))
                return $"「{(roots.TryGetValue(pair.RootId, out var other) ? other.DisplayName : pair.RootId)}{(pair.SourcePath.Length > 0 ? "\\" + pair.SourcePath : "")}」のバックアップ先と重なっています";
        }
        store.SetBackupPair(root.Id, volume, relative, sourcePath);
        return null;
    }

    /// <summary>バックアップ先の登録を外す。バックアップ先のファイルには触れない（待っている反映・削除予定は取り消す）。</summary>
    public void RemoveBackupPair(string rootId, string sourcePath = "") => store.RemoveBackupPair(rootId, sourcePath);

    /// <summary>バックアップ先の今の場所。未接続・見つからないときは null と理由。</summary>
    public (string? Path, string? Reason) BackupFolderOf(BackupPair pair)
    {
        var volume = volumes.GetMountedVolumes().FirstOrDefault(v => string.Equals(v.VolumeId, pair.VolumeId, StringComparison.OrdinalIgnoreCase));
        if (volume is null)
            return (null, "バックアップ先のドライブが接続されていません");
        var path = Path.Combine(volume.MountPath, pair.RelativePath);
        return Directory.Exists(path) ? (path, null) : (null, "バックアップ先のフォルダーが見つかりません");
    }

    public IReadOnlyList<BackupTask> GetBackupTasks() => store.GetBackupTasks();

    public IReadOnlyList<PendingBackupDeletion> GetPendingBackupDeletions() => store.GetPendingBackupDeletions();

    /// <summary>反映を一覧から外す（バックアップ先は変えない。失敗したものを手で直したときに使う）。</summary>
    public void DiscardBackupTask(BackupTask task) => store.SetBackupTaskState(task.Id, "done", null);

    /// <summary>バックアップ削除予定を取り消す（バックアップ先のコピーは残る）。</summary>
    public void CancelBackupDeletion(PendingBackupDeletion deletion) =>
        store.SetBackupDeletionState(deletion.Id, "cancelled", "取り消しました", UtcNow());

    /// <summary>保管先で移した・名前を変えたものを、バックアップ先へ反映する予定として積む（どちらのルートにもバックアップ先がなければ何もしない）。</summary>
    private void EnqueueBackup(string fromRootId, string toRootId, IReadOnlyList<(string From, string To)> moves)
    {
        var pairs = store.GetBackupPairs();
        if (!pairs.Any(p => p.RootId == fromRootId || p.RootId == toRootId))
            return;
        store.EnqueueBackupTasks("move", moves.Select(m => (fromRootId, m.From, toRootId, m.To)).ToList());
    }

    /// <summary>保管先で削除したものを、バックアップ削除予定に登録する（バックアップ先がなければ何もしない）。</summary>
    private void ScheduleBackupDeletion(string rootId, IReadOnlyList<string> paths)
    {
        var pairs = store.GetBackupPairs();
        var covered = paths.Where(p => PairFor(pairs, rootId, p) is not null).ToList(); // v0.63.0: バックアップ先のあるフォルダーの中だけ
        if (covered.Count == 0)
            return;
        var now = UtcNow();
        store.AddPendingBackupDeletions(rootId, covered, now, now.AddDays(BackupDeleteAfterDays));
    }

    /// <summary>
    /// 登録の中のパスに当たるバックアップ先（v0.63.0）。バックアップ元のフォルダーのうち、パスを含むいちばん深いもの。なければ null。
    /// </summary>
    public static BackupPair? PairFor(IEnumerable<BackupPair> pairs, string rootId, string path)
    {
        var key = CatalogStore.PathKey(path);
        return pairs.Where(p => p.RootId == rootId && IsSameOrUnder(key, CatalogStore.PathKey(p.SourcePath)))
            .MaxBy(p => p.SourcePath.Length);
    }

    /// <summary>バックアップ先の中でのパス（バックアップ元のフォルダーからの相対パス）。</summary>
    public static string PathInPair(BackupPair pair, string path)
    {
        var source = pair.SourcePath.Replace('/', '\\').Trim('\\');
        path = path.Replace('/', '\\').Trim('\\');
        return source.Length == 0 ? path : path.Length <= source.Length ? "" : path[(source.Length + 1)..];
    }

    /// <summary>
    /// 待っている反映と、期限が来た削除予定を行う（起動時・再走査のあと・整理の実行のあと・整理の画面の「今すぐ反映」）。
    /// バックアップ先が未接続なら待ったままにする。同じルートの反映は積んだ順に行い、前のものが待っていれば後のものも待つ。
    /// バックアップ先で上書きはしない。retryFailed なら失敗したものももう一度試す。
    /// </summary>
    public BackupRunResult ProcessBackups(IReadOnlyList<RootStatus> roots, bool retryFailed = false, CancellationToken cancellationToken = default,
        IProgress<BackupCopyProgress>? progress = null)
    {
        if (journal is null)
            return new BackupRunResult(0, 0, 0, 0);
        var pairs = store.GetBackupPairs();
        var folders = new Dictionary<BackupPair, (string? Path, string? Reason)>();
        (string? Path, string? Reason) Folder(BackupPair pair)
        {
            if (!folders.TryGetValue(pair, out var folder))
                folders[pair] = folder = BackupFolderOf(pair);
            return folder;
        }

        int done = 0, waiting = 0, failed = 0, deleted = 0;
        var blocked = new HashSet<string>();
        var tasks = store.GetBackupTasks().Where(t => t.State != "failed" || retryFailed).ToList();
        var now = UtcNow();
        var deletions = store.GetPendingBackupDeletions().Where(d => d.DueAtUtc <= now && (d.State != "failed" || retryFailed)).ToList();
        // v1.3.0: 進み具合は件数（反映 1 件・削除 1 件を 1 と数える。大きさは数えない）
        var meter = new CopyMeter(tasks.Count + deletions.Count > 0 ? progress : null, tasks.Count + deletions.Count, 0);
        foreach (var task in tasks)
        {
            if (cancellationToken.IsCancellationRequested)
                return new BackupRunResult(done, waiting, failed, deleted, Cancelled: true);
            meter.Start(task.ToPath);
            var (state, error) = blocked.Contains(task.FromRootId) || blocked.Contains(task.ToRootId)
                ? ("pending", "前の反映を待っています")
                : RunBackupTask(task, pairs, Folder, roots, cancellationToken);
            if (cancellationToken.IsCancellationRequested && state == "failed")
                (state, error) = ("pending", "中止しました（次の反映でもう一度行います）"); // 失敗にすると、自動の反映で試し直さない
            store.SetBackupTaskState(task.Id, state, error);
            meter.Finish(1, 0);
            switch (state)
            {
                case "done":
                    done++;
                    if (PairFor(pairs, task.ToRootId, task.ToPath) is { } worked)
                        store.RecordBackupWork(worked.RootId, worked.SourcePath, UtcNow());
                    break;
                case "failed": failed++; break;
                default:
                    waiting++;
                    blocked.Add(task.FromRootId);
                    blocked.Add(task.ToRootId);
                    break;
            }
        }

        foreach (var deletion in deletions)
        {
            if (cancellationToken.IsCancellationRequested)
                return new BackupRunResult(done, waiting, failed, deleted, Cancelled: true);
            meter.Start(deletion.RelativePath);
            meter.Finish(1, 0);
            if (PairFor(pairs, deletion.RootId, deletion.RelativePath) is not { } pair)
            {
                store.SetBackupDeletionState(deletion.Id, "cancelled", "バックアップ先の登録がありません", now);
                continue;
            }
            if (Folder(pair).Path is not { } folder)
                continue;
            var (state, error) = DeleteFromBackup(folder, PathInPair(pair, deletion.RelativePath));
            store.SetBackupDeletionState(deletion.Id, state, error, state == "failed" ? null : now);
            if (state == "done")
            {
                deleted++;
                store.RecordBackupWork(pair.RootId, pair.SourcePath, UtcNow());
            }
            else failed++;
        }
        return new BackupRunResult(done, waiting, failed, deleted);
    }

    private (string State, string? Error) RunBackupTask(BackupTask task, IReadOnlyList<BackupPair> pairs,
        Func<BackupPair, (string? Path, string? Reason)> folder, IReadOnlyList<RootStatus> roots, CancellationToken cancellationToken)
    {
        if (!IsSafeRelative(task.FromPath) || !IsSafeRelative(task.ToPath))
            return ("failed", "パスが正しくありません");
        var fromPair = PairFor(pairs, task.FromRootId, task.FromPath);
        if (PairFor(pairs, task.ToRootId, task.ToPath) is not { } toPair)
        {
            // バックアップのないルートへ移したので、バックアップ先の元のコピーは削除予定にする（すぐには消さない）
            if (fromPair is not null)
            {
                var now = UtcNow();
                store.AddPendingBackupDeletions(task.FromRootId, [task.FromPath], now, now.AddDays(BackupDeleteAfterDays));
            }
            return ("done", null);
        }
        var (toFolder, toReason) = folder(toPair);
        if (toFolder is null)
            return ("pending", toReason);
        string? fromFolder = null;
        if (fromPair is not null)
        {
            (fromFolder, var fromReason) = folder(fromPair);
            if (fromFolder is null)
                return ("pending", fromReason);
        }

        var target = Path.Combine(toFolder, PathInPair(toPair, task.ToPath));
        // 走査で見つけた新しいファイル（v0.50.0）: バックアップ先に同じ大きさのものがあれば、写し済みとみなす（上書きはしない）
        if (task.Operation == "copy" && File.Exists(target)
            && roots.FirstOrDefault(r => r.Root.Id == task.ToRootId) is { State: RootState.Online, CurrentPath: { } copyRoot }
            && File.Exists(Path.Combine(copyRoot, task.ToPath))
            && new FileInfo(target).Length == new FileInfo(Path.Combine(copyRoot, task.ToPath)).Length)
            return ("done", "バックアップ先にもうありました");
        if (File.Exists(target) || Directory.Exists(target))
            return ("failed", $"バックアップ先に「{Path.GetFileName(target)}」が既にあります（上書きしません）");
        var executor = new MoveExecutor(journal!, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
        var source = fromFolder is null ? null : Path.Combine(fromFolder, PathInPair(fromPair!, task.FromPath));
        MoveResult result;
        if (source is not null && (File.Exists(source) || Directory.Exists(source)))
            result = executor.Execute([new PlannedMove(source, target)], cancellationToken: cancellationToken);
        else
        {
            // バックアップ先に元がない（新しく入ったもの・バックアップの前のもの）: 保管先からコピーして照合する
            if (roots.FirstOrDefault(r => r.Root.Id == task.ToRootId) is not { State: RootState.Online, CurrentPath: { } primaryRoot })
                return ("pending", "保管先のドライブが接続されていません");
            var primary = Path.Combine(primaryRoot, task.ToPath);
            if (!File.Exists(primary) && !Directory.Exists(primary))
                return ("failed", $"保管先にもバックアップ先にも「{Path.GetFileName(primary)}」が見つかりません");
            result = executor.Copy([new PlannedMove(primary, target)], cancellationToken: cancellationToken);
        }
        return result.Succeeded ? ("done", result.Leftover) : ("failed", result.Error);
    }

    /// <summary>期限が来たバックアップ先のコピーを、ごみ箱へ移す（許可していれば完全に削除する）。</summary>
    private (string State, string? Error) DeleteFromBackup(string folder, string relativePath)
    {
        if (!IsSafeRelative(relativePath))
            return ("failed", "パスが正しくありません");
        var full = Path.Combine(folder, relativePath);
        if (!File.Exists(full) && !Directory.Exists(full))
            return ("done", "バックアップ先にはありませんでした");
        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(full, "") };
        if (BackupPermanentDelete)
        {
            journal!.Append(new JournalEntry(id, UtcNow(), "backup-delete", "planned", moves));
            string? error = null;
            try
            {
                if (Directory.Exists(full))
                    Directory.Delete(full, recursive: true);
                else
                    File.Delete(full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"削除できませんでした（使用中かもしれません）: {ex.Message}";
            }
            journal.Append(new JournalEntry(id, UtcNow(), "backup-delete", error is null ? "done" : "failed", moves, error));
            return error is null ? ("done", null) : ("failed", error);
        }
        if (recycleBin is null)
            return ("failed", "ごみ箱が使えません");
        if (recycleBin.CheckAvailable(full) is { } unavailable)
            return ("failed", $"{unavailable}（設定で完全削除を許可すると消せます）");
        journal!.Append(new JournalEntry(id, UtcNow(), "backup-recycle", "planned", moves));
        var recycleError = recycleBin.MoveToRecycleBin([full]);
        if (recycleError is null && (File.Exists(full) || Directory.Exists(full)))
            recycleError = "ごみ箱へ移せませんでした";
        journal.Append(new JournalEntry(id, UtcNow(), "backup-recycle", recycleError is null ? "done" : "failed", moves, recycleError));
        return recycleError is null ? ("done", null) : ("failed", recycleError);
    }

    /// <summary>
    /// バックアップ先を同じ構成にする計画（v0.75.0。2026-11-05 ユーザー決定: バックアップ先にだけあるものは削除予定〔N 日後〕、中身が違うものは写さずに知らせる）。
    /// ファイルは変えない。中に別のバックアップ先を持つフォルダーは、そちらに任せて比べない。
    /// </summary>
    public BackupSyncPreview PlanBackupSync(BackupPair pair, IReadOnlyList<RootStatus> roots, CancellationToken cancellationToken = default)
    {
        if (roots.FirstOrDefault(r => r.Root.Id == pair.RootId) is not { State: RootState.Online, CurrentPath: { } rootPath })
            return new BackupSyncPreview(pair, null, null, "バックアップ元のドライブが接続されていません", null, null);
        var source = pair.SourcePath.Length == 0 ? rootPath : Path.Combine(rootPath, pair.SourcePath);
        if (!Directory.Exists(source))
            return new BackupSyncPreview(pair, source, null, "バックアップ元のフォルダーが見つかりません", null, null);
        var (backup, reason) = BackupFolderOf(pair);
        if (backup is null)
            return new BackupSyncPreview(pair, source, null, reason, null, null);
        var sourceKey = CatalogStore.PathKey(pair.SourcePath);
        var excluded = store.GetBackupPairs()
            .Where(p => p.RootId == pair.RootId && CatalogStore.PathKey(p.SourcePath) != sourceKey
                        && IsSameOrUnder(CatalogStore.PathKey(p.SourcePath), sourceKey))
            .Select(p => PathInPair(pair, p.SourcePath))
            .ToList();
        var plan = BackupSync.Plan(source, backup, excluded, cancellationToken);
        // もう削除予定にしてあるものは、数えなおさない
        var pending = store.GetPendingBackupDeletions()
            .Where(d => d.RootId == pair.RootId)
            .Select(d => CatalogStore.PathKey(d.RelativePath))
            .ToHashSet();
        plan = plan with { Extras = plan.Extras.Where(e => !pending.Contains(CatalogStore.PathKey(RootPathInPair(pair, e.Path)))).ToList() };
        return new BackupSyncPreview(pair, source, backup, null, plan, MoveEnvironment.FreeSpace(backup));
    }

    /// <summary>
    /// 計画どおりに揃える: 足りないものをコピー＋照合で写し（上書きしない）、バックアップ先にだけあるものを削除予定にする。
    /// 元にまたあるものの削除予定は取り消す（消したあとで戻したものを、バックアップ先から消さない）。
    /// </summary>
    public BackupSyncResult RunBackupSync(BackupSyncPreview preview, IProgress<BackupCopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (journal is null || preview.Plan is not { } plan || preview.SourceFolder is not { } source || preview.BackupFolder is not { } backup)
            return new BackupSyncResult(0, 0, 0, [preview.Error ?? "揃えられません"]);
        var pair = preview.Pair;
        var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
        int copied = 0, failed = 0;
        var errors = new List<string>();
        BackupSyncResult Stopped()
        {
            store.RecordBackupRun(pair.RootId, pair.SourcePath, BackupRun.Cancelled, UtcNow());
            return new BackupSyncResult(copied, failed, 0, errors, Cancelled: true);
        }
        var meter = new CopyMeter(progress, plan.CopyFiles, plan.CopyBytes);
        foreach (var copy in plan.Copies)
        {
            // v1.3.0: 中止したら、いま写しているものを片付けて止める（写し終えたものはそのまま。削除予定は作らない）
            if (cancellationToken.IsCancellationRequested)
                return Stopped();
            var result = executor.Copy([new PlannedMove(Path.Combine(source, copy.Path), Path.Combine(backup, copy.Path))],
                meter.Bytes(copy.Path), cancellationToken);
            if (result.Succeeded)
                copied += copy.Files;
            else if (!cancellationToken.IsCancellationRequested)
            {
                failed += copy.Files;
                errors.Add($"{copy.Path}: {result.Error}");
            }
            meter.Finish(copy.Files, copy.Bytes);
        }
        if (cancellationToken.IsCancellationRequested)
            return Stopped();

        var now = UtcNow();
        var pairs = store.GetBackupPairs();
        var pairKey = (pair.RootId, CatalogStore.PathKey(pair.SourcePath));
        foreach (var deletion in store.GetPendingBackupDeletions().Where(d => d.RootId == pair.RootId
                     && PairFor(pairs, pair.RootId, d.RelativePath) is { } owner && (owner.RootId, CatalogStore.PathKey(owner.SourcePath)) == pairKey))
        {
            var path = Path.Combine(source, PathInPair(pair, deletion.RelativePath));
            if (IsSafeRelative(deletion.RelativePath) && (File.Exists(path) || Directory.Exists(path)))
                store.SetBackupDeletionState(deletion.Id, "cancelled", "元にあるので取り消しました（バックアップ先を揃えたとき）", now);
        }
        var extras = plan.Extras.Select(e => RootPathInPair(pair, e.Path)).ToList();
        if (extras.Count > 0)
            store.AddPendingBackupDeletions(pair.RootId, extras, now, now.AddDays(BackupDeleteAfterDays));
        store.RecordBackupRun(pair.RootId, pair.SourcePath, failed > 0 ? BackupRun.Partial : BackupRun.Done, UtcNow());
        return new BackupSyncResult(copied, failed, extras.Count, errors);
    }

    public IReadOnlyDictionary<(string RootId, string SourceKey), BackupRun> GetBackupRuns() => store.GetBackupRuns();

    /// <summary>比べた結果、写すものがなかった（比べたので、実行した記録を残す）。</summary>
    public void RecordBackupChecked(IEnumerable<BackupPair> pairs)
    {
        foreach (var pair in pairs)
            store.RecordBackupRun(pair.RootId, pair.SourcePath, BackupRun.Done, UtcNow());
    }

    // ---- 完全バックアップ（v1.2.0。2026-11-06 ユーザー決定: どのフォルダーでも・押したときだけ・要らないものはすぐごみ箱へ・中身が違うものは置き換える） ----

    public IReadOnlyList<MirrorPair> GetMirrorPairs() => store.GetMirrorPairs();

    public IReadOnlyDictionary<string, BackupRun> GetMirrorRuns() => store.GetMirrorRuns();

    /// <summary>比べた結果、変えるものがなかった（比べたので、実行した記録を残す）。</summary>
    public void RecordMirrorChecked(IEnumerable<MirrorPair> pairs)
    {
        foreach (var pair in pairs)
            store.RecordMirrorRun(pair.Id, BackupRun.Done, UtcNow());
    }

    public void RemoveMirrorPair(string id) => store.RemoveMirrorPair(id);

    /// <summary>
    /// 完全バックアップの組を足す。失敗したら理由を返す。バックアップ先はライブラリのルート・バックアップ先（メディアの歯車）・ほかの完全バックアップと
    /// 重ならないこと（バックアップ先の中身を消すので、ほかの仕組みが扱う場所は選ばせない）。バックアップ先にドライブのいちばん上は選べない。
    /// </summary>
    public string? AddMirrorPair(string sourceFolder, string targetFolder)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolder));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetFolder));
        if (!Directory.Exists(source))
            return "バックアップ元のフォルダーが見つかりません";
        if (!Directory.Exists(target))
            return "バックアップ先のフォルダーが見つかりません";
        if (!volumes.TryLocate(source, out var sourceVolume, out var sourceRelative))
            return "バックアップ元のドライブは選べません（ネットワークドライブ等は未対応）";
        if (!volumes.TryLocate(target, out var targetVolume, out var targetRelative))
            return "バックアップ先のドライブは選べません（ネットワークドライブ等は未対応）";
        var sourceKey = CatalogStore.PathKey(sourceRelative);
        var targetKey = CatalogStore.PathKey(targetRelative);
        if (targetKey.Length == 0)
            return "バックアップ先にドライブのいちばん上は選べません（中にフォルダーを作って選んでください）";
        bool Overlaps(string volumeA, string keyA, string volumeB, string keyB) =>
            string.Equals(volumeA, volumeB, StringComparison.OrdinalIgnoreCase) && (IsSameOrUnder(keyA, keyB) || IsSameOrUnder(keyB, keyA));
        if (Overlaps(sourceVolume.VolumeId, sourceKey, targetVolume.VolumeId, targetKey))
            return "バックアップ元とバックアップ先が同じか、片方がもう片方の中にあります";
        foreach (var root in store.GetRoots())
        {
            if (Overlaps(targetVolume.VolumeId, targetKey, root.VolumeId, CatalogStore.PathKey(root.RelativeRoot)))
                return $"バックアップ先がライブラリのフォルダー「{root.DisplayName}」と重なっています（バックアップ先はライブラリの外にしてください）";
        }
        // v1.2.1: メディアの歯車のバックアップ先と重なってもよいのは、同じ並びのとき（例: E:\作品 → D:\作品 と、E:\作品\アニメ → D:\作品\アニメ）。
        // どちらもバックアップ先をバックアップ元と同じ形にするだけなのでぶつからない。並びが食い違うと、完全バックアップがそのバックアップ先の中身を消すので断る
        var roots = store.GetRoots().ToDictionary(r => r.Id);
        foreach (var pair in store.GetBackupPairs())
        {
            var pairTarget = CatalogStore.PathKey(pair.RelativePath);
            if (!Overlaps(targetVolume.VolumeId, targetKey, pair.VolumeId, pairTarget))
                continue;
            if (!roots.TryGetValue(pair.RootId, out var pairRoot))
                return "バックアップ先が、メディアの歯車で決めたバックアップ先と重なっています";
            var pairSource = CatalogStore.PathKey(Path.Combine(pairRoot.RelativeRoot, pair.SourcePath));
            var sameVolume = string.Equals(pairRoot.VolumeId, sourceVolume.VolumeId, StringComparison.OrdinalIgnoreCase);
            var consistent = sameVolume && (IsSameOrUnder(pairTarget, targetKey)
                ? pairSource == JoinKey(sourceKey, Below(pairTarget, targetKey))   // 歯車のバックアップ先が完全バックアップのバックアップ先の中
                : sourceKey == JoinKey(pairSource, Below(targetKey, pairTarget))); // 完全バックアップのバックアップ先が歯車のバックアップ先の中
            if (!consistent)
                return $"バックアップ先が、メディアの歯車で決めたバックアップ先（{pair.RelativePath}）と重なっていて、並びがバックアップ元と合いません"
                    + "（そのまま行うと、そのバックアップ先の中身を消してしまいます）";
        }
        foreach (var mirror in store.GetMirrorPairs())
        {
            if (Overlaps(targetVolume.VolumeId, targetKey, mirror.TargetVolumeId, CatalogStore.PathKey(mirror.TargetPath)))
                return "バックアップ先が、ほかの完全バックアップのバックアップ先と重なっています";
            if (Overlaps(targetVolume.VolumeId, targetKey, mirror.SourceVolumeId, CatalogStore.PathKey(mirror.SourcePath)))
                return "バックアップ先が、ほかの完全バックアップのバックアップ元と重なっています";
            if (Overlaps(sourceVolume.VolumeId, sourceKey, mirror.TargetVolumeId, CatalogStore.PathKey(mirror.TargetPath)))
                return "バックアップ元が、ほかの完全バックアップのバックアップ先と重なっています";
        }
        store.AddMirrorPair(sourceVolume, sourceRelative, targetVolume, targetRelative);
        return null;
    }

    /// <summary>key が parentKey の中（か同じ）のとき、parentKey からの残り（同じなら ""）。</summary>
    private static string Below(string key, string parentKey) =>
        parentKey.Length == 0 ? key : key.Length <= parentKey.Length ? "" : key[(parentKey.Length + 1)..];

    private static string JoinKey(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + "\\" + b;

    /// <summary>ボリューム＋相対パスの今の場所。未接続・見つからないときは null と理由（what は「バックアップ元」「バックアップ先」）。</summary>
    public (string? Path, string? Reason) MirrorFolderOf(string volumeId, string relativePath, string what)
    {
        var volume = volumes.GetMountedVolumes().FirstOrDefault(v => string.Equals(v.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase));
        if (volume is null)
            return (null, $"{what}のドライブが接続されていません");
        var path = relativePath.Length == 0 ? volume.MountPath : Path.Combine(volume.MountPath, relativePath);
        return Directory.Exists(path) ? (Path.TrimEndingDirectorySeparator(path), null) : (null, $"{what}のフォルダーが見つかりません");
    }

    /// <summary>完全バックアップの計画（ファイルは変えない。UI スレッドの外で呼ぶ）。</summary>
    public MirrorPreview PlanMirror(MirrorPair pair, CancellationToken cancellationToken = default)
    {
        var (source, sourceReason) = MirrorFolderOf(pair.SourceVolumeId, pair.SourcePath, "バックアップ元");
        if (source is null)
            return new MirrorPreview(pair, null, null, sourceReason, null, null);
        var (target, targetReason) = MirrorFolderOf(pair.TargetVolumeId, pair.TargetPath, "バックアップ先");
        if (target is null)
            return new MirrorPreview(pair, source, null, targetReason, null, null);
        var plan = BackupSync.Plan(source, target, [], cancellationToken);
        // バックアップ元が空（つなぎ忘れ・中身を移した直後など）のままバックアップ先を全部消さないように、止めて知らせる
        if (plan.Copies.Count == 0 && plan.Different.Count == 0 && plan.SameFiles == 0 && plan.Extras.Count > 0)
            return new MirrorPreview(pair, source, target, "バックアップ元のフォルダーが空です（バックアップ先を消しすぎないよう行いません）", null, null);
        if (plan.Unreadable.Contains("（バックアップ元のフォルダー）"))
            return new MirrorPreview(pair, source, target, "バックアップ元のフォルダーが読めません", null, null);
        return new MirrorPreview(pair, source, target, null, plan, MoveEnvironment.FreeSpace(target));
    }

    /// <summary>
    /// 計画どおりにバックアップ先をバックアップ元と同じにする。順に: バックアップ先にだけあるものをごみ箱へ（空きを作る）→ 中身が違うものはバックアップ先の古い方を
    /// ごみ箱へ移してからコピー＋照合 → 足りないものをコピー＋照合。ごみ箱が使えないドライブでは消さずに失敗にする（完全削除はしない）。
    /// </summary>
    public MirrorResult RunMirror(MirrorPreview preview, IProgress<BackupCopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (journal is null || preview.Plan is not { } plan || preview.SourceFolder is not { } source || preview.TargetFolder is not { } target)
            return new MirrorResult(0, 0, 0, 0, [preview.Error ?? "行えません"]);
        var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
        int copied = 0, replaced = 0, recycled = 0, failed = 0;
        var errors = new List<string>();
        void Fail(string path, string? error)
        {
            failed++;
            errors.Add($"{path}: {error}");
        }
        MirrorResult Result(bool cancelled = false)
        {
            store.RecordMirrorRun(preview.Pair.Id, cancelled ? BackupRun.Cancelled : failed > 0 ? BackupRun.Partial : BackupRun.Done, UtcNow());
            return new(copied, replaced, recycled, failed, errors, cancelled);
        }

        // v1.3.0: 進み具合はファイルの数と大きさ（ごみ箱へ移すものは大きさ 0）。中止したら、いまのものを片付けて止める
        var differentBytes = plan.Different.Select(d => (Path: d.TrimEnd('\\'), Bytes: SizeOfFile(Path.Combine(source, d.TrimEnd('\\'))))).ToList();
        var meter = new CopyMeter(progress, plan.ExtraFiles + plan.Different.Count + plan.CopyFiles, plan.CopyBytes + differentBytes.Sum(d => d.Bytes));
        foreach (var extra in plan.Extras)
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            meter.Start(extra.Path);
            if (!IsSafeRelative(extra.Path))
                Fail(extra.Path, "パスが正しくありません");
            else if (RecycleInBackup(Path.Combine(target, extra.Path)) is { } error)
                Fail(extra.Path, error);
            else
                recycled += Math.Max(1, extra.Files);
            meter.Finish(extra.Files, 0);
        }
        foreach (var (path, bytes) in differentBytes)
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            meter.Start(path);
            if (!IsSafeRelative(path))
                Fail(path, "パスが正しくありません");
            else if (RecycleInBackup(Path.Combine(target, path)) is { } error)
                Fail(path, error);
            else
            {
                var result = executor.Copy([new PlannedMove(Path.Combine(source, path), Path.Combine(target, path))], meter.Bytes(path), cancellationToken);
                if (result.Succeeded)
                    replaced++;
                else
                    Fail(path, (cancellationToken.IsCancellationRequested ? "中止しました" : result.Error) + "（バックアップ先の古い方はごみ箱にあります）");
            }
            meter.Finish(1, bytes);
        }
        foreach (var copy in plan.Copies)
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(cancelled: true);
            var result = executor.Copy([new PlannedMove(Path.Combine(source, copy.Path), Path.Combine(target, copy.Path))],
                meter.Bytes(copy.Path), cancellationToken);
            if (result.Succeeded)
                copied += copy.Files;
            else if (!cancellationToken.IsCancellationRequested)
                Fail(copy.Path, result.Error);
            meter.Finish(copy.Files, copy.Bytes);
        }
        return Result(cancellationToken.IsCancellationRequested);
    }

    private static long SizeOfFile(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>バックアップ先のファイル・フォルダーをごみ箱へ移す（ジャーナルの操作 backup-recycle）。失敗したら理由を返す。</summary>
    private string? RecycleInBackup(string full)
    {
        if (!File.Exists(full) && !Directory.Exists(full))
            return null;
        if (recycleBin is null)
            return "ごみ箱が使えません";
        if (recycleBin.CheckAvailable(full) is { } unavailable)
            return $"{unavailable}（消さずに残しました）";
        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(full, "") };
        journal!.Append(new JournalEntry(id, UtcNow(), "backup-recycle", "planned", moves));
        var error = recycleBin.MoveToRecycleBin([full]);
        if (error is null && (File.Exists(full) || Directory.Exists(full)))
            error = "ごみ箱へ移せませんでした";
        journal.Append(new JournalEntry(id, UtcNow(), "backup-recycle", error is null ? "done" : "failed", moves, error));
        return error;
    }

    /// <summary>バックアップ先の中のパスを、登録の中のパス（ルートからの相対パス）に戻す。</summary>
    private static string RootPathInPair(BackupPair pair, string pathInPair)
    {
        var sourcePath = pair.SourcePath.Replace('/', '\\').Trim('\\');
        return sourcePath.Length == 0 ? pathInPair : sourcePath + "\\" + pathInPair;
    }

    /// <summary>ルートからの相対パスとして安全か（空・絶対パス・「..」はバックアップ先の外やルートそのものを指すので扱わない）。</summary>
    private static bool IsSafeRelative(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.Split('\\', '/').Any(part => part is ".." or "." or "");

    // ---- 作品のファイル操作（右クリックの「名前の変更」「削除」） ----

    /// <summary>名前の変更を計画する（ファイルはまだ変えない）。プレビューと検証に使う。</summary>
    public RenamePlan PlanRename(WorkSummary work, IReadOnlyList<RootStatus> roots, string newName) =>
        KeptReason(work) is { } kept ? RenamePlan.Invalid(kept)
        : RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanRename(rootPath, work.SourcePath, work.Unit, AssetPaths(work), newName)
            : RenamePlan.Invalid("ドライブが接続されていません");

    /// <summary>計画どおりに名前を変え、DB に反映する（作品 ID・手動の値は保つ）。失敗したら理由を返す。</summary>
    public string? Rename(WorkSummary work, RenamePlan plan) => ChangingFiles(() => RenameCore(work, plan));

    private string? RenameCore(WorkSummary work, RenamePlan plan)
    {
        if (journal is null)
            return "ファイル操作の記録先が設定されていません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteRename(plan, journal) is { } error)
            return error;
        var parsed = CreateNameParser().Parse(plan.ToSourcePath, work.Unit);
        var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(plan.ToSourcePath)) : parsed.Title;
        try
        {
            var moves = plan.Moves.Select(m => (m.From, m.To)).ToList();
            RetryWhileBusy(() => store.RelocateWork(work.Id, WithGroupPath(work, moves, plan.ToSourcePath), title, parsed.Facts));
            RetryWhileBusy(() => store.AddNameHistory(work.Id, Path.GetFileName(work.SourcePath), Path.GetFileName(plan.ToSourcePath)));
            RetryWhileBusy(() => EnqueueBackup(work.RootId, work.RootId, moves));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return $"名前は変更しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
        }
        return null;
    }

    /// <summary>一括命名（§5.16）: 新しい名前（拡張子を除く）を計画して変える。名前の変更と同じ手順。失敗したら理由を返す。</summary>
    public string? ApplyName(WorkSummary work, IReadOnlyList<RootStatus> roots, string newName)
    {
        var plan = PlanRename(work, roots, newName);
        return plan.IsValid ? Rename(work, plan) : plan.Error;
    }

    /// <summary>名前の履歴（新しい順）。</summary>
    public IReadOnlyList<NameHistoryEntry> GetNameHistory(WorkSummary work) => store.GetNameHistory(work.Id);

    /// <summary>覚えている訳（v0.26.0。ローカル AI で訳した結果）。</summary>
    public IReadOnlyDictionary<string, string> GetTranslations() => store.GetTranslations();

    /// <summary>既定で流す別版のフォルダー（v0.28.0）。</summary>
    public string? GetPreferredVariant(WorkSummary work) => store.GetPreferredVariant(work.Id);

    public void SetPreferredVariant(WorkSummary work, string? variant) => store.SetPreferredVariant(work.Id, variant);

    public IReadOnlyList<int> GetBookmarks(WorkSummary work) => store.GetBookmarks(work.Id);

    public void SetBookmark(WorkSummary work, int page, bool on) => store.SetBookmark(work.Id, page, on);

    public void SetTranslation(string source, string translated, string engine) => store.SetTranslation(source, translated, engine);

    public int ClearTranslations() => store.ClearTranslations();

    /// <summary>ごみ箱へ移す計画。ごみ箱が使えないドライブでは理由を返す。</summary>
    public DeletePlan PlanDelete(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (recycleBin is null)
            return DeletePlan.Invalid("ごみ箱が使えません");
        if (KeptReason(work) is { } kept)
            return DeletePlan.Invalid(kept);
        return RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanDelete(rootPath, work.SourcePath, work.Unit, AssetPaths(work), recycleBin)
            : DeletePlan.Invalid("ドライブが接続されていません");
    }

    /// <summary>ごみ箱へ移し、作品を一覧から除く。失敗したら理由を返す。</summary>
    public string? Delete(WorkSummary work, DeletePlan plan) => ChangingFiles(() => DeleteCore(work, plan));

    private string? DeleteCore(WorkSummary work, DeletePlan plan)
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteDelete(plan, recycleBin, journal) is { } error)
            return error;
        try
        {
            RetryWhileBusy(() => store.RemoveWork(work.Id));
            RetryWhileBusy(() => ScheduleBackupDeletion(work.RootId, plan.Paths));
        }
        catch (SqliteException ex)
        {
            return $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
        }
        return null;
    }

    /// <summary>完全削除の計画（設定で許可したときだけ。§5.13）。保管フォルダーの作品は作らない。</summary>
    public DeletePlan PlanPermanentDelete(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (KeptReason(work) is { } kept)
            return DeletePlan.Invalid(kept);
        return RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanPermanentDelete(rootPath, work.SourcePath, work.Unit, AssetPaths(work))
            : DeletePlan.Invalid("ドライブが接続されていません");
    }

    /// <summary>完全に削除し、作品を一覧から除く。失敗したら理由を返す。</summary>
    public string? PermanentDelete(WorkSummary work, DeletePlan plan) => ChangingFiles(() => PermanentDeleteCore(work, plan));

    private string? PermanentDeleteCore(WorkSummary work, DeletePlan plan)
    {
        if (journal is null)
            return "ファイル操作の記録先が設定されていません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecutePermanentDelete(plan, journal) is { } error)
            return error;
        try
        {
            RetryWhileBusy(() => store.RemoveWork(work.Id));
            RetryWhileBusy(() => ScheduleBackupDeletion(work.RootId, plan.Paths));
        }
        catch (SqliteException ex)
        {
            return $"削除しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
        }
        return null;
    }

    // ---- ライブラリから解除（§5.13。ファイルは残す） ----

    /// <summary>作品をライブラリから外し、再走査でも取り込まない。ファイルは変えない（保管フォルダーの作品も外せる）。</summary>
    public void ExcludeWorks(IReadOnlyCollection<WorkSummary> works) => store.ExcludeWorks(works.Select(w => w.Id).ToList());

    public IReadOnlyList<ExcludedWork> GetExcludedWorks() => store.GetExcludedWorks();

    /// <summary>解除を取り消す。次の走査でまた取り込まれる。</summary>
    public void RestoreExcludedWork(ExcludedWork excluded) => store.RestoreExcludedWork(excluded.RootId, excluded.PathKey);

    // ---- 作者・サークルの入力 ----

    /// <summary>作者・サークルを手動で入れる（再走査で自動の値に戻さない）。circle が null ならサークルは空にする。</summary>
    public void SetAuthor(WorkSummary work, string author, string? circle)
    {
        store.SetFactsManually(work.Id, NameFields.Author, author.Length > 0 ? [author] : []);
        store.SetFactsManually(work.Id, NameFields.Circle, circle is { Length: > 0 } ? [circle] : []);
    }

    private IEnumerable<string> AssetPaths(WorkSummary work) => store.GetWorkAssets(work.Id).Select(a => a.RelativePath);

    /// <summary>
    /// DB の付け替え用の移動の一覧。ファイルの束（v0.44.0）は作品のパス（束の名前）がファイルとしては無いので、その付け替えを先頭に足す。
    /// </summary>
    private static IReadOnlyList<(string From, string To)> WithGroupPath(WorkSummary work, IReadOnlyList<(string From, string To)> moves, string newSource) =>
        work.Unit == WorkUnit.Group ? [(work.SourcePath, newSource), .. moves] : moves;

    /// <summary>
    /// 作品の中身のファイルの入れ物（ルートからの相対パス）。フォルダーの作品はそのフォルダー、ファイルの束は束のあるフォルダー。
    /// 中身の名前はここからの相対で見せる。
    /// </summary>
    private static string ContainerOf(WorkSummary work) =>
        work.Unit == WorkUnit.Group ? Path.GetDirectoryName(work.SourcePath) ?? "" : work.SourcePath;

    // ---- フォルダーの形式（v0.44.0。2026-10-30 ユーザー決定: フォルダーに「形式」を選ぶ。自分で名前の型を書いて作れる） ----

    /// <summary>選べる形式（用意した形式 → 自分で作った形式）。</summary>
    public IReadOnlyList<FolderFormat> GetFolderFormats() => [.. FolderFormats.BuiltIn, .. store.GetFolderFormats()];

    /// <summary>形式を作る。名前と名前の型（1 行に 1 つ）を確かめ、使えなければ理由を返す。</summary>
    public (FolderFormat? Format, string? Error) AddFolderFormat(string name, IReadOnlyList<string> templates)
    {
        name = name.Trim();
        var lines = templates.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct().ToList();
        if (name.Length == 0)
            return (null, "形式の名前を入力してください");
        if (GetFolderFormats().Any(f => string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            return (null, $"「{name}」という形式はもうあります");
        if (lines.Count == 0)
            return (null, "名前の型を入力してください");
        if (lines.Select(FolderFormats.Validate).FirstOrDefault(e => e is not null) is { } error)
            return (null, error);
        return (store.AddFolderFormat(name, lines), null);
    }

    /// <summary>自分で作った形式を消す（付けていたフォルダーは形式なしに戻る。次の走査でふだんの判定になる）。</summary>
    public void DeleteFolderFormat(FolderFormat format)
    {
        if (!format.IsBuiltIn)
            store.DeleteFolderFormat(format.Id);
    }

    /// <summary>走査で使う、フォルダーごとの形式の名前の型（形式がない・消えた形式なら null）。</summary>
    private Func<string, IReadOnlyList<Regex>?> FormatTemplates(string rootId, FolderPolicyResolver policies)
    {
        var compiled = GetFolderFormats().ToDictionary(f => f.Id,
            f => (IReadOnlyList<Regex>)f.Templates.Select(FolderFormats.Compile).OfType<Regex>().ToList());
        return path => policies.Resolve(rootId, path).FormatId is { } id && compiled.TryGetValue(id, out var templates) && templates.Count > 0
            ? templates
            : null;
    }

    private static string? RootPathOf(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        roots.FirstOrDefault(r => r.Root.Id == work.RootId) is { State: RootState.Online, CurrentPath: { } path } ? path : null;

    private static bool IsSameOrUnder(string key, string parentKey) =>
        parentKey.Length == 0 || key == parentKey || key.StartsWith(parentKey + "\\", StringComparison.Ordinal);
}

/// <summary>
/// バックアップの進み具合（v1.3.0。2026-11-06 ユーザー希望「バックアップの進捗が分かるようにしたい」）。
/// ファイルの数と大きさ。Current はいま扱っているもの（バックアップ元・バックアップ先からの相対パス。なければ null）。
/// </summary>
public sealed record BackupCopyProgress(int DoneFiles, int TotalFiles, long DoneBytes, long TotalBytes, string? Current);

/// <summary>写すたびに、済んだ数と大きさを足して報告する（UI スレッドの外で使う）。</summary>
internal sealed class CopyMeter(IProgress<BackupCopyProgress>? progress, int totalFiles, long totalBytes)
{
    private int _files;
    private long _bytes;

    /// <summary>1 つ始めた（大きさの報告のないもの: ごみ箱へ移すなど）。</summary>
    public void Start(string path) => progress?.Report(new BackupCopyProgress(_files, totalFiles, _bytes, totalBytes, path));

    /// <summary>1 つのコピーの中の進み具合（MoveExecutor の大きさの報告を、全体の大きさに直す）。</summary>
    public IProgress<long>? Bytes(string path)
    {
        if (progress is null)
            return null;
        Start(path);
        var before = _bytes;
        var files = _files;
        return new InlineProgress<long>(done => progress.Report(new BackupCopyProgress(files, totalFiles, before + done, totalBytes, path)));
    }

    /// <summary>1 つ済んだ（失敗しても数える）。</summary>
    public void Finish(int files, long bytes)
    {
        _files += files;
        _bytes += bytes;
        progress?.Report(new BackupCopyProgress(_files, totalFiles, _bytes, totalBytes, null));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
