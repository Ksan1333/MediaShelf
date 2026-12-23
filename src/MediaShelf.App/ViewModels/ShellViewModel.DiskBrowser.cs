using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// フォルダー画面は PC のフォルダーをそのまま見る（2026-11-13 ユーザー希望「フォルダではPCのすべてのフォルダを閲覧できる形にしてください。
// メディア形式で自動で整理することもなくフラットにしてほしいです」）。
// 一番上はドライブの一覧。中ではサブフォルダーとファイルを、エクスプローラーと同じく 1 つずつ並べる（作品にまとめない・メディアで絞らない）。
// 隠しファイル・システムのファイルは出さない。中身はフォルダーを開くたびにディスクから読む（ライブラリの DB は見ない）。
// ファイルを開くとアプリの中で見る・再生する（ライブラリの作品ならその作品として開く）。アプリの中で開けない形式は既定のアプリで開く。
public sealed partial class ShellViewModel
{
    /// <summary>フォルダー画面の項目。Ai はライブラリの外のファイルを AI で読んだ結果（今のファイルと同じときだけ。2026-11-22）。</summary>
    private sealed record DiskEntry(string Path, string Name, bool IsFolder, long Size, DateTime ModifiedUtc, string? Detail = null, FileAiResult? Ai = null, double? UsedRatio = null);

    /// <summary>_diskEntries を読んだ場所（null なら次に出すときに読み直す）。</summary>
    private string? _diskPath;

    private IReadOnlyList<DiskEntry> _diskEntries = [];

    /// <summary>読んでいる途中の場所（同じ場所を重ねて読まない）。</summary>
    private string? _diskLoading;

    private int _diskVersion;

    private Task _diskTask = Task.CompletedTask;

    /// <summary>フォルダーの中身を読み終わるまで（テスト・画面の書き出し用）。</summary>
    public Task FolderLoading => _diskTask;

    /// <summary>今のフォルダーのファイルの行（パス → 行。読み込んだサムネイルを使い回す。フォルダーを移ったら作り直す）。</summary>
    private readonly Dictionary<string, WorkRow> _diskRows = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>お気に入り・年齢区分・タグ・拡張子の絞り込みを出すか（フォルダー画面は PC のファイルなので出さない）。</summary>
    public bool ShowWorkFilters => !IsFolderMode;

    /// <summary>今の場所の項目を並べる（読んでいなければ裏で読み、読み終わったら並べ直す）。</summary>
    private void ApplyDisk(string searchKey)
    {
        UiActivity.Mark("ApplyDisk"); // 2026-11-20 フリーズ対策の見張り（フォルダー画面の並べ替え・絞り込み。#3）
        IReadOnlyList<DiskEntry> entries;
        if (_location.RootId is null)
        {
            // 2026-11-20 フリーズ対策 #3: ドライブは裏で読んだ値を出す。読んでいない・古ければ裏で読み直し、変わっていたら並べ直す
            var drives = ReadDrives();
            _listDrives = drives;
            entries = DriveEntries(drives);
            _diskPending = !_drives.HasRead;
            if (!_drivesTask.IsCompleted)
            {
                _diskTask = _drivesTask; // FolderLoading で読み終わりを待てるように
                if (_diskPending)
                    ShowDrivesLoading();
            }
        }
        else if (string.Equals(_diskPath, _location.Path, StringComparison.OrdinalIgnoreCase))
        {
            entries = _diskEntries;
            _diskPending = false;
        }
        else
        {
            entries = [];
            _diskPending = true;
            if (!string.Equals(_diskLoading, _location.Path, StringComparison.OrdinalIgnoreCase))
                _diskTask = LoadDiskAsync(_location.Path);
        }
        var shown = entries.Where(e => searchKey.Length == 0 || SearchKeys.Normalize(e.Name).Contains(searchKey, StringComparison.Ordinal)).ToList();
        // ドライブの一覧はドライブ文字の順（C: から）
        var folders = shown.Where(e => e.IsFolder).Select(DiskFolder);
        _folders = (_location.RootId is null ? folders : SortFolders(folders)).ToList();
        var policy = DiskPolicy();
        _filtered = Sort(shown.Where(e => !e.IsFolder).Select(e => DiskRow(e, policy)));
        UpdateBreadcrumbs();
    }

