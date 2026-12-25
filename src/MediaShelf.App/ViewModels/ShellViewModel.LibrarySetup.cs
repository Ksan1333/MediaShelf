using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.App.ViewModels;

// ---- はじめの準備（2026-12-25。LibrarySetupViewModel） ----
public sealed partial class ShellViewModel
{
    public const string LibrarySetupLabel = "はじめの準備（試し）";

    public bool IsLibrarySetupPage => SelectedNav?.IsLibrarySetup == true;

    private readonly Dictionary<string, WorkRow> _setupRows = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>初めて開いたときに作る。</summary>
    public LibrarySetupViewModel LibrarySetup { get => field ??= NewLibrarySetup(); internal set; }

    private LibrarySetupViewModel NewLibrarySetup() => new(new LibrarySetupHost(_dialogs, () => _roots, () => _allWorks, SetupCoverOf, OpenSetupWorkAsync,
        ReadOutside, text => StatusText = text, _dataDirectory is { } data ? Path.Combine(data, "library-setup.json") : null, SetupKinds, SplitReader));

    private SplitReading SplitReader => field ??= new(this);

    /// <summary>今のメディア（隠したものは除く）を、種類とその対象フォルダーとして渡す。</summary>
    private (IReadOnlyList<BundleKind>, IReadOnlyList<KindPlace>) SetupKinds()
    {
        var media = _media.Where(m => !m.Hidden).ToList();
        return ([.. media.Select(m => new BundleKind(m.Id, m.Name, m.BuiltinKey == BuiltinMedia.Fan ? null : m.OpenAs, m.IsBuiltin && m.BuiltinKey != BuiltinMedia.Fan))],
            [.. media.SelectMany(m => Places(m.Id, m.Folders, false).Concat(Places(m.Id, m.ExcludedFolders, true)))]);

        IEnumerable<KindPlace> Places(string kind, IReadOnlyList<MediaFolder> folders, bool excluded) =>
            from folder in folders
            let root = _roots.FirstOrDefault(r => r.Root.Id == folder.RootId)?.CurrentPath
            where root is not null
            select new KindPlace(Path.Combine(root, folder.RelativePath.Replace('/', '\\').Trim('\\')), kind, excluded);
    }

    /// <summary>画面を出している間だけ、開いたときとライブラリが変わったときに数え直す。</summary>
    private void RefreshLibrarySetup()
    {
        if (IsLibrarySetupPage && _worksRead)
            LibrarySetupLoading = LibrarySetup.ShowAsync();
    }

    internal Task LibrarySetupLoading { get; private set; } = Task.CompletedTask;

    /// <summary>登録していないフォルダーの作品（走査と同じ判定。DB には書かない）。</summary>
    private static IReadOnlyList<WorkSummary> ReadOutside(string folder, IProgress<int> progress, CancellationToken token)
    {
        var tree = new DirectoryWalker(new ZipInspector()).Walk(folder, progress, token);
        return [.. WorkDetector.Detect(tree.Root).Select(c =>
        {
            var path = Path.Combine(folder, c.SourcePath);
            return new WorkSummary(LooseRootId + path, LooseRootId, path, c.Unit, c.Kind, c.Title, AgeRating.Unrated, false, c.Reason, Availability.Online, c.SizeBytes,
                c.Assets.Count == 0 ? DateTime.UtcNow : c.Assets.Max(a => a.ModifiedUtc), c.ThumbnailPath is { } picture ? Path.Combine(folder, picture) : null, c.ThumbnailMode) { Facts = c.Facts };
        })];
    }

    /// <summary>カードの絵にする行。登録していないフォルダーの作品は、絵の元のファイルの行にする。</summary>
    private WorkRow SetupCoverOf(WorkSummary work)
    {
        if (!IsLoose(work))
            return RowFor(work);
        if (_setupRows.TryGetValue(work.Id, out var row))
            return row;
        var file = work.Unit == WorkUnit.File ? work : work.ThumbnailPath is { } picture
            ? LooseFileWork(picture, Path.GetFileName(picture), work.SizeBytes, work.UpdatedAt) with { Kind = work.Kind } : work;
        Action<WorkRow>? request = _thumbnails is null ? null : r => _ = LoadThumbnailAsync(r);
        row = new WorkRow(file, "ライブラリの外", RootState.Online, request, _thumbnailBudget);
        (row.IsBlurred, row.BlurRadius) = (ShouldBlur(work), BlurRadius);
        return _setupRows[work.Id] = row;
    }

    private async Task OpenSetupWorkAsync(WorkSummary work, IReadOnlyList<WorkSummary> beside, string label)
    {
        if (IsLoose(work))
        {
            var path = work.Unit == WorkUnit.Group ? work.ThumbnailPath ?? work.SourcePath : work.SourcePath;
            using var loading = BeginLoading($"「{work.Title}」を開いています…");
            await OpenLooseAsync(path);
            return;
        }
        await OpenWithListAsync(RowFor(work), [.. beside.Select(RowFor)], label);
    }
}
