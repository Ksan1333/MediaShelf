using System.Text;
using System.Text.RegularExpressions;
using MediaShelf.Data;

namespace MediaShelf.App.Transcription;

/// <summary>
/// 年齢区分が R18 の作品の起こし方（2026-12-21 ユーザー希望「もっとエロい言葉に対応してほしい。アクメが悪夢になっている」
/// 「喘ぎ声の時とかは♡つけたり、こまかい喘ぎ声を表現してほしい」「濁点の喘ぎも表現してほしい」）。
/// Whisper に言葉と書き方の手がかり（--prompt）を渡し、起こした文の聞き違いを直して、喘ぎ声とエロい言葉の行に ♡ を付ける。
/// 濁点の喘ぎ（あ゛っ）は文字からは分からないので、手がかりの例文で Whisper に書かせる。
/// </summary>
public static partial class AdultSpeech
{
    /// <summary>
    /// 手がかりの文。whisper.cpp は --max-context の数より長い手がかりの終わりの方だけを使う（そのとき前の文は混ぜない）ので、
    /// 大事な書き方の例を終わりに置き、--max-context（<see cref="PromptTokens"/>）より確かに長くしておく。
    /// </summary>
    public const string Prompt =
        "成人向け作品の音声を、喘ぎ声や息づかいも省かずに、聞こえたとおりに書き起こした字幕。"
        + "言葉: アクメ、イク、イっちゃう、イクイク、気持ちいい、おまんこ、おちんちん、ちんぽ、クリ、乳首、中出し、潮吹き、フェラ、手マン、"
        + "パイズリ、騎乗位、バック、正常位、ピストン、奥、子宮、精子、ザーメン、射精、絶頂、敏感、ぐちょぐちょ、とろとろ。"
        + "書き方: 喘ぎ声とエロい言葉には♡を付け、濁った喘ぎは濁点で書く。"
        + "「んっ…♡」「はぁ…はぁ…♡」「あっ♡あっ♡あっ♡」「んぅ…♡」「ひぅっ♡」「あ゛っ♡」「お゛ぉっ♡」「ん゛ぅっ♡」「い゛ぐっ♡」"
        + "「だめぇっ♡」「もっと奥…♡」「すごいっ♡」「イクッ♡イっちゃう♡」「アクメきちゃう♡」「気持ちいいっ♡」";

    /// <summary>--max-context に渡す数（手がかりの終わりのこれだけのトークンを使い、前の文は混ぜない）。</summary>
    public const int PromptTokens = 128;

    /// <summary>聞き違いの直し（R18 の作品だけ。ふつうの動画では直さない）。</summary>
    private static readonly (string From, string To)[] Fixes =
    [
        ("悪夢", "アクメ"),
        ("行く行く", "イクイク"),
        ("行っちゃう", "イっちゃう"),
        ("行っちゃ", "イっちゃ"),
        ("行くっ", "イクッ"),
    ];

    /// <summary>♡ を付ける言葉（これを含む行は、文の終わりに ♡）。</summary>
    private static readonly string[] Words =
        ["イク", "イッ", "イっ", "アクメ", "気持ちい", "きもちい", "おまんこ", "ちんぽ", "おちんちん", "中出し", "奥", "だめぇ", "ダメぇ", "すごいっ", "もっと", "絶頂"];

    /// <summary>起こした文を、R18 の作品の書き方に直す。</summary>
    public static IReadOnlyList<SpokenLine> Touch(IReadOnlyList<SpokenLine> lines) => [.. lines.Select(l => l with { Text = Touch(l.Text) })];

    internal static string Touch(string text)
    {
        foreach (var (from, to) in Fixes)
            text = text.Replace(from, to, StringComparison.Ordinal);
        if (text.Contains('♡', StringComparison.Ordinal))
            return text; // Whisper が自分で付けた
        if (MoanPattern().IsMatch(text))
        {
            // 喘ぎ声だけの行: 区切りごとに ♡（「あっ、あっ」→「あっ♡あっ♡」）
            var parts = MoanSplit().Split(text).Where(p => p.Length > 0);
            return string.Concat(parts.Select(p => p + "♡"));
        }
        if (Words.Any(w => text.Contains(w, StringComparison.Ordinal)))
            return EndMark().Replace(text, "") + "♡";
        return text;
    }

    /// <summary>喘ぎ声だけの行（あ・ん・は などと小さい字・のばす棒・濁点・区切りだけ）。</summary>
    [GeneratedRegex(@"^[\s、。,.!?！？…〜~ー゛゙っッぁぃぅぇぉゃゅょあいうえおんはひふへほアイウエオンハヒフヘホァィゥェォ]*[あいうえおんはひふへほアイウエオンハヒフヘホぁぃぅぇぉ][\s、。,.!?！？…〜~ー゛゙っッぁぃぅぇぉゃゅょあいうえおんはひふへほアイウエオンハヒフヘホァィゥェォ]*$")]
    private static partial Regex MoanPattern();

    [GeneratedRegex(@"[\s、。,.]+")]
    private static partial Regex MoanSplit();

    [GeneratedRegex(@"[。.]+$")]
    private static partial Regex EndMark();

    /// <summary>whisper-cli の引数ファイル（@ファイル。1 行に 1 つ、UTF-8。コマンド行では日本語が化ける）。</summary>
    internal static string ResponseFile(IEnumerable<string> arguments) => string.Concat(arguments.Select(a => a.ReplaceLineEndings(" ") + "\n"));

    internal static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
