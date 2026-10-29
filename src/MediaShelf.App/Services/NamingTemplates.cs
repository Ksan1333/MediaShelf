using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.App.Services;

/// <summary>改名案の名前の部分の種類（一括命名画面で色分けする。§5.16）。</summary>
public enum NamePart
{
    Literal,
    Author,
    Title,
    Date,
    Id,
    Episode,
    Version,
}

public sealed record NameSegment(string Text, NamePart Part);

public enum NamingStatus
{
    /// <summary>すでに規則どおり。</summary>
    Conforming,
    /// <summary>規則に合わせた案がある。</summary>
    Proposed,
    /// <summary>要相談: 名前から必要な部分（日付・ID・作者など）を読み取れない、当てはまる規則がない。手で入力する。</summary>
    NeedsReview,
    /// <summary>名前を変えない（写真・画像、テンプレートを空にした種類）。</summary>
    Excluded,
}

/// <summary>どの作品にどのテンプレートを当てるか（媒体と、名前から読み取れたもので決める）。</summary>
public enum NamingRuleKind
{
    Manga,
    YouTube,
    Anime,
    Video,
    VoiceFolder,
    VoiceFile,
    VoiceZip,
    Game,
    Music,
}

/// <summary>規則 1 つ（設定画面の 1 行）。</summary>
public sealed record NamingRuleInfo(NamingRuleKind Kind, string Label, string DefaultTemplate, string Description);

/// <summary>
/// 作品 1 件の改名案。CurrentName と ProposedName は拡張子を除いた名前（フォルダーの作品はフォルダー名）。
/// Rule は当てはめた規則の文字（「マンガ: {年月} {タイトル}」）、Note は要相談の理由など。
/// </summary>
public sealed record NamingProposal(WorkSummary Work, string CurrentName, string? ProposedName, IReadOnlyList<NameSegment> Segments,
    NamingStatus Status, NamingRuleKind? RuleKind, string Rule, string? Note);

/// <summary>
/// 「自分の規則」（v0.25.0）: 決まった形でない名前のための規則。媒体別の規則より先に、上から順に当てはめる（最初に合ったもの 1 つ）。
/// Media は対象（"" すべて（写真・画像を除く）/ Manga / Video / Audio / Music / Game / Photo）。Extensions は拡張子（空白・カンマ区切り。空なら問わない）、
/// FolderContains・NameContains は入っているフォルダー・今の名前に含まれる文字（空なら問わない）。
/// Pattern は今の名前の形（「{作者}_{タイトル}」のように書く。{_} は何でもよい部分。空なら形を問わない）で、そこから読んだ部分は名前の読み取りの値より優先する。
/// Template は新しい名前の形（空なら名前を変えない）。Sample は設定画面で試す名前（保存するだけで、作品には使わない）。
/// </summary>
public sealed record CustomNamingRule(string Name = "", string Media = "", string Extensions = "", string FolderContains = "", string NameContains = "",
    string Pattern = "", string Template = "", string Sample = "");

/// <summary>媒体別のテンプレート（設定で変えられる。空なら名前を変えない）と、自分の規則。</summary>
public sealed class NamingRules
{
    private readonly Dictionary<NamingRuleKind, string> _templates;

    private NamingRules(Dictionary<NamingRuleKind, string> templates, IReadOnlyList<CustomNamingRule> custom, TitleTranslator? translator = null) =>
        (_templates, Custom, Translator) = (templates, custom, translator);

    /// <summary>外国語のタイトルを訳す（v0.26.0。null なら訳さない）。{タイトル} が訳になり、{原題} が元の題になる。</summary>
    public TitleTranslator? Translator { get; }

    public NamingRules WithTranslator(TitleTranslator? translator) => new(_templates, Custom, translator);

    public static NamingRules Default { get; } = new(NamingTemplates.Rules.ToDictionary(r => r.Kind, r => r.DefaultTemplate), []);

    /// <summary>自分の規則（上から順に、媒体別の規則より先に当てはめる）。</summary>
    public IReadOnlyList<CustomNamingRule> Custom { get; }

    public string this[NamingRuleKind kind] => _templates[kind];

    /// <summary>設定ファイルの値から作る（種類の名前 → テンプレート）。無い・使えないものは既定値にする。</summary>
    public static NamingRules From(IReadOnlyDictionary<string, string>? saved, IReadOnlyList<CustomNamingRule>? custom = null)
    {
        var templates = NamingTemplates.Rules.ToDictionary(r => r.Kind, r => r.DefaultTemplate);
        foreach (var (key, value) in saved ?? new Dictionary<string, string>())
        {
            if (Enum.TryParse<NamingRuleKind>(key, out var kind) && templates.ContainsKey(kind) && NamingTemplates.Validate(value) is null)
                templates[kind] = value;
        }
        return new(templates, [.. custom ?? []]);
    }

    public NamingRules With(NamingRuleKind kind, string template) => new(new(_templates) { [kind] = template }, Custom, Translator);

    public NamingRules WithCustom(IEnumerable<CustomNamingRule> custom) => new(_templates, [.. custom], Translator);

    /// <summary>既定値と違うものだけ（設定ファイルに書く）。</summary>
    public Dictionary<string, string> ToSaved() =>
        _templates.Where(t => t.Value != Default[t.Key]).ToDictionary(t => t.Key.ToString(), t => t.Value);
}