    /// <summary>開いているフォルダーのファイルの行の設定（登録したフォルダーの中なら、フォルダーの年齢区分を受け継ぐ。ぼかしの設定が効くように）。</summary>
    private FolderPolicy DiskPolicy() =>
        _location.IsDisk && LibraryLocationOf(_location.Path) is { RootId: { } rootId, Path: var path } ? _policies.Resolve(rootId, path) : FolderPolicy.Default;

    /// <summary>
    /// 今のフォルダーのファイルの行に、ライブラリの作品の値（年齢区分・タグ）と AI で読んだ結果を出し直す（行はそのまま。一覧も並べ直さない。2026-11-22）。
    /// </summary>
    private void RefreshDiskRowValues()
    {
        if (!IsFolderMode || !_location.IsDisk || !string.Equals(_diskPath, _location.Path, StringComparison.OrdinalIgnoreCase))
            return;
        var policy = DiskPolicy();
        foreach (var entry in _diskEntries)
        {
            if (!entry.IsFolder && _diskRows.ContainsKey(entry.Path))
                DiskRow(entry, policy);
        }
    }

    /// <summary>フォルダーの中身を裏で読む。読めなければ（アクセスが拒否された・なくなった）状態欄で知らせる。</summary>
    private async Task LoadDiskAsync(string path)
    {
        var version = ++_diskVersion;
        _diskLoading = path;
        try
        {
            using var loading = BeginLoading($"「{DiskName(path)}」を読み込んでいます…");
            // 2026-11-22: 初めて開くときに、ライブラリの外のファイルの AI の結果があるフォルダーも読む（フォルダーの右クリックの「外す」に使う）
            var readFolders = !_fileAiFoldersRead;
            var (entries, error, aiFolders) = await Task.Run(() =>
            {
                var (entries, error) = ReadFolder(path);
                return (entries, error, readFolders ? ReadFileAiFolders() : null);
            });
            if (aiFolders is not null)
                (_fileAiFolders, _fileAiFoldersRead) = (aiFolders, true);
            if (version != _diskVersion || !IsFolderMode || !string.Equals(_location.Path, path, StringComparison.OrdinalIgnoreCase))
                return;
            if (!string.Equals(_diskPath, path, StringComparison.OrdinalIgnoreCase))
                _diskRows.Clear();
            (_diskEntries, _diskPath) = (entries, path);
            if (error is not null)
                StatusText = error;
            else
            {
                RememberRecentFolder(path);
                SyncDiskTree(path, entries.Where(e => e.IsFolder).Select(e => (e.Path, e.Name))); // 2026-11-24: 左のツリーの同じフォルダーの行も
            }
            ApplyFilter();
        }
        finally
        {
            if (version == _diskVersion)
                _diskLoading = null;
        }
    }

    /// <summary>開いているフォルダーを読み直す（F5・「最新の状態にする」）。</summary>
    [RelayCommand]
    private void ReloadFolder()
    {
        if (!IsFolderMode)
            return;
        _diskPath = null;
        _diskLoading = null;
        ApplyFilter();
        _ = RefreshDiskTreeAsync(); // 2026-11-24: 左のツリーも読み直す（F5・作った・消した・移したあと）
    }

    /// <summary>
    /// 開いているフォルダーを、今の一覧を出したまま読み直す（2026-11-20: 移した・戻したあと）。ReloadFolder と違って一覧を空にしないので、
    /// ビューアの左の一覧・スクロールの位置が飛ばない。
    /// </summary>
    private async Task RereadFolderAsync()
    {
        var path = _location.Path;
        if (!IsFolderMode || _location.RootId is null || !string.Equals(_diskPath, path, StringComparison.OrdinalIgnoreCase))
        {
            ReloadFolder();
            return;
        }
        var version = ++_diskVersion;
        var (entries, _) = await Task.Run(() => ReadFolder(path));
        if (version != _diskVersion || !IsFolderMode || !string.Equals(_location.Path, path, StringComparison.OrdinalIgnoreCase))
            return;
        _diskEntries = entries;
        ApplyFilter();
        await RefreshDiskTreeAsync(); // 2026-11-24: 作った・消した・移したフォルダーを左のツリーにも出す
    }

