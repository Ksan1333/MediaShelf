using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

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
}

/// <summary>規則 1 つ（設定画面の 1 行）。</summary>
public sealed record NamingRuleInfo(NamingRuleKind Kind, string Label, string DefaultTemplate, string Description);

/// <summary>
/// 作品 1 件の改名案。CurrentName と ProposedName は拡張子を除いた名前（フォルダーの作品はフォルダー名）。
/// Rule は当てはめた規則の文字（「マンガ: {年月} {タイトル}」）、Note は要相談の理由など。
/// </summary>
public sealed record NamingProposal(WorkSummary Work, string CurrentName, string? ProposedName, IReadOnlyList<NameSegment> Segments,
    NamingStatus Status, NamingRuleKind? RuleKind, string Rule, string? Note);

/// <summary>媒体別のテンプレート（設定で変えられる。空なら名前を変えない）。</summary>
public sealed class NamingRules
{
    private readonly Dictionary<NamingRuleKind, string> _templates;

    private NamingRules(Dictionary<NamingRuleKind, string> templates) => _templates = templates;

    public static NamingRules Default { get; } = new(NamingTemplates.Rules.ToDictionary(r => r.Kind, r => r.DefaultTemplate));

    public string this[NamingRuleKind kind] => _templates[kind];

    /// <summary>設定ファイルの値から作る（種類の名前 → テンプレート）。無い・使えないものは既定値にする。</summary>
    public static NamingRules From(IReadOnlyDictionary<string, string>? saved)
    {
        var templates = NamingTemplates.Rules.ToDictionary(r => r.Kind, r => r.DefaultTemplate);
        foreach (var (key, value) in saved ?? new Dictionary<string, string>())
        {
            if (Enum.TryParse<NamingRuleKind>(key, out var kind) && templates.ContainsKey(kind) && NamingTemplates.Validate(value) is null)
                templates[kind] = value;
        }
        return new(templates);
    }

