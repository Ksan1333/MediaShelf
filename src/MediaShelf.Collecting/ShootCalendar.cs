using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 月のカレンダーの表から、日程を読む（2026-12-23）。「2026年12月」の見出しのあとに、1 日から順に並ぶ日付のマスを見つけ、同じマスか、
/// すぐ下の段の同じ列（WordPress のカレンダーの部品の形）にある名前を、その日のものとする。
/// </summary>
internal static partial class ShootCalendarReader
{
    private sealed record Cell(int Column, int Depth, List<(string Text, string Url)> Pieces);

    /// <param name="isName">名前になりうる文字か。</param>
    public static List<(DateOnly Date, string Text, string Url)> Read(string html, Uri page, Func<string, bool> isName)
    {
        var found = new List<(DateOnly, string, string)>();
        var (columns, cells) = (new Stack<int>(), new Stack<Cell>());
        var days = new Dictionary<int, DateOnly>(); // 今の週の、列 → 日付
        var (first, last, lastColumn, depth) = ((DateOnly?)null, 0, -1, 0);
        var (url, inCaption, monthInCaption) = ("", false, false);

        void End() { first = null; last = 0; lastColumn = -1; days.Clear(); }
        void Close(int from)
        {
            while (cells.TryPeek(out var cell) && cell.Depth >= from) Take(cells.Pop());
        }
        void Take(Cell cell)
        {
            if (first is not { } month || cell.Pieces.Count == 0) return;
            var (rest, m) = (cell.Pieces, DayNumber().Match(cell.Pieces[0].Text));
            if (m.Success)
            {
                var n = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
                if (n != last + 1 || n > DateTime.DaysInMonth(month.Year, month.Month))
                {
                    if (m.Groups[2].Length == 0) days.Remove(cell.Column); // 前と次の月の日
                    return;
                }
                if (cell.Column <= lastColumn) days.Clear(); // 次の週
                (last, lastColumn, days[cell.Column]) = (n, cell.Column, month.AddDays(n - 1));
                rest = [.. m.Groups[2].Length > 0 ? [(m.Groups[2].Value, cell.Pieces[0].Url)] : Array.Empty<(string, string)>(), .. rest.Skip(1)];
            }
            if (!days.TryGetValue(cell.Column, out var date)) return;
            var names = rest.Where(p => isName(p.Text) && !Closed().IsMatch(p.Text)).ToList();
            var linked = names.Where(p => p.Url.Length > 0).DistinctBy(p => p.Url).ToList();
            found.AddRange((linked.Count > 0 ? linked : names.Take(1)).Select(p => (date, p.Text, p.Url.Length > 0 ? p.Url : page.AbsoluteUri)));
        }

        foreach (Match t in Token().Matches(html))
        {
            if (t.Groups[4].Success)
            {
                var text = WebUtility.HtmlDecode(t.Groups[4].Value).Nfkc().Trim();
                if (text.Length is 0 or > 300) continue;
                if (Month().Match(text) is { Success: true } m && int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture) is >= 1 and <= 12 and var number)
                {
                    End();
                    (first, depth, monthInCaption) = (new DateOnly(int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture), number, 1), columns.Count, inCaption);
                }
                else if (cells.TryPeek(out var cell)) cell.Pieces.Add((text, url));
                continue;
            }
            var closes = t.Groups[1].Length > 0;
            switch (t.Groups[2].Value.ToLowerInvariant())
            {
                case "a":
                    url = !closes && Href().Match(t.Groups[3].Value) is { Success: true } h && Uri.TryCreate(page, WebUtility.HtmlDecode(h.Groups[1].Value + h.Groups[2].Value).Trim(), out var to)
                        && to.Scheme is "http" or "https" ? to.AbsoluteUri : "";
                    break;
                case "caption": inCaption = !closes; break;
                case "table" when !closes: columns.Push(0); break;
                case "table":
                    Close(columns.Count);
                    columns.TryPop(out _);
                    // カレンダーの表が終わった（見出しが表の中なら、その表が閉じたとき）
                    if (first is { } f && (columns.Count < depth || columns.Count == depth && !monthInCaption && last == DateTime.DaysInMonth(f.Year, f.Month))) End();
                    break;
                case "tr":
                    Close(columns.Count);
                    if (!closes && columns.TryPop(out _)) columns.Push(0);
                    break;
                case "td" or "th":
                    Close(columns.Count);
                    if (closes || !columns.TryPop(out var column)) break;
                    var span = Span().Match(t.Groups[3].Value) is { Success: true } s && int.TryParse(s.Groups[1].ValueSpan, out var n) ? Math.Clamp(n, 1, 31) : 1;
                    columns.Push(column + span);
                    cells.Push(new(column, columns.Count, []));
                    break;
            }
        }
        return found;
    }

    [GeneratedRegex(@"<(/?)([a-z][a-z0-9]*)((?:[^>""']|""[^""]*""|'[^']*')*)>|([^<]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Token();
    [GeneratedRegex(@"\bhref\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex Href();
    [GeneratedRegex(@"\bcolspan\s*=\s*[""']?(\d{1,2})", RegexOptions.IgnoreCase)]
    private static partial Regex Span();
    [GeneratedRegex(@"(20\d\d)\s*年\s*(\d{1,2})\s*月(?!\s*\d)")]
    private static partial Regex Month();
    [GeneratedRegex(@"^(\d{1,2})(?:\s*日)?(?:\s*\(?[日月火水木金土](?:・祝)?\)?)?(?:\s+(.+))?$", RegexOptions.Singleline)]
    private static partial Regex DayNumber();
    [GeneratedRegex(@"^(?:定?休(?:日|み|業)?|お休み|.{1,4}の日|元日|振替休日|天皇誕生日|closed?)$", RegexOptions.IgnoreCase)]
    private static partial Regex Closed();
}
