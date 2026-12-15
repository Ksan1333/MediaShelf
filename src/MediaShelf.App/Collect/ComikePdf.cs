using System.IO;
using MediaShelf.Collecting;
using MediaShelf.Reading;

namespace MediaShelf.App.Collect;

/// <summary>コミケラボの「お気に入り（配置図つき・PDF 出力）」を読んだもの（PDF を何冊か選んだら合わせる）。</summary>
/// <param name="Event">開催の回（C109）。</param>
/// <param name="Circles">サークルの番号。</param>
public sealed record ComikePdf(string? Event, IReadOnlyList<long> Circles, IReadOnlyDictionary<(int Day, string Place), ComikePriority> Marks)
{
    /// <summary>PDF の ◎○△（読めなければ ○）。</summary>
    public ComikePriority PriorityOf(ComikeCircle circle) => Marks.GetValueOrDefault((circle.Day, circle.Place), ComikePriority.Want);

    /// <exception cref="ReadingException">PDF として開けない。</exception>
    public static ComikePdf Read(IEnumerable<string> paths)
    {
        string? eventId = null;
        var ids = new List<long>();
        var marks = new Dictionary<(int, string), ComikePriority>();
        foreach (var path in paths)
        {
            var (id, circles) = Comike.ReadFavoritesPdf(File.ReadAllBytes(path));
            if (circles.Count == 0)
                continue;
            eventId ??= id;
            if (id != eventId)
                continue; // 違う回の PDF は混ぜない
            ids.AddRange(circles.Except(ids).ToList());
            using var pdf = PdfPageSource.Open(path);
            foreach (var (key, mark) in Comike.ReadPriorities(Enumerable.Range(0, pdf.Pages.Count).Select(pdf.TextOf)))
                marks[key] = marks.TryGetValue(key, out var before) && before > mark ? before : mark;
        }
        return new(eventId, ids, marks);
    }
}
