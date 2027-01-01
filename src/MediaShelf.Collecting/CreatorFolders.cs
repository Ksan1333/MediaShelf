using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>保存済みで、登録した作者につながる作品（保存した場所と作者の名前・ID）。</summary>
public sealed record CreatorAsset(string Source, string ExternalId, string Path, string CreatorName, long CreatorId = 0);

/// <summary>作品をまとめて保存したときの作者（アカウントの識別子と、フォルダーに使う名前）。</summary>
public sealed record BulkAuthor(string AccountId, string Name);

/// <summary>作品1つ分の移動（作品のファイルすべてと、保存済みとして覚えている場所の移動先）。</summary>
public sealed record CreatorMove(CreatorAsset Asset, IReadOnlyList<(string From, string To)> Files, string NewPath);

/// <summary>
/// 作者ごとのフォルダ。Pawchive・X・Misskey・pixiv・hitomi.la・nhentai・Rule34Video の作品は「保存先\作者名\ファイル名」に保存する。
/// 登録した作者につながる作品は「保存先\作者名」、ほかは「保存先\@tmp\サイトでの作者の表示名」（分からなければ「保存先\@tmp\サイト名」）。
/// 保存先はそのサイトの保存先（なければ共通の保存先）。YouTube（再生リストのフォルダ）は対象にしない。
/// </summary>
public static partial class CreatorFolders
{
    /// <summary>作者ごとのフォルダに分けるサイト。</summary>
    public static bool Applies(string source) =>
        source is Sources.Hitomi or Sources.Nhentai or Sources.Rule34Video or Sources.Pawchive or Sources.Pixiv or Sources.X or Sources.Misskey;

    /// <summary>まとめて保存したときの作者を覚えるサイト（1 つの作品に作者が何人もいるサイトと、名前が読めないことのある Pawchive）。</summary>
    public static bool TakesBulkAuthor(string source) => source is Sources.Hitomi or Sources.Nhentai or Sources.Rule34Video or Sources.Pawchive;

    /// <summary>作者ごとのフォルダを置く場所（そのサイトの保存先。なければ共通の保存先）。</summary>
    public static string? Root(Store store, string source) => FileNames.ResolveFolder(store, source);

    /// <summary>登録していない作者の作品を入れるフォルダの名前（保存先の下）。</summary>
    public const string Unregistered = "@tmp";

    /// <summary>「保存先\@tmp」。登録していない作者の作品はこの下に入れる。保存先が未設定なら null。</summary>
    public static string? TmpRoot(Store store, string source) => Root(store, source) is { } root ? Path.Combine(root, Unregistered) : null;

    /// <summary>作者が分からない作品のフォルダ「保存先\@tmp\サイト名」。保存先が未設定なら null。</summary>
    public static string? UnknownFolder(Store store, string source) =>
        TmpRoot(store, source) is { } tmp ? Path.Combine(tmp, FileNames.SiteFolderName(source) ?? source) : null;

    /// <summary>
    /// DLsite の作品の種類（音声・マンガ・動画）ごとの保存先。その種類の保存先、なければ DLsite の保存先、なければ共通の保存先。
    /// </summary>
    public static string? DlsiteRoot(Store store, string kind) =>
        FileNames.OwnFolder(store, Dlsite.SettingSource(kind)) ?? FileNames.OwnFolder(store, Sources.Dlsite)
        ?? store.GetSetting(SettingKeys.SaveFolder) ?? FileNames.AutoFolder(store, Dlsite.SettingSource(kind));

    /// <summary>DLsite で保存した作品を入れるフォルダの名前（種類ごとの保存先の中。2026-11-29 ユーザー希望。ADR 0011）。</summary>
    public const string DlsiteFolderName = "Dlsite";

