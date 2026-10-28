using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Scanning;

/// <summary>
/// 走査結果から作品の候補を作る。種類は名前（RJ 等）だけで決めず、中身の構成で決める（§5.2）。
/// 規則は P1-1 の暫定版で、迷うものは NeedsReview にする。パターン辞書（P1〜P22）は P1-2 で追加する。
/// </summary>
public static partial class WorkDetector
{
    /// <summary>これ以上の画像を直接含むフォルダーは、CG集と判定しても要確認にする。</summary>
    private const int LargeImageSetThreshold = 300;
    /// <summary>サブフォルダーがこれより多いフォルダーは CG集にしない（分類用フォルダーの可能性が高い）。</summary>
    private const int MaxImageSetSubfolders = 10;

    public static IReadOnlyList<WorkCandidate> Detect(ScannedDirectory root)
    {
        var output = new List<WorkCandidate>();
        Visit(root, isRoot: true, output);
        return output;
    }

    private static void Visit(ScannedDirectory dir, bool isRoot, List<WorkCandidate> output)
    {
        // ルートと分類用フォルダー（10_video / @inbox 等）は作品にしない
        if (!isRoot && !CategoryFolderPattern().IsMatch(dir.Name) && TryFolderWork(dir) is { } work)
        {
            output.Add(work);
            return;
        }

        AddFileWorks(dir, output);
        foreach (var sub in dir.Directories)
            Visit(sub, isRoot: false, output);
    }

