using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// アプリの画面の上に重ねて出すプロパティ（2026-12-17 ユーザー希望「別ウィンドウで開くのではなく、モーダルとして出してもらえますか？」）の中身。
/// ファイル・フォルダー・ドライブの情報を読むだけで、何も変えない。フォルダーの大きさは、出してから裏で数える。
/// </summary>
public sealed partial class FilePropertiesViewModel : ObservableObject
{
    private const string SizeLabel = "大きさ";
    private const string ContentsLabel = "中身";

    private static readonly CultureInfo Ja = CultureInfo.GetCultureInfo("ja-JP");

    private readonly Action<string, string>? _copy;

    internal FilePropertiesViewModel(string path, string name, string glyph, IReadOnlyList<InfoRow> rows, bool measures = false, Action<string, string>? copy = null)
    {
        (Path, Name, Glyph, Rows, MeasuresFolder, _copy) = (path, name, glyph, rows, measures, copy);
    }

    public string Path { get; }

    public string Name { get; }

    public string Glyph { get; }

    /// <summary>出したあとに大きさを数えるフォルダーか。</summary>
    public bool MeasuresFolder { get; }

    [ObservableProperty]
    public partial IReadOnlyList<InfoRow> Rows { get; private set; }

    /// <summary>行の値をコピーする。</summary>
    [RelayCommand]
    private void CopyInfo(InfoRow? row)
    {
        if (row is not null)
            _copy?.Invoke(row.Value, row.Label);
    }

    /// <summary>パスの情報を読む（裏で呼ぶ）。なくなっていれば null。typeName は Windows が付けた種類の名前。copy は（文字, 呼び名）をクリップボードへ写す。</summary>
    public static FilePropertiesViewModel? Read(string path, Func<string, string?> typeName, Action<string, string>? copy = null)
    {
        try
        {
            if (File.Exists(path))
                return ReadFile(new FileInfo(path), typeName(path), copy);
            if (!Directory.Exists(path))
                return null;
            return System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) is null ? ReadDrive(new DriveInfo(path), copy) : ReadFolder(new DirectoryInfo(System.IO.Path.TrimEndingDirectorySeparator(path)), copy);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static FilePropertiesViewModel ReadFile(FileInfo file, string? type, Action<string, string>? copy)
    {
        var extension = file.Extension.Length > 1 ? file.Extension : "";
        List<InfoRow> rows =
        [
            new("種類", type is not { Length: > 0 } ? extension.Length > 0 ? extension + " ファイル" : "ファイル" : extension.Length > 0 ? $"{type}（{extension}）" : type),
            new("場所", file.DirectoryName ?? "", CanCopy: true),
            new(SizeLabel, SizeText(file.Length)),
        ];
        if (PictureSize(file) is { } size)
            rows.Add(new("画像の大きさ", size));
        AddTimes(rows, file);
        return new(file.FullName, file.Name, "", rows, copy: copy);
    }

    private static FilePropertiesViewModel ReadFolder(DirectoryInfo folder, Action<string, string>? copy)
    {
        List<InfoRow> rows =
        [
            new("種類", "ファイル フォルダー"), new("場所", folder.Parent?.FullName ?? "", CanCopy: true),
            new(SizeLabel, "数えています…"), new(ContentsLabel, "数えています…"),
        ];
        AddTimes(rows, folder);
        return new(folder.FullName, folder.Name, "", rows, measures: true, copy);
    }

    private static FilePropertiesViewModel ReadDrive(DriveInfo drive, Action<string, string>? copy)
    {
        var name = drive.Name.TrimEnd('\\');
        return new(drive.Name, drive.VolumeLabel.Length > 0 ? $"{drive.VolumeLabel} ({name})" : name, "",
        [
            new("種類", drive.DriveType switch { DriveType.Removable => "リムーバブル ディスク", DriveType.Network => "ネットワーク ドライブ", DriveType.CDRom => "CD ドライブ", _ => "ローカル ディスク" }),
            new("ファイル システム", drive.DriveFormat),
            new("使っている分", SizeText(drive.TotalSize - drive.TotalFreeSpace)),
            new("空き", SizeText(drive.TotalFreeSpace)),
            new("全体", SizeText(drive.TotalSize)),
        ], copy: copy);
    }

    private static void AddTimes(List<InfoRow> rows, FileSystemInfo info)
    {
        rows.Add(new("作成日時", WorkInfo.FormatTime(info.CreationTime)));
        rows.Add(new("更新日時", WorkInfo.FormatTime(info.LastWriteTime)));
        rows.Add(new("アクセス日時", WorkInfo.FormatTime(info.LastAccessTime)));
        List<string> attributes = [];
        if (info is FileInfo && info.Attributes.HasFlag(FileAttributes.ReadOnly)) // フォルダーの印は、中のファイルに効かない
            attributes.Add("読み取り専用");
        if (info.Attributes.HasFlag(FileAttributes.Hidden))
            attributes.Add("隠しファイル");
        if (attributes.Count > 0)
            rows.Add(new("属性", string.Join("・", attributes)));
    }

    /// <summary>画像の縦横（見出しだけを読む。読めない形式なら null）。</summary>
    private static string? PictureSize(FileInfo file)
    {
        if (file.Extension.ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff"))
            return null;
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            return $"{frame.PixelWidth:N0} × {frame.PixelHeight:N0} px";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FormatException or ArgumentException or OverflowException
            or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    internal static string SizeText(long bytes) =>
        bytes < 1024 ? $"{bytes.ToString("N0", Ja)} バイト" : $"{MoveExecutor.FormatBytes(bytes)}（{bytes.ToString("N0", Ja)} バイト）";

    /// <summary>フォルダーの中のファイルを数えて出す（途中の数も出す。閉じたら止める）。リンクの先は数えない。</summary>
    public async Task MeasureAsync(CancellationToken cancellationToken)
    {
        if (!MeasuresFolder)
            return;
        var progress = new Progress<(int Files, int Folders, long Bytes)>(n =>
        {
            if (!cancellationToken.IsCancellationRequested && !_measured)
                Show(n, "…");
        });
        try
        {
            var total = await Task.Run(() => Measure(Path, progress, cancellationToken), cancellationToken);
            _measured = true;
            Show(total, "");
        }
        catch (OperationCanceledException)
        {
            // 閉じた
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _measured = true;
            Replace("数えられませんでした", "数えられませんでした");
        }
    }

    private bool _measured;

    private void Show((int Files, int Folders, long Bytes) n, string more) =>
        Replace(SizeText(n.Bytes) + more, $"ファイル {n.Files:N0} 個・フォルダー {n.Folders:N0} 個{more}");

    private void Replace(string size, string contents) =>
        Rows = [.. Rows.Select(r => r.Label == SizeLabel ? r with { Value = size } : r.Label == ContentsLabel ? r with { Value = contents } : r)];

    private static (int Files, int Folders, long Bytes) Measure(string path, IProgress<(int, int, long)> progress, CancellationToken cancellationToken)
    {
        var (files, folders, bytes) = (0, 0, 0L);
        var told = Environment.TickCount64;
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*",
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is FileInfo file)
                (files, bytes) = (files + 1, bytes + file.Length);
            else
                folders++;
            if (Environment.TickCount64 - told < 250)
                continue;
            told = Environment.TickCount64;
            progress.Report((files, folders, bytes));
        }
        return (files, folders, bytes);
    }
}
