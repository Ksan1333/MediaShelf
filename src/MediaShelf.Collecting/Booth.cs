using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>BOOTH の商品に付いている、ダウンロードできるファイル。</summary>
/// <param name="Id">ダウンロードの番号（booth.pm/downloadables/番号）。</param>
/// <param name="Name">ファイルの名前（ページから読めなければ空）。</param>
public sealed record BoothFile(string Id, string Name);

/// <summary>BOOTH のライブラリ（買った商品と、もらったギフト）の商品。</summary>
/// <param name="Id">商品番号（booth.pm/ja/items/番号）。</param>
/// <param name="Shop">ショップの名前。</param>
/// <param name="ShopId">ショップのアドレスの名前（〇〇.booth.pm の〇〇）。</param>
public sealed record BoothItem(string Id, string Title, string? Shop, string? ShopId, string? Thumb, IReadOnlyList<BoothFile> Files)
{
    /// <summary>MediaShelf で開けそうか。素材・3D モデル・ソフトなどは、はじめは選ばない（<see cref="Booth.Opens"/>）。</summary>
    public bool Opens => Booth.Opens(this);
}

/// <summary>ライブラリの 1 ページ。</summary>
/// <param name="Next">次のページの番号（なければ null）。</param>
public sealed record BoothPage(IReadOnlyList<BoothItem> Items, int? Next);

/// <summary>
/// BOOTH で買った商品の取り込み（2026-12-31 ユーザー希望。ADR 0027）。利用者がログインしたアプリの中のブラウザーで、
/// ライブラリのページ（買った商品・もらったギフト）に並んでいる商品だけを読む。ファイルはページにあるダウンロードの番号から取る。
/// 保存先は「保存先\Booth\[ショップ名] 商品名\」。zip は展開する（DLsite と同じ形。ADR 0011）。
/// </summary>
public static partial class Booth
{
    /// <summary>買った商品の一覧。アプリの BOOTH の最初のページ。</summary>
    public const string Library = "https://accounts.booth.pm/library";

    /// <summary>もらったギフトの一覧。</summary>
    public const string Gifts = Library + "/gifts";

    /// <summary>ページとファイルの間に空ける時間。</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);

    /// <summary>混み合っている（429・503）と言われたときに休む時間。</summary>
    public static readonly TimeSpan BusyRest = TimeSpan.FromHours(1);

    /// <summary>読むページ数の上限（1 ページ 10 件ほど。終わらないページ送りで止まらないため）。</summary>
    public const int MaxPages = 200;

    public static bool IsHost(string host) =>
        host.Equals("booth.pm", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".booth.pm", StringComparison.OrdinalIgnoreCase);

    /// <summary>ライブラリのページ（買った商品・もらったギフト・無料で落としたもの）のパス。</summary>
    public const string LibraryPattern = @"^/library(?:/[a-z_]+)?/?$";