    /// <summary>
    /// DLsite の作品を入れるフォルダ「保存先\Dlsite」（2026-11-29 ユーザー希望「Dlsite を親フォルダとして、フォルダ名にサークル名を付けてほしい。
    /// それぞれのメディアフォルダに Dlsite フォルダを入れる」。ADR 0011）。保存先は作品の種類ごと。保存先そのものが Dlsite のフォルダなら二重にしない。
    /// 作品のフォルダはこの下の「[サークル名] 作品名」（<see cref="DlsiteWorkName"/>）。保存先が未設定なら null。
    /// </summary>
    public static string? DlsiteFolder(Store store, DlsiteWork work) =>
        DlsiteRoot(store, work.Kind) is { } root ? DlsiteContainer(root) : null;

    /// <summary>保存先の中の Dlsite のフォルダ（保存先そのものが Dlsite のフォルダならそのまま）。</summary>
    public static string DlsiteContainer(string root) =>
        string.Equals(Path.GetFileName(root.TrimEnd('\\', '/')), DlsiteFolderName, StringComparison.OrdinalIgnoreCase)
            ? root : Path.Combine(root, DlsiteFolderName);

    /// <summary>BOOTH で買った商品を入れるフォルダの名前（入れるメディアの中。ADR 0027）。</summary>
    public const string BoothFolderName = "Booth";

    /// <summary>
    /// BOOTH の商品を入れるフォルダ「保存先\Booth」。保存先を決めていればそこ、おまかせなら中身の種類（<see cref="Booth.KindOf"/>）に合うメディア。
    /// 保存先そのものが Booth のフォルダなら二重にしない。未設定なら null。
    /// </summary>
    public static string? BoothFolder(Store store, string kind)
    {
        var auto = store.GetSetting(SettingKeys.SaveFolderFor(Sources.Booth)) is null && store.GetSetting(SettingKeys.SaveMediaFor(Sources.Booth)) is null or "" or SettingKeys.AutoMedia;
        var root = !auto ? FileNames.OwnFolder(store, Sources.Booth)
            : store.GetSetting(SettingKeys.SaveMediaFor(Sources.Booth)) == SettingKeys.AutoMedia ? FileNames.AutoFolder(store, Booth.SettingSource(kind))
            : store.GetSetting(SettingKeys.SaveFolder) ?? FileNames.AutoFolder(store, Booth.SettingSource(kind));
        return root is null ? null : FileNames.SiteFolder(root, Sources.Booth);
    }

    /// <summary>
    /// BOOTH の商品のフォルダの名前「[ショップ名] 商品名」。その店を作者に登録していれば、[ ] の中は登録した作者の名前
    /// （ライブラリの作者の画面は、この名前で人を見分ける）。ショップが分からなければ商品名だけ。
    /// </summary>
    public static string BoothWorkName(Store store, BoothItem item)
    {
        var name = FileNames.Sanitize(item.Title) is { Length: > 0 } title ? title : item.Id;
        var maker = (item.ShopId is { } shop ? store.FindCreatorByAccount(Sources.Booth, shop)?.Name : null) ?? Blank(item.Shop);
        return maker is null ? name : CircleWorkName(maker, name);
    }

    /// <summary>
    /// DLsite の作品のフォルダの名前「[サークル名] 作品名」。サークル名は DLsite のサークル名（登録した作者の名前ではない。ユーザーの回答
    /// 「サークルも作者として出す」: ライブラリの作者の画面はこの名前でつなぐ）。サークルが分からなければ作品名だけ。
    /// </summary>
    public static string DlsiteWorkName(DlsiteWork work) =>
        (Blank(work.MakerName) ?? work.MakerId) is { } circle ? CircleWorkName(circle, Dlsite.FolderName(work)) : Dlsite.FolderName(work);

    /// <summary>
    /// 「[サークル名] 作品のフォルダの名前」。サークル名の [ ] は全角にする（ライブラリはいちばん初めの ] までをサークル名として読む。
    /// 作者の名前のキーは全角半角を区別しないので、同じ作者につながる）。
    /// </summary>
    public static string CircleWorkName(string circle, string workFolderName) =>
        $"[{Name(circle).Replace('[', '［').Replace(']', '］')}] {workFolderName}";

