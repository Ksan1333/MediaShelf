using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>同じ見た目で続く文字。</summary>
/// <param name="Url">リンクの行き先（https:// の形）。</param>
public sealed record GuideRun(string Text, string? Url = null, bool Bold = false);

/// <summary>表の 1 マス。</summary>
public sealed record GuideCell(IReadOnlyList<GuideRun> Runs, bool Head = false, int Across = 1, int Down = 1);

/// <summary>お役立ち情報の本文の 1 かたまり。画面は、種類（<see cref="Kinds"/>）ごとに自分の見た目で描く。</summary>
public sealed record GuideBlock(string Kind)
{
    /// <summary>見出しは 2〜4、箇条書きと文は字下げの深さ（0 から）。</summary>
    public int Level { get; init; }
    /// <summary>箇条書きの印（番号つきなら「1.」、ふつうは空）。</summary>
    public string? Mark { get; init; }
    public IReadOnlyList<GuideRun>? Runs { get; init; }
    /// <summary>枠・折りたたみの中身。</summary>
    public IReadOnlyList<GuideBlock>? Blocks { get; init; }
    public IReadOnlyList<IReadOnlyList<GuideCell>>? Rows { get; init; }
    /// <summary>絵の URL。</summary>
    public string? Image { get; init; }
    /// <summary>絵の説明（読み上げと、絵がないとき）。</summary>
    public string? Alt { get; init; }
    /// <summary>元のページの場所（図のとき）。</summary>
    public string? Url { get; init; }
    /// <summary>ページの中のリンクの行き先になる名前。</summary>
    public IReadOnlyList<string>? Ids { get; init; }

    [JsonIgnore]
    public string Text => string.Concat((Runs ?? []).Select(r => r.Text));

    /// <summary>探すときに見る文字（中身も）。</summary>
    public string AllText()
    {
        var text = new StringBuilder(Text);
        foreach (var cell in (Rows ?? []).SelectMany(r => r)) text.Append('\n').AppendJoin("", cell.Runs.Select(r => r.Text));
        foreach (var block in Blocks ?? []) text.Append('\n').Append(block.AllText());
        if (Alt is not null) text.Append('\n').Append(Alt);
        return text.ToString();
    }
}

/// <summary><see cref="GuideBlock.Kind"/> の値。</summary>
public static class GuideKinds
{
    /// <summary>見出し・文・箇条書き・気をつけること・表・絵・枠・折りたたみ・元のページで見る図。</summary>
    public const string Heading = "h", Text = "p", Item = "li", Note = "note", Table = "table", Picture = "img", Card = "card", Fold = "fold", Diagram = "map";
}

/// <summary>お役立ち情報の 1 ページ。</summary>
public sealed record GuidePage(string Slug, string Url, string Title, DateTimeOffset? Updated, IReadOnlyList<GuideBlock> Blocks);

/// <summary>目次の 1 行。</summary>
/// <param name="Label">短い名前（「入場チケット」など）。</param>
/// <param name="IsOld">前の回のガイドや読みもの。</param>
/// <param name="Version">中身の版（スマホが、変わったページだけを読むため）。</param>
public sealed record GuideEntry(string Slug, string Url, string Label, string Title, bool IsOld, DateTimeOffset? Updated, string Version);

/// <summary>保存してあるガイドの目次。</summary>
/// <param name="CheckedAt">最後にすべて読めた時刻。</param>
/// <param name="TriedAt">最後に読みに行った時刻。</param>
/// <param name="Error">読めなかったわけ（読めていれば空）。</param>
public sealed record GuideIndex(IReadOnlyList<GuideEntry> Pages, DateTimeOffset? CheckedAt = null, DateTimeOffset? TriedAt = null, string Error = "")
{
    public static GuideIndex Empty { get; } = new([]);
}

