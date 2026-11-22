using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

// ---- ファイルの変更の自動反映（2026-11-22 ユーザー希望「整理の 4: ファイル変更の自動反映」）----
// エクスプローラーと同じく、ほかのアプリでファイルを足した・消した・名前を変えたら、押さなくても一覧に出す。
// ・フォルダー画面: 開いているフォルダー（直下）を見張り、変わったら少し待ってから読み直す（一覧は空にしない）。登録したフォルダーの中なら、
//   開いたときと同じくそのフォルダーだけを走査し直す。
// ・ライブラリ: つながっている登録したフォルダーを（中のフォルダーも）見張り、変わったフォルダーをためて、少し待ってからそこだけを走査する
//   （ほかの走査中なら終わってから）。
// ・MediaShelf 自身が消した・移した・名前を変えた変更は拾わない（その操作の間と、終わってから OwnChangeGrace の間の変更。2026-11-22 ユーザー指摘
//   「fan サイトの整理が難しい。毎回走査がはじまってないか？」: 前は自分の変更でも変わったフォルダーを走査し、消すたびに走査が始まって、
//   その書き込みを次の削除が待っていた）。自分の操作のあとは一覧をその場で直している。その間にほかのアプリで変えたものは、次に開いたとき・走査したときに反映する。
// 見張りがあふれた（一度に大量に変わった）ときは、その回は諦める（次に開いたとき・走査したときに反映される）。
public sealed partial class ShellViewModel
{
    /// <summary>ファイルの変更を見張るか（アプリでだけ true。テスト・見本の画面では見張らない）。</summary>
    public bool WatchFileChanges { get; init; }

    /// <summary>MediaShelf 自身がファイルを変え終わってから、見張りの変更を自分のものとみなす時間（変更の知らせは少し遅れて届く）。</summary>
    public static readonly TimeSpan OwnChangeGrace = TimeSpan.FromSeconds(2);

    /// <summary>MediaShelf 自身の変更の知らせか（拾わない）。</summary>
    private bool IsOwnChange => _library.OwnChanges.IsActiveOrRecent(OwnChangeGrace);

    /// <summary>変わってから反映するまで待つ時間（続けて変わる間は待ち直す）。</summary>
    public TimeSpan WatchDelay { get; init; } = TimeSpan.FromSeconds(1.5);

    private FileSystemWatcher? _folderWatcher;
    private string? _watchedFolder;
    private readonly List<FileSystemWatcher> _rootWatchers = [];
    private string _watchedRoots = "";
    private SynchronizationContext? _watchContext;
    private CancellationTokenSource? _folderWatchDelay;
    private CancellationTokenSource? _rootWatchDelay;
    private readonly object _watchLock = new();

    /// <summary>ライブラリの見張りで、走査し直すのを待っているフォルダー（ルートの Id → ルートからの相対パス）。</summary>
    private readonly Dictionary<string, HashSet<string>> _changedFolders = new(StringComparer.Ordinal);

    private Task _watchTask = Task.CompletedTask;

    /// <summary>ビューアを開いている間に変わった、開いているフォルダー（閉じたら読み直す）。</summary>
    private string? _folderChangePending;

    /// <summary>見張りで変わったものを反映し終わるまで待つ（テスト用）。</summary>
    public Task WhenWatchedChangesApplied() => _watchTask;

    /// <summary>フォルダー画面で開いているフォルダーを見張り直す（場所を移ったとき）。</summary>
    private void RestartFolderWatcher()
    {
        if (!WatchFileChanges)
            return;
        var path = IsFolderMode && _location is { IsDisk: true, Path.Length: > 0 } location ? location.Path : null;
        if (string.Equals(path, _watchedFolder, StringComparison.OrdinalIgnoreCase))
            return;
        _folderWatcher?.Dispose();
        _folderWatcher = null;
        _watchedFolder = path;
        if (path is null)
            return;
        _watchContext ??= SynchronizationContext.Current;
        _folderWatcher = CreateWatcher(path, includeSubdirectories: false, (_, e) => OnFolderChanged(path, e));
    }

    /// <summary>登録したフォルダーを見張り直す（ルートが変わった・つながった・外れたとき）。</summary>
    private void RestartRootWatchers()
    {
        if (!WatchFileChanges || IsDetachedWindow)
            return; // 分けた窓はメインの窓の見張りで足りる（同じフォルダーを 2 回走査しない）
        var online = _roots.Where(r => r.State == RootState.Online && r.CurrentPath is { Length: > 0 }).Select(r => (r.Root.Id, Path: r.CurrentPath!)).ToList();
        var key = string.Join("|", online.Select(r => r.Id + ">" + r.Path));
        if (key == _watchedRoots)
            return;
        _watchedRoots = key;
        foreach (var watcher in _rootWatchers)
            watcher.Dispose();
        _rootWatchers.Clear();
        _watchContext ??= SynchronizationContext.Current;
        foreach (var (rootId, rootPath) in online)
            if (CreateWatcher(rootPath, includeSubdirectories: true, (_, e) => OnRootChanged(rootId, rootPath, e)) is { } watcher)
                _rootWatchers.Add(watcher);
    }

    private static FileSystemWatcher? CreateWatcher(string path, bool includeSubdirectories, FileSystemEventHandler changed)
    {
        try
        {
            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = includeSubdirectories,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += changed;
            watcher.Deleted += changed;
            watcher.Changed += changed;
            watcher.Renamed += (sender, e) => changed(sender, e);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null; // 見張れないフォルダー（ネットワークの一部など）は、開いたとき・走査したときに反映する
        }
    }

