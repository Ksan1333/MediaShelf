using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// 作品をメディアに振り分ける（v0.55.0。設計 §6.3 の 3）。メディアは「どのフォルダーの、どの拡張子を表示するか」だけを決める（D16）。
/// - 対象フォルダーの中（下のフォルダーも含む）の作品だけ。対象フォルダーが 0 個なら何も出さない（D13）。
/// - 作品の拡張子（<see cref="WorkSummary.Extension"/>）がメディアの拡張子に入っているもの。複数のメディアに当てはまれば全部に出る（D12）。
/// - 基本メディアは、判定した種類（開き方）も合うものだけ（同じ zip でも、音声の zip は音声、本の zip はドキュメント、体験版はゲーム）。
///   フォルダー・束の作品は中のファイルの種類で判定済みなので、基本メディアでは種類だけで入れる（拡張子はファイルの作品に当てる）。
/// - 自分のメディアは種類を問わない（例: 「CG」に zip を入れると、ドキュメントと CG の両方に出る。タグ・お気に入りは 1 つ）。
/// </summary>
public sealed class MediaMatcher
{
    private readonly MediaDefinition _media;
    private readonly Dictionary<string, List<string>> _folders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _extensions;

    public MediaMatcher(MediaDefinition media)
    {
        _media = media;
        foreach (var folder in media.Folders)
        {
            if (!_folders.TryGetValue(folder.RootId, out var keys))
                _folders[folder.RootId] = keys = [];
            keys.Add(FolderPolicyResolver.Key(folder.RelativePath));
        }
        _extensions = new HashSet<string>(media.Extensions.Select(MediaExtensions.Normalize).OfType<string>(), StringComparer.Ordinal);
    }

    public MediaDefinition Media => _media;

    public bool Contains(WorkSummary work)
    {
        if (!InFolders(work.RootId, work.SourcePath))
            return false;
        if (_media.IsBuiltin)
        {
            if (work.Kind != _media.OpenAs)
                return false;
            if (work.Unit != WorkUnit.File)
                return true;
        }
        return work.Extension is { } extension && _extensions.Contains(extension);
    }

    /// <summary>ルートからの相対パスが対象フォルダーの中（フォルダー自身を含む）か。</summary>
    public bool InFolders(string rootId, string relativePath)
    {
        if (!_folders.TryGetValue(rootId, out var keys))
            return false;
        var key = FolderPolicyResolver.Key(relativePath);
        foreach (var folder in keys)
        {
            if (folder.Length == 0 || key == folder || (key.Length > folder.Length && key[folder.Length] == '\\' && key.StartsWith(folder, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }
}

/// <summary>メディアの拡張子（v0.55.0）。</summary>
public static class MediaExtensions
{
    /// <summary>「.ZIP」「 zip 」を「zip」にする。拡張子として使えない文字があれば null。</summary>
    public static string? Normalize(string? text)
    {
        var value = text?.Trim().TrimStart('.').ToLowerInvariant();
        return string.IsNullOrEmpty(value) || value.Length > 12 || !value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9')
            ? null
            : value;
    }

    /// <summary>
    /// 開き方ごとのチェックの候補（設計 §5。基本メディアの初期の拡張子）。D11 の新しい形式（rar・7z・epub・psd・clip・html）は
    /// 一覧に出せるようになる v0.56.0 で足す。ほかの拡張子は「その他の拡張子」に書く。
    /// </summary>
    public static IReadOnlyList<string> CandidatesOf(MediaKind openAs) =>
        BuiltinMedia.Defaults.Where(d => d.OpenAs == openAs).SelectMany(d => d.Extensions).Distinct().ToList();

    /// <summary>ファイル名の拡張子（小文字・点なし。なければ null）。</summary>
    public static string? OfPath(string path) => Normalize(Path.GetExtension(path));
}

/// <summary>
/// 作品の拡張子（設計 §6.3: フォルダーの作品の拡張子は、中の主なファイル（いちばん多い種類）の拡張子）。
/// 種類に合うファイル（ゲームなら EXE・SWF、音声なら音声）を先に数える（画像の多いゲームのフォルダーを png にしないため）。
/// DB の移行（Schema v23）も同じ規則で埋める。
/// </summary>
public static class WorkExtension
{
    private static readonly AssetRole[] Primary =
        [AssetRole.Video, AssetRole.AudioTrack, AssetRole.BookArchive, AssetRole.BookPdf, AssetRole.Image, AssetRole.Cover, AssetRole.Executable];

    public static IReadOnlyList<AssetRole> PreferredRoles(MediaKind kind) => kind switch
    {
        MediaKind.Game => [AssetRole.Executable],
        MediaKind.Audio => [AssetRole.AudioTrack],
        MediaKind.Video => [AssetRole.Video],
        MediaKind.Manga => [AssetRole.BookArchive, AssetRole.BookPdf, AssetRole.Image, AssetRole.Cover],
        MediaKind.Image => [AssetRole.Image, AssetRole.Cover],
        _ => Primary,
    };

    public static string? Main(MediaKind kind, WorkUnit unit, string sourcePath, IEnumerable<CandidateAsset> assets)
    {
        if (unit == WorkUnit.File)
            return MediaExtensions.OfPath(sourcePath);
        var list = assets.ToList();
        return MostCommon(list.Where(a => PreferredRoles(kind).Contains(a.Role)))
            ?? MostCommon(list.Where(a => Primary.Contains(a.Role)));
    }

    private static string? MostCommon(IEnumerable<CandidateAsset> assets) =>
        assets.Select(a => MediaExtensions.OfPath(a.RelativePath))
            .OfType<string>()
            .GroupBy(e => e)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key)
            .FirstOrDefault();
}