/// <summary>お役立ち情報の置き場所（collect\event-guide）。目次・ページごとの本文・絵。ページのプログラム（スクリプト）は残さない。</summary>
public sealed partial class EventGuideFiles(string folder)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string Folder => folder;

    public string IndexPath => Path.Combine(folder, "guide.json");

    /// <summary>ページの本文のファイル（知らない形の名前なら null。名前はファイルの場所に使うので確かめる）。</summary>
    public string? PagePath(string slug) => Slug().IsMatch(slug) ? Path.Combine(folder, "pages", slug + ".json") : null;

    /// <summary>絵のファイルの名前（URL から決まる）。</summary>
    public static string PictureName(string url) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..40];

    /// <summary>絵のファイル（知らない形の名前なら null）。</summary>
    public string? PicturePath(string name) => Picture().IsMatch(name) ? Path.Combine(folder, "pictures", name + ".img") : null;

    public GuideIndex Load()
    {
        try { return File.Exists(IndexPath) && JsonSerializer.Deserialize<GuideIndex>(File.ReadAllText(IndexPath), Json) is { Pages: not null } index ? index : GuideIndex.Empty; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return GuideIndex.Empty; }
    }

    public GuidePage? LoadPage(string slug)
    {
        try { return PagePath(slug) is { } path && File.Exists(path) && JsonSerializer.Deserialize<GuidePage>(File.ReadAllText(path), Json) is { Blocks: not null } page ? page : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save(GuideIndex index) => Write(IndexPath, JsonSerializer.Serialize(index, Json));

    /// <summary>本文をしまい、版を返す。</summary>
    public string SavePage(GuidePage page)
    {
        var text = JsonSerializer.Serialize(page, Json);
        Write(PagePath(page.Slug) ?? throw new ArgumentException("ページの名前が正しくありません", nameof(page)), text);
        return PictureName(text)[..12];
    }

    internal static void Write(string path, string text) => Write(path, Encoding.UTF8.GetBytes(text));

    internal static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path + ".tmp", bytes);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>もうどのページにもない本文と絵を消す（このフォルダーには、自分で保存したものしかない）。</summary>
    internal void DropOld(IEnumerable<string> slugs, IEnumerable<string> pictures)
    {
        var used = slugs.Select(PagePath).Concat(pictures.Select(u => PicturePath(PictureName(u)))).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, pattern) in new[] { ("pages", "*.json"), ("pictures", "*.img") })
            if (Path.Combine(folder, name) is var at && Directory.Exists(at))
                foreach (var path in Directory.EnumerateFiles(at, pattern).Where(p => !used.Contains(p)).ToList())
                    try { File.Delete(path); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 次に読んだときに消す
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,79}$")]
    private static partial Regex Slug();

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex Picture();
}

/// <summary>ガイドのページの HTML から、本文だけを取り出す。</summary>
public static partial class EventGuideReader
{
    private static readonly HashSet<string> BlockTags =
    [
        "address", "article", "blockquote", "center", "details", "div", "dl", "dt", "dd", "fieldset", "figure", "figcaption", "footer", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hr", "li", "main", "ol", "p", "pre", "section", "table", "ul",
    ];

    /// <summary>本文ではないもの（案内の並び・入力欄・宣伝の欄・スクリプト）。</summary>
    private static readonly HashSet<string> SkippedTags =
        ["nav", "aside", "button", "input", "select", "option", "form", "label", "script", "style", "noscript", "template", "textarea", "iframe", "video", "audio", "canvas", "object", "embed", "title"];

    public static GuidePage Read(string html, Uri url)
    {
        var root = MiniHtml.Parse(html);
        var main = root.Below().FirstOrDefault(n => n.Tag == "main") ?? root.Below().FirstOrDefault(n => n.Tag == "article") ?? root;
        var title = Clean(main.Below().FirstOrDefault(n => n.Tag == "h1") is { } h1 ? new Walk(url).TitleOf(h1) : "");
        if (title.Length == 0) title = TitleTag().Match(html) is { Success: true } m ? Clean(System.Net.WebUtility.HtmlDecode(m.Groups[1].Value)).Split(" | ")[0] : url.AbsolutePath;
        return new(SlugOf(url), url.AbsoluteUri, title, UpdatedAt(html), new Walk(url).BlocksOf(main));
    }