    /// <summary>ASMR Online の保存先。ASMR Online の保存先、なければ DLsite の音声の保存先（なければ共通の保存先）。</summary>
    public static string? AsmrOneRoot(Store store) =>
        FileNames.OwnFolder(store, Sources.AsmrOne) ?? DlsiteRoot(store, Dlsite.Voice);

    /// <summary>
    /// ASMR Online の作品のフォルダ「保存先\作者^作者名」。作者名はサークルを登録した作者の名前か、サークル名。
    /// DLsite の作品の「Dlsite\[サークル名] 作品名」（2026-11-29）には合わせない（ユーザーの回答「ASMR Online は今のまま」）。
    /// 保存先が未設定なら null。
    /// </summary>
    public static string? AsmrOneFolder(Store store, AsmrOneWork work)
    {
        if (AsmrOneRoot(store) is not { } root) return null;
        var name = (work.CircleId is { } circle ? store.FindCreatorByAccount(Sources.Dlsite, circle)?.Name : null)
            ?? Blank(work.CircleName) ?? work.CircleId;
        return name is null ? null : Folder(root, name);
    }

    /// <summary>作者名のフォルダの名前（使えない文字は置き換える）。</summary>
    public static string Name(string creatorName) =>
        FileNames.Sanitize(creatorName) is { Length: > 0 } n ? n : "作者";

    /// <summary>「保存先\作者名」。</summary>
    public static string Folder(string root, string creatorName) => Path.Combine(root, Prefix + Name(creatorName));

    /// <summary>登録した作者のフォルダの名前の頭（「作者^名前」）。</summary>
    public const string Prefix = "作者^";

    /// <summary>
    /// 作品を保存するフォルダ。作品が登録した作者につながっていれば「保存先\作者名」、
    /// つながっていなければ「保存先\@tmp\<paramref name="siteName"/>（サイトでの作者の表示名）」。どちらもない・対象外なら null。
    /// まとめて保存した作品は、頼んだ作者のフォルダー（<see cref="Store.RecordBulkAuthor"/>。共作の相手を登録していても、そちらには入れない）。
    /// </summary>
    public static string? FolderOf(Store store, string source, string id, string? siteName = null)
    {
        if (!Applies(source) || Root(store, source) is not { } root) return null;
        var bulk = store.BulkAuthorOf(source, id);
        var creator = bulk is null ? store.CreatorNameOfItem(source, id) : store.FindCreatorByAccount(source, bulk.AccountId)?.Name;
        if (creator is not null) return Folder(root, creator);
        return (Blank(siteName) ?? bulk?.Name) is { } name ? Path.Combine(root, Unregistered, Name(name)) : null;
    }