/// <summary>
/// 媒体別のファイル名テンプレート（仕様 §2.4 の表の既定値。設定で変えられる）。パターン辞書で読み取った値（作者・日付・ID・話数・版数）から改名案を作る。
/// 書き方: <c>{作者}</c> などの部分と、そのままの文字。<c>&lt; &gt;</c> で囲んだところは、中の部分が読み取れないときだけ省く
/// （<c>&lt;</c> <c>&gt;</c> はファイル名に使えない文字なので、そのままの文字とは混ざらない）。囲んでいない部分が読み取れないものは「要相談」にして、推し量った名前は作らない。
/// 巻・話の書き方（「第1巻」など）は元の名前のまま残す（2026-10-29 ユーザー決定）。
/// </summary>
public static partial class NamingTemplates
{
    public static IReadOnlyList<NamingRuleInfo> Rules { get; } =
    [
        new(NamingRuleKind.Manga, "マンガ", "{年月} {タイトル}", "マンガ（ZIP・CBZ・PDF・画像のフォルダー）"),
        new(NamingRuleKind.YouTube, "YouTube", "{日付} - {タイトル} [{動画ID}]", "YouTube の 11 文字の動画 ID がある動画"),
        new(NamingRuleKind.Anime, "アニメ", "{シリーズ} - {話数}", "話数がある動画"),
        new(NamingRuleKind.Video, "動画", "{作者} - {タイトル}", "そのほかの動画"),
        new(NamingRuleKind.VoiceFolder, "音声", "[{RJ番号}] {タイトル}", "フォルダーの音声作品"),
        new(NamingRuleKind.VoiceFile, "音声（単体）", "{サークル} - {日付} - {タイトル}< [{ID}]>", "単体の音声ファイル"),
        new(NamingRuleKind.VoiceZip, "音声（RJ の ZIP）", "", "RJ 番号のある ZIP の音声作品（既定は名前を変えない）"),
        new(NamingRuleKind.Game, "ゲーム", "{タイトル}< [{RJ番号}]>< v{版数}>< {体験版}>", "ゲーム（フォルダー・EXE・ZIP）"),
        new(NamingRuleKind.Music, "音楽", "<{トラック} >{タイトル}", "音楽フォルダーの曲（フォルダーの右クリックで指定）"),
    ];

    /// <summary>テンプレートで使える部分。</summary>
    public static IReadOnlyList<(string Name, NamePart Part, string Help)> Tokens { get; } =
    [
        ("タイトル", NamePart.Title, "作品名（ゲームは版数・体験版を除いたもの）"),
        ("作者", NamePart.Author, "作者（なければサークル）"),
        ("サークル", NamePart.Author, "サークル（なければ作者）"),
        ("年月", NamePart.Date, "YYYYMM"),
        ("日付", NamePart.Date, "YYYYMMDD"),
        ("シリーズ", NamePart.Title, "話数の前の題"),
        ("話数", NamePart.Episode, "2 桁"),
        ("RJ番号", NamePart.Id, "RJ01234567"),
        ("動画ID", NamePart.Id, "YouTube の 11 文字"),
        ("ID", NamePart.Id, "読み取れた ID（RJ 番号・動画 ID など）"),
        ("版数", NamePart.Version, "1.0（前に v を付けるなら v{版数}）"),
        ("体験版", NamePart.Version, "体験版なら「(体験版)」"),
        ("トラック", NamePart.Episode, "名前の先頭の曲番号（2 桁）"),
        ("アーティスト", NamePart.Author, "作者（なければサークル）"),
        ("アルバム", NamePart.Title, "入っているフォルダーの名前"),
        ("フォルダー", NamePart.Title, "入っているフォルダーの名前"),
        ("元の名前", NamePart.Title, "今の名前（拡張子を除く）"),
        ("原題", NamePart.Title, "訳す前のタイトル（訳さないときはタイトルと同じ）"),
    ];

    public static NamingRuleInfo InfoOf(NamingRuleKind kind) => Rules.Single(r => r.Kind == kind);

    public static string RuleText(NamingRuleKind kind, string template) =>
        $"{InfoOf(kind).Label}: {(template.Length == 0 ? "名前を変えない" : template)}";

    public static NamingProposal Propose(WorkSummary work) => Propose(work, NamingRules.Default);

