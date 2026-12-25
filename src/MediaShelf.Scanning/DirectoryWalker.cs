using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Scanning;

/// <summary>
/// ルート以下のフォルダー・ファイルを列挙する。ファイルは開かず（ZIP の目録だけ読む）、何も実行しない。
/// ジャンクション・シンボリックリンクはたどらない（巡回とルート外への脱出を防ぐ）。
/// 読めないフォルダーや壊れた ZIP は問題として記録し、全体は止めない。
/// </summary>
public sealed class DirectoryWalker(IZipInspector zipInspector)
{
    /// <summary>書庫の目録を読む部品（読んだものは覚えていて、変わっていなければ開き直さない）。</summary>
    public IZipInspector Archives => zipInspector;

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    /// <param name="relativeBase">rootFullPath のルートからの相対パス（v1.15.0: ルートの中のフォルダーだけを読むとき。パスはルートからの相対で返す）。</param>
    /// <param name="skipDirectory">読まないフォルダー（ルートからの相対パスで答える。2026-11-14: メディアの除外するフォルダー）。中も読まず、木にも入れない。</param>
    public ScanTree Walk(string rootFullPath, IProgress<int>? progress = null, CancellationToken cancellationToken = default, string relativeBase = "",
        Func<string, bool>? skipDirectory = null)
    {
        try
        {
            return Read(rootFullPath, progress, relativeBase, skipDirectory, cancellationToken);
        }
        finally
        {
            zipInspector.Completed(); // 中止しても、そこまでに読んだ書庫は読み直さない
        }
    }

    private ScanTree Read(string rootFullPath, IProgress<int>? progress, string relativeBase, Func<string, bool>? skipDirectory, CancellationToken cancellationToken)
    {
        var root = new ScannedDirectory(relativeBase, Path.GetFileName(Path.TrimEndingDirectorySeparator(rootFullPath)));
        var issues = new List<ScanIssue>();
        var fileCount = 0;
        var pending = new Stack<(ScannedDirectory Node, string FullPath)>();
        pending.Push((root, rootFullPath));

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (node, fullPath) = pending.Pop();

            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(fullPath).EnumerateFileSystemInfos("*", Options).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                issues.Add(new ScanIssue(node.RelativePath, ScanIssueCodes.DirectoryUnreadable, ex.Message));
                continue;
            }

            entries.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.Name, b.Name));
            foreach (var entry in entries)
            {
                var relativePath = node.RelativePath.Length == 0 ? entry.Name : node.RelativePath + "\\" + entry.Name;
                var attributes = entry.Attributes;

                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    issues.Add(new ScanIssue(relativePath, ScanIssueCodes.ReparsePointSkipped, "ジャンクション/リンクはたどらない"));
                    continue;
                }
                if (attributes.HasFlag(FileAttributes.Hidden) && attributes.HasFlag(FileAttributes.System))
                    continue;

                if (entry is DirectoryInfo)
                {
                    if (skipDirectory?.Invoke(relativePath) == true || KeptOriginals.IsHere(entry.FullName))
                        continue;
                    var child = new ScannedDirectory(relativePath, entry.Name);
                    node.Directories.Add(child);
                    pending.Push((child, entry.FullName));
                    continue;
                }

                var category = FileClassifier.Classify(entry.Name);
                if (category == FileCategory.Ignored)
                    continue;

                ZipSummary? zip = null;
                if (category == FileCategory.Archive)
                {
                    try
                    {
                        zip = zipInspector.Inspect(entry.FullName);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
                    {
                        issues.Add(new ScanIssue(relativePath, ScanIssueCodes.ArchiveUnreadable, ex.Message));
                    }
                }

                var file = (FileInfo)entry;
                node.Files.Add(new ScannedFile(relativePath, entry.Name, file.Length, file.LastWriteTimeUtc, category, zip));
                fileCount++;
                if (fileCount % 500 == 0 || zip is not null) // 書庫は 1 つ開くのに時間がかかることがあるので、そのたびに知らせる
                    progress?.Report(fileCount);
            }
        }

        progress?.Report(fileCount);
        return new ScanTree(root, issues, fileCount);
    }
}