    /// <summary>ライブラリのページか（ログインが切れていると、ログインのページへ移されて、ここではなくなる）。</summary>
    public static bool IsLibrary(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Equals("accounts.booth.pm", StringComparison.OrdinalIgnoreCase) && LibraryPath().IsMatch(u.AbsolutePath);

    public static string PageUrl(string list, int page) => page <= 1 ? list : $"{list}?page={page}";

    public static string ItemUrl(string id) => $"https://booth.pm/ja/items/{id}";

    public static string FileUrl(string fileId) => $"https://booth.pm/downloadables/{fileId}";

    /// <summary>商品のページ（booth.pm/ja/items/番号、〇〇.booth.pm/items/番号）の商品番号。</summary>
    public static string? IdFromUrl(Uri uri) => ItemPath().Match(uri.AbsolutePath) is { Success: true } m ? m.Groups[1].Value : null;

    public static bool IsValidId(string id) => Digits().IsMatch(id);

    public static string ShopUrl(string shopId) => $"https://{shopId}.booth.pm/";

    // ───────────── 種類 ─────────────

    /// <summary>保存先を分ける種類：本・画像／音声／動画（中身で決める）。</summary>
    public const string Book = "book", Audio = "audio", Video = "video";

    /// <summary>おまかせのときに、種類ごとの入れるメディアを決める名前。本・画像は BOOTH そのもの。</summary>
    public static string SettingSource(string kind) => kind == Book ? Sources.Booth : Sources.Booth + "_" + kind;

    static readonly HashSet<string> Books = [".pdf", ".epub", ".cbz", ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".avif", ".jxl", ".tif", ".tiff"];
    static readonly HashSet<string> Sounds = [".mp3", ".wav", ".flac", ".m4a", ".ogg", ".opus", ".aac", ".wma", ".aif", ".aiff"];
    static readonly HashSet<string> Movies = [".mp4", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".m4v", ".mpg", ".ts"];

    /// <summary>MediaShelf では開けないもの（3D モデル・素材・ソフトなど）の拡張子。</summary>
    static readonly HashSet<string> Tools =
    [
        ".unitypackage", ".fbx", ".vrm", ".vrma", ".blend", ".obj", ".stl", ".3mf", ".pmx", ".pmd", ".vmd", ".vpd", ".max", ".ma", ".mb", ".spp", ".sbsar", ".glb", ".gltf", ".usdz",
        ".psd", ".clip", ".sut", ".abr", ".brush", ".brushset", ".procreate", ".ai", ".aep", ".mogrt", ".ffx", ".cube", ".prproj",
        ".cmo3", ".can3", ".moc3", ".ttf", ".otf", ".ttc", ".woff", ".woff2",
        ".exe", ".msi", ".apk", ".aab", ".dmg", ".pkg", ".jar", ".dll", ".vst3", ".bat", ".ps1", ".mid", ".midi", ".sf2",
    ];

    /// <summary>中身のファイルの名前から種類を決める（いちばん多いもの。1 つも分からなければ null）。</summary>
    public static string? KindOf(IEnumerable<string> names)
    {
        var (book, audio, video) = (0, 0, 0);
        foreach (var name in names)
        {
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (Books.Contains(ext)) book++;
            else if (Sounds.Contains(ext)) audio++;
            else if (Movies.Contains(ext)) video++;
        }
        // 音声や動画の作品には、表紙や歌詞の絵が一緒に入っている
        return video > 0 && video >= audio ? Video : audio > 0 ? Audio : book > 0 ? Book : null;
    }

    /// <summary>落とす前の見込みの種類（ファイルの名前、zip なら題名の言葉から）。</summary>
    public static string GuessKind(BoothItem item) =>
        KindOf(item.Files.Select(f => f.Name)) ?? (AudioWords().IsMatch(item.Title) ? Audio : VideoWords().IsMatch(item.Title) ? Video : Book);

    /// <summary>MediaShelf で開けそうか。開ける種類のファイルがあれば開ける。なければ、開けない種類のファイルか、題名の言葉（素材・3D モデル・ソフトなど）で決める。</summary>
    public static bool Opens(BoothItem item)
    {
        var extensions = item.Files.Select(f => Path.GetExtension(f.Name).ToLowerInvariant()).ToList();
        if (extensions.Any(e => Books.Contains(e) || Sounds.Contains(e) || Movies.Contains(e))) return !ToolWords().IsMatch(item.Title) || !extensions.Any(Tools.Contains);
        return !extensions.Any(Tools.Contains) && !ToolWords().IsMatch(item.Title) && !item.Files.Any(f => ToolWords().IsMatch(f.Name));
    }

    // ───────────── ページの読み取り ─────────────

    /// <summary>
    /// ライブラリのページに並んでいる商品を読む関数（ページの中で動かす）。クラスの名前は変わりやすいので、商品へのリンクとダウンロードの番号だけを手がかりに、
    /// 1 つの商品だけを含むいちばん外側の枠を、その商品の欄とみなす。返す値：[{ el, id, title, shop, shopUrl, thumb, files: [{ id, name }] }]。
    /// </summary>
    public const string CardsFunction = """
        () => {
          const tidy = (s) => (s || '').replace(/\s+/g, ' ').trim();
          const at = (s) => { try { return new URL(s, location.href); } catch { return null; } };
          const itemOf = (a) => { const u = at(a.getAttribute('href')); return u && /(^|\.)booth\.pm$/i.test(u.hostname) ? (u.pathname.match(/^\/(?:[a-z]{2}(?:-[a-z]{2})?\/)?items\/(\d+)\/?$/i) || [])[1] : undefined; };
          const shopOf = (a) => { const u = at(a.getAttribute('href')); const m = u && u.hostname.match(/^([a-z0-9-]+)\.booth\.pm$/i); return m && !/^(?:www|accounts|manage|asset|api|s\d*)$/i.test(m[1]) && !itemOf(a) ? u.origin + '/' : ''; };
          const fileOf = (e) => { const u = at(e.getAttribute('data-href') || e.getAttribute('href')); const m = u && /(^|\.)booth\.pm$/i.test(u.hostname) && u.pathname.match(/^\/downloadables\/(\d+)\/?$/); return m && !u.searchParams.has('browse') ? m[1] : undefined; };
          const links = [...document.querySelectorAll('a[href*="/items/"]')].filter(itemOf);
          const buttons = [...document.querySelectorAll('[data-href*="/downloadables/"], a[href*="/downloadables/"]')];
          // only に当てはまるものだけを含む、いちばん外側の枠
          const widest = (el, only) => { let box = el; while (box.parentElement && !/^(?:BODY|HTML|MAIN)$/.test(box.parentElement.tagName) && only(box.parentElement)) box = box.parentElement; return box; };
          const cards = [], seen = new Set();
          for (const link of links) {
            const id = itemOf(link);
            if (seen.has(id)) continue;
            const card = widest(link, (box) => !box.querySelector('header, footer, nav') && [...box.querySelectorAll('a[href*="/items/"]')].every((a) => (itemOf(a) || id) === id));
            const files = [], numbers = new Set();
            for (const button of buttons) {
              const file = fileOf(button);
              if (!file || numbers.has(file) || !card.contains(button)) continue;
              numbers.add(file);
              const row = widest(button, (box) => card.contains(box) && !box.querySelector('a[href*="/items/"]') && [...box.querySelectorAll('[data-href*="/downloadables/"], a[href*="/downloadables/"]')].every((b) => (fileOf(b) || file) === file)
                && ![...box.querySelectorAll('a[href]')].some(shopOf));
              const words = [];
              const walk = document.createTreeWalker(row, NodeFilter.SHOW_TEXT);
              for (let n = walk.nextNode(); n; n = walk.nextNode()) if (!n.parentElement.closest('script, style, button, a, [role="button"], [data-href]')) { const t = tidy(n.nodeValue); if (t) words.push(t); }
              files.push({ id: file, name: (words.find((t) => /\.[A-Za-z0-9]{1,14}$/.test(t)) || words[0] || '').slice(0, 200) });
            }
            if (!files.length) continue;
            seen.add(id);
            const own = [...card.querySelectorAll('a[href]')];
            const title = own.filter((a) => itemOf(a) === id).map((a) => tidy(a.textContent)).sort((a, b) => b.length - a.length)[0]
              || tidy(card.querySelector('a[href*="/items/"] img')?.getAttribute('alt'));
            const shops = own.filter(shopOf);
            const shop = shops.map((a) => tidy(a.textContent)).find((t) => t) || tidy(shops[0]?.querySelector('img')?.getAttribute('alt'));
            const image = card.querySelector('a[href*="/items/"] img') || card.querySelector('img');
            const thumb = image && at(image.currentSrc || image.getAttribute('src') || image.getAttribute('data-src') || '');
            cards.push({ el: card, id, title: title.slice(0, 200), shop: shop.slice(0, 100), shopUrl: shops[0] ? shopOf(shops[0]) : '', thumb: thumb && /^https?:$/.test(thumb.protocol) ? thumb.href.slice(0, 2000) : '', files });
          }
          return cards;
        }
        """;

    /// <summary>今のページの商品と、次のページの番号を返すスクリプト（<see cref="ParsePage"/> で読む）。</summary>
    public const string PageScript = $$"""
        (() => {
          const cards = ({{CardsFunction}})().map(({ el, ...card }) => card);
          const here = parseInt(new URL(location.href).searchParams.get('page') || '1', 10) || 1;
          const pages = [...document.querySelectorAll('a[href*="page="]')].map((a) => { try { const u = new URL(a.getAttribute('href'), location.href); return u.pathname === location.pathname ? parseInt(u.searchParams.get('page') || '', 10) : 0; } catch { return 0; } });
          return { cards, next: pages.some((p) => p > here) ? here + 1 : null };
        })()
        """;

    /// <summary><see cref="PageScript"/> の返事を読む。ページの中身は信用せず、番号とアドレスの形を確かめる。読めなければ null。</summary>
    public static BoothPage? ParsePage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cards", out var cards)) return null;
            return new(ParseCards(cards), root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.Number && next.TryGetInt32(out var n) && n > 1 ? n : null);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>商品の並び（<see cref="CardsFunction"/> の返す値）を読む。番号の正しくない商品・ファイルは捨てる。</summary>
    public static List<BoothItem> ParseCards(JsonElement cards)
    {
        var found = new List<BoothItem>();
        if (cards.ValueKind != JsonValueKind.Array) return found;
        foreach (var card in cards.EnumerateArray())
        {
            if (card.ValueKind != JsonValueKind.Object || Str(card, "id") is not { } id || !IsValidId(id) || found.Any(i => i.Id == id)) continue;
            var files = new List<BoothFile>();
            if (card.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var f in list.EnumerateArray())
                    if (f.ValueKind == JsonValueKind.Object && Str(f, "id") is { } file && IsValidId(file) && files.All(x => x.Id != file))
                        files.Add(new(file, Cut(Str(f, "name"), 200)));
            if (files.Count == 0) continue;
            var shopId = Shops.Find(Str(card, "shopUrl")) is (Shops.Booth, var circle) ? circle : null;
            var thumb = Str(card, "thumb") is { } t && Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Scheme is "https" ? u.AbsoluteUri : null;
            found.Add(new(id, Cut(Str(card, "title"), 200) is { Length: > 0 } title ? title : id, Cut(Str(card, "shop"), 100) is { Length: > 0 } shop ? shop : shopId, shopId, thumb, files));
        }
        return found;
    }

    static string Cut(string? text, int length) => (text?.Trim() ?? "") is var t && t.Length > length ? t.Cut(length) : t;

    static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(LibraryPattern)]
    private static partial Regex LibraryPath();