    /// <summary>「保存先\@tmp\名前」に保存した作品の、名前の部分（サイトでの作者の表示名）。作者の分からないときのフォルダー・ほかの場所なら null。</summary>
    public static string? SiteNameIn(string source, string? path)
    {
        var parts = path?.Split('\\') ?? [];
        var at = Array.FindIndex(parts, p => p.Equals(Unregistered, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 2 < parts.Length && !parts[at + 1].Equals(FileNames.SiteFolderName(source), StringComparison.OrdinalIgnoreCase) ? parts[at + 1] : null;
    }

    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>
    /// 作品のページに載っている作者のリンク（URL と文字）から、作品の作者のアカウントと、フォルダに使う表示名を選ぶ。
    /// hitomi.la は作家（artist）を先に、なければサークル（group）。Rule34Video は artists・models・members の順。
    /// 表示名はリンクの文字（なければアカウント名）。まとめて保存した作品（<paramref name="bulk"/>）なら、いつもその作者の名前。
    /// </summary>
    public static (List<AccountRef> Accounts, string? Name) PickAuthor(string source, IEnumerable<(string Url, string Text)> links, BulkAuthor? bulk = null)
    {
        var found = links.Select(l => (Account: CreatorAccounts.Parse(l.Url), l.Text))
            .Where(t => t.Account is { } a && a.Source == source).Select(t => (Account: t.Account!, t.Text))
            .DistinctBy(t => t.Account.AccountId).ToList();
        var best = bulk is null ? found.OrderBy(t => AuthorRank(source, t.Account.AccountId)).FirstOrDefault()
            : found.FirstOrDefault(t => t.Account.AccountId.Equals(bulk.AccountId, StringComparison.OrdinalIgnoreCase));
        if (best.Account is null) return ([.. found.Select(t => t.Account)], bulk?.Name);
        var name = Blank(best.Text) ?? Uri.UnescapeDataString(best.Account.AccountId.Split('/').Last(s => s.Length > 0));
        return (found.Select(t => t.Account).ToList(), name);
    }

    /// <summary>
    /// hitomi.la と nhentai は作者の名前が英字なので、日本語の名前が分かっていれば（<see cref="Store.RememberLocalName"/>）それをフォルダに使う。
    /// 作家の名前が分からなければ、サークルの名前。どちらも分からなければ <paramref name="name"/> のまま。
    /// </summary>
    public static string? LocalName(Store store, string source, IReadOnlyList<AccountRef> accounts, string? name, BulkAuthor? bulk = null)
    {
        if (source is not (Sources.Hitomi or Sources.Nhentai)) return name;
        if (bulk is not null) return store.LocalNameOf(bulk.AccountId) ?? name;
        var ranked = accounts.Select(a => a.AccountId).OrderBy(a => AuthorRank(source, a)).ToList();
        return new[] { ranked.FirstOrDefault(), ranked.Find(a => a.StartsWith("group/", StringComparison.Ordinal)) }.OfType<string>()
            .Select(store.LocalNameOf).FirstOrDefault(n => n is not null) ?? name;
    }

    /// <summary>1 つの作品にアカウントがいくつもあるときの、作者らしい順（小さいほど先）。</summary>
    public static int AuthorRank(string source, string accountId)
    {
        string[] order = source switch
        {
            Sources.Hitomi or Sources.Nhentai => ["artist/", "group/"],
            Sources.Rule34Video => ["artists/", "models/", "members/"],
            _ => [""],
        };
        var i = Array.FindIndex(order, o => accountId.StartsWith(o, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? order.Length : i;
    }

    /// <summary>
    /// 作品のページで、作者のリンクを拾わない欄（関連作品・おすすめ・お気に入り・コメント・横の欄）。
    /// 横の欄は aside 要素でないこともある（Rule34Video の「Top Artists」は div.aside_wrap。2026-11-26 まではこれを拾い、
    /// 全部の作品が人気の作者 10 人ほどにつながって、登録したいちばん古い作者（derpixon）のフォルダに保存されていた）。
    /// </summary>
    public const string AuthorLinkExclusions =
        """header, footer, aside, nav, [class*="aside" i], [id*="aside" i], [class*="sidebar" i], [id*="sidebar" i], """ +
        """[class*="related" i], [id*="related" i], [class*="recommend" i], [id*="recommend" i], [class*="fav" i], [id*="fav" i], [class*="comment" i]""";

    /// <summary>
    /// 作品のページに載っている、同じサイトの作者ページへのリンク（URL と文字）を集めるスクリプト（<see cref="AuthorLinkExclusions"/> の欄は除く）。
    /// 返す値：[{ url, text }]。
    /// </summary>
    public static string AuthorLinksScript(string userPattern) => """
        (() => {
          const re = new RegExp(__PATTERN__), host = location.hostname.replace(/^www\./, ''), out = [], seen = new Set();
          for (const a of document.querySelectorAll('a[href]')) {
            if (a.closest(__EXCLUDE__)) continue;
            try {
              const u = new URL(a.href);
              if (u.hostname.replace(/^www\./, '') !== host || !re.test(u.pathname)) continue;
              const url = u.origin + u.pathname;
              if (seen.has(url)) continue;
              seen.add(url);
              out.push({ url, text: (a.textContent || '').replace(/\s+/g, ' ').trim() });
            } catch { }
          }
          return out.slice(0, 50);
        })()
        """.Replace("__PATTERN__", System.Text.Json.JsonSerializer.Serialize(userPattern))
        .Replace("__EXCLUDE__", System.Text.Json.JsonSerializer.Serialize(AuthorLinkExclusions));

    /// <summary>
    /// 作品のファイル。保存済みとして覚えているのは最初のファイルだけなので、同じフォルダから同じ作品のファイルを探す
    /// （pixiv の複数ページ・Pawchive の添付・X と Misskey の何枚もある投稿）。
    /// </summary>
    public static List<string> WorkFiles(string source, string id, string path)
    {
        if (!File.Exists(path)) return [];
        var dir = System.IO.Path.GetDirectoryName(path);
        if (SiblingsOf(source, id, System.IO.Path.GetFileName(path)) is not { } sibling || dir is null) return [path];
        var files = Directory.EnumerateFiles(dir).Where(f => sibling.IsMatch(System.IO.Path.GetFileName(f)) && !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (!files.Contains(path, StringComparer.OrdinalIgnoreCase)) files.Insert(0, path);
        return files;
    }

    /// <summary>何枚かに分かれる作品の、ほかのファイルの名前の形（name は最初のファイルの名前）。1 つだけの作品なら null。</summary>
    internal static Regex? SiblingsOf(string source, string id, string name) =>
        source switch
        {
            // 前の名前「… [pixiv-ID]…」と、今の名前「元_p番号.拡張子」
            Sources.Pixiv when name.Contains($"[pixiv-{id}]", StringComparison.OrdinalIgnoreCase) => new($@"\[pixiv-{Regex.Escape(id)}\]", RegexOptions.IgnoreCase),
            Sources.Pixiv when PixivPage().Match(name) is { Success: true } m => new($@"^{Regex.Escape(m.Groups[1].Value)}_p\d+\.[^.]+$", RegexOptions.IgnoreCase),
            Sources.X or Sources.Misskey => new($@"^\d{{8}}-{Regex.Escape(SitePost.FileKey(id))}(?:_\d+)?\.[^.]+$", RegexOptions.IgnoreCase),
            // まとめた PDF と、PDF に入らなかった添付（動画・zip など）
            Sources.Pawchive when Pawchive.BaseOfPdf(name) is { } merged => new($@"^{Regex.Escape(merged)}_\d+(?:\.[^.]+)?$", RegexOptions.IgnoreCase),
            Sources.Pawchive when PawchiveNumber().Match(name) is { Success: true } m =>
                new($@"^{Regex.Escape(m.Groups[1].Value)}_\d{{{m.Groups[2].Length}}}(?:\.[^.]+)?$", RegexOptions.IgnoreCase),
            _ => null,
        };

    /// <summary>
    /// 作者ごとのフォルダへの移動の計画。すでに作者のフォルダにあるもの・ファイルがないもの・保存先の外に
    /// 自分で置いたもの（「毎回保存先を選ぶ」など）は動かさない。移動先に同じ名前のファイルがあるものも動かさない。
    /// </summary>
    public static List<CreatorMove> Plan(Store store, IEnumerable<CreatorAsset> assets)
    {
        return Plan(store, assets, a => Root(store, a.Source) is { } root ? Folder(root, a.CreatorName) : null);
    }

    /// <summary>「保存先\@tmp\名前」への移動の計画（登録していない作者の、フォルダの名前を変える）。</summary>
    public static List<CreatorMove> PlanInTmp(Store store, IEnumerable<CreatorAsset> assets) =>
        Plan(store, assets, a => TmpRoot(store, a.Source) is { } tmp ? Path.Combine(tmp, Name(a.CreatorName)) : null);

    static List<CreatorMove> Plan(Store store, IEnumerable<CreatorAsset> assets, Func<CreatorAsset, string?> targetOf)
    {
        var moves = new List<CreatorMove>();
        foreach (var a in assets)
        {
            if (!Applies(a.Source) || targetOf(a) is not { } target) continue;
            var dir = System.IO.Path.GetDirectoryName(a.Path);
            if (dir is null || SamePath(dir, target)) continue;
            if (!new[] { store.GetSetting(SettingKeys.SaveFolder), FileNames.ResolveFolder(store, a.Source) }.OfType<string>().Any(r => IsUnder(a.Path, r))) continue;
            List<(string From, string To)> pairs;
            try
            {
                var files = WorkFiles(a.Source, a.ExternalId, a.Path);
                if (files.Count == 0) continue;
                pairs = files.Select(f => (From: f, To: System.IO.Path.Combine(target, System.IO.Path.GetFileName(f)))).ToList();
                if (pairs.Any(p => File.Exists(p.To))) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; } // 読めないドライブなど
            moves.Add(new(a, pairs, System.IO.Path.Combine(target, System.IO.Path.GetFileName(a.Path))));
        }
        return moves;
    }

    /// <summary>
    /// 計画どおりにファイルを動かし、保存済み・履歴の場所を書き換える。動かしたあと空になった元のフォルダ
    /// （Pawchive・pixiv・X の作者名のフォルダなど）は消す。動かせた作品の数と、動かせなかった作品の説明を返す。
    /// </summary>
    public static (int Moved, List<string> Errors) Apply(Store store, IEnumerable<CreatorMove> moves, IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        int moved = 0, done = 0;
        var errors = new List<string>();
        // 同じ日付・題名の Pawchive の投稿などは、2つの作品が同じファイルを指している。先に動かしたら、あとの作品は場所の記録だけ書き換える
        var movedNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in moves)
        {
            if (ct.IsCancellationRequested) break;
            var undo = new List<(string From, string To)>();
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(m.Files[0].To)!);
                foreach (var (from, to) in m.Files)
                {
                    if (movedNow.Contains(from) && !File.Exists(from) && File.Exists(to)) continue;
                    File.Move(from, to);
                    undo.Add((from, to));
                }
                store.MoveAssetPath(m.Asset.Source, m.Asset.ExternalId, m.Asset.Path, m.NewPath);
                foreach (var (from, _) in undo) movedNow.Add(from);
                moved++;
                foreach (var dir in m.Files.Select(f => System.IO.Path.GetDirectoryName(f.From)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                    DeleteIfEmpty(store, m.Asset.Source, dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                // 途中まで動かしたファイルは元に戻す（作品のファイルが2か所に分かれないように）
                foreach (var (from, to) in Enumerable.Reverse(undo))
                    try { File.Move(to, from); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                errors.Add($"{System.IO.Path.GetFileName(m.Asset.Path)}：{ex.Message}");
            }
            progress?.Report(++done);
        }
        return (moved, errors);
    }

    /// <summary>空になった元のフォルダを消す。保存先とサイト名のフォルダは残す。</summary>
    static void DeleteIfEmpty(Store store, string source, string dir)
    {
        var keep = new[] { store.GetSetting(SettingKeys.SaveFolder), FileNames.ResolveFolder(store, source), FileNames.ResolveSaveFolder(store, source), TmpRoot(store, source) }
            .OfType<string>().ToList();
        if (keep.Any(k => SamePath(k, dir)) || !keep.Any(k => IsUnder(dir, k))) return;
        try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string Full(string p) => System.IO.Path.GetFullPath(p).TrimEnd('\\', '/');

    static bool SamePath(string a, string b) => string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);

    static bool IsUnder(string path, string root)
    {
        var r = Full(root) + System.IO.Path.DirectorySeparatorChar;
        return Full(path).StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    // Pawchive のファイル名「yyyymmdd-タイトル_01.拡張子」の番号
    [GeneratedRegex(@"^(.*)_(\d+)(?:\.[^.]+)?$")]
    private static partial Regex PawchiveNumber();

    // pixiv の複数ページのファイル名「yyyymmdd-タイトル_p0.拡張子」の元
    [GeneratedRegex(@"^(.*)_p\d+\.[^.]+$")]
    private static partial Regex PixivPage();
}
