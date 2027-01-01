using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 即売会の、回る順の決め方など（2026-12-27）。回ごとに、名前と文字の組で覚える（collect.db の comike_plan）。PC と Go で共通：
/// must（空＝◎を先に・「0」＝近い順・「3」＝◎→○→△）・wide（「1」＝広い通路を通る）・first:日:ホール（最初に行くサークルの番号）・
/// start:日:ホール と goal:日:ホール（始める所・終わる所。図の座標「x,y」）・order:日:ホール（自分で直した順。番号を空白で区切る）・
/// halls:日（回るホールの順）・twice:日（「1」＝◎だけ先に全部のホールを回る）・way:前のホール:次のホール（ホールの間のメモ）。
/// </summary>
public static partial class ComikePlan
{
    public const string MustFirst = "must", Wide = "wide";

    public static string Start(int day, string hall) => $"start:{day}:{hall}";

    public static string Goal(int day, string hall) => $"goal:{day}:{hall}";

    public static string Order(int day, string hall) => $"order:{day}:{hall}";

    public static string Halls(int day) => $"halls:{day}";

    public static string Twice(int day) => $"twice:{day}";

    public static string Between(string from, string to) => $"way:{from}:{to}";

    public static ComikeRouteOrder OrderOf(string? must) => must switch { "0" => ComikeRouteOrder.Near, "3" => ComikeRouteOrder.ByMark, _ => ComikeRouteOrder.MustFirst };

    /// <summary>「x,y」の点（読めなければ null）。</summary>
    public static MapPoint? PointOf(string? text) => text?.Split(',') is [var x, var y]
        && double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) && double.TryParse(y, NumberStyles.Float, CultureInfo.InvariantCulture, out var py) ? new(px, py) : null;

    public static string TextOf(MapPoint p) => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(p.X, 1)},{Math.Round(p.Y, 1)}");

    /// <summary>お気に入りから自分で外した、ほかの日の場所（サークルの番号を空白で区切る。端末からは変えられない）。</summary>
    public const string Declined = "declined";

    /// <summary>ほかの人の投稿の絵が入っていても、このままでよいと言ったサークル（書き方は <see cref="Declined"/> と同じ）。</summary>
    public const string MixedOk = "mixed-ok";

    /// <summary><see cref="Declined"/>・<see cref="MixedOk"/> の中身（サークルの番号を、空白で区切ったもの）。</summary>
    public static SortedSet<long> IdsOf(string? text) =>
        [.. (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id != 0)];

    /// <summary>番号を空白で区切ったもの（並びのまま）。</summary>
    public static IReadOnlyList<long> ListOf(string? text) =>
        [.. (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => Yen(t) ?? 0).Where(id => id != 0).Distinct()];

    public static string First(int day, string hall) => $"first:{day}:{hall}";

    public static long? Yen(string? value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var yen) ? yen : null;

    /// <summary>書いてよい名前と中身か（端末から届いたものを確かめる）。空は、消すこと。</summary>
    public static bool IsValid(string key, string value) => Key().IsMatch(key) && (value.Length == 0 || key.Split(':')[0] switch
    {
        "must" => value is "0" or "3",
        "wide" or "twice" => value == "1",
        "first" => Ids().IsMatch(value) && !value.Contains(' '),
        "order" => value.Length <= 6000 && Ids().IsMatch(value),
        "start" or "goal" => Point().IsMatch(value),
        "halls" => value.Length <= 400 && HallNames().IsMatch(value),
        _ => value.Length <= 200 && !value.Any(char.IsControl), // way
    });

    [GeneratedRegex(@"^(?:must|wide|(?:(?:first|order|start|goal):[0-9]{1,2}|way:[A-Za-z0-9_-]{1,40}):[A-Za-z0-9_-]{1,40}|(?:halls|twice):[0-9]{1,2})\z")]
    private static partial Regex Key();

    [GeneratedRegex(@"^[0-9]{1,16}(?: [0-9]{1,16})*\z")]
    private static partial Regex Ids();

    [GeneratedRegex(@"^-?[0-9]{1,6}(?:\.[0-9]{1,2})?,-?[0-9]{1,6}(?:\.[0-9]{1,2})?\z")]
    private static partial Regex Point();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,40}(?: [A-Za-z0-9_-]{1,40})*\z")]
    private static partial Regex HallNames();
}
