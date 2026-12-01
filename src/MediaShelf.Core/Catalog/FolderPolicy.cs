using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>フォルダーの扱い（§5.1）。保管は閲覧とタグだけで、アプリから名前の変更・削除・移動をしない。</summary>
public enum FolderHandling
{
    /// <summary>整理対象（新しく登録したルートの既定。ユーザー決定 2026-10-29）。</summary>
    Organize,
    /// <summary>保管。</summary>
    Keep,
    /// <summary>受信箱（§5.10）。整理対象と同じく名前の変更・削除ができ、まだ確認していない作品を受信箱の画面に出す（ユーザー決定 2026-10-29: フォルダー設定で指定）。</summary>
    Inbox,
}

/// <summary>
/// フォルダーに直接付けた設定。RelativePath はルートからの相対パス（"" はルート自身）。
/// null の項目は親フォルダーから受け継ぐ。IsMusic は「音楽フォルダー」（中の音声は 1 曲ずつの作品。v0.25.0。ユーザー決定 2026-10-29）。
/// FormatId はフォルダーの形式（v0.44.0。<see cref="FolderFormats"/>。<see cref="FolderFormats.NoneId"/> は親の形式を受け継がない）。
/// </summary>
public sealed record FolderSetting(string RootId, string RelativePath, FolderHandling? Handling, AgeRating? AgeRating, bool? IsMusic = null,
    string? FormatId = null, FolderGrouping? Grouping = null, bool? MergeVolumes = null)
{
    /// <summary>どの項目も持たない（保存しない）。</summary>
    public bool IsEmpty => Handling is null && AgeRating is null && IsMusic is null && FormatId is null && Grouping is null && MergeVolumes is null;

    // MergeVolumes（2026-12-01。ADR 0015）: 走査のたびに、このフォルダーのすぐ下の同じシリーズの巻の書庫を 1 つの zip にまとめる（受け継がない）
}

/// <summary>受け継ぎを解決した結果。*From は値を決めたフォルダー（ルートからの相対パス。既定値なら null）。</summary>
public sealed record FolderPolicy(FolderHandling Handling, AgeRating AgeRating, string? HandlingFrom, string? AgeRatingFrom)
{
    /// <summary>音楽フォルダーの中（受け継ぐ。既定は false）。</summary>
    public bool IsMusic { get; init; }

    /// <summary>フォルダーの形式（受け継ぐ。形式なしは null）と、それを付けたフォルダー。</summary>
    public string? FormatId { get; init; }

    public string? FormatFrom { get; init; }

    /// <summary>まとめ方（v0.55.0。受け継ぐ。おまかせ・なしは null）と、それを付けたフォルダー（深さはここから数える）。</summary>
    public FolderGrouping? Grouping { get; init; }

    public string? GroupingFrom { get; init; }

    public static readonly FolderPolicy Default = new(FolderHandling.Organize, AgeRating.Unrated, null, null);
}

/// <summary>
/// フォルダー設定の受け継ぎ（§5.1）。パスに近いフォルダーの設定ほど優先し、
/// 項目ごとに、値を持つ最も近いフォルダーを使う。どこにもなければ既定値（整理対象・未分類）。
/// </summary>
public sealed class FolderPolicyResolver
{
    private readonly Dictionary<(string RootId, string Key), FolderSetting> _settings = [];

    public FolderPolicyResolver(IEnumerable<FolderSetting> settings)
    {
        foreach (var setting in settings)
            _settings[(setting.RootId, Key(setting.RelativePath))] = setting;
    }

    public static FolderPolicyResolver Empty { get; } = new([]);

    /// <summary>直接付けた設定すべて（設定の「受信箱のフォルダー」「R18 のフォルダー」の一覧に使う。v0.61.0）。</summary>
    public IEnumerable<FolderSetting> All => _settings.Values;

    /// <summary>フォルダーに直接付けた設定（なければ null）。</summary>
    public FolderSetting? Own(string rootId, string relativePath) =>
        _settings.GetValueOrDefault((rootId, Key(relativePath)));