    /// <summary>ページの名前（URL の最後の部分）。</summary>
    public static string SlugOf(Uri url) => url.AbsolutePath.Trim('/').Split('/')[^1].ToLowerInvariant();

    /// <summary>特集のページの並び（本文のいちばん上の、このページ自身も入っている案内）。</summary>
    public static IReadOnlyList<(Uri Url, string Label)> Pages(string html, Uri hub)
    {
        var root = MiniHtml.Parse(html);
        // 本文の中の案内を先に見る（サイト全体の案内にも、このページへのリンクがある）
        var main = root.Below().FirstOrDefault(n => n.Tag == "main") ?? root;
        foreach (var nav in main.Below().Where(n => n.Tag == "nav"))
        {
            var links = nav.Below().Where(n => n.Tag == "a").Select(a => (Url: Uri.TryCreate(hub, a["href"], out var to) ? to : null, Label: Clean(a.AllText())))
                .Where(l => l.Url is not null && l.Url.Host == hub.Host && l.Label.Length is > 0 and <= 20)
                .Select(l => (Url: new Uri(l.Url!.GetLeftPart(UriPartial.Path)), l.Label)).DistinctBy(l => l.Url).ToList();
            // 特集の案内は、どれもサイトのすぐ下のページ（「/comiket/my/」のような、使う人ごとの画面は入れない）
            links = [.. links.Where(l => l.Url.AbsolutePath.Trim('/') is { Length: > 0 } path && !path.Contains('/'))];
            if (links.Count >= 4 && links.Exists(l => l.Url == hub)) return links;
        }
        return [];
    }

    private static DateTimeOffset? UpdatedAt(string html)
    {
        foreach (var found in new[] { UpdatedTime().Match(html), ModifiedMeta().Match(html), ModifiedJson().Match(html) })
            if (found.Success && DateTimeOffset.TryParse(found.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at)) return at;
        return null;
    }

    private static string Clean(string text) => Blanks().Replace(text, " ").Trim();

    [GeneratedRegex(@"<title[^>]*>([^<]{1,300})", RegexOptions.IgnoreCase)]
    private static partial Regex TitleTag();

    [GeneratedRegex(@"最終更新[^<]{0,6}(?:<[^t>][^>]*>\s*){0,4}<time[^>]*datetime=""([^""]{10,40})""")]
    private static partial Regex UpdatedTime();

    [GeneratedRegex(@"<meta[^>]*article:modified_time[^>]*content=""([^""]{10,40})""", RegexOptions.IgnoreCase)]
    private static partial Regex ModifiedMeta();

    [GeneratedRegex(@"""dateModified""\s*:\s*""([^""]{10,40})""")]
    private static partial Regex ModifiedJson();

    [GeneratedRegex(@"[\s ]+")]
    private static partial Regex Blanks();

    /// <summary>
    /// 名前（class）から分かる、本文ではないもの：読み上げだけの文字・別の言葉の日付・作者の欄・ほかの記事への案内・目次・「この一覧から探す」の道具。
    /// 回が替わると名前の頭（c109-）も変わるので、終わりの方で見分ける。
    /// </summary>
    [GeneratedRegex(@"^(sr-only|visually-hidden|careers-card|post-tools|byline|crumbs|next-reads|post-rail|post-widgets|post-toc|post-kicker|post-header__dateline|related)$|(^|-)(vh|date-en|date-num|tx-en|fixed-en|number-pre|shared-save|toc|topnav|kicker|updated|skip|doornote|controls|empty|legend)$|ask$")]
    private static partial Regex SkippedClass();

    [GeneratedRegex(@"(^|-)card$")]
    private static partial Regex CardClass();

