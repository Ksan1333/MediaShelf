using System.Globalization;
using System.Text;

namespace MediaShelf.Collecting;

/// <summary>カタログのお気に入り 1 つ。</summary>
/// <param name="Color">カタログで付けた色（1〜9。0 は色なし）。</param>
public sealed record CatalogFavorite(int Color, ComikeCircle Circle, string Memo);

/// <summary>書き出す 1 行。</summary>
/// <param name="Number">そのホールで回る順（回り終わった・地図にないものは null）。</param>
/// <param name="Hall">ホールの名前。</param>
public sealed record ComikeListRow(int? Number, string Hall, ComikeCircle Circle, ComikePriority Priority, string Memo, bool IsVisited);

/// <summary>お気に入りを、表計算で開ける CSV にする（2027-01-01 ユーザー希望）。</summary>
public static class ComikeListCsv
{
    public static byte[] Write(ComikeEvent info, IEnumerable<ComikeListRow> rows) =>
        [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(string.Concat(rows.Select(r => Line(
            r.Number?.ToString(CultureInfo.InvariantCulture), info.DayCount > 1 ? ComikeEvent.DayName(r.Circle.Day) : "", r.Hall, r.Circle.Place, Comike.MarkOf(r.Priority),
            r.Circle.Name, r.Circle.Author, r.Circle.XUrl, r.Memo, r.IsVisited ? "回った" : "")).Prepend(Line("順", "日", "ホール", "場所", "印", "サークル名", "作者", "X", "メモ", "回った"))))];

    /// <summary>「=」などで始まる名前は、表計算が式として読まないように、前に空白を付ける。</summary>
    static string Line(params string?[] cells) => ComikeCatalogCsv.Line(cells.Select(c => c is { Length: > 0 } && "=+-@\t\r".Contains(c[0]) ? " " + c : c));
}

/// <summary>
/// 公式の Web カタログの「お気に入りデータ」（チェックリストの CSV）を読み書きする（2027-01-01 ユーザー希望）。列は公式の仕様書（C66 版）のとおりで、書き出せるのは有料会員だけ。
/// 本物の書き出しではまだ試していないので、列が足りない行・知らない行は飛ばす。
/// </summary>
public static class ComikeCatalogCsv
{
    /// <summary>C109 などの回（書いていなければ null）と、お気に入り。</summary>
    /// <exception cref="FormatException">チェックリストの CSV ではない。</exception>
    public static (string? Event, IReadOnlyList<CatalogFavorite> Favorites) Read(byte[] bytes, ComikeEvent info)
    {
        var start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        var first = Encoding.Latin1.GetString(bytes, start, Math.Min(bytes.Length - start, 400)).Split('\n')[0];
        if (Rows(first).FirstOrDefault() is not ["Header", var maker, var market, var charset, ..] || !maker.StartsWith("ComicMarket", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("カタログの「お気に入りデータ」（チェックリストの CSV）ではないようです。");
        var text = EventFinder.Decode(bytes[start..], start > 0 ? "utf-8" : charset);
        var eventId = string.Concat(market.Where(char.IsAsciiDigit)) is { Length: > 0 } number ? $"C{number}" : null;
        var favorites = new List<CatalogFavorite>();
        foreach (var row in Rows(text).Where(r => r.Count >= 22 && r[0] == "Circle"))
        {
            string Cell(int column) => row[column - 1].Trim();
            var day = info.Days.Select((d, i) => (d, i)).Where(d => "日月火水木金土"[(int)d.d.DayOfWeek].ToString() == Cell(6)).Select(d => d.i + 1).FirstOrDefault();
            if (Comike.PlaceText($"{Cell(7)}{Cell(8)}{Cell(9)}{(Cell(22) == "1" ? "b" : "a")}") is not { } place)
                continue;
            var accounts = ComikeAccounts.Find($"{Cell(15)}\n{Cell(17)}\n{Cell(18)}");
            var circle = new ComikeNotice("", day, place, Cell(11)) { Author = Cell(13), Accounts = accounts }.ToCircle(eventId ?? info.Id);
            favorites.Add(new(int.TryParse(Cell(3), NumberStyles.None, CultureInfo.InvariantCulture, out var color) ? color : 0,
                circle with { Url = accounts is null && Uri.TryCreate(Cell(15), UriKind.Absolute, out var url) && url.Scheme is "https" or "http" ? Cell(15) : null }, Cell(18)));
        }
        return (eventId, favorites);
    }

    /// <summary>色の番号（1〜）ごとの、行きたさと色。</summary>
    static readonly (ComikePriority Priority, string Color)[] Colors = [(ComikePriority.Must, "4a94ff"), (ComikePriority.Want, "ff00ff"), (ComikePriority.Maybe, "00f7ff"), (ComikePriority.Extra, "4ab500")];

    /// <summary>同じ形の CSV を書く（この形を読めるほかの道具に、自分で渡すため）。分からない列は空か 0。</summary>
    public static byte[] Write(ComikeEvent info, IEnumerable<(ComikeCircle Circle, ComikePriority Priority, string Memo)> favorites)
    {
        var lines = new List<string> { Line(["Header", "ComicMarketCD-ROMCatalog", "ComicMarket" + info.Id.TrimStart('C', 'c'), "UTF-8", "MediaShelf"]) };
        lines.AddRange(Colors.Select((c, i) => Line(["Color", $"{i + 1}", c.Color, c.Color, $"{Comike.MarkOf(c.Priority)} {Comike.NameOf(c.Priority)}"])));
        foreach (var (circle, priority, memo) in favorites)
            if (ComikePlace.Parse(circle.Place) is { } place)
                lines.Add(Line(["Circle", Comike.IsCatalogId(circle.Id) ? $"{circle.Id}" : "0", $"{Array.FindIndex(Colors, c => c.Priority == priority) + 1}", "0", "0",
                    circle.Day > 0 && circle.Day <= info.Days.Count ? "日月火水木金土"[(int)info.Days[circle.Day - 1].DayOfWeek].ToString() : "", place.Area, place.Block, $"{place.Number}", "",
                    circle.Name, "", circle.Author, "", circle.Url ?? circle.XUrl, "", string.Join(' ', new[] { circle.XUrl, circle.PixivUrl }.Where(u => u.Length > 0)), memo, "0", "0", "0", place.Side == "b" ? "1" : "0", "", "", "", ""]));
        return Encoding.UTF8.GetBytes(string.Concat(lines));
    }

    /// <summary>1 行（区切り・改行・「"」のある欄は囲む）。</summary>
    internal static string Line(IEnumerable<string?> cells) =>
        string.Join(',', cells.Select(c => c?.AsSpan().ContainsAny("\",\r\n") == true ? $"\"{c.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : c)) + "\r\n";

    /// <summary>CSV の行（「"」で囲んだ欄には、区切りと改行も入る）。</summary>
    static IEnumerable<List<string>> Rows(string text)
    {
        var (row, cell, quoted) = (new List<string>(), new StringBuilder(), false);
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : '\n';
            if (quoted && i < text.Length)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') cell.Append(text[i++]);
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0)
                quoted = true;
            else if (c is ',' or '\n')
            {
                row.Add(cell.ToString().TrimEnd('\r'));
                cell.Clear();
                if (c == ',')
                    continue;
                if (row.Count > 1)
                    yield return row;
                row = [];
            }
            else
                cell.Append(c);
        }
    }
}
