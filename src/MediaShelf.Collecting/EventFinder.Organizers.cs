using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 主催者のページから、次の回の日付と会場を読む（2026-12-31 ユーザー希望「コミケ以外も自動で登録してほしい（近いイベントを）」）。
/// どれも、誰でも見られるトップか案内のページを 1 日に 1 ページだけ読み、いちばん近い 1 回を覚える。サークルの一覧は、決まった場所に公開されたら取る。
/// 一覧を公開していない催し（こみトレ：ログインの要るカタログ）は日付と会場だけを覚え、一覧は写した文字から入れてもらう。
/// </summary>
public sealed partial class EventFinder
{
    private const string KansaiSite = "https://www.k-comitia.com/", SunshineSite = "https://www.creation.gr.jp/", TreasureSite = "https://aoboo.jp/",
        Comic1Site = "https://www.comic1.jp/", M3Site = "https://www.m3net.jp/";

    private async Task<IReadOnlyList<ComikeEvent>> FindNextAsync(HttpClient http, string series, CancellationToken ct)
    {
        var page = await ReadAsync(http, series switch
        {
            KansaiComitia => KansaiSite, SunshineCreation => SunshineSite, ComicTreasure => TreasureSite + "api/next-event", Comic1 => Comic1Site + "circle.htm", _ => M3Site + "circle/",
        }, false, ct) ?? "";
        var rounds = RoundsIn(series, page);
        if (rounds.Count == 0) throw new FormatException("次の回が読めない");
        var today = DateOnly.FromDateTime(_now().LocalDateTime);
        return [.. rounds.Where(e => !e.IsOver(today)).OrderBy(e => e.Days[0]).Take(1)];
    }

    /// <summary>主催者のページに出ている回（終わったものもありうる）。</summary>
    internal static IReadOnlyList<ComikeEvent> RoundsIn(string series, string page)
    {
        var rounds = series switch
        {
            KansaiComitia => KansaiRound().Matches(PlainText(page).Nfkc()).Select(m => Round($"関西コミティア{m.Groups[1].Value}", "", m.Groups[2].Value, m.Groups[3].Value, KansaiSite, $"{KansaiSite}list{m.Groups[1].Value}/")),
            SunshineCreation => SunshineRound().Matches(PlainText(page).Nfkc()).Select(m =>
            {
                var (year, season) = (m.Groups[1].Value, m.Groups[2].Value);
                var site = $"{SunshineSite}sc{year}{season[..3].ToLowerInvariant()}/"; // sc2027spr・sum・aut・win
                return Round($"サンクリ{year}{season}", $"サンクリ {year} {season}", m.Groups[3].Value, m.Groups[4].Value, site, site + "circle-list/");
            }),
            Comic1 => Comic1Round().Matches(PlainText(page).Nfkc()).Select(m =>
                Round($"COMIC1☆{m.Groups[1].Value}", "", m.Groups[2].Value, HallName().Replace(m.Groups[3].Value, "$1 "), Comic1Site, $"{Comic1Site}CM{m.Groups[1].Value}_circle_list2.htm")),
            M3 => M3Round().Matches(PlainText(page).Nfkc()).Select(m =>
                Round($"M3-{m.Groups[1].Value}{m.Groups[2].Value}", "", m.Groups[3].Value, m.Groups[4].Value, M3Site, $"{M3Site}attendance/circle{m.Groups[1].Value}{(m.Groups[2].Value == "春" ? "s" : "f")}.php")),
            ComicTreasure => TreasureRounds(page),
            _ => [],
        };
        return [.. rounds.Where(e => e.Days.Count > 0).Select(e => e with { Series = series }).DistinctBy(e => e.Id)];
    }

    private static ComikeEvent Round(string id, string name, string date, string venue, string site, string? list) =>
        new(id, DatesIn(date)) { Name = name, Venue = venue.Trim() is { Length: > 0 } at ? at.Cut(60) : null, Site = site, ListUrl = list };

    /// <summary>一覧を読んでみるページ。COMIC1 は、場所の決まった一覧（_list2）の前に、申し込んだサークルだけの一覧（_list）を出す。</summary>
    private static IEnumerable<string> ListPages(ComikeEvent info) =>
        info.Series == Comic1 && info.ListUrl!.Replace("_list2.htm", "_list.htm") is var early && early.EndsWith("_list.htm", StringComparison.Ordinal)
            ? [early.Replace("_list.htm", "_list2.htm"), early] : [info.ListUrl!];

    /// <summary>こみトレの主催者が配っている、次の回のデータ（robots.txt でも読んでよいとしている）。</summary>
    private static List<ComikeEvent> TreasureRounds(string json)
    {
        var rounds = new List<ComikeEvent>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return rounds;
            foreach (var item in items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
            {
                string Of(string name) => item.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "";
                if (TreasureTitle().Match(Of("title").Nfkc()) is { Success: true } m && DateOnly.TryParseExact(Of("heldOn"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    rounds.Add(new($"こみトレ{m.Groups[1].Value}", [day]) { Name = $"こみトレ{m.Groups[1].Value}", Venue = $"{Of("place")} {Of("hall")}".Trim() is { Length: > 0 } at ? at.Cut(60) : null, Site = TreasureSite });
            }
        }
        catch (JsonException)
        {
            // 形が変わった
        }
        return rounds;
    }

    [GeneratedRegex(@"『関西コミティア\s*(\d{2,3})』\s*開催日\s*([^\n]+)\n\s*開催場所\s*([^\n]+)")]
    private static partial Regex KansaiRound();
    [GeneratedRegex(@"(20\d\d)\s*(Spring|Summer|Autumn|Winter)\s*\n\s*(20\d\d年[^\n]+)\n\s*([^\n]+)")]
    private static partial Regex SunshineRound();
    [GeneratedRegex(@"COMIC1☆\s*(\d{1,3})\s*イベント概要\s*開催日時\s*([^\n]+)\n\s*開催場所\s*([^\n]+)")]
    private static partial Regex Comic1Round();
    /// <summary>「…有明『東京国際展示場 (東京ビッグサイト)』南ホール」→「東京ビッグサイト 南ホール」。</summary>
    [GeneratedRegex(@"^.*『[^』]*\(([^)]+)\)』\s*")]
    private static partial Regex HallName();
    [GeneratedRegex(@"M3-(20\d\d)\s*(春|秋)\s*開催日時\s*([^\n]+)\n\s*会\s*場\s*([^\n]+)")]
    private static partial Regex M3Round();
    [GeneratedRegex(@"^こみっくトレジャー\s*(\d{1,3})$")]
    private static partial Regex TreasureTitle();
}