    public NamingRules With(NamingRuleKind kind, string template) => new(new(_templates) { [kind] = template });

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
    ];

    public static NamingRuleInfo InfoOf(NamingRuleKind kind) => Rules.Single(r => r.Kind == kind);

    public static string RuleText(NamingRuleKind kind, string template) =>
        $"{InfoOf(kind).Label}: {(template.Length == 0 ? "名前を変えない" : template)}";

    public static NamingProposal Propose(WorkSummary work) => Propose(work, NamingRules.Default);

    public static NamingProposal Propose(WorkSummary work, NamingRules rules)
    {
        var current = work.Unit == WorkUnit.Folder ? Path.GetFileName(work.SourcePath) : Path.GetFileNameWithoutExtension(work.SourcePath);
        if (work.Kind is MediaKind.Photo or MediaKind.Image)
            return new(work, current, null, [], NamingStatus.Excluded, null, "写真・画像", "写真・画像は名前を変えません");
        if (RuleOf(work) is not { } kind)
            return new(work, current, null, [], NamingStatus.NeedsReview, null, "規則なし", "種類が決まっていません（要確認の作品）");

        var template = rules[kind];
        var rule = RuleText(kind, template);
        if (template.Length == 0)
            return new(work, current, null, [], NamingStatus.Excluded, kind, rule, "この種類は名前を変えない設定です");
        var (segments, missing) = Render(template, ValuesOf(work, kind));
        if (missing is not null)
            return new(work, current, null, [], NamingStatus.NeedsReview, kind, rule, MissingNote(missing));
        var name = string.Concat(segments.Select(s => s.Text)).Trim();
        if (WorkFileOperations.ValidateName(name) is { } invalid)
            return new(work, current, null, [], NamingStatus.NeedsReview, kind, rule, $"案の名前が使えません（{invalid}）");
        var status = string.Equals(name, current, StringComparison.Ordinal) ? NamingStatus.Conforming : NamingStatus.Proposed;
        return new(work, current, name, segments, status, kind, rule, null);
    }

    /// <summary>設定画面の例: 架空の値で名前を作る（読み取れない部分は「?」）。</summary>
    public static string Example(NamingRuleKind kind, string template)
    {
        if (template.Length == 0)
            return "（名前を変えません）";
        var values = new Dictionary<string, string>
        {
            ["タイトル"] = kind == NamingRuleKind.Anime ? "架空アニメ 第1話" : "架空のタイトル",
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

    private static NamingRuleKind? RuleOf(WorkSummary work)
    {
        var ids = work.Facts.Where(f => f.Field == NameFields.ExternalId).Select(f => f.Value);
        return work.Kind switch
        {
            MediaKind.Manga => NamingRuleKind.Manga,
            MediaKind.Video when ids.Any(i => YouTubeId(i) is not null) => NamingRuleKind.YouTube,
            MediaKind.Video when work.FirstFact(NameFields.Episode) is not null => NamingRuleKind.Anime,
            MediaKind.Video => NamingRuleKind.Video,
            MediaKind.Audio when work.Unit == WorkUnit.Folder => NamingRuleKind.VoiceFolder,
            MediaKind.Audio when RjOf(work) is not null && work.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) => NamingRuleKind.VoiceZip,
            MediaKind.Audio => NamingRuleKind.VoiceFile,
            MediaKind.Game => NamingRuleKind.Game,
            _ => null,
        };
    }

    /// <summary>作品から部分の値を読む（読み取れないものは null）。</summary>
    private static Func<string, string?> ValuesOf(WorkSummary work, NamingRuleKind kind)
    {
        var title = work.Title.Trim();
        var date = work.FirstFact(NameFields.Date);
        var ids = work.Facts.Where(f => f.Field == NameFields.ExternalId).Select(f => f.Value).ToList();
        var author = work.FirstFact(NameFields.Author) is { Length: > 0 } a ? a : null;
        var circle = work.FirstFact(NameFields.Circle) is { Length: > 0 } c ? c : null;
        var gameTitle = Clean(VersionText().Replace(EditionText().Replace(title, ""), ""));
        var shownTitle = kind == NamingRuleKind.Game ? gameTitle : title;
        return name => name switch
        {
            "タイトル" => shownTitle.Length > 0 ? shownTitle : null,
            "作者" => author ?? circle,
            "サークル" => circle ?? author,
            "年月" => Month(date),
            "日付" => Day(date),
            "シリーズ" => AutoGrouping.SeriesKey(title) is { Length: > 0 } series && series != title ? series : null,
            "話数" => work.FirstFact(NameFields.Episode) is { } episode
                ? int.TryParse(episode, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n.ToString("00", CultureInfo.InvariantCulture) : episode
                : null,
            "RJ番号" => RjOf(work),
            "動画ID" => ids.Select(YouTubeId).FirstOrDefault(i => i is not null),
            "ID" => ids.Select(i => i[(i.IndexOf(':') + 1)..]).FirstOrDefault(),
            "版数" => work.FirstFact(NameFields.Version),
            "体験版" => work.FirstFact(NameFields.Edition) == "trial" && !shownTitle.Contains("体験版", StringComparison.Ordinal) ? "(体験版)" : null,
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

    private static string Clean(string text) => MultiSpace().Replace(text, " ").Trim(' ', '　', '-', '_');

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex YouTubeIdPattern();

    // 版数（「ver1.4.1」「v1.0」）。パターン辞書の P15 と同じ形
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:ver\.?\s?\d+(?:\.\d+){0,3}|v\d+(?:\.\d+){1,3})(?![\d.])", RegexOptions.IgnoreCase)]
    private static partial Regex VersionText();

    // 区切り（空白・_・括弧）のあとの「体験版」などだけを外す（「架空の体験版」のような題の一部は残す）
    [GeneratedRegex(@"(?:(?<=^|[\s　_])[（(]?|[（(])(?:体験版|製品版|DEMO|trial)[)）]?", RegexOptions.IgnoreCase)]
    private static partial Regex EditionText();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();
}