    /// <summary>消した・移したファイルを、ディスクを読み直さずに今の一覧から外す（2026-11-20 ユーザー指摘「削除したのにギャラリーで残留したまま」）。</summary>
    private void ForgetDiskPaths(IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0 || _diskPath is null)
            return;
        var gone = new HashSet<string>(paths.Select(p => Path.TrimEndingDirectorySeparator(p)), StringComparer.OrdinalIgnoreCase);
        var kept = _diskEntries.Where(e => !gone.Contains(e.Path)).ToList();
        if (kept.Count == _diskEntries.Count)
            return;
        _diskEntries = kept;
        foreach (var path in gone)
            _diskRows.Remove(path);
        ++_diskVersion; // 読み込み途中の古い一覧で戻さない
        _diskLoading = null;
    }

    // ---- フォルダー画面のファイルとライブラリの作品（2026-11-20）----
    // フォルダー画面の一覧はディスクのファイルのまま（ファイル名・ファイルの右クリック）。ライブラリの 1 つのファイルの作品は、
    // 開く・ビューアの左の一覧・消す・移す・名前の変更でその作品として扱う（タグ・お気に入り・続きの位置を保ち、ほかの画面の一覧からもすぐ外す）。

    private Dictionary<string, WorkSummary>? _diskWorks;
    private IReadOnlyList<WorkSummary>? _diskWorksOf;
    private string? _diskWorksPath;

    /// <summary>開いているフォルダーの直下にある、ライブラリの 1 つのファイルの作品（フルパス → 作品）。作品の一覧か場所が変わったら作り直す。</summary>
    private IReadOnlyDictionary<string, WorkSummary> DiskWorks()
    {
        var path = _location.Path;
        if (_diskWorks is { } cached && ReferenceEquals(_diskWorksOf, _allWorks) && string.Equals(_diskWorksPath, path, StringComparison.OrdinalIgnoreCase))
            return cached;
        var map = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        if (_location.IsDisk && LibraryLocationOf(path) is { RootId: { } rootId, Path: var folder }
            && _roots.FirstOrDefault(r => r.Root.Id == rootId) is { State: RootState.Online, CurrentPath: { } rootPath })
        {
            var prefix = folder.Length == 0 ? "" : folder + "\\";
            foreach (var work in _allWorks)
            {
                if (work.RootId != rootId || work.Unit != WorkUnit.File || !work.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || work.SourcePath.IndexOf('\\', prefix.Length) >= 0)
                    continue;
                map[Path.Combine(rootPath, work.SourcePath)] = work;
            }
        }
        (_diskWorks, _diskWorksOf, _diskWorksPath) = (map, _allWorks, path);
        return map;
    }

    /// <summary>フォルダー画面のファイルの行が、ライブラリの 1 つのファイルの作品なら、その作品の行（なければ null）。</summary>
    private WorkRow? LibraryRowOf(WorkRow row) =>
        IsFolderMode && IsLoose(row.Work) && row.Work.Unit == WorkUnit.File && DiskWorks().TryGetValue(row.Work.SourcePath, out var work) ? RowFor(work) : null;

    /// <summary>今のフォルダーのファイルの行のうち、ライブラリでその作品（ID）に当たる行（一覧の並び。作品を変えたあとの選び直しに使う。2026-11-22）。</summary>
    private List<WorkRow> DiskRowsOfWorks(IReadOnlyCollection<string> ids)
    {
        var paths = DiskWorks().Where(p => ids.Contains(p.Value.Id)).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return paths.Count == 0 ? [] : [.. Works.Where(w => IsLoose(w.Work) && paths.Contains(w.Work.SourcePath))];
    }

    /// <summary>
    /// 行が一覧に出ている形（フォルダー画面では、ライブラリの作品の行・開くときに作ったファイルの行を、一覧のそのファイルの行にする）。
    /// ビューアを閉じたときに一覧で選ぶ行。
    /// </summary>
    private WorkRow GalleryRowOf(WorkRow row)
    {
        if (!IsFolderMode)
            return row;
        var path = IsLoose(row.Work) ? row.Work.SourcePath : RootPathOf(row) is { } rootPath ? Path.Combine(rootPath, row.Work.SourcePath) : null;
        return path is not null && _diskRows.TryGetValue(path, out var disk) ? disk : row;
    }

    /// <summary>
    /// ビューアの左の一覧・画像の前後・次の作品の元にする今の一覧（ギャラリーと同じ並び）。フォルダー画面では、ライブラリの作品のファイルをその作品の行にする
    /// （2026-11-20 ユーザー指摘「ギャラリーの並びとビュワーの一覧の並びが一致しない」: 前は同じ投稿・同じフォルダーの画像を名前順に並べていた）。
    /// </summary>
    private IReadOnlyList<WorkRow> ViewedSource => IsFolderMode ? [.. ShownWorks.Select(r => LibraryRowOf(r) ?? r)] : ShownWorks;

    /// <summary>
    /// 使えるドライブ（名前と空きを添える）。2026-11-20 フリーズ対策 #3: 画面のスレッドではドライブに問い合わせず、裏で読んだ値（DriveCache）を使う
    /// （前はここで名前・空きを問い合わせていて、止まっている HDD が回り出すまで画面が止まっていた。見張りの記録で最長 8.94 秒）。
    /// まだ読んでいない・読んでから 30 秒たったら裏で読み直し、変わっていたら出しているドライブの一覧・左のツリー・場所の帯を作り直す。
    /// </summary>
    private IReadOnlyList<DriveSnapshot> ReadDrives()
    {
        UiActivity.Mark("ReadDrives"); // 2026-11-20 フリーズ対策の見張り（裏で読んだ値を使う。読み直しは裏で。#3）
        if (!_drives.InBackground)
        {
            if (_drives.IsStale)
                _ = _drives.RefreshAsync(); // テスト・見本の画面: ここで読み、読んだ値をそのまま使う（並べ直さない）
        }
        else if (_drives.IsStale || _drives.IsReading)
            _ = RefreshDrivesAsync(); // 古ければ裏で読み直す。ほかで読んでいる途中（起動したときの読み込みなど）なら、読み終わるのを待って出し直す
        return _drives.Drives;
    }

    /// <summary>
    /// フォルダー画面に出す中身をまだ読み終えていない（ドライブを一度も読み終えていない・開いたフォルダーを読んでいる途中）。
    /// その間は「条件に合う作品はありません」も「0 ファイル」も出さない（2026-11-20 フリーズ対策 #3）。
    /// </summary>
    private bool _diskPending;

    private IDisposable? _drivesLoading;

    /// <summary>
    /// ドライブを一度も読み終えていないうちにドライブの一覧を出したら、読み終わるまで「ドライブを読み込んでいます…」と出す
    /// （読み直している途中（_drivesTask）だけ呼ぶ。読み直しの終わりで閉じる）。
    /// </summary>
    private void ShowDrivesLoading() => _drivesLoading ??= BeginLoading("ドライブを読み込んでいます…");

    /// <summary>ドライブの一覧の行（名前と空きを添える）。</summary>
    private static List<DiskEntry> DriveEntries(IEnumerable<DriveSnapshot> drives) =>
        [.. drives.Select(d => new DiskEntry(d.Root, d.Label, true, d.TotalBytes, DateTime.MinValue,
            $"空き {WorkRow.FormatSize(d.FreeBytes)} / {WorkRow.FormatSize(d.TotalBytes)}", UsedRatio: d.TotalBytes > 0 ? Math.Clamp(1 - (double)d.FreeBytes / d.TotalBytes, 0, 1) : null))];

    /// <summary>この窓のドライブの一覧・左のツリーを作ったときのドライブ（読み直した値と比べて、変わっていたら作り直す）。</summary>
    private IReadOnlyList<DriveSnapshot>? _listDrives, _treeDrives;

    /// <summary>ドライブを読み直している途中（終わったら完了）。</summary>
    private Task _drivesTask = Task.CompletedTask;

    /// <summary>ドライブを読み終わるまで（テスト用）。</summary>
    public Task DrivesLoading => _drivesTask;

    /// <summary>
    /// ドライブを裏で読み直し（ほかで読んでいる途中ならそれを待ち）、変わっていたら、出しているドライブの一覧・左のツリーの「PC」・場所の帯を作り直す
    /// （分けた窓とは読んだ値を分け合うので、読む前の値ではなく、この窓でそれぞれを作ったときの値と比べる）。
    /// </summary>
    private Task RefreshDrivesAsync()
    {
        if (!_drivesTask.IsCompleted)
            return _drivesTask;
        return _drivesTask = Run();

        async Task Run()
        {
            try
            {
                do
                    await _drives.RefreshAsync();
                while (_drives.IsStale); // 読んでいる間に抜き差しがあった（読み落としたかもしれない）ら、もう一度読む
                ShowDrives();
            }
            finally
            {
                _drivesLoading?.Dispose(); // ShowDrivesLoading で出した「ドライブを読み込んでいます…」
                _drivesLoading = null;
            }
        }
    }

    /// <summary>読んだドライブを画面に出す（それぞれを作ったときの値と比べて、変わったところだけ）。</summary>
    private void ShowDrives()
    {
        var now = _drives.Drives;
        // ドライブの一覧（空きも出すので、空きが変わっただけでも並べ直す。数件なのですぐ終わる）。読み終える前に出していたら、必ず出し直す
        if (IsFolderMode && _location.RootId is null && (_diskPending || _listDrives is null || !now.SequenceEqual(_listDrives)))
            ApplyFilter();
        // 左のツリーの「PC」（抜き差し・名前の変更。空きだけなら作り直さない。開いた枝が閉じるため）
        if (_diskTree is not null && _treeDrives is not null && !SameDriveNames(now, _treeDrives))
            ResetDiskTree();
        // 場所の帯のドライブの名前（帯の 2 つめ）だけを直す（UpdateBreadcrumbs は開いたフォルダーを読み直すので呼ばない）
        if (IsFolderMode && _location.IsDisk && Breadcrumbs is [var top, var drive, ..]
            && DriveLabel(drive.Location.Path) is var label && label != drive.Label)
        {
            Breadcrumbs = [top, drive with { Label = label }, .. Breadcrumbs.Skip(2)];
            UpdateTabTitle();
        }
    }

    private static bool SameDriveNames(IReadOnlyList<DriveSnapshot> a, IReadOnlyList<DriveSnapshot> b) =>
        a.Select(d => (d.Root, d.Label)).SequenceEqual(b.Select(d => (d.Root, d.Label)));

    /// <summary>
    /// ドライブの抜き差しがあった（画面が WM_DEVICECHANGE を受けたら呼ぶ）。フォルダー画面を出していれば、すぐ裏で読み直す。
    /// 出していなければ、次にドライブを使うときに読み直す。
    /// </summary>
    public void OnDrivesChanged()
    {
        _drives.Invalidate();
        CheckAwayDisks(starting: false);
        _fileAiFoldersRead = false; // AI の結果があるフォルダーは、ドライブ文字が変わるかもしれないので、次にフォルダーを開いたときに読み直す
        if (IsFolderMode || _diskTree is not null)
            _ = RefreshDrivesAsync();
    }

    /// <summary>ドライブの名前（「MAIN (E:)」。名前がなければ「ローカル ディスク (C:)」）。裏で読んだ値で、まだ読んでいなければドライブ文字だけ（問い合わせない）。</summary>
    private string DriveLabel(string root) => _drives.LabelOf(root);

    /// <summary>パスの表示名（ドライブの一番上ならドライブの名前）。</summary>
    private string DiskName(string path) =>
        Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } name ? name : DriveLabel(path);

    /// <summary>フォルダーの直下（隠し・システムのものは除く。裏のスレッドで呼ぶ）。</summary>
    private (IReadOnlyList<DiskEntry> Entries, string? Error) ReadFolder(string path)
    {
        var entries = new List<DiskEntry>();
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
            var locked = _library.LockedFiles();
            foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
            {
                if (!locked.Contains(info.FullName)) // 鍵のかかったコレクションの作品
                    entries.Add(new DiskEntry(info.FullName, info.Name, info is DirectoryInfo, info is FileInfo file ? file.Length : 0, info.LastWriteTimeUtc));
            }
            // 2026-11-22: ライブラリの外のファイルを AI で読んだ結果（読んだあとに変わっていないファイルだけ。年齢区分の札・ぼかし・タグに出す）
            if (ReadFileAiIn(path) is { Count: > 0 } ai)
                entries = [.. entries.Select(e => e.IsFolder ? e : e with { Ai = MatchingAi(ai, e.Path, e.Size, e.ModifiedUtc) })];
            // 2026-11-20 ユーザー指摘「ギャラリーの名前での並び順などがエクスプローラーの並び方と一致しない」: 読んだ順（NTFS の順。「10」が「2」より先）のままにせず、
            // エクスプローラーと同じ名前の順にしておく（ファイルの行の並べ替えは、名前順ならこの順のまま、ほかの基準でも同じ値ならこの順）
            return (ExplorerOrder.Sort(entries, e => e.Name), null);
        }
        catch (UnauthorizedAccessException)
        {
            return (entries, $"「{DiskName(path)}」を開けません（アクセスが拒否されました）");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or System.Security.SecurityException)
        {
            return (entries, $"「{DiskName(path)}」を開けません: {ex.Message}");
        }
    }

    /// <summary>フォルダーの直下のファイルの AI の結果（裏のスレッドで。DB を読めなければ出さない）。</summary>
    private IReadOnlyDictionary<string, FileAiResult> ReadFileAiIn(string path)
    {
        try
        {
            return _library.GetFileAiResultsIn(path);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return new Dictionary<string, FileAiResult>();
        }
    }

    /// <summary>AI の結果があるフォルダー（裏のスレッドで。DB を読めなければ空）。</summary>
    private IReadOnlySet<string> ReadFileAiFolders()
    {
        try
        {
            return _library.GetFileAiFolders();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private FolderItem DiskFolder(DiskEntry entry)
    {
        var library = LibraryLocationOf(entry.Path);
        var detail = entry.Detail ?? entry.ModifiedUtc.ToLocalTime().ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture);
        if (library is not { RootId: { } rootId, Path: var path })
            return new FolderItem(FolderLocation.OnDisk(entry.Path), entry.Name, 0, entry.Size) { Detail = detail, ModifiedUtc = entry.ModifiedUtc, Formats = FolderFormatList, UsedRatio = entry.UsedRatio, CoversRequested = RequestFolderCovers };
        return new FolderItem(FolderLocation.OnDisk(entry.Path), entry.Name, 0, entry.Size, _policies.Resolve(rootId, path), _policies.Own(rootId, path))
        {
            Detail = detail,
            ModifiedUtc = entry.ModifiedUtc,
            LibraryLocation = library,
            UsedRatio = entry.UsedRatio,
            CoversRequested = RequestFolderCovers,
            InheritedPolicy = path.Length == 0 ? FolderPolicy.Default : _policies.Resolve(rootId, Path.GetDirectoryName(path) ?? ""),
            Formats = FolderFormatList,
        };
    }

    /// <summary>
    /// ファイルの行（ライブラリの外のファイルと同じく DB にはない。サムネイルはパスと更新日時で作る）。2026-11-22: ライブラリの 1 つのファイルの作品なら
    /// その作品の年齢区分（手で決めた・AI）とタグを、ライブラリの外のファイルなら AI で読んだ結果を添える（年齢区分の札・ぼかし・リストのタグ）。
    /// 年齢区分・タグ・フォルダーの設定だけが変わったときは、行をそのまま差し替える（サムネイル・選択はそのまま）。
    /// </summary>
    private WorkRow DiskRow(DiskEntry entry, FolderPolicy policy)
    {
        var work = DiskWork(entry, policy);
        if (_diskRows.TryGetValue(entry.Path, out var cached) && cached.Work.SizeBytes == entry.Size && cached.Work.UpdatedAt == entry.ModifiedUtc)
        {
            if (!SameRatingAndTags(cached.Work, work))
            {
                cached.Replace(work);
                cached.IsBlurred = ShouldBlur(work);
            }
            return cached;
        }
        Action<WorkRow>? request = _thumbnails is null ? null : r => _ = LoadThumbnailAsync(r);
        var row = new WorkRow(work, Path.GetPathRoot(entry.Path)?.TrimEnd('\\') ?? "", RootState.Online, request, _thumbnailBudget);
        (row.IsBlurred, row.BlurRadius) = (ShouldBlur(work), BlurRadius);
        _diskRows[entry.Path] = row;
        return row;
    }

    /// <summary>ファイルの行の作品（DB にはない作品。DiskRow）。</summary>
    private WorkSummary DiskWork(DiskEntry entry, FolderPolicy policy)
    {
        var library = DiskWorks().GetValueOrDefault(entry.Path);
        var ai = library is null ? entry.Ai : null;
        return LooseFileWork(entry.Path, entry.Name, entry.Size, entry.ModifiedUtc) with
        {
            AgeRating = library?.AgeRating ?? AgeRating.Unrated,
            Policy = policy,
            AgeRatingIsManual = library?.AgeRatingIsManual ?? false,
            AiAgeRating = library is not null ? library.AiAgeRating : ai?.Rating,
            SiteAgeRating = library?.SiteAgeRating,
            Rating = library?.Rating ?? 0,
            ColorLabel = library?.ColorLabel ?? ColorLabel.None,
            Tags = library?.Tags ?? (ai is null ? [] : [.. ai.Tags.Select(t => t.Name).Order(StringComparer.Ordinal)]),
            HasAiTags = library?.HasAiTags ?? ai is { Tags.Count: > 0 },
        };
    }

    /// <summary>PC のファイルを、DB にない作品にする（フォルダー画面のファイルの行・フォルダーの中から AI で読むファイル）。</summary>
    private static WorkSummary LooseFileWork(string path, string name, long size, DateTime modifiedUtc) =>
        new(LooseRootId + path, LooseRootId, path, WorkUnit.File, KindOfFile(name), name, AgeRating.Unrated, false, null, Availability.Online, size, modifiedUtc)
        {
            CreatedAt = modifiedUtc,
            ModifiedAt = modifiedUtc,
        };

    /// <summary>行に出す年齢区分・タグ・フォルダーの設定が同じか（違えば行を差し替える）。</summary>
    private static bool SameRatingAndTags(WorkSummary a, WorkSummary b) =>
        a.Policy == b.Policy && a.AgeRating == b.AgeRating && a.AgeRatingIsManual == b.AgeRatingIsManual && a.AiAgeRating == b.AiAgeRating && a.SiteAgeRating == b.SiteAgeRating
        && a.HasAiTags == b.HasAiTags && a.Rating == b.Rating && a.ColorLabel == b.ColorLabel && a.Tags.SequenceEqual(b.Tags, StringComparer.Ordinal);

    /// <summary>ファイルの種類（拡張子で決める。中身は読まない）。</summary>
    private static MediaKind KindOfFile(string name) => FileClassifier.Classify(name) switch
    {
        FileCategory.Image => MediaKind.Image,
        FileCategory.Video => MediaKind.Video,
        FileCategory.Audio => MediaKind.Audio,
        FileCategory.Archive or FileCategory.Pdf => MediaKind.Manga,
        FileCategory.Executable or FileCategory.Flash => MediaKind.Game,
        _ => MediaKind.Mixed,
    };

    /// <summary>PC のパスが登録したフォルダー（ルート）の中にあれば、ライブラリでの場所（なければ null）。</summary>
    private FolderLocation? LibraryLocationOf(string path)
    {
        var full = path.TrimEnd('\\');
        foreach (var root in _roots)
        {
            if (root.CurrentPath is not { Length: > 0 } rootPath)
                continue;
            var top = rootPath.TrimEnd('\\');
            if (string.Equals(full, top, StringComparison.OrdinalIgnoreCase))
                return new FolderLocation(root.Root.Id, "");
            if (full.StartsWith(top + "\\", StringComparison.OrdinalIgnoreCase))
                return new FolderLocation(root.Root.Id, full[(top.Length + 1)..]);
        }
        return null;
    }

    /// <summary>
    /// フォルダー画面のファイルを開く。ライブラリでそのファイルが 1 つの作品なら作品として開き（続きから・最後に開いた日を残す）、
    /// そうでなければファイルとして開く。左の一覧・前後の送りは、どちらも一覧の並び（ViewedSource）。
    /// </summary>
    private async Task OpenDiskFileAsync(WorkRow row)
    {
        // 2026-11-20 ユーザー指摘「ギャラリーの並びとビュワーの一覧の並びが一致しない」: 左の一覧・前後の送りはこの一覧の並び（ViewedSource）のまま。
        // 前はエクスプローラーから開いたときと同じく、同じ投稿・同じフォルダーの画像や動画を名前順に並べ直していた
        if (LibraryRowOf(row) is { } work)
        {
            await OpenAsync(work);
            return;
        }
        if (IsImageFile(row.Work))
        {
            OpenImages(row); // 一覧の画像（ライブラリの作品の画像も）を一覧の並びで前後へ送る
            return;
        }
        if (WorkContentsViewModel.IsTextFile(row.Work.SourcePath))
        {
            await ShowTextAsync(row.Work.SourcePath);
            return;
        }
        using var loading = BeginLoading($"「{row.Title}」を開いています…");
        await OpenLooseRowAsync(row);
    }

    /// <summary>フォルダー画面で選んでいるファイル（右クリック・F2・Delete の相手）。</summary>
    private IReadOnlyList<WorkRow> DiskTargets(WorkRow? row)
    {
        var selected = Items.OfType<WorkRow>().Where(r => r.IsSelected && IsLoose(r.Work)).ToList();
        if (row is not null && IsLoose(row.Work) && !selected.Contains(row))
            return [row];
        return selected.Count > 0 ? selected : row is not null && IsLoose(row.Work) ? [row] : [];
    }

    /// <summary>
    /// フォルダー画面のファイルの右クリック・キーの操作（エクスプローラーから開いたファイルと同じ操作）。
    /// 名前を変えた・消したあとはフォルダーを読み直す。
    /// </summary>
    [RelayCommand]
    private async Task DiskFileActionAsync(string? action)
    {
        if (action is null || DiskTargets(SelectedItem as WorkRow) is not { Count: > 0 } targets)
            return;
        // 2026-11-22: ギャラリーと並べた左のギャラリーから。見ている作品なら、ビューアの帯と同じく先に次の作品を開いてから変える（開いているファイルを放す）。
        // 見ているファイルの入ったフォルダーを変えるときは、ビューアを閉じる
        var beside = IsBesideViewer;
        if (beside && action is "delete" or "rename")
            foreach (var folder in targets.Where(t => t.Work.Unit != WorkUnit.File))
                CloseViewedInside(folder.Work.SourcePath);
        switch (action)
        {
            case "delete":
                // 2026-11-20 ユーザー指摘「整理画面と同じような操作感にしてほしい」: 確認なしでごみ箱へ移し（Ctrl+Z で戻せる）、すぐ一覧から外して同じ位置の項目を選ぶ。
                // ライブラリの作品のファイルは作品として消す（ほかの画面の一覧からも外し、戻すとタグなども戻る）
                var next = FirstIndexOf(targets.Select(t => t.Work.Id).ToHashSet());
                if (beside)
                {
                    await ChangeBesideViewerAsync([.. targets.Select(t => LibraryRowOf(t) ?? t)], PrepareDeleteAsync);
                    SelectNextAfterRemoval(next);
                }
                else if (await PrepareDeleteAsync([.. targets.Select(t => LibraryRowOf(t) ?? t)]) is { } change)
                {
                    await change.Run();
                    SelectNextAfterRemoval(next);
                }
                return;
            case "rename" when targets is [var single] && LibraryRowOf(single) is { } work:
                // ライブラリの作品は作品として名前を変える（タグ・お気に入り・続きの位置を保つ）
                if (!CanEditFiles(work))
                    return;
                if (beside)
                {
                    await RenameViewedAsync(work);
                    RebindViewedRows();
                    await RereadFolderAsync();
                }
                else if (AskRename(work) is { } name)
                {
                    await ApplyRenameAsync(work, name);
                    await RereadFolderAsync();
                }
                return;
        }
        await LooseActionAsync(action, targets);
        if (action is "rename")
            await RereadFolderAsync();
    }

    public bool IsDiskSingle => DiskTargets(SelectedItem as WorkRow).Count == 1;
}
