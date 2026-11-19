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

    /// <summary>使えるドライブ（名前と空きを添える）。</summary>
    private static List<DiskEntry> ReadDrives()
    {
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
    /// そうでなければファイルとして開く（画像は同じフォルダーの画像を並べて前後へ送れる）。
    /// </summary>
    private async Task OpenDiskFileAsync(WorkRow row)
    {
        var path = row.Work.SourcePath;
        if (LibraryService.FindWorkByPath(path, _allWorks, _roots) is { } work
            && RootPathOf(work) is { } rootPath
            && string.Equals(Path.Combine(rootPath, work.SourcePath).TrimEnd('\\'), path, StringComparison.OrdinalIgnoreCase))
        {
            await OpenFileAsync(path);
            return;
        }
        using var loading = BeginLoading($"「{row.Title}」を開いています…");
        await OpenLooseAsync(path, row.Title, withSiblings: true);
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
        await LooseActionAsync(action, targets);
        if (action is "rename" or "delete" or "permanent")
            ReloadFolder();
    }

    /// <summary>右クリックの先頭に出す、フォルダー画面の操作の相手。</summary>
    public string DiskTargetText => DiskTargets(SelectedItem as WorkRow) switch
    {
        [var single] => single.Title,
        var targets => $"{targets.Count:N0} 個の項目を選択中",
    };

    public bool IsDiskSingle => DiskTargets(SelectedItem as WorkRow).Count == 1;
}