    [GeneratedRegex(@"^/(?:[a-z]{2}(?:-[a-z]{2})?/)?items/(\d+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ItemPath();

    [GeneratedRegex(@"^\d{1,12}$")]
    private static partial Regex Digits();

    [GeneratedRegex(@"音声|ボイス|ASMR|ドラマ\s?CD|音楽|楽曲|サウンドトラック|サントラ|朗読|ラジオ|\b(?:OST|EP|album|voice|CD)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AudioWords();

    [GeneratedRegex(@"動画|アニメーション|映像|ムービー|\b(?:MV|movie|video|mp4)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VideoWords();

    [GeneratedRegex(@"3D\s?(?:モデル|衣装|データ|model)|VR\s?Chat|VRC|アバター|avatar|unity|(?<![A-Za-z])VRM(?![A-Za-z])|(?<![A-Za-z])MMD(?![A-Za-z])|Live\s?2D|Blender|ブラシ|brush|フォント|font|素材|テクスチャ|texture|シェーダー?|shader|ギミック|ワールド用|"
        + @"対応衣装|改変|プラグイン|plugin|ソフトウェア|スクリプト|script|テンプレート|template|プリセット|preset|オーバーレイ|overlay|ペーパークラフト|型紙|ツール|(?<![A-Za-z])tools?(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex ToolWords();
}
