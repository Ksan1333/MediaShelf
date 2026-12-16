using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 集めるで届いたものを開く（2026-12-16。ダウンロードの画面の絵の壁から）----
public sealed partial class ShellViewModel
{
    /// <summary>
    /// 届いたものを開く。左の一覧と前後の作品は、その日に届いたものの並び（paths。見ていた並びと同じ）。ライブラリにあるものはその作品として、
    /// まだ入っていないもの・ライブラリの外のものはファイルのまま開く。画像が何枚かある投稿は、同じ投稿の画像を続けて並べる。
    /// 保存した場所にもうなければ（入れる先へ移したなど）、同じ名前の作品がライブラリに 1 つだけあれば、それを開く。
    /// </summary>
    /// <param name="showInfo">「情報」の欄を出して開く（生成結果）。</param>
    public async Task OpenArrivalsAsync(string path, IReadOnlyList<string> paths, string label, bool showInfo = false)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        using var loading = BeginLoading($"「{name}」を開いています…");
        var (works, roots) = (_allWorks, _roots);
        var found = await Task.Run(() => ArrivalFiles(path, paths, works, roots));
        if (found.Opened is not { } opened)
        {
            StatusText = found.Missing!;
            return;
        }
        var rows = new List<WorkRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        WorkRow? target = null;
        foreach (var file in found.Files)
        {
            var row = file.Work is { } work ? RowFor(work) : file.Loose!;
            if (seen.Add(row.Work.Id))
                rows.Add(row);
            if (file.Path == opened)
                target ??= rows.Find(r => r.Work.Id == row.Work.Id);
        }
        _openingFile = true; // 情報の欄は、ふだんは出さない（エクスプローラーから開いたときと同じ）
        _openedFromResults = showInfo;
        try
        {
            await OpenWithListAsync(target!, rows, label);
        }
        finally
        {
            _openingFile = false;
        }
        _openedFromResults = showInfo && ActionWork is not null;
        ShowWorkInfo = _openedFromResults;
    }

    private sealed record ArrivalFile(string Path, WorkSummary? Work, WorkRow? Loose);

    /// <summary>並べるもの（あるものだけ）と、開くもの。開くものがなければ、その理由。ディスクに聞くので、裏で呼ぶ。</summary>
    private static (List<ArrivalFile> Files, string? Opened, string? Missing) ArrivalFiles(string path, IReadOnlyList<string> paths,
        IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var all = paths.Contains(path) ? paths : [path, .. paths];
        var known = LibraryService.FindWorksByPath([.. all], works, roots);
        var files = new List<ArrivalFile>();
        var folders = new Dictionary<string, ILookup<string, string>>(StringComparer.OrdinalIgnoreCase); // 同じフォルダーの画像は 1 回だけ数える
        string? missing = null;
        foreach (var one in all)
        {
            if (known.TryGetValue(one, out var work))
            {
                files.Add(new ArrivalFile(one, work, null));
                continue;
            }
            var isFolder = Directory.Exists(one);
            if (!isFolder && !File.Exists(one))
            {
                if (one != path)
                    continue;
                if (MovedWork(path, works) is { } moved)
                    files.Add(new ArrivalFile(one, moved, null));
                else
                    missing = MissingText(path);
                continue;
            }
            if (isFolder)
                files.Add(new ArrivalFile(one, null, LooseRow(one, isFolder: true, MediaKind.Mixed)));
            else if (FileClassifier.Classify(one) == FileCategory.Image && PostOf(one) is { Count: > 1 } post)
                files.AddRange(post.Select(image => new ArrivalFile(string.Equals(image, one, StringComparison.OrdinalIgnoreCase) ? one : image, null, LooseRow(image, isFolder: false, MediaKind.Image))));
            else
                files.Add(new ArrivalFile(one, null, LooseRow(one, isFolder: false, LooseKindOf(one))));
        }
        return files.Exists(f => f.Path == path) ? (files, path, null) : (files, null, missing ?? MissingText(path));

        List<string> PostOf(string image)
        {
            var folder = Path.GetDirectoryName(image) ?? "";
            if (!folders.TryGetValue(folder, out var posts))
                folders[folder] = posts = ImagesIn(folder).ToLookup(PostKey, StringComparer.OrdinalIgnoreCase);
            return [.. posts[PostKey(image)]];
        }
    }

    /// <summary>同じ名前の作品（束ねた投稿は、番号を除いた名前）がライブラリに 1 つだけあれば、それ。</summary>
    private static WorkSummary? MovedWork(string path, IReadOnlyList<WorkSummary> works)
    {
        var name = Path.GetFileName(path);
        var post = PostKey(path);
        WorkSummary? found = null;
        foreach (var work in works)
        {
            if (!Path.GetFileName(work.SourcePath.AsSpan()).Equals(work.Unit == WorkUnit.Group ? post : name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (found is not null)
                return null; // 2 つ以上: どれか分からない
            found = work;
        }
        return found;
    }

    private static string MissingText(string path) => Path.GetPathRoot(path) is { Length: > 0 } drive && !Directory.Exists(drive)
        ? $"ドライブ {drive.TrimEnd('\\')} がつながっていないので、「{Path.GetFileName(path)}」を開けません"
        : $"「{Path.GetFileName(path)}」は、保存した場所にありません（保存したあとに、移したか消したもの）";

    /// <summary>ファイルの絵（なければ null）。ダウンロードの画面で、サイトの絵の控えがないものに使う。ディスクを読むので、裏で呼ぶ。</summary>
    public BitmapSource? FilePicture(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && FileClassifier.Classify(path) is FileCategory.Image or FileCategory.Video or FileCategory.Archive or FileCategory.Pdf
            ? _thumbnails?.LoadFile(path, file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)) : null;
    }
}
