using System.Text;
using System.Text.RegularExpressions;
using MediaShelf.Data;

namespace MediaShelf.App.Transcription;

/// <summary>
/// 年齢区分が R18 の作品の起こし方（2026-12-21 ユーザー希望「もっとエロい言葉に対応してほしい。アクメが悪夢になっている」
/// 「喘ぎ声の時とかは♡つけたり、こまかい喘ぎ声を表現してほしい」「濁点の喘ぎも表現してほしい」）。
/// Whisper に言葉と書き方の手がかり（--prompt）を渡し、起こした文の聞き違いを直して、喘ぎ声とエロい言葉の行に ♡ を付ける。
/// 濁点の喘ぎ（あ゛っ）は、手がかりの例文で Whisper に書かせるほか、長く伸ばした叫び（あああ…・おーおーおー）を濁点で書く
/// （音の濁りを聞き分けてはいない。Whisper は濁点をほとんど書かなかった。2026-12-21 に実際の 1 本で確かめた）。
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

    /// <summary>
    /// 聞き違いの直し（R18 の作品だけ。ふつうの動画では直さない）。2026-12-21 に実際の 1 本の起こした文で見つけたもの
    /// （「行く！行く！」「あくま登ってきた」「このちっぽ」「生死を」「制服されて」「腹ばされちゃう」「イエス、イエス、…」「聞く聞く聞く」）。
    /// 「いくら」「言った」のような、ふつうの言葉は直さない（イク は、続くのが区切り・イク・終わりのときだけ）。
    /// </summary>
    private static readonly (Regex From, string To)[] Fixes =
    [
        (new(@"悪夢|あくま"), "アクメ"),
        (new(@"(?:行く|いく)(?=$|[!！?？、。,.…ー〜ぅっッ♡\s]|行く|いく|イク)"), "イク"),
        (new(@"(?:行っ|いっ)(?=ちゃ)"), "イっ"),
        (new(@"行って(?=る)"), "イって"),
        (new(@"いっく"), "イック"),
        (new(@"(?<!落)ちっぽ"), "チンポ"),
        (new(@"生死"), "精子"),
        (new(@"制服(?=され)"), "征服"),
        (new(@"腹[ばま](?=され|せ)"), "孕ま"),
    ];

    /// <summary>繰り返すと イク の聞き違い（1 回なら直さない）。</summary>
    private static readonly Regex RepeatedMishearing = new(@"(?:(?:イエス|聞く)[、,\s]*){2,}");

    /// <summary>♡ を付ける言葉（これを含む行は、文の終わりに ♡）。</summary>
    private static readonly string[] Words =
        ["イク", "イッ", "イっ", "アクメ", "気持ちい", "きもちい", "まんこ", "マンコ", "ちんぽ", "チンポ", "おちんちん", "中出し", "精子", "孕ま", "奥", "だめぇ", "ダメぇ", "すごいっ", "もっと", "好き", "絶頂", "メス"];

    /// <summary>起こした文を、R18 の作品の書き方に直す。</summary>
    public static IReadOnlyList<SpokenLine> Touch(IReadOnlyList<SpokenLine> lines) => [.. lines.Select(l => l with { Text = Touch(l.Text) })];

    internal static string Touch(string text)
    {
        var whisperHearts = text.Contains('♡', StringComparison.Ordinal);
        // 長く伸ばした叫びは濁点で（「あああ…」→「あ゛あ゛あ゛ぁぁぁっ」、「おーおーおーおー」→「お゛っ♡お゛っ♡…」）
        text = LongScream().Replace(text, m => Scream(m.Value[0]));
        text = OhMoans().Replace(text, m => string.Concat(Enumerable.Repeat("お゛っ♡", Math.Min(m.Value.Count(c => c is 'お' or 'オ'), 4))) + (m.Value.Count(c => c is 'お' or 'オ') > 4 ? "…" : ""));
        text = SpokenRepeats.Shorten(text);
        text = RepeatedMishearing.Replace(text, m => m.Value.Replace("イエス", "イク", StringComparison.Ordinal).Replace("聞く", "イク", StringComparison.Ordinal));
        foreach (var (from, to) in Fixes)
            text = from.Replace(text, to);
        if (whisperHearts)
            return text; // Whisper が自分で付けた
        if (MoanPattern().IsMatch(text))
        {
            // 喘ぎ声だけの行: 区切りごとに ♡（「あっ、あっ」→「あっ♡あっ♡」）
            var parts = MoanSplit().Split(text).Where(p => p.Length > 0);
            return string.Concat(parts.Select(p => p.TrimEnd('…').EndsWith('♡') ? p : p + "♡"));
        }
        if (text.EndsWith('♡'))
            return text;
        if (Words.Any(w => text.Contains(w, StringComparison.Ordinal)))
            return EndMark().Replace(text, "") + "♡";
        return text;
    }

    private static string Scream(char c) => c switch
    {
        'あ' => "あ゛あ゛あ゛ぁぁぁっ",
        'ア' => "ア゛ア゛ア゛ァァァッ",
        'お' => "お゛お゛お゛ぉぉぉっ",
        _ => "オ゛オ゛オ゛ォォォッ",
    };

    /// <summary>7 字以上伸ばした「あ」「お」。</summary>
    [GeneratedRegex(@"([あアおオ])\1{6,}")]
    private static partial Regex LongScream();

    /// <summary>4 回以上続く「おー」「お」。</summary>
    [GeneratedRegex(@"(?:[おオ][ーぉォ]?[、,\s]*){4,}")]
    private static partial Regex OhMoans();

    /// <summary>喘ぎ声だけの行（あ・ん・は などと小さい字・のばす棒・濁点・♡・区切りだけ）。</summary>
    [GeneratedRegex(@"^[\s、。,.!?！？…〜~ー゛゙っッ♡ぁぃぅぇぉゃゅょあいうえおんはひふへほアイウエオンハヒフヘホァィゥェォ]*[あいうえおんはひふへほアイウエオンハヒフヘホぁぃぅぇぉ][\s、。,.!?！？…〜~ー゛゙っッ♡ぁぃぅぇぉゃゅょあいうえおんはひふへほアイウエオンハヒフヘホァィゥェォ]*$")]
    private static partial Regex MoanPattern();

    [GeneratedRegex(@"[\s、。,.]+")]
    private static partial Regex MoanSplit();

    /// <summary>♡ の前に残さない区切り（「変になっちゃう、♡」にしない）。</summary>
    [GeneratedRegex(@"[。.、,\s]+$")]
    private static partial Regex EndMark();

    /// <summary>whisper-cli の引数ファイル（@ファイル。1 行に 1 つ、UTF-8。コマンド行では日本語が化ける）。</summary>
    internal static string ResponseFile(IEnumerable<string> arguments) => string.Concat(arguments.Select(a => a.ReplaceLineEndings(" ") + "\n"));

    internal static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