    /// <summary>
    /// relativePath（作品ならその場所、フォルダーならそのフォルダー自身）に効く設定を求める。
    /// 自分自身 → 親 → … → ルートの順に探す。
    /// </summary>
    public FolderPolicy Resolve(string rootId, string relativePath)
    {
        FolderHandling? handling = null;
        AgeRating? age = null;
        bool? music = null;
        string? format = null;
        FolderGrouping? grouping = null;
        string? handlingFrom = null, ageFrom = null, formatFrom = null, groupingFrom = null;
        var key = Key(relativePath);
        while (true)
        {
            if (_settings.TryGetValue((rootId, key), out var setting))
            {
                if (handling is null && setting.Handling is { } h)
                    (handling, handlingFrom) = (h, setting.RelativePath);
                if (age is null && setting.AgeRating is { } a)
                    (age, ageFrom) = (a, setting.RelativePath);
                music ??= setting.IsMusic;
                if (format is null && setting.FormatId is { } f)
                    (format, formatFrom) = (f, setting.RelativePath);
                if (grouping is null && setting.Grouping is { } g)
                    (grouping, groupingFrom) = (g, setting.RelativePath);
                if (handling is not null && age is not null && music is not null && format is not null && grouping is not null)
                    break;
            }
            // v1.15.0: @tmp のフォルダーは、手で扱いを付けていなければ新着の整理（ルートの設定より近いので先に効く）。
            // 2026-11-14 ユーザー指摘「新着の整理が正しく読み込まれない」: 前は登録したフォルダー（ルート）のすぐ下だけで、
            // メディアのフォルダーの中の @tmp（E:\@KX\1_anime\@tmp など）は新着の整理にならなかった。どの深さの @tmp も新着の整理にする
            if (handling is null && IsTempFolderKey(key))
            {
                var depth = key.Count(c => c == '\\') + 1;
                (handling, handlingFrom) = (FolderHandling.Inbox, string.Join('\\', relativePath.Replace('/', '\\').Trim('\\').Split('\\')[..depth]));
            }
            if (key.Length == 0)
                break;
            var slash = key.LastIndexOf('\\');
            key = slash < 0 ? "" : key[..slash];
        }
        return new FolderPolicy(handling ?? FolderHandling.Organize, age ?? AgeRating.Unrated, handlingFrom, ageFrom) {
            IsMusic = music ?? false,
            FormatId = format is null or FolderFormats.NoneId ? null : format,
            FormatFrom = format is null or FolderFormats.NoneId ? null : formatFrom,
            Grouping = grouping is null || grouping.IsAuto ? null : grouping,
            GroupingFrom = grouping is null || grouping.IsAuto ? null : groupingFrom,
        };
    }

    /// <summary>
    /// たくさんの作品をまとめて求めるとき（v1.14.1。起動時の 24 万件）: 作品の場所そのものに設定がなければ、親のフォルダーの結果と同じなので、
    /// 親のフォルダーごとに 1 回だけ求めて使い回す。cache は呼ぶ側が一覧 1 回分だけ持つ。
    /// </summary>
    public FolderPolicy Resolve(string rootId, string relativePath, Dictionary<(string RootId, string Folder), FolderPolicy> cache)
    {
        var key = Key(relativePath);
        if (key.Length == 0 || IsTempFolderKey(key) || _settings.ContainsKey((rootId, key)))
            return Resolve(rootId, key);
        var slash = key.LastIndexOf('\\');
        var parent = slash < 0 ? "" : key[..slash];
        if (!cache.TryGetValue((rootId, parent), out var policy))
            cache[(rootId, parent)] = policy = Resolve(rootId, parent);
        return policy;
    }

    /// <summary>
    /// 一時フォルダーの名前（v1.15.0。2026-11-11 ユーザー希望「各登録フォルダの下にあるtmpフォルダを対象にして新着整理はここを参考にする」、名前は「@tmpにして」）。
    /// 登録したフォルダーのすぐ下のこの名前のフォルダー（大文字小文字は問わない）は、自動で新着の整理になる。手での指定もそのまま使える（同日ユーザー決定「両方使う」）。
    /// </summary>
    public const string TempFolderName = "@tmp";

    private static readonly string TempFolderKey = TempFolderName.ToUpperInvariant();

    /// <summary>キー（大文字）のいちばん下のフォルダーが @tmp か。</summary>
    public static bool IsTempFolderKey(string key) =>
        key == TempFolderKey || key.EndsWith("\\" + TempFolderKey, StringComparison.Ordinal);

    /// <summary>照合用のキー（Windows のパスは大文字小文字を区別しない）。CatalogStore.PathKey と同じ規則。</summary>
    public static string Key(string relativePath) => relativePath.Replace('/', '\\').Trim('\\').ToUpperInvariant();
}
