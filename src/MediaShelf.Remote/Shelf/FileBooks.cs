using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Files;

namespace MediaShelf.Remote.Shelf;

/// <summary>
/// フォルダーから開いた本（棚にない書庫・PDF）。スマホのビューアが棚の作品と同じ道（/api/shelf/works/{id}）で読めるように、
/// 公開フォルダーの番号・版・場所から ID を作る：「file.番号.版.場所（base64url）」。ID は誰でも作れるので、使うたびに公開フォルダーの中か確かめる。
/// 版はファイルが変わったときに端末の覚えた絵を使わせないためのもので、開くときは見ない。続きからは端末だけが覚える。
/// </summary>
internal static class FileBooks
{
    private const string Prefix = "file.";

    public static bool IsFile(string id) => id.StartsWith(Prefix, StringComparison.Ordinal);

    public static string IdOf(long root, string rel, string path)
    {
        var info = new FileInfo(path);
        var place = Convert.ToBase64String(Encoding.UTF8.GetBytes(rel)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return string.Create(CultureInfo.InvariantCulture, $"{Prefix}{root}.{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}.{place}");
    }

    /// <summary>ID の指す本（公開フォルダーの外・なくなったファイル・読めるページがなければ null）。</summary>
    public static (ShelfWork Work, FileBook Book, string Path)? Find(RemoteState st, string id)
    {
        if (Place(st, id) is not var (_, rel, path) || st.Options.Books is not { } books || !books.CanOpen(path) || books.Open(path) is not { Pages.Count: > 0 } book)
            return null;
        return (WorkOf(id, rel, path) with { Pages = book.Pages.Count, Version = book.Version }, book, path);
    }

    private static (long Root, string Rel, string Path)? Place(RemoteState st, string id)
    {
        var parts = id.Split('.');
        if (parts.Length != 4 || !IsFile(id) || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || st.Root(number) is not { } root)
            return null;
        try
        {
            var place = parts[3].Replace('-', '+').Replace('_', '/');
            var rel = Encoding.UTF8.GetString(Convert.FromBase64String(place.PadRight((place.Length + 3) / 4 * 4, '=')));
            var path = root.Resolve(rel);
            return File.Exists(path) ? (number, rel, path) : null;
        }
        catch (Exception e) when (e is FormatException or RemotePathException)
        {
            return null;
        }
    }

    private static ShelfWork WorkOf(string id, string rel, string path) =>
        new(id, Path.GetFileNameWithoutExtension(path), null, [], rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "", 0, Rtl: true, File.GetLastWriteTimeUtc(path), "");

    /// <summary>ビューアが読む形（ShelfService.WorkDetail と同じ）。とじる向きは分からないので、端末の設定に任せる。</summary>
    public static JsonObject Detail(RemoteState st, ShelfWork work, string path)
    {
        var (prev, next) = Neighbors(st, work, path);
        return new JsonObject
        {
            ["type"] = "file", ["id"] = work.Id, ["title"] = work.Title, ["author"] = null, ["tags"] = new JsonArray(), ["pages"] = work.Pages, ["rtl"] = null,
            ["cover"] = CoverOf(work.Id), ["progress"] = null, ["series"] = null, ["bookmarks"] = new JsonArray(), ["prev"] = prev, ["next"] = next,
        };
    }

    public static JsonObject Pages(ShelfWork work, FileBook book)
    {
        var o = new JsonObject { ["count"] = work.Pages, ["rtl"] = null, ["names"] = new JsonArray([.. book.Pages.Select(p => (JsonNode)p)]), ["single"] = new JsonArray(0) };
        if (book.Volumes.Count > 1)
            o["volumes"] = new JsonArray([.. book.Volumes.Select(v => (JsonNode)new JsonObject { ["label"] = v.Label, ["first"] = v.First, ["count"] = v.Count })]);
        return o;
    }

    private static string CoverOf(string id) => $"/api/shelf/works/{Uri.EscapeDataString(id)}/thumb?size=320&v=1";

    /// <summary>同じフォルダーにある、同じシリーズの前と次の巻（棚と同じ見分け方。関係のない本へは移らない）。</summary>
    private static (JsonObject? Prev, JsonObject? Next) Neighbors(RemoteState st, ShelfWork work, string path)
    {
        if (Place(st, work.Id) is not var (root, rel, _) || rel.Length == 0 || st.Options.Books is not { } books) return (null, null); // 場所が空は、整理のファイルの作品（隣は開けない）
        var folder = work.Folder ?? "";
        var mine = Path.GetFileName(path);
        List<string> files;
        var hidden = st.Hidden();
        try { files = [.. Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Where(f => RemotePaths.IsValidSegment(Path.GetFileName(f)) && !hidden(f) && books.CanOpen(f))]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, null); }
        string RelOf(string file) => RemotePaths.RelJoin(folder, Path.GetFileName(file));
        // 名前だけで見分ける（中は開かない）。番号は、あとで ID にするファイルの名前
        var (series, _) = SeriesGrouper.Group([.. files.Select(f => WorkOf(Path.GetFileName(f), RelOf(f), f))], []);
        var volumes = series.Select(s => s.Volumes.Where(v => !v.Duplicate || v.Work.Id == mine).ToList()).FirstOrDefault(v => v.Any(x => x.Work.Id == mine));
        var at = volumes?.FindIndex(v => v.Work.Id == mine) ?? -1;
        JsonObject? One(int i)
        {
            if (volumes is null || at < 0 || i < 0 || i >= volumes.Count) return null;
            var file = Path.Combine(Path.GetDirectoryName(path)!, volumes[i].Work.Id);
            var id = books.WorkOf(file) ?? IdOf(root, RelOf(file), file);
            return new JsonObject { ["id"] = id, ["label"] = volumes[i].Label, ["cover"] = CoverOf(id) };
        }
        return (One(at - 1), One(at + 1));
    }
}