    /// <summary>文のすぐ後ろに付く、ただし書き。</summary>
    [GeneratedRegex(@"(^|-)(cond|sub|muted)$")]
    private static partial Regex AsideClass();

    [GeneratedRegex(@"(^|-)(warn|warning|notice|alert|caution)$")]
    private static partial Regex NoteClass();

    /// <summary>木をたどって、かたまりにする。</summary>
    private sealed class Walk(Uri page)
    {
        private readonly List<string> _ids = [];

        public List<GuideBlock> BlocksOf(HtmlNode root)
        {
            var blocks = new List<GuideBlock>();
            Into(root, blocks, new Style());
            return blocks;
        }

        public List<GuideRun> RunsOf(HtmlNode node)
        {
            var runs = new List<GuideRun>();
            Inline(node, runs, new Style());
            return Trim(runs);
        }

        /// <summary>題名。折り返しのために細かく分けてあるので、間は空けない。</summary>
        public string TitleOf(HtmlNode node) => node.Tag.Length == 0 ? node.Text : IsSkipped(node) ? "" : string.Concat(node.Children.Select(TitleOf));

        private readonly record struct Style(string? Url = null, bool Bold = false, int Depth = 0, bool InBox = false);

        private static string[] Classes(HtmlNode node) => node["class"].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        /// <summary>読み上げだけの文字のうち、「：」などの区切りは残す（目で見るときは、色や余白が区切りになっている）。</summary>
        private static bool IsSkipped(HtmlNode node) => SkippedTags.Contains(node.Tag) || node.Has("hidden") || node["aria-hidden"] == "true"
            || Classes(node).Any(c => SkippedClass().IsMatch(c)) && !(node.Tag == "span" && node.AllText().Trim() is { Length: 1 } mark && !char.IsLetterOrDigit(mark[0]));

        private static bool IsBlock(HtmlNode node) => BlockTags.Contains(node.Tag) || node.Tag == "svg" && DiagramTitle(node) is not null || node.Tag == "img" && node["alt"].Trim().Length > 0;

        private static bool HoldsBlock(HtmlNode node) => IsBlock(node) || node.Children.Exists(c => c.Tag.Length > 0 && !IsSkipped(c) && HoldsBlock(c));

        private void Add(List<GuideBlock> blocks, GuideBlock block)
        {
            blocks.Add(_ids.Count == 0 ? block : block with { Ids = [.. _ids] });
            _ids.Clear();
        }

        /// <summary>node の中を、かたまりに分けて blocks へ足す。</summary>
        private void Into(HtmlNode node, List<GuideBlock> blocks, Style style)
        {
            var loose = new List<GuideRun>();
            void Flush()
            {
                // 更新の日時は、題名の横に出す
                if (Trim(loose) is { Count: > 0 } runs && !(runs[0].Text.StartsWith("最終更新", StringComparison.Ordinal) && runs.Sum(r => r.Text.Length) < 60))
                    Add(blocks, new(GuideKinds.Text) { Runs = runs, Level = style.Depth });
                loose = [];
            }
            HtmlNode? taken = null; // 折りたたみの中身として、もう読んだもの
            for (var i = 0; i < node.Children.Count; i++)
            {
                var child = node.Children[i];
                if (child == taken || child.Tag.Length > 0 && IsSkipped(child)) continue;
                if (child.Tag.Length == 0 || !HoldsBlock(child))
                {
                    if (child.Tag == "br") Flush();
                    else
                    {
                        Gap(loose, child, i > 0 ? node.Children[i - 1] : null);
                        Inline(child, loose, style);
                    }
                    continue;
                }
                Flush();
                if (child["id"] is { Length: > 0 } id) _ids.Add(id);
                Block(child, blocks, style, node, i, ref taken);
            }
            Flush();
        }

