using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// DLsite の試し（<see cref="DlsiteBookTrial"/>）で 1 つに決まらなかった本が、hitomi.la で何冊見つかるかの試し（<c>tools\hitomi-books-trial.ps1</c>）。
/// 読むのは DLsite の試しの表だけで、ライブラリは開かない。題名は hitomi.la へ送らない（<see cref="HitomiIndex"/>）。画面には数だけを出し、題名は表に書く。
/// </summary>
internal static class HitomiBookTrial
{
    public const string Arg = "--try-hitomi-books";

    /// <summary>1 回ごとに空ける時間。</summary>
    private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(500);

    /// <param name="Title">探す題名。</param>
    /// <param name="HasPeople">手元の名前から、サークルか作者が分かる。</param>
    internal sealed record Book(string Title, bool HasPeople);

    internal sealed record Try(Book Book, HitomiBookChoice Choice);

    /// <summary>DLsite の試しの表から、1 つに決まらなかった本を読む。</summary>
    internal static (IReadOnlyList<Book> Left, int All) ReadTable(string html)
    {
        var at = html.IndexOf("{\"note\":", StringComparison.Ordinal);
        if (at < 0)
            throw new FormatException("DLsite の試しの表ではありません。");
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(html[at..]));
        using var json = JsonDocument.ParseValue(ref reader);
        var rows = json.RootElement.GetProperty("rows").EnumerateArray().ToList();
        return ([.. rows.Where(r => r.GetProperty("sure").ValueKind == JsonValueKind.Null).Select(r => new Book(r.GetProperty("title").GetString()!, r.GetProperty("people").GetArrayLength() > 0))], rows.Count);
    }

    internal static string Count(IReadOnlyList<Try> tries, int all)
    {
        List<Try> Of(HitomiBookFind kind) => [.. tries.Where(t => t.Choice.Kind == kind)];
        var (one, text) = (Of(HitomiBookFind.One), new StringBuilder());
        string Has(Func<HitomiGallery, IReadOnlyList<string>> what) => $"{one.Count(t => what(t.Choice.Found[0].Gallery).Count > 0):N0} 冊";
        text.AppendLine($"DLsite の試しの {all:N0} 冊のうち、1 つに決まらなかった {tries.Count:N0} 冊を調べました。");
        text.AppendLine($"  同じ題名で、作者が 1 組：{one.Count:N0} 冊（うち題名が {DlsiteBooks.LongTitle} 文字に満たない {one.Count(t => NewReleases.FoldTitle(t.Book.Title).Length < DlsiteBooks.LongTitle):N0} 冊・手元の名前から作者もサークルも分からない {one.Count(t => !t.Book.HasPeople):N0} 冊）");
        text.AppendLine($"    そのうち、原作あり {Has(g => g.Parodies)}・キャラクターあり {Has(g => g.Characters)}・タグあり {Has(g => g.Tags)}・日本語版あり {one.Count(t => t.Choice.Found.Any(f => f.Gallery.Language == "japanese")):N0} 冊");
        text.AppendLine($"  同じ題名が、別々の作者にある：{Of(HitomiBookFind.Several).Count:N0} 冊");
        text.AppendLine($"  似た題名だけ：{Of(HitomiBookFind.Similar).Count:N0} 冊");
        text.Append($"  見つからない：{Of(HitomiBookFind.None).Count:N0} 冊");
        return text.ToString();
    }

    internal static string ToHtml(IReadOnlyList<Try> tries, int all)
    {
        static string E(string? text) => WebUtility.HtmlEncode(text ?? "");
        var rows = tries.OrderByDescending(t => t.Choice.Kind).Select(t => $"<tr><td>{t.Choice.Kind switch { HitomiBookFind.One => "作者が 1 組", HitomiBookFind.Several => "別々の作者", HitomiBookFind.Similar => "似ている", _ => "ない" }}<td>{E(t.Book.Title)}<td>"
            + string.Join("<br>", t.Choice.Found.Take(4).Select(f => $"<a href=\"https://hitomi.la/galleries/{f.Id}.html\">{E(f.Gallery.Title)}</a>　{E(f.Gallery.Author)}　{E(string.Join("・", f.Gallery.Parodies))}　{E(f.Gallery.Language)}")));
        return $"<!DOCTYPE html><meta charset=\"utf-8\"><title>hitomi.la の試し</title><style>body{{font:14px/1.6 'Yu Gothic UI',sans-serif;margin:24px;color-scheme:light dark}}td{{border-top:1px solid #8886;padding:6px 10px;vertical-align:top}}</style><pre>{E(Count(tries, all))}</pre><table>{string.Concat(rows)}</table>";
    }

    public static int RunProcess(IReadOnlyList<string> args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Referrer = new("https://hitomi.la/");
        var last = DateTimeOffset.MinValue;
        return Run(args, async (url, range, ct) =>
        {
            if (last + Gap - DateTimeOffset.Now is var wait && wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (range is { } r)
                    request.Headers.Range = new RangeHeaderValue(r.From, r.To);
                using var answer = await http.SendAsync(request, ct);
                return await answer.EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync(ct);
            }
            finally { last = DateTimeOffset.Now; }
        }, Console.WriteLine).GetAwaiter().GetResult();
    }

    internal static async Task<int> Run(IReadOnlyList<string> args, Func<string, (long From, long To)?, CancellationToken, Task<byte[]>> read, Action<string> write)
    {
        var at = args.ToList().IndexOf(Arg);
        if (args.ElementAtOrDefault(at + 1) is not { } table || args.ElementAtOrDefault(at + 2) is not { } output || !File.Exists(table))
        {
            write("DLsite の試しの表と、書き出す HTML の場所を付けてください（先に tools\\dlsite-books-trial.ps1 を動かします）。");
            return 1;
        }
        var (left, all) = ReadTable(await File.ReadAllTextAsync(table));
        var (index, tries) = (new HitomiIndex(read), new List<Try>());
        try
        {
            foreach (var book in left)
            {
                tries.Add(new(book, await HitomiBooks.FindAsync(book.Title, index, async (id, ct) =>
                {
                    try { return HitomiPages.ParseGallery(Encoding.UTF8.GetString(await read(HitomiPages.GalleryUrl($"{id}", null), null, ct))); }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
                })));
                await File.WriteAllTextAsync(output, ToHtml(tries, all));
                if (tries.Count % 10 == 0)
                    write($"{tries.Count} / {left.Count} 冊");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException)
        {
            write($"{tries.Count} 冊でやめました：{ex.Message}");
        }
        write(Count(tries, all));
        return tries.Count == left.Count ? 0 : 1;
    }
}