    public static NamingProposal Propose(WorkSummary work, NamingRules rules)
    {
        var current = work.Unit == WorkUnit.Folder ? Path.GetFileName(work.SourcePath) : Path.GetFileNameWithoutExtension(work.SourcePath);
        foreach (var custom in rules.Custom)
        {
            if (MatchCustom(custom, work, current) is not { } captured)
                continue;
            var values = ValuesOf(work, RuleOf(work), current, rules.Translator);
            // 形から読んだタイトルも訳す
            var translatedCapture = captured.TryGetValue("タイトル", out var capturedTitle) ? rules.Translator?.Translate(capturedTitle) : null;
            return Build(work, current, custom.Template, null, CustomRuleText(custom),
                name => name == "タイトル" && translatedCapture is not null ? translatedCapture
                    : name == "原題" && capturedTitle is not null ? capturedTitle
                    : captured.TryGetValue(name, out var value) ? value : values(name),
                capturedTitle is not null
                    ? TranslatedNote(custom.Template, capturedTitle, translatedCapture ?? capturedTitle)
                    : TranslatedNote(custom.Template, values("原題"), values("タイトル")));
        }
        if (work.Kind is MediaKind.Photo or MediaKind.Image)
            return new(work, current, null, [], NamingStatus.Excluded, null, "写真・画像", "写真・画像は名前を変えません");
        if (RuleOf(work) is not { } kind)
            return new(work, current, null, [], NamingStatus.NeedsReview, null, "規則なし", "種類が決まっていません（要確認の作品）");

        var template = rules[kind];
        var builtIn = ValuesOf(work, kind, current, rules.Translator);
        return Build(work, current, template, kind, RuleText(kind, template), builtIn, TranslatedNote(template, builtIn("原題"), builtIn("タイトル")));
    }

    /// <summary>タイトルを訳した案の説明（訳していなければ null）。</summary>
    private static string? TranslatedNote(string template, string? original, string? title) =>
        original is not null && title is not null && original != title && template.Contains("{タイトル}", StringComparison.Ordinal)
            ? $"タイトルを訳した案（原題: {original}）"
            : null;

    /// <summary>テンプレートと部分の値から改名案を作る。kind が null なら自分の規則。note は案ありのときの説明。</summary>
    private static NamingProposal Build(WorkSummary work, string current, string template, NamingRuleKind? kind, string rule, Func<string, string?> values,
        string? note = null)
    {
        if (template.Length == 0)
            return new(work, current, null, [], NamingStatus.Excluded, kind, rule, kind is null ? "この規則は名前を変えない設定です" : "この種類は名前を変えない設定です");
        var (segments, missing) = Render(template, values);
        if (missing is not null)
            return new(work, current, null, [], NamingStatus.NeedsReview, kind, rule, MissingNote(missing));
        var name = string.Concat(segments.Select(s => s.Text)).Trim();
        if (WorkFileOperations.ValidateName(name) is { } invalid)
            return new(work, current, null, [], NamingStatus.NeedsReview, kind, rule, $"案の名前が使えません（{invalid}）");
        var status = string.Equals(name, current, StringComparison.Ordinal) ? NamingStatus.Conforming : NamingStatus.Proposed;
        return new(work, current, name, segments, status, kind, rule, status == NamingStatus.Proposed ? note : null);
    }

    /// <summary>設定画面の例: 架空の値で名前を作る（読み取れない部分は「?」）。</summary>
    public static string Example(NamingRuleKind? kind, string template)
    {
        if (template.Length == 0)
            return "（名前を変えません）";
        var values = new Dictionary<string, string>
        {
            ["タイトル"] = kind == NamingRuleKind.Anime ? "架空アニメ 第1話" : kind == NamingRuleKind.Music ? "架空の曲" : "架空のタイトル",
            ["トラック"] = "01",
            ["アーティスト"] = "架空アーティスト",
            ["アルバム"] = "架空アルバム",
            ["フォルダー"] = "架空フォルダー",
            ["元の名前"] = "元の名前",
            ["原題"] = "Original Title",
            ["作者"] = "架空作者",
            ["サークル"] = "架空サークル",
            ["年月"] = "202401",
            ["日付"] = "20240105",
            ["シリーズ"] = "架空アニメ",
            ["話数"] = "01",
            ["RJ番号"] = "RJ01234567",
            ["動画ID"] = "abcDEF12345",
            ["ID"] = kind == NamingRuleKind.YouTube ? "abcDEF12345" : "RJ01234567",
            ["版数"] = "1.0",
        };
        var (segments, _) = Render(template, name => values.GetValueOrDefault(name) ?? (name == "体験版" ? null : "?"));
        return string.Concat(segments.Select(s => s.Text)).Trim();
    }

    /// <summary>テンプレートの書き方を確かめる（使えるなら null、使えなければ理由）。空は「名前を変えない」で使える。</summary>
    public static string? Validate(string template)
    {
        if (template.Length == 0)
            return null;
        if (Parse(template, out var error) is not { } parts)
            return error;
        if (!parts.Any(p => p.Token is not null || p.Group?.Any(g => g.Token is not null) == true))
            return "{タイトル} などの部分を 1 つ以上入れてください（名前を変えないなら空にします）";
        return null;
    }

    /// <summary>自分の規則の対象（設定画面の選択肢）。</summary>
    public static IReadOnlyList<(string Key, string Label)> CustomMedia { get; } =
    [
        ("", "すべて（写真・画像を除く）"), ("Manga", "マンガ"), ("Video", "動画"), ("Audio", "音声（音楽を含む）"),
        ("Music", "音楽"), ("Game", "ゲーム"), ("Photo", "写真・画像"),
    ];

    public static string CustomRuleText(CustomNamingRule rule) =>
        $"自分の規則「{(rule.Name.Trim() is { Length: > 0 } name ? name : "名前なし")}」: {(rule.Template.Length == 0 ? "名前を変えない" : rule.Template)}";

