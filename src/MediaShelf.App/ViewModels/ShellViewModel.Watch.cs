using System.IO;
using MediaShelf.App.Services;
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
// 見張りがあふれた（一度に大量に変わった）ときは、開いているフォルダーは読み直し、登録したフォルダーは次の「再走査」で全体を読む。
public sealed partial class ShellViewModel
{
    /// <summary>ファイルの変更を見張るか（アプリでだけ true。テスト・見本の画面では見張らない）。</summary>
    public bool WatchFileChanges { get; init; }

    /// <summary>MediaShelf 自身がファイルを変え終わってから、見張りの変更を自分のものとみなす時間（変更の知らせは少し遅れて届く）。</summary>
    public static readonly TimeSpan OwnChangeGrace = TimeSpan.FromSeconds(2);

    /// <summary>MediaShelf 自身の変更の知らせか（拾わない）。</summary>
    private bool IsOwnChange => _library.OwnChanges.IsActiveOrRecent(OwnChangeGrace);

    /// <summary>ファイルのメモを書いただけの知らせか（拾わない。「ファイルの名前:メモの名前」で届くこともある）。</summary>
    private bool IsMemoChange(string path) => Path.GetFileName(path).Contains(':') || Core.Platform.MemoBookFile.Is(path) || _library.OwnChanges.IsChangedOnly(path, OwnChangeGrace);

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
        StopFolderWatcher();
        _watchedFolder = path;
        var turn = _folderWatchTurn;
        if (path is null)
            return;
        _watchContext ??= SynchronizationContext.Current;
        // 見張り始めるときにフォルダーを開く（眠っている HDD だと数秒かかる）ので、裏で作る
        _watchStarting = Task.Run(() =>
        {
            var watcher = CreateWatcher(path, includeSubdirectories: false, (_, e) => OnFolderChanged(path, e.FullPath), overflow =>
            {
                if (overflow)
                    OnFolderChanged(path, path);
                else
                    OnUi(() => { if (_folderWatchTurn == turn) _watchedFolder = null; }); // 外れたドライブなど。次に開いたときに作り直す
            });
            lock (_watchLock)
            {
                if (_folderWatchTurn == turn && !_windowClosed)
                {
                    _folderWatcher = watcher;
                    return;
                }
            }
            watcher?.Dispose(); // 作っている間に、ほかの場所へ移った
        });
    }

    /// <summary>窓を閉じた: 見張りをやめる。</summary>
    private void StopFolderWatcher()
    {
        lock (_watchLock)
        {
            _folderWatchTurn++;
            _folderWatcher?.Dispose();
            _folderWatcher = null;
        }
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
        int turn;
        lock (_watchLock)
        {
            turn = ++_rootWatchTurn;
            foreach (var watcher in _rootWatchers)
                watcher.Dispose();
            _rootWatchers.Clear();
        }
        _watchContext ??= SynchronizationContext.Current;
        _watchStarting = Task.Run(() =>
        {
            foreach (var (rootId, rootPath) in online)
            {
                var watcher = CreateWatcher(rootPath, includeSubdirectories: true, (_, e) => OnRootChanged(rootId, rootPath, e), overflow => OnRootWatchFailed(rootId, overflow));
                if (watcher is null)
                    continue;
                lock (_watchLock)
                {
                    if (_rootWatchTurn == turn)
                    {
                        _rootWatchers.Add(watcher);
                        continue;
                    }
                }
                watcher.Dispose(); // 作っている間に、登録したフォルダーが変わった
                return;
            }
        });
    }

    /// <summary>見張りの作り直しの番号（作っている間に場所が変わったら、できたものを捨てる）。</summary>
    private int _folderWatchTurn, _rootWatchTurn;

    private Task _watchStarting = Task.CompletedTask;

    /// <summary>見張りが始まるまで待つ（テスト用）。</summary>
    internal Task WhenWatching() => _watchStarting;

    /// <summary>登録したフォルダーの見張りが続けられなかった: あふれたら次の再走査で全体を読む。ドライブが外れたなどなら、つながったときに作り直す。</summary>
    private void OnRootWatchFailed(string rootId, bool overflow)
    {
        if (overflow && IsOwnChange)
            return; // 自分の操作で一度に変わった分は、一覧もその場で直している
        OnUi(() =>
        {
            if (!overflow)
            {
                _watchedRoots = "";
                return;
            }
            MarkRescan([rootId]);
            StatusText = "一度にたくさんのファイルが変わったので、一部をまだ一覧に出していません。「再走査」で反映します";
        });
    }

    private static FileSystemWatcher? CreateWatcher(string path, bool includeSubdirectories, FileSystemEventHandler changed, Action<bool> failed)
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
            watcher.Error += (_, e) => failed(e.GetException() is InternalBufferOverflowException);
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

    private void OnFolderChanged(string folder, string changed)
    {
        if (IsTemporary(changed) || IsOwnChange || IsMemoChange(changed))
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
        if (IsTemporary(e.FullPath) || IsOwnChange || IsMemoChange(e.FullPath))
            return;
        // 変わったもののフォルダーを走査する（足されたフォルダー・名前を変えたフォルダーはそのフォルダー）。
        // 登録したフォルダーそのもの（全体）は走査しない（20 万件では重い。全体は「再走査」で）
        var isFolder = Directory.Exists(e.FullPath);
        if (isFolder && e.ChangeType == WatcherChangeTypes.Changed)
            return; // フォルダーの更新日時だけ（中身が変わった知らせは別に来る。ここで走査すると、上のフォルダーの全体を読んでしまう）
        var target = isFolder ? e.FullPath : Path.GetDirectoryName(e.FullPath);
        // 名前を変えたフォルダーは、前の名前の作品を外せるよう、入っているフォルダーから見る（登録したフォルダーのすぐ下なら、そのフォルダーだけ）
        if (isFolder && e is RenamedEventArgs && Path.GetDirectoryName(e.FullPath) is { } parent && !string.Equals(parent, Path.TrimEndingDirectorySeparator(rootPath), StringComparison.OrdinalIgnoreCase))
            target = parent;
        if (target is null || !target.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
            return;
        var relative = Path.GetRelativePath(rootPath, target);
        if (relative is "." or "" || relative.StartsWith("..", StringComparison.Ordinal))
            return;
        ScanSoon(rootId, relative);
    }

    /// <summary>
    /// 作品になっていないファイルを自分で変えた（消した・移した・名前を変えた・戻した）あと、少し待ってから、入っているフォルダーを走査する。
    /// 自分の変更は見張りでは拾わないので、作品のフォルダーの中のファイルを変えると、作品の中身（曲の一覧・大きさ）が古いまま残る。
    /// mayBeNew は、そのファイルが新しい作品になりうるとき（入れた・名前を変えた）。それ以外は、作品のフォルダーの中のときだけ走査する。
    /// </summary>
    private async Task NoteLooseChangesAsync(IEnumerable<string> files, bool mayBeNew = false)
    {
        if (!WatchFileChanges)
            return;
        _watchContext ??= SynchronizationContext.Current;
        var folders = files.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Select(LibraryLocationOf)
            .OfType<FolderLocation>().Where(l => l is { RootId: not null, Path.Length: > 0 }).ToList();
        if (folders.Count == 0)
            return;
        if (!mayBeNew)
            folders = await Task.Run(() => folders.Where(l => _library.IsInsideFolderWork(l.RootId!, l.Path)).ToList());
        foreach (var folder in folders)
            ScanSoon(folder.RootId!, folder.Path);
    }

    /// <summary>変わったフォルダーを覚えて、変化が落ち着いたらまとめて走査する。</summary>
    private void ScanSoon(string rootId, string relative)
    {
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
    private bool IsReadingOrWatching => Viewer is not null || Player is { IsVideo: true };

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
