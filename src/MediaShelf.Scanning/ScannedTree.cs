using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Scanning;

/// <summary>
/// ZIP の中身の内訳（中央ディレクトリのエントリ名だけを数える。展開しない）。
/// RootFolder は、すべてのファイルが入っている一番上のフォルダーの名前（1 つにまとまっていなければ null）。
/// Inner は、画像がなく書庫が入った書庫（巻ごとの書庫をまとめたもの）の、名前の自然順で最初の中の書庫の内訳
/// （その中の書庫だけは一時フォルダーに取り出して目録を読む。ADR 0010）。ほかの書庫・中の書庫を読めなかったときは null。
/// </summary>
public sealed record ZipSummary(int Total, int Images, int Executables, int Audio, int Video, int Pdf, string? RootFolder = null,
    ZipSummary? Inner = null);

public sealed record ScannedFile(string RelativePath, string Name, long SizeBytes, DateTime ModifiedUtc, FileCategory Category, ZipSummary? Zip = null);

public sealed class ScannedDirectory(string relativePath, string name)
{
    public string RelativePath { get; } = relativePath;
    public string Name { get; } = name;
    public List<ScannedFile> Files { get; } = [];
    public List<ScannedDirectory> Directories { get; } = [];
}

public sealed record ScanTree(ScannedDirectory Root, IReadOnlyList<ScanIssue> Issues, int FileCount);
