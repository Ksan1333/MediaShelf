using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.App.Services;
using MediaShelf.Scanning;

namespace MediaShelf.App.ViewModels;

// ---- フォルダーのカードにのぞかせる絵（2026-12-16。Views/FolderArt） ----
// 画面に出たフォルダーだけ、裏で集める。登録したフォルダーの中なら、ライブラリの作品から選ぶ（ディスクを読まない）。
public sealed partial class ShellViewModel
{
    private const int FolderCoverCount = 3;

    /// <summary>1 つのフォルダーで見る項目の上限（中に何万件あっても、ここで打ち切る）。</summary>
    private const int FolderCoverScan = 300;

    private readonly LatestFirstGate _folderCoverGate = new(2, 200);
    private readonly Dictionary<string, (DateTime ModifiedUtc, IReadOnlyList<WorkRow> Covers)> _folderCovers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>集め終わるまで（テスト・見本の絵）。</summary>
    internal Task FolderCoversLoading { get; private set; } = Task.CompletedTask;

    private void RequestFolderCovers(FolderItem folder)
    {
        if (_folderCovers.TryGetValue(folder.Location.Path, out var known) && known.ModifiedUtc == folder.ModifiedUtc)
            folder.Covers = known.Covers;
        else
            FolderCoversLoading = Task.WhenAll(FolderCoversLoading, LoadFolderCoversAsync(folder));
    }

    private async Task LoadFolderCoversAsync(FolderItem folder)
    {
        var (place, works, path) = (_location, _allWorks, folder.Location.Path);
        if (!await _folderCoverGate.EnterAsync())
        {
            folder.AskCoversAgain();
            return;
        }
        try
        {
            if (_location != place)
            {
                folder.AskCoversAgain(); // もう別のフォルダーへ移った（戻ったときに読む）
                return;
            }
            var inLibrary = folder.LibraryLocation is { RootId: { } rootId, Path: var inRoot } ? await Task.Run(() => CoverWorksIn(works, rootId, inRoot)) : [];
            IReadOnlyList<WorkRow> covers = inLibrary.Count > 0
                ? [.. inLibrary.Select(RowFor)]
                : [.. (await Task.Run(() => CoverFilesIn(path, folder.Policy))).Select(LooseCoverRow)];
            if (_folderCovers.Count > 1000)
                _folderCovers.Clear();
            _folderCovers[path] = (folder.ModifiedUtc, covers);
            folder.Covers = covers;
        }
        finally
        {
            _folderCoverGate.Release();
        }
    }

    internal static List<WorkSummary> CoverWorksIn(IReadOnlyList<WorkSummary> works, string rootId, string folder)
    {
        var prefix = folder.Length == 0 ? "" : folder + "\\";
        return [.. works.Where(w => w.RootId == rootId && w.ThumbnailPath is not null && w.ThumbnailMode is not (ThumbnailMode.None or ThumbnailMode.Icon)
            && (w.ThumbnailMode != ThumbnailMode.Shell || FileClassifier.Classify(w.ThumbnailPath) is FileCategory.Image or FileCategory.Video or FileCategory.Pdf) // フォルダー・exe のアイコンは除く
            && w.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Take(FolderCoverCount)];
    }

    /// <summary>登録していないフォルダー: 直下の画像・動画・書庫・PDF（なければ、最初のいくつかのフォルダーの中）。裏のスレッドで呼ぶ。</summary>
    private List<WorkSummary> CoverFilesIn(string path, FolderPolicy policy)
    {
        var found = new List<FileInfo>();
        var folders = new List<string>();
        var locked = _library.LockedFiles(); // 鍵のかかった作品は、一覧と同じく絵も出さない
        Look(path, folders);
        foreach (var inner in folders.Take(FolderCoverCount))
            if (found.Count == 0 || found.Count < FolderCoverCount && found[0].DirectoryName != path)
                Look(inner, null);
        var ratings = found.Select(f => f.DirectoryName!).Distinct().ToDictionary(d => d, ReadFileAiIn);
        return [.. found.Select(f => LooseFileWork(f.FullName, f.Name, f.Length, f.LastWriteTimeUtc) with
        {
            Policy = policy,
            AiAgeRating = MatchingAi(ratings[f.DirectoryName!], f.FullName, f.Length, f.LastWriteTimeUtc)?.Rating,
        })];

        void Look(string folder, List<string>? inside)
        {
            try
            {
                // 手元にない（クラウドの）ファイルは、絵のためにダウンロードしないよう除く
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline | (FileAttributes)0x400000,
                };
                foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options).Take(FolderCoverScan))
                {
                    if (locked.Contains(info.FullName))
                        continue;
                    if (info is DirectoryInfo)
                        inside?.Add(info.FullName);
                    else if (info is FileInfo file && FileClassifier.Classify(file.Name) is FileCategory.Image or FileCategory.Video or FileCategory.Archive or FileCategory.Pdf)
                        found.Add(file);
                    if (found.Count >= FolderCoverCount)
                        return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
            {
                // 読めないフォルダー: 絵なし
            }
        }
    }

    private WorkRow LooseCoverRow(WorkSummary work) =>
        new(work, "", RootState.Online, _thumbnails is null ? null : RequestThumbnail, _thumbnailBudget) { IsBlurred = ShouldBlur(work), BlurRadius = BlurRadius };
}
