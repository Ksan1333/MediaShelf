using System.Globalization;
using System.IO;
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
    /// <summary>規則の対象外（写真・画像は名前を変えない）。</summary>
    Excluded,
}

/// <summary>
/// 作品 1 件の改名案。CurrentName と ProposedName は拡張子を除いた名前（フォルダーの作品はフォルダー名）。
/// Rule は当てはめた規則の名前、Note は要相談の理由など。
/// </summary>
public sealed record NamingProposal(WorkSummary Work, string CurrentName, string? ProposedName, IReadOnlyList<NameSegment> Segments,
    NamingStatus Status, string Rule, string? Note);

/// <summary>
/// 媒体別のファイル名テンプレート（仕様 §2.4 の表の既定値）。パターン辞書で読み取った値（作者・日付・ID・話数・版数）から改名案を作る。
/// 必要な部分が読み取れないものは「要相談」にして、推し量った名前は作らない。巻・話の書き方（「第1巻」など）は元の名前のまま残す。
/// </summary>
public static partial class NamingTemplates
{
    public const string MangaRule = "マンガ: YYYYMM タイトル";
    public const string YouTubeRule = "YouTube: YYYYMMDD - タイトル [動画ID]";
    public const string AnimeRule = "アニメ: シリーズ - NN";
    public const string VideoRule = "動画: 作者 - タイトル";
    public const string VoiceFolderRule = "音声: [RJ番号] タイトル";
    public const string VoiceFileRule = "音声（単体）: サークル - YYYYMMDD - タイトル [ID]";
    public const string GameRule = "ゲーム: タイトル [RJ番号] vX.Y";
    public const string VoiceZipRule = "音声（RJ の ZIP）: 未定";

    public static NamingProposal Propose(WorkSummary work)
    {
        var current = work.Unit == WorkUnit.Folder ? Path.GetFileName(work.SourcePath) : Path.GetFileNameWithoutExtension(work.SourcePath);
        var title = work.Title.Trim();
        var date = work.FirstFact(NameFields.Date);
        var ids = work.Facts.Where(f => f.Field == NameFields.ExternalId).Select(f => f.Value).ToList();
        var rj = ids.FirstOrDefault(i => i.StartsWith("dlsite:", StringComparison.OrdinalIgnoreCase))?[7..];

        NamingProposal Review(string rule, string note) => new(work, current, null, [], NamingStatus.NeedsReview, rule, note);
        NamingProposal Make(string rule, params NameSegment[] segments)
        {
            var name = string.Concat(segments.Select(s => s.Text)).Trim();
            if (WorkFileOperations.ValidateName(name) is { } invalid)
                return Review(rule, $"案の名前が使えません（{invalid}）");
            var status = string.Equals(name, current, StringComparison.Ordinal) ? NamingStatus.Conforming : NamingStatus.Proposed;
            return new NamingProposal(work, current, name, segments, status, rule, null);
        }

        switch (work.Kind)
        {
            case MediaKind.Photo or MediaKind.Image:
                return new NamingProposal(work, current, null, [], NamingStatus.Excluded, "写真・画像", "写真・画像は名前を変えません");
            case MediaKind.Manga:
                if (Month(date) is not { } month)
                    return Review(MangaRule, "発行の年月がわかりません");
                return Make(MangaRule, new(month, NamePart.Date), new(" ", NamePart.Literal), new(title, NamePart.Title));
            case MediaKind.Video:
                if (ids.Select(YouTubeId).FirstOrDefault(i => i is not null) is { } video)
                {
                    if (Day(date) is not { } day)
                        return Review(YouTubeRule, "投稿日がわかりません");
                    return Make(YouTubeRule, new(day, NamePart.Date), new(" - ", NamePart.Literal), new(title, NamePart.Title),
                        new(" [", NamePart.Literal), new(video, NamePart.Id), new("]", NamePart.Literal));
                }
                if (work.FirstFact(NameFields.Episode) is { } episode)
                {
                    var series = AutoGrouping.SeriesKey(title);
                    if (series.Length == 0 || series == title)
                        return Review(AnimeRule, "シリーズ名と話数を分けられません");
                    var number = int.TryParse(episode, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n.ToString("00", CultureInfo.InvariantCulture) : episode;
                    return Make(AnimeRule, new(series, NamePart.Title), new(" - ", NamePart.Literal), new(number, NamePart.Episode));
                }
                if (AuthorOf(work) is not { } author)
                    return Review(VideoRule, "作者がわかりません");
                return Make(VideoRule, new(author, NamePart.Author), new(" - ", NamePart.Literal), new(title, NamePart.Title));
            case MediaKind.Audio when work.Unit == WorkUnit.Folder:
                if (rj is null)
                    return Review(VoiceFolderRule, "RJ 番号がわかりません");
                return Make(VoiceFolderRule, new("[", NamePart.Literal), new(rj, NamePart.Id), new("] ", NamePart.Literal), new(title, NamePart.Title));
            case MediaKind.Audio when rj is not null && work.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase):
                return Review(VoiceZipRule, "ZIP の音声作品の名前の規則はまだ決まっていません（確認をお願いしています）");
            case MediaKind.Audio:
            {
                var circle = work.FirstFact(NameFields.Circle) ?? work.FirstFact(NameFields.Author);
                if (circle is null || Day(date) is not { } day)
                    return Review(VoiceFileRule, circle is null ? "サークルがわかりません" : "日付がわかりません");
                var id = ids.Select(i => i[(i.IndexOf(':') + 1)..]).FirstOrDefault();
                var segments = new List<NameSegment>
                {
                    new(circle, NamePart.Author), new(" - ", NamePart.Literal), new(day, NamePart.Date), new(" - ", NamePart.Literal), new(title, NamePart.Title),
                };
                if (id is not null)
                    segments.AddRange([new(" [", NamePart.Literal), new(id, NamePart.Id), new("]", NamePart.Literal)]);
                return Make(VoiceFileRule, [.. segments]);
            }
            case MediaKind.Game:
            {
                var core = Clean(VersionText().Replace(EditionText().Replace(title, ""), ""));
                if (core.Length == 0)
                    return Review(GameRule, "タイトルがわかりません");
                var segments = new List<NameSegment> { new(core, NamePart.Title) };
                if (rj is not null)
                    segments.AddRange([new(" [", NamePart.Literal), new(rj, NamePart.Id), new("]", NamePart.Literal)]);
                var version = work.FirstFact(NameFields.Version);
                if (version is not null)
                    segments.AddRange([new(" ", NamePart.Literal), new("v" + version, NamePart.Version)]);
                if (work.FirstFact(NameFields.Edition) == "trial" && !core.Contains("体験版", StringComparison.Ordinal))
                    segments.Add(new(version is null ? " (体験版)" : "(体験版)", NamePart.Version));
                return Make(GameRule, [.. segments]);
            }
            default:
                return Review("規則なし", "種類が決まっていません（要確認の作品）");
        }
    }

    /// <summary>作者（サークルがあり作者と違えば「作者 (サークル)」にはせず、作者だけ）。</summary>
    private static string? AuthorOf(WorkSummary work) =>
        work.FirstFact(NameFields.Author) is { Length: > 0 } author ? author : work.FirstFact(NameFields.Circle) is { Length: > 0 } circle ? circle : null;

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