    private static WorkCandidate? TryFolderWork(ScannedDirectory dir)
    {
        // 「作品名 [RJ…] v1.0\作品名\…」のような外側の包みフォルダーは中を見て判定し、作品は外側にする。
        // 名前が互いに含まれる場合だけ包みとみなす（「voice\作品」の voice を作品にしないため）
        var inner = dir;
        while (inner.Directories.Count == 1 && inner.Files.All(IsWrapperNoise) && IsWrapperOf(inner, inner.Directories[0]))
            inner = inner.Directories[0];

        MediaKind kind;
        string reason;
        var needsReview = false;

        if (inner.Files.Any(f => f.Category == FileCategory.Executable))
        {
            kind = MediaKind.Game;
            reason = "EXE を含むフォルダー";
        }
        else if (AudioWorkReason(inner, dir.Name) is { } audioReason)
        {
            kind = MediaKind.Audio;
            reason = audioReason;
        }
        else if (IsImageSet(inner, out var imageCount))
        {
            kind = MediaKind.Image;
            reason = "画像だけのフォルダー（CG集）";
            if (imageCount >= LargeImageSetThreshold)
            {
                needsReview = true;
                reason += $"・画像 {imageCount} 枚（1枚単位の可能性）";
            }
        }
        else
        {
            return null;
        }

        var files = new List<ScannedFile>();
        CollectFiles(dir, files);
        files.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.RelativePath, b.RelativePath));
        var assets = files.Select((f, i) => ToAsset(f, FolderRole(f), i)).ToList();
        return new WorkCandidate(dir.RelativePath, WorkUnit.Folder, kind, dir.Name, reason, needsReview, assets);
    }

    private static string? AudioWorkReason(ScannedDirectory dir, string workName)
    {
        var audio = CountRecursive(dir, FileCategory.Audio, depth: 2);
        if (audio < 2 || CountRecursive(dir, FileCategory.Video, depth: 2) > 0)
            return null;

        if (RjPattern().IsMatch(workName))
            return "RJ 番号のフォルダーで音声を含む";

        var direct = dir.Files.Where(f => f.Category == FileCategory.Audio).ToList();
        if (direct.Count >= 2 && direct.Count(f => TrackPattern().IsMatch(Path.GetFileNameWithoutExtension(f.Name))) * 2 >= direct.Count)
            return "トラック番号付きの音声フォルダー";

        if (dir.Directories.Any(d => FormatFolderPattern().IsMatch(d.Name) && d.Files.Any(f => f.Category == FileCategory.Audio)))
            return "形式別フォルダー（mp3/wav 等）を持つ音声フォルダー";

        return null;
    }

    private static bool IsImageSet(ScannedDirectory dir, out int imageCount)
    {
        imageCount = dir.Files.Count(f => f.Category == FileCategory.Image);
        if (imageCount < 2 || dir.Name.StartsWith('@') || dir.Directories.Count > MaxImageSetSubfolders)
            return false;
        if (dir.Files.Any(f => f.Category is FileCategory.Video or FileCategory.Audio or FileCategory.Archive or FileCategory.Pdf or FileCategory.Executable))
            return false;
        if (dir.Files.Count(f => f.Category == FileCategory.Image && CameraPattern().IsMatch(f.Name)) * 2 >= imageCount)
            return false;
        // 差分などのサブフォルダーも画像だけであること
        return dir.Directories.All(OnlyImagesOrNoise);
    }

    private static bool OnlyImagesOrNoise(ScannedDirectory dir) =>
        dir.Files.All(f => f.Category is FileCategory.Image || IsWrapperNoise(f)) && dir.Directories.All(OnlyImagesOrNoise);

    private static void AddFileWorks(ScannedDirectory dir, List<WorkCandidate> output)
    {
        var consumed = new HashSet<ScannedFile>();
        foreach (var primary in dir.Files.Where(f => f.Category is FileCategory.Video or FileCategory.Audio or FileCategory.Archive or FileCategory.Pdf))
        {
            var stem = Path.GetFileNameWithoutExtension(primary.Name);
            var sidecars = dir.Files
                .Where(f => f != primary && f.Category is FileCategory.Subtitle or FileCategory.Metadata or FileCategory.Image && IsSidecarOf(f.Name, stem))
                .ToList();
            consumed.UnionWith(sidecars);

            var (kind, role, reason, needsReview) = ClassifyPrimary(primary);
            var assets = new List<CandidateAsset> { ToAsset(primary, role, 0) };
            assets.AddRange(sidecars.Select((f, i) => ToAsset(f, f.Category switch
            {
                FileCategory.Subtitle => AssetRole.Subtitle,
                FileCategory.Metadata => AssetRole.Metadata,
                _ => AssetRole.Cover,
            }, i + 1)));
            output.Add(new WorkCandidate(primary.RelativePath, WorkUnit.File, kind, stem, reason, needsReview, assets));
        }

        // 付属ファイルにならなかった画像は 1 枚 = 1 項目（写真）
        foreach (var image in dir.Files.Where(f => f.Category == FileCategory.Image && !consumed.Contains(f)))
        {
            output.Add(new WorkCandidate(image.RelativePath, WorkUnit.File, MediaKind.Photo,
                Path.GetFileNameWithoutExtension(image.Name), "画像ファイル（1枚単位）", false, [ToAsset(image, AssetRole.Image, 0)]));
        }
    }

    private static (MediaKind Kind, AssetRole Role, string Reason, bool NeedsReview) ClassifyPrimary(ScannedFile file)
    {
        switch (file.Category)
        {
            case FileCategory.Video:
                return (MediaKind.Video, AssetRole.Video, "動画ファイル", false);
            case FileCategory.Audio:
                return (MediaKind.Audio, AssetRole.AudioTrack, "音声ファイル（単体）", false);
            case FileCategory.Pdf:
                return (MediaKind.Manga, AssetRole.BookPdf, "PDF", false);
        }

        return file.Zip switch
        {
            null => (MediaKind.Mixed, AssetRole.Attachment, "ZIP を読めなかった", true),
            { Executables: > 0 } => (MediaKind.Game, AssetRole.Attachment, "EXE を含む ZIP（未展開）", false),
            { Images: > 0 } z when z.Images * 2 >= z.Total => (MediaKind.Manga, AssetRole.BookArchive, "画像中心の ZIP", false),
            _ => (MediaKind.Mixed, AssetRole.Attachment, "中身が画像中心でない ZIP", true),
        };
    }

    private static AssetRole FolderRole(ScannedFile file) => file.Category switch
    {
        FileCategory.Audio => AssetRole.AudioTrack,
        FileCategory.Video => AssetRole.Video,
        FileCategory.Image when CoverPattern().IsMatch(Path.GetFileNameWithoutExtension(file.Name)) => AssetRole.Cover,
        FileCategory.Image => AssetRole.Image,
        FileCategory.Executable => AssetRole.Executable,
        FileCategory.Subtitle => AssetRole.Subtitle,
        FileCategory.Metadata => AssetRole.Metadata,
        _ => AssetRole.Attachment,
    };

    /// <summary>包みフォルダーの判定で無視してよいファイル（説明書・リンク等）。</summary>
    private static bool IsWrapperNoise(ScannedFile file) =>
        file.Category is FileCategory.Other or FileCategory.Metadata or FileCategory.Script;

    private static bool IsWrapperOf(ScannedDirectory outer, ScannedDirectory inner) =>
        outer.Name.Contains(inner.Name, StringComparison.OrdinalIgnoreCase)
        || inner.Name.Contains(outer.Name, StringComparison.OrdinalIgnoreCase);

    private static bool IsSidecarOf(string fileName, string primaryStem)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return stem.Equals(primaryStem, StringComparison.OrdinalIgnoreCase)
            || stem.StartsWith(primaryStem + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static int CountRecursive(ScannedDirectory dir, FileCategory category, int depth) =>
        dir.Files.Count(f => f.Category == category)
        + (depth > 0 ? dir.Directories.Sum(d => CountRecursive(d, category, depth - 1)) : 0);

    private static void CollectFiles(ScannedDirectory dir, List<ScannedFile> files)
    {
        files.AddRange(dir.Files);
        foreach (var sub in dir.Directories)
            CollectFiles(sub, files);
    }

    private static CandidateAsset ToAsset(ScannedFile file, AssetRole role, int ordinal) =>
        new(file.RelativePath, file.SizeBytes, file.ModifiedUtc, role, ordinal);

    // P1 番号_名前 / P2 @名前
    [GeneratedRegex(@"^(?:\d{1,3}_|@)")]
    private static partial Regex CategoryFolderPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9])RJ\d{6,8}(?!\d)")]
    private static partial Regex RjPattern();

    // 01 / 01_ / 1. / tr01 / track 1 / トラック1（日付の 8 桁は含めない）
    [GeneratedRegex(@"^(?:\d{1,3}|tr(?:ack)?\s*\d{1,3}|トラック\s*\d{1,3})(?:[\s._\-)\]]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TrackPattern();

    [GeneratedRegex(@"^(?:mp3|wav|flac|ogg|m4a|aac|opus|wma)", RegexOptions.IgnoreCase)]
    private static partial Regex FormatFolderPattern();

    // P18 カメラ連番など
    [GeneratedRegex(@"^(?:\d{8}_\d{6}|IMG_\d+|DSC_?\d+|PXL_\d{8})", RegexOptions.IgnoreCase)]
    private static partial Regex CameraPattern();

    [GeneratedRegex(@"^(?:cover|jacket|folder|表紙|ジャケット)", RegexOptions.IgnoreCase)]
    private static partial Regex CoverPattern();
}