        private void Block(HtmlNode node, List<GuideBlock> blocks, Style style, HtmlNode parent, int at, ref HtmlNode? taken)
        {
            switch (node.Tag)
            {
                case "h1":
                    return; // 題名として別に出す
                case "h2" or "h3" or "h4" or "h5" or "h6":
                    if (RunsOf(node) is { Count: > 0 } heading)
                        Add(blocks, new(GuideKinds.Heading) { Level = Math.Min(node.Tag[1] - '0', 4), Runs = heading });
                    return;
                case "ul" or "ol":
                    List(node, blocks, style);
                    return;
                case "table":
                    Table(node, blocks);
                    return;
                case "img":
                    Picture(node, blocks, style);
                    return;
                case "svg":
                    Add(blocks, new(GuideKinds.Diagram) { Runs = [new(DiagramTitle(node)!)], Url = Here(node) });
                    return;
                case "figure":
                    Figure(node, blocks, style);
                    return;
                case "details":
                    Fold(node, blocks, style, parent, at, ref taken);
                    return;
                case "hr":
                    return;
                case "dt":
                    Into(node, blocks, style with { Bold = true });
                    return;
                case "dd":
                    Into(node, blocks, style with { Depth = style.Depth + 1 });
                    return;
                case "a":
                    Into(node, blocks, style with { Url = LinkOf(node) ?? style.Url });
                    return;
            }
            var classes = Classes(node);
            if (node.Tag is "article" or "div" or "li" or "section" && classes.Any(c => CardClass().IsMatch(c))) Box(node, blocks, style, GuideKinds.Card);
            else if (classes.Any(c => NoteClass().IsMatch(c))) Box(node, blocks, style, GuideKinds.Note);
            else Into(node, blocks, style);
        }

        /// <summary>枠（1 つのブースなど）か、気をつけることの枠。枠の中の枠は作らない。絵だけの枠は、絵だけにする。</summary>
        private void Box(HtmlNode node, List<GuideBlock> blocks, Style style, string kind)
        {
            if (style.InBox) { Into(node, blocks, style); return; }
            var ids = _ids.ToList();
            _ids.Clear();
            var inside = new List<GuideBlock>();
            Into(node, inside, style with { Depth = 0, InBox = true });
            _ids.InsertRange(0, ids);
            if (inside.Count == 0) return;
            if (inside.TrueForAll(b => b.Kind == GuideKinds.Picture)) blocks.AddRange(inside);
            else if (kind == GuideKinds.Note && inside is [{ Kind: GuideKinds.Text } one]) Add(blocks, one with { Kind = kind, Level = 0 });
            else Add(blocks, new(kind) { Blocks = inside });
        }

        private void List(HtmlNode list, List<GuideBlock> blocks, Style style)
        {
            var number = int.TryParse(list["start"], out var start) ? start : 1;
            foreach (var item in list.Children.Where(c => c.Tag.Length > 0 && !IsSkipped(c)))
            {
                if (item["id"] is { Length: > 0 } id) _ids.Add(id);
                if (item.Tag != "li") { Into(item, blocks, style); continue; }
                if (Classes(item).Any(c => CardClass().IsMatch(c))) { Box(item, blocks, style, GuideKinds.Card); continue; }
                var inside = new List<GuideBlock>();
                Into(item, inside, style with { Depth = style.Depth + 1 });
                if (inside.Count == 0) continue;
                // 最初の文に印を付け、続きは字下げして並べる
                if (inside[0].Kind == GuideKinds.Text)
                    inside[0] = inside[0] with { Kind = GuideKinds.Item, Level = style.Depth, Mark = list.Tag == "ol" ? $"{number++}." : null };
                blocks.AddRange(inside);
            }
        }

