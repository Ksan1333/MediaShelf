using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 即売会の準備（2026-12-27）。回ごとに、名前と文字の組で覚える（collect.db の comike_plan）。PC と Go で共通：
/// budget:日（軍資金。円）・first:日:ホール（最初に行くサークルの番号）・must（「0」なら、本命を先に回らない）・items（持ち物。1 行に 1 つで、行の頭の「✓」は用意したもの）。
/// </summary>
public static partial class ComikePlan
{
    public const string Items = "items", MustFirst = "must";

    /// <summary>お気に入りから自分で外した、ほかの日の場所（サークルの番号を空白で区切る。端末からは変えられない）。</summary>
    public const string Declined = "declined";

    /// <summary>ほかの人の投稿の絵が入っていても、このままでよいと言ったサークル（書き方は <see cref="Declined"/> と同じ）。</summary>
    public const string MixedOk = "mixed-ok";

    /// <summary><see cref="Declined"/>・<see cref="MixedOk"/> の中身（サークルの番号を、空白で区切ったもの）。</summary>
    public static SortedSet<long> IdsOf(string? text) =>
        [.. (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0).Where(id => id != 0)];

    /// <summary>はじめに入れておく持ち物。</summary>
    public const string DefaultItems = "リストバンド・チケット\n身分証\n現金（千円札と 500 円玉を多めに）\n交通系 IC カード\nスマホ\nモバイルバッテリーとケーブル\n飲み物\n軽い食べ物\n大きめのバッグ\nクリアファイル・本を守る袋\n防寒着・カイロ\nウェットティッシュ\n常備薬・ばんそうこう\n雨具（折りたたみでない傘は混む所で危ない）";

    public static string Budget(int day) => $"budget:{day}";

    public static string First(int day, string hall) => $"first:{day}:{hall}";

    public static long? Yen(string? value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var yen) ? yen : null;

    /// <summary>書いてよい名前と中身か（端末から届いたものを確かめる）。</summary>
    public static bool IsValid(string key, string value) => Key().IsMatch(key) && value.Length <= 10_000
        && (key == Items || (key == MustFirst ? value is "" or "0" : value.Length is 0 or <= 12 && value.All(char.IsAsciiDigit)));

    [GeneratedRegex(@"^(items|must|budget:[0-9]{1,2}|first:[0-9]{1,2}:[A-Za-z0-9_-]{1,40})\z")]
    private static partial Regex Key();
}