    /// <summary>自分の規則を確かめる（使えるなら null、使えなければ理由）。使えない規則は当てはめない。</summary>
    public static string? ValidateCustom(CustomNamingRule rule) =>
        // 条件のない規則はすべての作品に合ってしまう（足したばかりの空の規則で、ほかの規則が効かなくならないように）
        rule.Media.Length == 0 && rule.Extensions.Trim().Length == 0 && rule.FolderContains.Trim().Length == 0
            && rule.NameContains.Trim().Length == 0 && rule.Pattern.Length == 0
            ? "対象・拡張子・フォルダー・名前・今の名前の形のどれか 1 つ以上で、対象を絞ってください"
        : PatternOf(rule.Pattern).Error is { } pattern ? $"今の名前の形: {pattern}"
        : Validate(rule.Template) is { } template ? $"新しい名前の形: {template}"
        : null;

    // ---- 書き間違いの警告（v0.26.0。2026-10-30 ユーザー希望）。使えるが、おそらく思いどおりにならない書き方。保存は止めない ----

    // 作品ごとに違う値になる部分（これがないと、同じフォルダーの作品が同じ名前になる）
    private static readonly string[] DistinctTokens = ["タイトル", "原題", "元の名前", "シリーズ", "話数", "トラック", "ID", "動画ID", "RJ番号"];

    private static readonly (char Open, char Close)[] Brackets = [('(', ')'), ('[', ']'), ('（', '）'), ('【', '】'), ('「', '」'), ('『', '』')];

    /// <summary>テンプレート（新しい名前の形）の警告。書き方が正しくないとき（Validate のエラー）は空。</summary>
    public static IReadOnlyList<string> Warn(string template)
    {
        if (template.Length == 0 || Parse(template, out _) is not { } parts || Validate(template) is not null)
            return [];
        var warnings = new List<string>();
        warnings.AddRange(CommonWarnings(template, parts));
        var tokens = parts.SelectMany(p => p.Group ?? [p]).Select(p => p.Token).OfType<string>().ToHashSet();
        if (!tokens.Overlaps(DistinctTokens))
            warnings.Add("{タイトル} など作品ごとに違う部分がないので、同じフォルダーの作品が同じ名前になります（一括命名では要相談にします）");
        var literal = string.Concat(parts.SelectMany(p => p.Group ?? [p]).Select(p => p.Literal));
        foreach (var (open, close) in Brackets)
        {
            if (literal.Count(c => c == open) != literal.Count(c => c == close))
                warnings.Add($"「{open}」と「{close}」の数が合いません");
        }
        if (template.Contains("  ", StringComparison.Ordinal) || template.Contains("　　", StringComparison.Ordinal))
            warnings.Add("空白が 2 つ続いています");
        if (parts.Count > 0 && (parts[0].Literal is { } first && first.Length > 0 && char.IsWhiteSpace(first[0])
            || parts[^1].Literal is { } last && last.Length > 0 && char.IsWhiteSpace(last[^1])))
            warnings.Add("先頭・末尾の空白は名前から除かれます");
        return warnings;
    }

    /// <summary>今の名前の形の警告。</summary>
    public static IReadOnlyList<string> WarnPattern(string pattern)
    {
        if (pattern.Length == 0 || PatternOf(pattern).Error is not null)
            return [];
        var warnings = new List<string>();
        if (FullWidthBraces().IsMatch(pattern))
            warnings.Add("全角の「｛ ｝」があります。部分は半角の { } で書きます");
        if (UnbracedToken(pattern) is { } name)
            warnings.Add($"「{name}」が {{ }} で囲まれていません（部分として読むなら {{{name}}}）");
        if (AdjacentTokens().IsMatch(pattern))
            warnings.Add("部分が区切りなしで続いています（{作者}{タイトル} のように続けると、前の部分が 1 文字になります）");
        if (!pattern.Contains('{'))
            warnings.Add("部分も {_} もないので、この名前ちょうどの作品にしか合いません");
        return warnings;
    }

    /// <summary>自分の規則の警告。earlier は上にある規則（この規則より先に当てはめる）。</summary>
    public static IReadOnlyList<string> WarnCustom(CustomNamingRule rule, IEnumerable<CustomNamingRule> earlier)
    {
        if (ValidateCustom(rule) is not null)
            return [];
        var warnings = new List<string>();
        warnings.AddRange(WarnPattern(rule.Pattern).Select(w => "今の名前の形: " + w));
        warnings.AddRange(Warn(rule.Template).Select(w => "新しい名前の形: " + w));
        if (rule.Extensions.Contains('*'))
            warnings.Add("拡張子に「*」は要りません（mp4 のように書きます）");
        var captured = PatternOf(rule.Pattern).Names;
        if (rule.Template.Length > 0 && captured.Count > 0 && !captured.Any(n => rule.Template.Contains("{" + n + "}", StringComparison.Ordinal)))
            warnings.Add($"今の名前の形で読んだ部分（{string.Join(" ", captured.Select(n => "{" + n + "}"))}）を、新しい名前の形で使っていません");
        if (earlier.FirstOrDefault(e => ValidateCustom(e) is null && Covers(e, rule)) is { } shadow)
            warnings.Add($"上の規則「{(shadow.Name.Trim() is { Length: > 0 } n ? n : "名前なし")}」が先に当たるので、この規則は使われません");
        return warnings;
    }