        private void Fold(HtmlNode node, List<GuideBlock> blocks, Style style, HtmlNode parent, int at, ref HtmlNode? taken)
        {
            var summary = node.Children.Find(c => c.Tag == "summary");
            var name = summary is null ? [] : RunsOf(summary);
            var ids = _ids.ToList();
            _ids.Clear();
            var body = new HtmlNode("div", null);
            body.Children.AddRange(node.Children.Where(c => c != summary));
            var inside = new List<GuideBlock>();
            if (body.Children.Exists(c => c.Tag.Length > 0 || c.Text.Trim().Length > 0))
                Into(body, inside, style with { Depth = 0 });
            else if (parent.Children.Skip(at + 1).FirstOrDefault(c => c.Tag.Length > 0) is { Tag: "div" or "ul" or "section" } next && !IsSkipped(next))
            {
                // 見出しだけの折りたたみ：開くと、すぐ次の枠が出る作り
                taken = next;
                Into(next, inside, style with { Depth = 0 });
            }
            _ids.InsertRange(0, ids);
            if (inside.Count == 0) return;
            if (name.Count == 0) blocks.AddRange(inside);
            else Add(blocks, new(GuideKinds.Fold) { Runs = name, Blocks = inside });
        }

        private void Figure(HtmlNode node, List<GuideBlock> blocks, Style style)
        {
            var caption = node.Below().FirstOrDefault(n => n.Tag == "figcaption") is { } c ? RunsOf(c) : [];
            var pictures = node.Below().Where(n => n.Tag == "img" && !IsSkipped(n)).Select(i => (Url: LinkTo(i["src"]), Alt: Clean(i["alt"]))).Where(i => i.Url is not null).ToList();
            for (var i = 0; i < pictures.Count; i++)
                Add(blocks, new(GuideKinds.Picture) { Image = pictures[i].Url, Alt = pictures[i].Alt is { Length: > 0 } alt ? alt : null, Runs = i == pictures.Count - 1 && caption.Count > 0 ? caption : null });
            if (pictures.Count > 0) return;
            if (node.Below().FirstOrDefault(n => n.Tag == "svg") is { } svg)
            {
                Add(blocks, new(GuideKinds.Diagram) { Runs = DiagramTitle(svg) is { } title ? [new(title)] : [new("図")], Url = Here(node) });
                if (caption.Count > 0) Add(blocks, new(GuideKinds.Text) { Runs = caption });
            }
            else Into(node, blocks, style); // 表などを包んだだけのもの
        }

        private void Picture(HtmlNode node, List<GuideBlock> blocks, Style style)
        {
            if (LinkTo(node["src"]) is { } url && style.Url is null) // ほかの記事へのリンクの小さな絵は出さない
                Add(blocks, new(GuideKinds.Picture) { Image = url, Alt = Clean(node["alt"]) });
        }

        private void Table(HtmlNode table, List<GuideBlock> blocks)
        {
            if (table.Children.Find(c => c.Tag == "caption") is { } caption && RunsOf(caption) is { Count: > 0 } name)
                Add(blocks, new(GuideKinds.Text) { Runs = [.. name.Select(r => r with { Bold = true })] });
            var rows = new List<IReadOnlyList<GuideCell>>();
            foreach (var row in table.Children.SelectMany(c => c.Tag is "thead" or "tbody" or "tfoot" ? c.Children : [c]).Where(r => r.Tag == "tr" && !IsSkipped(r)))
                if (row.Children.Where(c => c.Tag is "td" or "th" && !IsSkipped(c)).Select(c => new GuideCell(RunsOf(c), c.Tag == "th", Span(c["colspan"]), Span(c["rowspan"]))).ToList() is { Count: > 0 } cells)
                    rows.Add(cells);
            if (rows.Count > 0) Add(blocks, new(GuideKinds.Table) { Rows = rows });
        }

        private static int Span(string text) => int.TryParse(text, out var span) ? Math.Clamp(span, 1, 20) : 1;

        /// <summary>図（SVG）の名前。飾りの絵なら null。</summary>
        private static string? DiagramTitle(HtmlNode svg) =>
            (svg.Children.Find(n => n.Tag == "title") is { } title ? Clean(title.AllText()) : svg["role"] is "img" or "group" ? Clean(svg["aria-label"]) : "") is { Length: > 0 } text ? text : null;

