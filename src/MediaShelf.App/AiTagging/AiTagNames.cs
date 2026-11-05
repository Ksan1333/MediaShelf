using System.IO;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.AiTagging;

/// <summary>
/// AI のタグの名前（v0.51.0。2026-10-30 ユーザー決定: 「AI:」の分類で分ける。翻訳対応表を用意し、表にないものは英語のまま）。
/// 表はアプリに入れた ai-tags.ja.txt と、設定で書いた行（同じタグなら設定の行が勝つ）。英語のままのタグは _ を空白にする（顔文字は除く）。
/// </summary>
public sealed class AiTagNames
{
    /// <summary>
    /// 前の版（v0.51.0〜v0.67.0）の AI のタグの軸（「AI:長い髪」）。v0.68.0 から名前には付けない（2026-11-05 ユーザー決定「見にくいのでなくしてほしい」）。
    /// 表の訳が使える名前かを確かめるのにだけ使う。
    /// </summary>
    public const string Axis = "AI";

    /// <summary>
    /// これより高い信頼率のタグだけを付ける（v0.68.0。2026-11-05 ユーザー決定「信頼率が60%以下のものは出さない」）。
    /// キャラクターは WdTagger.CharacterThreshold（0.85）のまま。
    /// </summary>
    public const float MinScore = 0.60f;

    private const string ResourceName = "MediaShelf.AiTags.ja.txt";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> BuiltIn = new(() =>
    {
        using var stream = typeof(AiTagNames).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"{ResourceName} がありません");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd()).Entries;
    });

    /// <summary>_ を空白にしない名前（顔文字。WD タガーの例と同じ）。</summary>
    private static readonly HashSet<string> Kaomoji =
    [
        "0_0", "(o)_(o)", "+_+", "+_-", "._.", "<o>_<o>", "<|>_<|>", "=_=", ">_<", "3_3", "6_9", ">_o", "@_@", "^_^", "o_o",
        "u_u", "x_x", "|_|", "||_||",
    ];

    private readonly IReadOnlyDictionary<string, string> _entries;

    private AiTagNames(IReadOnlyDictionary<string, string> entries) => _entries = entries;

    /// <summary>アプリに入れた表の行数。</summary>
    public static int BuiltInCount => BuiltIn.Value.Count;

    /// <summary>アプリに入れた表に、設定で書いた行（userText）を重ねる。</summary>
    public static AiTagNames Create(string? userText)
    {
        var entries = new Dictionary<string, string>(BuiltIn.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (english, japanese) in Parse(userText).Entries)
            entries[english] = japanese;
        return new(entries);
    }

    /// <summary>付けるタグの名前（「長い髪」、表にないものは「long hair」。v0.68.0 から「AI:」は付けない）。</summary>
    public string TagFor(string danbooruName) => Translate(danbooruName);

    /// <summary>訳（表にないものは英語のまま、_ は空白に）。</summary>
    public string Translate(string danbooruName) =>
        _entries.TryGetValue(danbooruName, out var japanese) ? japanese : Readable(danbooruName);

    public static string Readable(string danbooruName) =>
        Kaomoji.Contains(danbooruName) ? danbooruName : danbooruName.Replace('_', ' ');

    /// <summary>
    /// 表の文字を読む。1 行に「英語 = 日本語」。# で始まる行と空行は飛ばす。英語は空白で書いてもよい（_ にそろえる）。
    /// 読めない行は警告にする。
    /// </summary>
    public static (IReadOnlyDictionary<string, string> Entries, IReadOnlyList<string> Warnings) Parse(string? text)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var lines = (text ?? "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var equals = line.LastIndexOf(" = ", StringComparison.Ordinal) is var spaced and >= 0 ? spaced : line.IndexOf('=');
            var width = equals >= 0 && line.AsSpan(equals).StartsWith(" = ") ? 3 : 1;
            var english = equals > 0 ? line[..equals].Trim().Replace(' ', '_') : "";
            var japanese = equals > 0 ? line[(equals + width)..].Trim() : "";
            if (english.Length == 0 || japanese.Length == 0)
            {
                warnings.Add($"{i + 1} 行目: 「英語 = 日本語」の形で書いてください");
                continue;
            }
            if (TagNames.Validate(Axis + ":" + japanese) is { } error)
            {
                warnings.Add($"{i + 1} 行目: {error}");
                continue;
            }
            entries[english] = japanese;
        }
        return (entries, warnings);
    }
}