    /// <summary>規則 a の条件に合う作品が、規則 b の条件にも必ず合うか（a が b を覆う）。</summary>
    private static bool Covers(CustomNamingRule a, CustomNamingRule b)
    {
        if (a.Pattern.Length > 0 && a.Pattern != b.Pattern)
            return false;
        var mediaCovered = a.Media.Length == 0 ? b.Media != "Photo" : a.Media == b.Media || (a.Media == "Audio" && b.Media == "Music");
        static HashSet<string> Extensions(string text) =>
            text.Split([' ', '　', ',', '、', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.TrimStart('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (aExt, bExt) = (Extensions(a.Extensions), Extensions(b.Extensions));
        var extensionsCovered = aExt.Count == 0 || (bExt.Count > 0 && bExt.IsSubsetOf(aExt));
        static bool Contains(string outer, string inner) =>
            inner.Trim().Length == 0 || outer.Contains(inner.Trim(), StringComparison.OrdinalIgnoreCase);
        return mediaCovered && extensionsCovered && Contains(b.FolderContains, a.FolderContains) && Contains(b.NameContains, a.NameContains);
    }

    /// <summary>テンプレートと今の名前の形の共通の警告（全角の括弧・囲み忘れ・続いた部分）。</summary>
    private static IEnumerable<string> CommonWarnings(string template, List<TemplatePart> parts)
    {
        if (FullWidthBraces().IsMatch(template))
            yield return "全角の「｛ ｝」「＜ ＞」があります。部分と省ける囲みは半角の { } < > で書きます";
        if (UnbracedToken(string.Concat(parts.SelectMany(p => p.Group ?? [p]).Select(p => p.Literal + " "))) is { } name)
            yield return $"「{name}」が {{ }} で囲まれていません（部分にするなら {{{name}}}）";
        foreach (var sequence in parts.Select(p => p.Group ?? (IReadOnlyList<TemplatePart>)[p]).Prepend(parts))
        {
            for (var i = 1; i < sequence.Count; i++)
            {
                if (sequence[i - 1].Token is not null && sequence[i].Token is not null)
                {
                    yield return "部分が区切りなしで続いています（{作者}{タイトル} のように続けると、名前が読みにくくなります）";
                    yield break;
                }
            }
        }
    }

    /// <summary>{ } で囲まれていない部分の名前（2 文字以上のもの。「ID」は言葉の一部として使うことが多いので除く）。</summary>
    private static string? UnbracedToken(string text)
    {
        var plain = BracedPart().Replace(text, " ");
        return Tokens.Select(t => t.Name).Where(n => n.Length >= 2 && n != "ID").OrderByDescending(n => n.Length)
            .FirstOrDefault(n => plain.Contains(n, StringComparison.Ordinal));
    }

    [GeneratedRegex(@"[｛｝＜＞]")]
    private static partial Regex FullWidthBraces();

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex BracedPart();

    [GeneratedRegex(@"\}\{(?!_\})")]
    private static partial Regex AdjacentTokens();

    /// <summary>
    /// 同じフォルダーで同じ名前になる案を要相談にする（v0.26.0）。名前の変更は上書きしないので実行でも止まるが、案の時点で知らせる。
    /// 比べるのはフォルダー・案の名前・拡張子（大文字小文字は区別しない）。
    /// </summary>
    public static IReadOnlyList<NamingProposal> MarkCollisions(IReadOnlyList<NamingProposal> proposals)
    {
        static string? Key(NamingProposal p) => p.Status is NamingStatus.Proposed or NamingStatus.Conforming && p.ProposedName is { } name
            ? $"{p.Work.RootId}|{Path.GetDirectoryName(p.Work.SourcePath)}|{name}{(p.Work.Unit == WorkUnit.Folder ? "" : Path.GetExtension(p.Work.SourcePath))}".ToUpperInvariant()
            : null;
        var counts = proposals.Select(Key).OfType<string>().GroupBy(k => k).Where(g => g.Count() > 1).ToDictionary(g => g.Key, g => g.Count());
        if (counts.Count == 0)
            return proposals;
        return proposals.Select(p => p.Status == NamingStatus.Proposed && Key(p) is { } key && counts.TryGetValue(key, out var count)
            ? p with { ProposedName = null, Segments = [], Status = NamingStatus.NeedsReview, Note = $"ほかの作品と同じ名前「{p.ProposedName}」になります（{count:N0} 件。手で名前を入れてください）" }
            : p).ToList();
    }

    /// <summary>
    /// 設定画面の試し: Sample を今の名前として新しい名前を作る。今の名前の形から読んだ部分を使い、
    /// 名前の読み取りでしかわからない部分は「?」にする（{元の名前} は Sample）。
    /// </summary>
    public static string TryCustom(CustomNamingRule rule)
    {
        if (ValidateCustom(rule) is { } error)
            return error;
        if (rule.Template.Length == 0)
            return "（名前を変えません）";
        var sample = rule.Sample.Trim();
        if (sample.Length == 0)
            return Example(null, rule.Template);
        var captured = new Dictionary<string, string>();
        if (rule.Pattern.Length > 0)
        {
            if (Capture(rule.Pattern, sample) is not { } found)
                return "（試しの名前が「今の名前の形」に合いません）";
            captured = found;
        }
        var (segments, _) = Render(rule.Template, name =>
            captured.GetValueOrDefault(name) ?? (name == "元の名前" ? sample : name == "体験版" ? null : "?"));
        return string.Concat(segments.Select(s => s.Text)).Trim();
    }

    /// <summary>音楽フォルダーの曲か（走査で「音楽フォルダーの曲」と判定したもの）。</summary>
    public static bool IsMusicTrack(WorkSummary work) => work.Kind == MediaKind.Audio && work.Reason == WorkDetector.MusicTrackReason;

    /// <summary>作品に最初に合う自分の規則の番号（どれにも合わなければ -1）。</summary>
    public static int CustomRuleIndex(IReadOnlyList<CustomNamingRule> rules, WorkSummary work)
    {
        var current = work.Unit == WorkUnit.Folder ? Path.GetFileName(work.SourcePath) : Path.GetFileNameWithoutExtension(work.SourcePath);
        for (var i = 0; i < rules.Count; i++)
        {
            if (MatchCustom(rules[i], work, current) is not null)
                return i;
        }
        return -1;
    }

    /// <summary>自分の規則が作品に合うか。合えば今の名前の形から読んだ部分（形がなければ空）、合わなければ null。</summary>
    private static Dictionary<string, string>? MatchCustom(CustomNamingRule rule, WorkSummary work, string current)
    {
        if (ValidateCustom(rule) is not null || !MediaMatches(rule.Media, work))
            return null;
        var extensions = rule.Extensions.Split([' ', '　', ',', '、', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => "." + e.TrimStart('.'))
            .ToList();
        if (extensions.Count > 0
            && (work.Unit == WorkUnit.Folder || !extensions.Contains(Path.GetExtension(work.SourcePath), StringComparer.OrdinalIgnoreCase)))
            return null;
        if (rule.FolderContains.Trim() is { Length: > 0 } folder
            && !(Path.GetDirectoryName(work.SourcePath) ?? "").Contains(folder, StringComparison.OrdinalIgnoreCase))
            return null;
        if (rule.NameContains.Trim() is { Length: > 0 } part && !current.Contains(part, StringComparison.OrdinalIgnoreCase))
            return null;
        return rule.Pattern.Length == 0 ? [] : Capture(rule.Pattern, current);
    }

    private static bool MediaMatches(string media, WorkSummary work) => media switch
    {
        "" => work.Kind is not (MediaKind.Photo or MediaKind.Image),
        "Photo" => work.Kind is MediaKind.Photo or MediaKind.Image,
        "Music" => IsMusicTrack(work),
        _ => Enum.TryParse<MediaKind>(media, out var kind) && work.Kind == kind,
    };

    private static readonly ConcurrentDictionary<string, (Regex? Regex, IReadOnlyList<string> Names, string? Error)> Patterns = new();

    /// <summary>
    /// 今の名前の形を正規表現にする。{部分} は 1 文字以上（短い方を取る）、{_} は何でもよい部分、そのままの文字は大文字小文字を区別しない。
    /// 同じ部分を 2 回書いたときは最初のものを使う。空の形は Regex が null（形を問わない）。
    /// </summary>
    private static (Regex? Regex, IReadOnlyList<string> Names, string? Error) PatternOf(string pattern) =>
        pattern.Length == 0 ? (null, [], null) : Patterns.GetOrAdd(pattern, static pattern =>
        {
            var regex = new StringBuilder("^");
            var names = new List<string>();
            for (var i = 0; i < pattern.Length; i++)
            {
                var ch = pattern[i];
                if (ch == '{')
                {
                    var end = pattern.IndexOf('}', i + 1);
                    if (end < 0)
                        return (null, [], "「{」に対応する「}」がありません");
                    var name = pattern[(i + 1)..end];
                    if (name == "_")
                        regex.Append(".*?");
                    else if (!Tokens.Any(t => t.Name == name))
                        return (null, [], $"「{{{name}}}」は使えません（何でもよい部分は {{_}}）");
                    else if (names.Contains(name))
                        regex.Append(".+?");
                    else
                    {
                        regex.Append($"(?<g{names.Count}>.+?)");
                        names.Add(name);
                    }
                    i = end;
                }
                else if (ch == '}')
                {
                    return (null, [], "「}」に対応する「{」がありません");
                }
                else
                {
                    regex.Append(Regex.Escape(ch.ToString()));
                }
            }
            regex.Append('$');
            return (new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)), names, null);
        });

    /// <summary>名前を今の名前の形に当てて、読んだ部分を返す（合わなければ null）。話数・トラックの数字は 2 桁にする。</summary>
    private static Dictionary<string, string>? Capture(string pattern, string name)
    {
        if (PatternOf(pattern) is not ({ } regex, var names, null))
            return null;
        Match match;
        try
        {
            match = regex.Match(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        if (!match.Success)
            return null;
        var values = new Dictionary<string, string>();
        for (var i = 0; i < names.Count; i++)
        {
            if (match.Groups[$"g{i}"].Value.Trim() is { Length: > 0 } value)
                values[names[i]] = names[i] is "話数" or "トラック" ? TwoDigits(value) : value;
        }
        return values;
    }

    private static NamingRuleKind? RuleOf(WorkSummary work)
    {
        var ids = work.Facts.Where(f => f.Field == NameFields.ExternalId).Select(f => f.Value);
        return work.Kind switch
        {
            MediaKind.Manga => NamingRuleKind.Manga,
            MediaKind.Video when ids.Any(i => YouTubeId(i) is not null) => NamingRuleKind.YouTube,
            MediaKind.Video when work.FirstFact(NameFields.Episode) is not null => NamingRuleKind.Anime,
            MediaKind.Video => NamingRuleKind.Video,
            MediaKind.Audio when IsMusicTrack(work) => NamingRuleKind.Music,
            MediaKind.Audio when work.Unit == WorkUnit.Folder => NamingRuleKind.VoiceFolder,
            MediaKind.Audio when RjOf(work) is not null && work.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) => NamingRuleKind.VoiceZip,
            MediaKind.Audio => NamingRuleKind.VoiceFile,
            MediaKind.Game => NamingRuleKind.Game,
            _ => null,
        };
    }

    /// <summary>{タイトル} に使う題（ゲームは版数・体験版を除き、音楽は先頭の曲番号を除く）。訳すときはこれを訳す。</summary>
    private static string TitleFor(string title, NamingRuleKind? kind) => kind switch
    {
        NamingRuleKind.Game => Clean(VersionText().Replace(EditionText().Replace(title, ""), "")),
        NamingRuleKind.Music => Clean(TrackPrefix().Replace(title, "")),
        _ => title,
    };

    /// <summary>作品の {タイトル} の元（訳す前）。AI で訳す文字を集めるときに使う。</summary>
    public static string NamingTitle(WorkSummary work) => TitleFor(work.Title.Trim(), RuleOf(work));

    /// <summary>作品から部分の値を読む（読み取れないものは null）。</summary>
    private static Func<string, string?> ValuesOf(WorkSummary work, NamingRuleKind? kind, string current, TitleTranslator? translator)
    {
        var title = work.Title.Trim();
        var track = TrackPrefix().Match(current) is { Success: true } trackMatch ? TwoDigits(trackMatch.Groups[1].Value) : null;
        var folder = Path.GetFileName(Path.GetDirectoryName(work.SourcePath)) is { Length: > 0 } parent ? parent : null;
        var date = work.FirstFact(NameFields.Date);
        var ids = work.Facts.Where(f => f.Field == NameFields.ExternalId).Select(f => f.Value).ToList();
        var author = work.FirstFact(NameFields.Author) is { Length: > 0 } a ? a : null;
        var circle = work.FirstFact(NameFields.Circle) is { Length: > 0 } c ? c : null;
        var shownTitle = TitleFor(title, kind);
        var translated = shownTitle.Length > 0 ? translator?.Translate(shownTitle) : null;
        var series = AutoGrouping.SeriesKey(title) is { Length: > 0 } key && key != title ? key : null;
        return name => name switch
        {
            "タイトル" => translated ?? (shownTitle.Length > 0 ? shownTitle : null),
            "原題" => shownTitle.Length > 0 ? shownTitle : null,
            "作者" => author ?? circle,
            "サークル" => circle ?? author,
            "年月" => Month(date),
            "日付" => Day(date),
            "シリーズ" => series is null ? null : translator?.Translate(series) ?? series,
            "話数" => work.FirstFact(NameFields.Episode) is { } episode ? TwoDigits(episode) : null,
            "RJ番号" => RjOf(work),
            "動画ID" => ids.Select(YouTubeId).FirstOrDefault(i => i is not null),
            "ID" => ids.Select(i => i[(i.IndexOf(':') + 1)..]).FirstOrDefault(),
            "版数" => work.FirstFact(NameFields.Version),
            "体験版" => work.FirstFact(NameFields.Edition) == "trial" && !shownTitle.Contains("体験版", StringComparison.Ordinal) ? "(体験版)" : null,
            "トラック" => track,
            "アーティスト" => author ?? circle,
            "アルバム" or "フォルダー" => folder,
            "元の名前" => current.Length > 0 ? current : null,
            _ => null,
        };
    }

    private static string MissingNote(string token) => token switch
    {
        "シリーズ" => "シリーズ名と話数を分けられません",
        "RJ番号" => "RJ 番号がわかりません",
        "動画ID" => "動画 ID がわかりません",
        _ => $"{token}がわかりません",
    };

    private static string? RjOf(WorkSummary work) =>
        work.Facts.Where(f => f.Field == NameFields.ExternalId).Select(f => f.Value)
            .FirstOrDefault(i => i.StartsWith("dlsite:", StringComparison.OrdinalIgnoreCase))?[7..];

    /// <summary>テンプレートの 1 つ: そのままの文字、部分、&lt; &gt; の囲み（中は文字と部分だけ）。</summary>
    private sealed record TemplatePart(string? Literal, string? Token, IReadOnlyList<TemplatePart>? Group);

    private static List<TemplatePart>? Parse(string template, out string? error)
    {
        error = null;
        var top = new List<TemplatePart>();
        List<TemplatePart>? group = null;
        var literal = new StringBuilder();
        void Flush(List<TemplatePart> into)
        {
            if (literal.Length > 0)
                into.Add(new(literal.ToString(), null, null));
            literal.Clear();
        }
        for (var i = 0; i < template.Length; i++)
        {
            var ch = template[i];
            var into = group ?? top;
            switch (ch)
            {
                case '{':
                {
                    var end = template.IndexOf('}', i + 1);
                    if (end < 0)
                    {
                        error = "「{」に対応する「}」がありません";
                        return null;
                    }
                    var name = template[(i + 1)..end];
                    if (!Tokens.Any(t => t.Name == name))
                    {
                        error = $"「{{{name}}}」は使えません（使えるもの: {string.Join(" ", Tokens.Select(t => "{" + t.Name + "}"))}）";
                        return null;
                    }
                    Flush(into);
                    into.Add(new(null, name, null));
                    i = end;
                    break;
                }
                case '}':
                    error = "「}」に対応する「{」がありません";
                    return null;
                case '<':
                    if (group is not null)
                    {
                        error = "「<」の中に「<」は入れられません";
                        return null;
                    }
                    Flush(top);
                    group = [];
                    break;
                case '>':
                    if (group is null)
                    {
                        error = "「>」に対応する「<」がありません";
                        return null;
                    }
                    Flush(group);
                    top.Add(new(null, null, group));
                    group = null;
                    break;
                case '\\' or '/' or ':' or '*' or '?' or '"' or '|':
                    error = $"「{ch}」はファイル名に使えません";
                    return null;
                default:
                    literal.Append(ch);
                    break;
            }
        }
        if (group is not null)
        {
            error = "「<」に対応する「>」がありません";
            return null;
        }
        Flush(top);
        return top;
    }

    /// <summary>テンプレートから名前の部分を作る。囲んでいない部分が読み取れなければ、その部分の名前を返す。</summary>
    private static (List<NameSegment> Segments, string? Missing) Render(string template, Func<string, string?> value)
    {
        var parts = Parse(template, out _) ?? [];
        var segments = new List<NameSegment>();
        foreach (var part in parts)
        {
            if (part.Group is { } group)
            {
                var inner = new List<NameSegment>();
                var complete = true;
                foreach (var item in group)
                {
                    if (item.Token is { } token)
                    {
                        if (value(token) is not { } text)
                        {
                            complete = false;
                            break;
                        }
                        inner.Add(new(text, PartOf(token)));
                    }
                    else
                    {
                        inner.Add(new(item.Literal!, NamePart.Literal));
                    }
                }
                if (complete)
                    segments.AddRange(inner);
            }
            else if (part.Token is { } token)
            {
                if (value(token) is not { } text)
                    return ([], token);
                segments.Add(new(text, PartOf(token)));
            }
            else
            {
                segments.Add(new(part.Literal!, NamePart.Literal));
            }
        }
        return (segments, null);
    }

    private static NamePart PartOf(string token) => Tokens.First(t => t.Name == token).Part;

    /// <summary>"yyyy-MM" / "yyyy-MM-dd" → "yyyyMM"。</summary>
    private static string? Month(string? date) => date is { Length: >= 7 } ? date[..4] + date[5..7] : null;

    /// <summary>"yyyy-MM-dd" → "yyyyMMdd"（年月だけなら null）。</summary>
    private static string? Day(string? date) => date is { Length: 10 } ? date[..4] + date[5..7] + date[8..10] : null;

    /// <summary>YouTube の動画 ID（11 文字）なら ID。</summary>
    private static string? YouTubeId(string externalId)
    {
        var colon = externalId.IndexOf(':');
        var source = externalId[..colon];
        var value = externalId[(colon + 1)..];
        return source is "id" or "youtube" && YouTubeIdPattern().IsMatch(value) ? value : null;
    }

    /// <summary>数字なら 2 桁（「1」→「01」）。数字でなければそのまま。</summary>
    private static string TwoDigits(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n.ToString("00", CultureInfo.InvariantCulture) : text;

    private static string Clean(string text) => MultiSpace().Replace(text, " ").Trim(' ', '　', '-', '_');

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex YouTubeIdPattern();

    // 版数（「ver1.4.1」「v1.0」）。パターン辞書の P15 と同じ形
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:ver\.?\s?\d+(?:\.\d+){0,3}|v\d+(?:\.\d+){1,3})(?![\d.])", RegexOptions.IgnoreCase)]
    private static partial Regex VersionText();

    // 区切り（空白・_・括弧）のあとの「体験版」などだけを外す（「架空の体験版」のような題の一部は残す）
    [GeneratedRegex(@"(?:(?<=^|[\s　_])[（(]?|[（(])(?:体験版|製品版|DEMO|trial)[)）]?", RegexOptions.IgnoreCase)]
    private static partial Regex EditionText();

    // 曲番号: 「01 曲」「1. 曲」「01_曲」「01-曲」「track01 曲」「Tr.3 曲」（日付の 8 桁は含めない）
    [GeneratedRegex(@"^(?:tr(?:ack)?\.?\s*|トラック\s*)?(\d{1,3})(?:\s*[._\-)\]]\s*|\s+)(?=\S)", RegexOptions.IgnoreCase)]
    private static partial Regex TrackPrefix();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();
}