        /// <summary>node を元のページで見る場所。</summary>
        private string Here(HtmlNode node)
        {
            for (var at = node; at is not null; at = at.Parent)
                if (at["id"] is { Length: > 0 } id && at.Tag is "section" or "figure" or "div") return $"{page.AbsoluteUri}#{id}";
            return page.AbsoluteUri;
        }

        private string? LinkOf(HtmlNode a) => a["href"] is { Length: > 0 } href ? LinkTo(href) : null;

        private string? LinkTo(string href) => Uri.TryCreate(page, href.Trim(), out var to) && to.Scheme is "http" or "https" ? to.AbsoluteUri : null;

        /// <summary>かたまりを含まない部分の文字を集める。</summary>
        private void Inline(HtmlNode node, List<GuideRun> runs, Style style)
        {
            if (node.Tag.Length == 0) { runs.Add(new(Blanks().Replace(node.Text, " "), style.Url, style.Bold)); return; }
            if (node.Tag == "br") { runs.Add(new("\n")); return; }
            if (IsSkipped(node) || node.Tag is "svg" or "img") return;
            if (node.Tag == "a") style = style with { Url = LinkOf(node) };
            else if (node.Tag is "strong" or "b" or "th") style = style with { Bold = true };
            // 表のマスの中の箇条書きや段落は、行を替えて続ける
            var line = BlockTags.Contains(node.Tag) && runs.Count > 0;
            if (line) runs.Add(new("\n"));
            for (var i = 0; i < node.Children.Count; i++)
            {
                Gap(runs, node.Children[i], i > 0 ? node.Children[i - 1] : null);
                Inline(node.Children[i], runs, style);
            }
            if (line) runs.Add(new("\n"));
        }

        /// <summary>くっついて並ぶ部品（時刻と名前など。ページでは余白で離してある）の間に、空きを入れる。</summary>
        private static void Gap(List<GuideRun> runs, HtmlNode child, HtmlNode? before)
        {
            if (before is not null && child.Tag.Length > 0 && (before.Tag.Length > 0 || Classes(child).Any(c => AsideClass().IsMatch(c))) && before.Tag != "br" && !IsSkipped(before) && !IsSkipped(child)
                && runs.FindLast(r => r.Text.Length > 0)?.Text[^1] is { } last && child.AllText().TrimStart() is [var first, ..] && char.IsLetterOrDigit(first) && (char.IsLetterOrDigit(last) || last is '）' or '」' or '』'))
                runs.Add(new(" "));
        }

        /// <summary>前後と重なった空きを除き、同じ見た目の続きを 1 つにする。</summary>
        private static List<GuideRun> Trim(List<GuideRun> runs)
        {
            var kept = new List<GuideRun>();
            var last = '\n';
            foreach (var run in runs)
            {
                var text = new StringBuilder();
                foreach (var c in run.Text)
                {
                    if (c == ' ' && last is ' ' or '\n' || c == '\n' && last == '\n') continue;
                    if (c == '\n')
                    {
                        if (text.Length > 0 && text[^1] == ' ') text.Length--;
                        else if (text.Length == 0 && kept.Count > 0 && kept[^1].Text.EndsWith(' ')) kept[^1] = kept[^1] with { Text = kept[^1].Text[..^1] };
                    }
                    text.Append(last = c);
                }
                if (text.Length == 0) continue;
                if (kept.Count > 0 && kept[^1].Url == run.Url && kept[^1].Bold == run.Bold) kept[^1] = kept[^1] with { Text = kept[^1].Text + text };
                else kept.Add(run with { Text = text.ToString() });
            }
            while (kept.Count > 0 && kept[^1].Text.TrimEnd() is var end)
            {
                if (end.Length > 0) { kept[^1] = kept[^1] with { Text = end }; break; }
                kept.RemoveAt(kept.Count - 1);
            }
            return kept;
        }
    }
}
