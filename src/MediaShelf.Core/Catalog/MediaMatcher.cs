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
    private readonly Dictionary<string, List<string>> _excluded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _extensions;

    public MediaMatcher(MediaDefinition media)
    {
        _media = media;
        static void Add(Dictionary<string, List<string>> map, MediaFolder folder)
        {
            if (!map.TryGetValue(folder.RootId, out var keys))
                map[folder.RootId] = keys = [];
            keys.Add(FolderPolicyResolver.Key(folder.RelativePath));
        }
        foreach (var folder in media.Folders)
            Add(_folders, folder);
        // 2026-11-14: 除外するフォルダーの中は、ほかのメディアの対象で作品があっても、このメディアには出さない
        foreach (var folder in media.ExcludedFolders)
            Add(_excluded, folder);
        _extensions = new HashSet<string>(media.Extensions.Select(MediaExtensions.Normalize).OfType<string>(), StringComparer.Ordinal);
    }

    public MediaDefinition Media => _media;

    public bool Contains(WorkSummary work) => InFolders(work.RootId, work.SourcePath) && MatchesKind(work);

    /// <summary>
    /// 種類・拡張子だけがこのメディアに合うか（対象フォルダーは見ない）。
    /// v1.15.0: 新着の整理（@tmp など、メディアのフォルダーの外）の作品を、メディアごとに分けるのに使う。
    /// </summary>
    public bool MatchesKind(WorkSummary work)
    {
        // v1.15.0: ファンサイトは種類を問わない。投稿の束・フォルダーはそのまま入れ、ファイルは拡張子で決める
        if (_media.BuiltinKey == BuiltinMedia.Fan)
            return work.Unit != WorkUnit.File || (work.Extension is { } fanExtension && _extensions.Contains(fanExtension));
        if (_media.IsBuiltin)
        {
            if (work.Kind != _media.OpenAs)
                return false;
            // フォルダー・束の作品は種類だけで入れる。ただし新しい形式（HTML5 ゲームなど。v0.56.0）は拡張子にあるときだけ
            if (work.Unit != WorkUnit.File)
                return work.Extension is not { } folderExtension || !MediaExtensions.IsExternal(folderExtension) || _extensions.Contains(folderExtension);
        }
        return work.Extension is { } extension && _extensions.Contains(extension);
    }

    /// <summary>ルートからの相対パスが対象フォルダーの中（フォルダー自身を含む）か。</summary>
    public bool InFolders(string rootId, string relativePath) =>
        Under(_folders, rootId, relativePath) && (_excluded.Count == 0 || !Under(_excluded, rootId, relativePath));

    /// <summary>
    /// 対象フォルダーの中なら、いちばん近い（深い）対象フォルダーのキーの長さ（ルートそのものは 0）。外・除外の中なら -1。
    /// 2026-11-15: 新着の整理で、メディアのフォルダーの中の @tmp の作品をそのメディアに分けるのに使う（近いほうのメディアを選ぶ）。
    /// </summary>
    public int FolderMatchLength(string rootId, string relativePath)
    {
        if (!InFolders(rootId, relativePath) || !_folders.TryGetValue(rootId, out var keys))
            return -1;
        var key = FolderPolicyResolver.Key(relativePath);
        return keys.Where(f => f.Length == 0 || key == f || (key.Length > f.Length && key[f.Length] == '\\' && key.StartsWith(f, StringComparison.Ordinal)))
            .Select(f => f.Length)
            .DefaultIfEmpty(-1)
            .Max();
    }

    private static bool Under(Dictionary<string, List<string>> map, string rootId, string relativePath)
    {
        if (!map.TryGetValue(rootId, out var keys))
            return false;
        // v1.14.1: ふつうのパス（区切りが \）は、大文字にした文字列を作らずに比べる（一覧を作るたびに 24 万件 × メディアの数だけ呼ばれる）
        if (!relativePath.Contains('/'))
        {
            var path = relativePath.AsSpan().Trim('\\');
            foreach (var folder in keys)
            {
                if (folder.Length == 0
                    || (path.Length == folder.Length && path.Equals(folder, StringComparison.OrdinalIgnoreCase))
                    || (path.Length > folder.Length && path[folder.Length] == '\\' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        }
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
    /// 開き方ごとのチェックの候補（設計 §5。基本メディアの初期の拡張子のあとに、D11 の新しい形式 epub・psd・clip・html。v0.56.0）。
    /// ほかの拡張子は「その他の拡張子」に書く。rar・7z は 2026-11-28 から ZIP と同じ書庫（初期でチェック。ADR 0009）。
    /// </summary>
    public static IReadOnlyList<string> CandidatesOf(MediaKind openAs) =>
        BuiltinMedia.ByOpenAs(openAs).SelectMany(d => d.Extensions.Concat(d.Optional ?? [])).Distinct().ToList();

    /// <summary>初期の拡張子（候補のうち初期でチェックするもの。新しい形式は外す。D11）。</summary>
    public static IReadOnlyList<string> DefaultsOf(MediaKind openAs) =>
        BuiltinMedia.ByOpenAs(openAs).SelectMany(d => d.Extensions).Distinct().ToList();

    /// <summary>
    /// アプリの中では開けない拡張子（v0.56.0。D14）: 動画・音声・画像・書庫（ZIP・RAR・7z）・PDF・EXE などの決まった種類でないもの（epub・psd・clip・html や、
    /// 「その他の拡張子」に書いたもの）。メディアの拡張子に入れたときだけ作品にし、既定のアプリで開く（HTML はフォルダーの HTML5 ゲーム）。
    /// </summary>
    public static bool IsExternal(string extension) => FileClassifier.Classify("x." + extension) == FileCategory.Other;

    /// <summary>
    /// RAR・7z を ZIP と同じ書庫にしたとき（2026-11-28。ADR 0009）の、メディアの拡張子: zip があれば rar・7z、cbz があれば cbr・cb7 を、
    /// 今ある書庫の拡張子のすぐあとに足す（もうあるものは足さない。並びは組み込みの初期値と同じ rar・cbr・7z・cb7）。足すものがなければ元のまま。
    /// </summary>
    public static IReadOnlyList<string> WithArchiveFormats(IReadOnlyList<string> extensions)
    {
        var has = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
        var added = new[] { ("rar", "zip"), ("cbr", "cbz"), ("7z", "zip"), ("cb7", "cbz") }
            .Where(p => has.Contains(p.Item2) && !has.Contains(p.Item1))
            .Select(p => p.Item1)
            .ToList();
        if (added.Count == 0)
            return extensions;
        var list = extensions.ToList();
        var at = list.FindLastIndex(e => FileClassifier.Classify("x." + e) == FileCategory.Archive) + 1;
        list.InsertRange(at, added);
        return list;
    }

    /// <summary>HTML5 ゲーム（index.html のフォルダー）の拡張子。</summary>
    public static bool IsHtml(string extension) => extension is "html" or "htm";

    /// <summary>作品が、既定のアプリで開く形式のファイル（v0.56.0）か。</summary>
    public static bool IsExternalFile(WorkSummary work) =>
        work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Other;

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
