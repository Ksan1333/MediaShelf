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
    private sealed record DiskEntry(string Path, string Name, bool IsFolder, long Size, DateTime ModifiedUtc, string? Detail = null);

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
            entries = ReadDrives();
        }
        else if (string.Equals(_diskPath, _location.Path, StringComparison.OrdinalIgnoreCase))
        {
            entries = _diskEntries;
        }
        else
        {
            entries = [];
            if (!string.Equals(_diskLoading, _location.Path, StringComparison.OrdinalIgnoreCase))
                _diskTask = LoadDiskAsync(_location.Path);
        }
        var shown = entries.Where(e => searchKey.Length == 0 || SearchKeys.Normalize(e.Name).Contains(searchKey, StringComparison.Ordinal)).ToList();
        // ドライブの一覧はドライブ文字の順（C: から）
        var folders = shown.Where(e => e.IsFolder).Select(DiskFolder);
        _folders = (_location.RootId is null ? folders : SortFolders(folders)).ToList();
        // 登録したフォルダーの中なら、フォルダーの年齢区分を受け継ぐ（ぼかしの設定が効くように）
        var policy = _location.IsDisk && LibraryLocationOf(_location.Path) is { RootId: { } rootId, Path: var path } ? _policies.Resolve(rootId, path) : FolderPolicy.Default;
        _filtered = Sort(shown.Where(e => !e.IsFolder).Select(e => DiskRow(e, policy)));
        UpdateBreadcrumbs();
    }

    /// <summary>フォルダーの中身を裏で読む。読めなければ（アクセスが拒否された・なくなった）状態欄で知らせる。</summary>
    private async Task LoadDiskAsync(string path)
    {
        var version = ++_diskVersion;
        _diskLoading = path;
        try
        {
            using var loading = BeginLoading($"「{DiskName(path)}」を読み込んでいます…");
            var (entries, error) = await Task.Run(() => ReadFolder(path));
            if (version != _diskVersion || !IsFolderMode || !string.Equals(_location.Path, path, StringComparison.OrdinalIgnoreCase))
                return;
            if (!string.Equals(_diskPath, path, StringComparison.OrdinalIgnoreCase))
                _diskRows.Clear();
            (_diskEntries, _diskPath) = (entries, path);
            if (error is not null)
                StatusText = error;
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

    /// <summary>使えるドライブ（名前と空きを添える）。</summary>
    private static List<DiskEntry> ReadDrives()
    {
        UiActivity.Mark("ReadDrives"); // 2026-11-20 フリーズ対策の見張り（止まっている HDD は回り出すまで返らない。#3）
        var drives = new List<DiskEntry>();
        foreach (var drive in DriveInfo.GetDrives().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is DriveType.CDRom or DriveType.NoRootDirectory or DriveType.Unknown)
                    continue;
                var root = drive.RootDirectory.FullName;
                var detail = $"空き {WorkRow.FormatSize(drive.TotalFreeSpace)} / {WorkRow.FormatSize(drive.TotalSize)}";
                drives.Add(new DiskEntry(root, DriveLabel(root), true, drive.TotalSize, DateTime.MinValue, detail));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return drives;
    }

    /// <summary>ドライブの名前（「MAIN (E:)」。名前がなければ「ローカル ディスク (C:)」）。</summary>
    private static string DriveLabel(string root)
    {
        var letter = root.TrimEnd('\\');
        try
        {
            var label = new DriveInfo(root).VolumeLabel;
            return $"{(string.IsNullOrWhiteSpace(label) ? "ローカル ディスク" : label)} ({letter})";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return letter;
        }
    }

    /// <summary>パスの表示名（ドライブの一番上ならドライブの名前）。</summary>
    private static string DiskName(string path) =>
        Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } name ? name : DriveLabel(path);

    /// <summary>フォルダーの直下（隠し・システムのものは除く）。</summary>
    private static (IReadOnlyList<DiskEntry> Entries, string? Error) ReadFolder(string path)
    {
        var entries = new List<DiskEntry>();
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
            foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
                entries.Add(new DiskEntry(info.FullName, info.Name, info is DirectoryInfo, info is FileInfo file ? file.Length : 0, info.LastWriteTimeUtc));
            return (entries, null);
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

    private FolderItem DiskFolder(DiskEntry entry)
    {
        var library = LibraryLocationOf(entry.Path);
        var detail = entry.Detail ?? entry.ModifiedUtc.ToLocalTime().ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture);
        if (library is not { RootId: { } rootId, Path: var path })
            return new FolderItem(FolderLocation.OnDisk(entry.Path), entry.Name, 0, entry.Size) { Detail = detail, Formats = FolderFormatList };
        return new FolderItem(FolderLocation.OnDisk(entry.Path), entry.Name, 0, entry.Size, _policies.Resolve(rootId, path), _policies.Own(rootId, path))
        {
            Detail = detail,
            LibraryLocation = library,
            InheritedPolicy = path.Length == 0 ? FolderPolicy.Default : _policies.Resolve(rootId, Path.GetDirectoryName(path) ?? ""),
            Formats = FolderFormatList,
        };
    }

    /// <summary>ファイルの行（ライブラリの外のファイルと同じく DB にはない。サムネイルはパスと更新日時で作る）。</summary>
    private WorkRow DiskRow(DiskEntry entry, FolderPolicy policy)
    {
        if (_diskRows.TryGetValue(entry.Path, out var cached) && cached.Work.SizeBytes == entry.Size && cached.Work.UpdatedAt == entry.ModifiedUtc
            && cached.Work.Policy == policy)
            return cached;
        var work = new WorkSummary(LooseRootId + entry.Path, LooseRootId, entry.Path, WorkUnit.File, KindOfFile(entry.Name), entry.Name,
            AgeRating.Unrated, false, null, Availability.Online, entry.Size, entry.ModifiedUtc)
        {
            CreatedAt = entry.ModifiedUtc,
            ModifiedAt = entry.ModifiedUtc,
            Policy = policy,
        };
        Action<WorkRow>? request = _thumbnails is null ? null : r => _ = LoadThumbnailAsync(r);
        var row = new WorkRow(work, Path.GetPathRoot(entry.Path)?.TrimEnd('\\') ?? "", RootState.Online, request, _thumbnailBudget);
        (row.IsBlurred, row.BlurRadius) = (ShouldBlur(work), BlurRadius);
        _diskRows[entry.Path] = row;
        return row;
    }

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
        switch (action)
        {
            case "delete":
                // 2026-11-20 ユーザー指摘「整理画面と同じような操作感にしてほしい」: 確認なしでごみ箱へ移し（Ctrl+Z で戻せる）、すぐ一覧から外して同じ位置の項目を選ぶ。
                // ライブラリの作品のファイルは作品として消す（ほかの画面の一覧からも外し、戻すとタグなども戻る）
                var next = FirstIndexOf(targets.Select(t => t.Work.Id).ToHashSet());
                if (await PrepareDeleteAsync([.. targets.Select(t => LibraryRowOf(t) ?? t)]) is { } change)
                {
                    await change.Run();
                    SelectNextAfterRemoval(next);
                }
                return;
            case "permanent" when targets.Select(LibraryRowOf).OfType<WorkRow>().ToList() is { Count: > 0 } works:
                // ライブラリの作品は作品として消す（DB からも外す）。ほかのファイルはファイルとして消す
                if (await PreparePermanentDeleteAsync(works) is { } permanent)
                    await permanent.Run();
                if (targets.Where(t => LibraryRowOf(t) is null).ToList() is { Count: > 0 } rest)
                    await LooseActionAsync(action, rest);
                return;
            case "rename" when targets is [var single] && LibraryRowOf(single) is { } work:
                // ライブラリの作品は作品として名前を変える（タグ・お気に入り・続きの位置を保つ）
                if (CanEditFiles(work) && AskRename(work) is { } name)
                {
                    await ApplyRenameAsync(work, name);
                    await RereadFolderAsync();
                }
                return;
        }
        await LooseActionAsync(action, targets);
        if (action is "rename" or "permanent")
            await RereadFolderAsync();
    }

    /// <summary>右クリックの先頭に出す、フォルダー画面の操作の相手。</summary>
    public string DiskTargetText => DiskTargets(SelectedItem as WorkRow) switch
    {
        [var single] => single.Title,
        var targets => $"{targets.Count:N0} 個の項目を選択中",
    };

    public bool IsDiskSingle => DiskTargets(SelectedItem as WorkRow).Count == 1;
}