    /// <summary>書き途中の一時ファイル（移す途中・ダウンロードの途中）は数えない。</summary>
    private static bool IsTemporary(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(MoveExecutor.PartialSuffix, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) // yt-dlp の途中
            || name.Contains(".part-Frag", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".download", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("~$", StringComparison.Ordinal);
    }

    private void OnFolderChanged(string folder, FileSystemEventArgs e)
    {
        if (IsTemporary(e.FullPath) || IsOwnChange)
            return;
        var delay = Restart(ref _folderWatchDelay);
        _ = Task.Delay(WatchDelay, delay.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
                OnUi(() => _watchTask = ApplyFolderChangeAsync(folder));
        }, TaskScheduler.Default);
    }

    private void OnRootChanged(string rootId, string rootPath, FileSystemEventArgs e)
    {
        if (IsTemporary(e.FullPath) || IsOwnChange)
            return;
        // 変わったもののフォルダーを走査する（足されたフォルダー・名前を変えたフォルダーはそのフォルダー）。
        // 登録したフォルダーそのもの（全体）は走査しない（20 万件では重い。全体は「再走査」で）
        var target = Directory.Exists(e.FullPath) ? e.FullPath : Path.GetDirectoryName(e.FullPath);
        if (target is null || !target.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
            return;
        var relative = Path.GetRelativePath(rootPath, target);
        if (relative is "." or "" || relative.StartsWith("..", StringComparison.Ordinal))
            return;
        lock (_watchLock)
        {
            if (!_changedFolders.TryGetValue(rootId, out var set))
                _changedFolders[rootId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(relative);
        }
        var delay = Restart(ref _rootWatchDelay);
        _ = Task.Delay(WatchDelay * 2, delay.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
                OnUi(() => _watchTask = ApplyRootChangesAsync());
        }, TaskScheduler.Default);
    }

    private CancellationTokenSource Restart(ref CancellationTokenSource? field)
    {
        var next = new CancellationTokenSource();
        Interlocked.Exchange(ref field, next)?.Cancel();
        return next;
    }

    private void OnUi(Action action)
    {
        if (_watchContext is { } context)
            context.Post(_ => action(), null);
        else
            action();
    }

    /// <summary>開いているフォルダーが変わった: 今の一覧を出したまま読み直し、登録したフォルダーの中ならそこだけ走査し直す。</summary>
    private async Task ApplyFolderChangeAsync(string folder)
    {
        if (!IsFolderMode || !string.Equals(_location.Path, folder, StringComparison.OrdinalIgnoreCase))
            return;
        if (IsReadingOrWatching)
        {
            _folderChangePending = folder; // 閉じたら読み直す（読んでいる間は裏の一覧を差し替えない）
            return;
        }
        await RereadFolderAsync();
        await RefreshOpenFolderAsync();
    }

    /// <summary>登録したフォルダーの中が変わった: たまった変わったフォルダーだけを走査する。</summary>
    private async Task ApplyRootChangesAsync()
    {
        Dictionary<string, IReadOnlyList<string>> folders;
        lock (_watchLock)
        {
            folders = _changedFolders.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)Collapse(p.Value), StringComparer.Ordinal);
            _changedFolders.Clear();
        }
        if (folders.Count == 0)
            return;
        if (IsReadingOrWatching)
        {
            // 2026-11-22 ユーザー指摘「ドキュメントを開くと、ページを送るのにすごくおもい」: 読んでいる・見ている間に走査して一覧を差し替えると、
            // 裏のギャラリーを組み直して画面が 0.5〜2.5 秒止まる（crash.log の ApplyWorkChanges）。閉じるまで待たせる
            lock (_watchLock)
            {
                foreach (var (rootId, list) in folders)
                {
                    if (!_changedFolders.TryGetValue(rootId, out var set))
                        _changedFolders[rootId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.UnionWith(list);
                }
            }
            return;
        }
        // 開いているフォルダー画面の変化は、上の見張りで走査する（同じフォルダーを 2 回走査しない）
        await ScanDroppedAsync(folders, "変わったフォルダー");
    }

    /// <summary>ビューア・動画を開いている間（ファイルの変更の反映を閉じるまで待たせる）。</summary>
    private bool IsReadingOrWatching => Viewer is not null || Player is not null;

    /// <summary>ビューア・動画を閉じた: 待たせていた変更があれば反映する。</summary>
    private void ResumeWatchedChanges()
    {
        if (!WatchFileChanges || IsReadingOrWatching)
            return;
        bool pending;
        lock (_watchLock)
            pending = _changedFolders.Count > 0;
        if (pending)
            OnUi(() => _watchTask = ApplyRootChangesAsync());
        if (Interlocked.Exchange(ref _folderChangePending, null) is { } folder)
            OnUi(() => _watchTask = ApplyFolderChangeAsync(folder));
    }

    /// <summary>ほかのフォルダーの中にあるフォルダーは、外のフォルダーを走査すれば済むので外す。</summary>
    public static List<string> Collapse(IEnumerable<string> folders)
    {
        var sorted = folders.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f.Length).ToList();
        var kept = new List<string>();
        foreach (var folder in sorted)
            if (!kept.Exists(k => folder.StartsWith(k + "\\", StringComparison.OrdinalIgnoreCase) || string.Equals(folder, k, StringComparison.OrdinalIgnoreCase)))
                kept.Add(folder);
        return kept;
    }
}
