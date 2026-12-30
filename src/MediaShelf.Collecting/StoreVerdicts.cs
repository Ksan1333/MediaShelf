using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

/// <summary>
/// 新着の整理で、1 人の作者の作品を消した数と残した数。
/// </summary>
/// <param name="Rule">自分で選んだもの（true は保存しない、false は止めない、null は数で決める）。</param>
/// <param name="IsRegistered">作者別に登録した作者か（作品を集めたい作者なので、止めない）。</param>
public sealed record AuthorVerdict(string Source, string AccountId, string Name, int Deleted, int Kept, bool? Rule = null, bool IsRegistered = false)
{
    /// <summary>よく消す作者とみなす、消した件数。</summary>
    public const int AtLeast = 3;

    /// <summary>よく消す作者とみなす、消した割合。</summary>
    public const double Share = 0.7;

    public int Total => Deleted + Kept;

    /// <summary>文に入れる名前（表示名が分からなければ「この作者」）。</summary>
    public string Label => Name == AccountId ? "この作者" : $"「{Name}」";

    public bool IsOftenDeleted => Deleted >= AtLeast && Deleted >= Total * Share;

    /// <summary>この作者の作品は保存しない。</summary>
    public bool Stops => !IsRegistered && (Rule ?? IsOftenDeleted);

    /// <summary>「8 件中 7 件を消した」（まだ何も決めていなければ空）。</summary>
    public string CountText => Total == 0 ? "" : Kept == 0 ? $"{Deleted:N0} 件をすべて消した" : $"{Total:N0} 件中 {Deleted:N0} 件を消した";

    /// <summary>保存を止めた理由。</summary>
    public string Reason => Label + (Rule == true ? "は、保存しないことにした作者です" : $"は、新着の整理で {CountText}作者です");
}

// 新着の整理でよく消す作者（2026-12-30 ユーザー希望「整理でよく削除される作者を紐づけてDLを阻害するとかの仕組みが欲しい」）。
// 作品ごとに「消した・残した」を覚え、作者ごとに数える。止めるのは保存を始めるとき（App の DownloadService）。
public sealed partial class Store
{
    const string VerdictSchema = """
        CREATE TABLE IF NOT EXISTS item_verdict(
            source TEXT NOT NULL, external_id TEXT NOT NULL, kept INTEGER NOT NULL, decided_at TEXT NOT NULL,
            PRIMARY KEY(source, external_id)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS author_rule(
            source TEXT NOT NULL, account_id TEXT NOT NULL, stop INTEGER NOT NULL, name TEXT, chosen_at TEXT NOT NULL,
            PRIMARY KEY(source, account_id)) WITHOUT ROWID;
        """;

    /// <summary>よく消す作者の作品を止めるか（設定。はじめは止める）。</summary>
    public bool StopsOftenDeleted => GetSetting(SettingKeys.StopOftenDeleted) != "false";

    /// <summary>
    /// 新着の整理で消した（<paramref name="kept"/> が false）・残した（true）作品を覚える。null なら、元に戻したので忘れる。
    /// これで新しく止めることになった作者を返す。
    /// </summary>
    /// <param name="paths">作品のファイルかフォルダー（フォルダーなら、その中に保存したものも当てる）。</param>
    public IReadOnlyList<AuthorVerdict> RecordVerdicts(IEnumerable<string> paths, bool? kept)
    {
        var wanted = paths.Select(p => p.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = GetAssetPaths().Where(a => CreatorFolders.Applies(a.Source) && PlaceIn(a.Path, wanted.Contains)).Select(a => (a.Source, a.ExternalId)).ToList();
        if (items.Count == 0) return [];
        using var c = Open();
        foreach (var (source, id) in items) KnowAccount(c, source, id);
        var authors = items.SelectMany(i => MainAccounts(c, i.Source, i.ExternalId, null, pageRead: true).Select(a => (i.Source, Account: a))).Distinct().ToList();
        var stopped = authors.Where(a => VerdictOf(c, a.Source, a.Account).Stops).ToHashSet();
        using (var tx = c.BeginTransaction())
        {
            foreach (var (source, id) in items)
            {
                if (kept is { } k) SaveVerdict(c, source, id, k, Now, replace: true);
                else Exec(c, "DELETE FROM item_verdict WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id));
            }
            tx.Commit();
        }
        ForgetTallies();
        return !StopsOftenDeleted ? [] : [.. authors.Where(a => !stopped.Contains(a)).Select(a => VerdictOf(c, a.Source, a.Account)).Where(v => v.Stops)];
    }

    /// <summary>
    /// これまでの整理（操作の記録から読んだもの）を覚える。もう覚えてある作品は変えない。消したのに今もある（戻した・保存し直した）ものは数えない。
    /// 覚えた数を返す。
    /// </summary>
    public int ImportVerdicts(IEnumerable<(string Path, bool Kept, DateTimeOffset At)> decisions)
    {
        // 同じ場所を何度も決めていれば、最後のもの
        var last = decisions.GroupBy(d => d.Path.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(d => d.At), StringComparer.OrdinalIgnoreCase);
        var found = new List<(string Source, string Id, bool Kept, DateTimeOffset At)>();
        foreach (var a in GetAssetPaths().Where(a => CreatorFolders.Applies(a.Source)))
        {
            if (PlaceIn(a.Path, last.ContainsKey) && last[WantedPlace(a.Path, last.ContainsKey)!] is var d && (d.Kept || !File.Exists(a.Path)))
                found.Add((a.Source, a.ExternalId, d.Kept, d.At));
        }
        using var c = Open();
        using var tx = c.BeginTransaction();
        var count = 0;
        foreach (var (source, id, kept, at) in found)
        {
            KnowAccount(c, source, id);
            count += SaveVerdict(c, source, id, kept, at, replace: false);
        }
        tx.Commit();
        ForgetTallies();
        return count;
    }

    static bool PlaceIn(string path, Func<string, bool> wants) => WantedPlace(path, wants) is not null;

    /// <summary>path か、それが入っているフォルダーのうち、wants に合うもの（近いほうから見る）。</summary>
    static string? WantedPlace(string path, Func<string, bool> wants)
    {
        for (var place = path.TrimEnd('\\'); ; place = place[..place.LastIndexOf('\\')])
        {
            if (wants(place)) return place;
            if (place.LastIndexOf('\\') <= 2) return null;
        }
    }

    static int SaveVerdict(SqliteConnection c, string source, string id, bool kept, DateTimeOffset at, bool replace) =>
        Exec(c, $"INSERT OR {(replace ? "REPLACE" : "IGNORE")} INTO item_verdict(source, external_id, kept, decided_at) VALUES($s, $id, $k, $at)",
            ("$s", source), ("$id", id), ("$k", kept ? 1 : 0), ("$at", Iso(at)));

    /// <summary>作品の ID だけで作者が分かるサイト（Pawchive）は、作者を記録しておく（作者ごとに数えるため）。</summary>
    static void KnowAccount(SqliteConnection c, string source, string id)
    {
        if (CreatorAccounts.AccountOfItem(source, id, null) is { } account)
            Exec(c, "INSERT OR IGNORE INTO item_account(source, external_id, account_id, seen_at) VALUES($s, $id, $a, $now)",
                ("$s", source), ("$id", id), ("$a", account), ("$now", Iso(DateTimeOffset.Now)));
    }

    // ───────────── 止めるか ─────────────

    /// <summary>
    /// この作品の保存を止める理由になった作者（止めないなら null）。作者が何人もいる作品は、全員が止める作者のときだけ止める。
    /// </summary>
    /// <param name="pageRead">
    /// 作品のページを読んで、作者が全部分かっているか。読む前は、投稿者しか分からない作品を止めない（ページに、別の作者が載っているかもしれない）。
    /// </param>
    public AuthorVerdict? StopOf(string source, string id, string? url, bool pageRead)
    {
        if (!CreatorFolders.Applies(source) || !StopsOftenDeleted) return null;
        var authors = AuthorsOf(source, id, url, pageRead);
        return authors.Count > 0 && authors.All(a => a.Stops) ? authors[0] : null;
    }

    /// <summary>作品の作者（<see cref="CreatorFolders.AuthorRank"/> がいちばん上の人たち）の、消した数・残した数。分からなければ空。</summary>
    public IReadOnlyList<AuthorVerdict> AuthorsOf(string source, string id, string? url, bool pageRead)
    {
        if (!CreatorFolders.Applies(source)) return [];
        using var c = Open();
        return [.. MainAccounts(c, source, id, url, pageRead).Select(a => VerdictOf(c, source, a))];
    }

    static List<string> MainAccounts(SqliteConnection c, string source, string id, string? url, bool pageRead)
    {
        var accounts = new List<string>();
        using (var cmd = Cmd(c, "SELECT account_id FROM item_account WHERE source=$s AND external_id=$id ORDER BY account_id", ("$s", source), ("$id", id)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) accounts.Add(r.GetString(0));
        if (CreatorAccounts.AccountOfItem(source, id, url) is { } own && !accounts.Contains(own)) accounts.Add(own);
        var main = Foremost(source, accounts);
        return pageRead || main.Count > 0 && CreatorFolders.AuthorRank(source, main[0]) == 0 ? main : [];
    }

    /// <summary>作品に付いているアカウントのうち、作者らしい順でいちばん上のもの（Rule34Video の投稿者は、作者がいれば入れない）。</summary>
    static List<string> Foremost(string source, IReadOnlyCollection<string> accounts)
    {
        if (accounts.Count == 0) return [];
        var top = accounts.Min(a => CreatorFolders.AuthorRank(source, a));
        return [.. accounts.Where(a => CreatorFolders.AuthorRank(source, a) == top)];
    }

    /// <summary>その作者の作品を消した数・残した数と、止めるかどうか。</summary>
    public AuthorVerdict VerdictOf(string source, string accountId)
    {
        using var c = Open();
        return VerdictOf(c, source, accountId);
    }

    AuthorVerdict VerdictOf(SqliteConnection c, string source, string accountId)
    {
        var key = (connectionString, source, accountId);
        var version = Volatile.Read(ref tallyVersion); // 数えている間に変わったら、次は数え直す
        if (!knownTallies.TryGetValue(key, out var known) || known.Version != version)
            knownTallies[key] = known = (version, Tallies(c, (source, accountId)).GetValueOrDefault((source, accountId)));
        return Judge(c, source, accountId, known.Tally);
    }

    /// <summary>数えた結果の控え（何百件もまとめて保存を頼むときに、同じ作者を数え直さない）。同じファイルを開いている <see cref="Store"/> で共有する。</summary>
    static readonly ConcurrentDictionary<(string Db, string Source, string Account), (int Version, Tally? Tally)> knownTallies = new();
    static int tallyVersion;

    static void ForgetTallies() => Interlocked.Increment(ref tallyVersion);

    /// <summary>止める作者と、止めるかどうかを自分で選んだ作者（止めるもの → 消した数の多い順）。登録した作者は入れない。</summary>
    public List<AuthorVerdict> GetStoppedAuthors()
    {
        using var c = Open();
        var tallies = Tallies(c);
        using (var cmd = Cmd(c, "SELECT source, account_id FROM author_rule"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) tallies.TryAdd((r.GetString(0), r.GetString(1)), new());
        return [.. tallies.Select(t => Judge(c, t.Key.Source, t.Key.Account, t.Value))
            .Where(v => !v.IsRegistered && (v.Rule is not null || v.IsOftenDeleted))
            .OrderByDescending(v => v.Stops).ThenByDescending(v => v.Deleted).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>この作者の作品を保存しない（true）・止めない（false）と決める。null なら、数で決めるように戻す。</summary>
    /// <param name="name">一覧に出す名前（保存した作品がまだない作者は、ここでしか分からない）。</param>
    public void SetAuthorRule(string source, string accountId, bool? stop, string? name = null)
    {
        using var c = Open();
        if (stop is { } s)
            Exec(c, "INSERT OR REPLACE INTO author_rule(source, account_id, stop, name, chosen_at) VALUES($s, $a, $stop, $name, $now)",
                ("$s", source), ("$a", accountId), ("$stop", s ? 1 : 0), ("$name", name), ("$now", Iso(Now)));
        else
            Exec(c, "DELETE FROM author_rule WHERE source=$s AND account_id=$a", ("$s", source), ("$a", accountId));
    }

    /// <summary>この作者の作品を保存しない（true）・止めない（false）を選ぶ。数で決まるのと同じほうなら、選んだ印は残さない（あとで数が変われば、それに従う）。</summary>
    public void ChooseAuthor(AuthorVerdict author, bool stop) =>
        SetAuthorRule(author.Source, author.AccountId, stop == author.IsOftenDeleted ? null : stop, author.Name == author.AccountId ? null : author.Name);

    /// <summary>1 人分の数と、作品を入れたフォルダーの名前（サイトでの表示名）。</summary>
    sealed class Tally
    {
        public int Deleted, Kept;
        public readonly List<string> Folders = [];
    }

    static AuthorVerdict Judge(SqliteConnection c, string source, string accountId, Tally? tally)
    {
        var name = tally?.Folders.CountBy(f => f).OrderByDescending(f => f.Value).Select(f => f.Key).FirstOrDefault();
        if (name is null && CreatorAccounts.NameInId(source, accountId) is { Length: > 0 } inId) name = inId;
        bool? rule = null;
        using (var cmd = Cmd(c, "SELECT stop, name FROM author_rule WHERE source=$s AND account_id=$a", ("$s", source), ("$a", accountId)))
        using (var r = cmd.ExecuteReader())
            if (r.Read()) (rule, name) = (r.GetInt32(0) != 0, name ?? Str(r, 1));
        return new(source, accountId, name ?? accountId, tally?.Deleted ?? 0, tally?.Kept ?? 0, rule,
            Scalar(c, "SELECT 1 FROM creator_account WHERE source=$s AND account_id=$a", ("$s", source), ("$a", accountId)) is not null);
    }

    /// <summary>作者ごとの、消した数と残した数。only なら、その作者の付いている作品だけを読む。</summary>
    static Dictionary<(string Source, string Account), Tally> Tallies(SqliteConnection c, (string Source, string Account)? only = null)
    {
        var works = new Dictionary<(string Source, string Id), (bool Kept, string? Path, List<string> Accounts)>();
        var (from, args) = only is { } one
            // 索引と読む順を決めておく（任せると、1 人分のためにそのサイトの作品を全部読む）
            ? ("""
                item_account m INDEXED BY item_account_by_account
                CROSS JOIN item_verdict v ON m.source = $s AND m.account_id = $a AND v.source = m.source AND v.external_id = m.external_id
                """, new (string, object?)[] { ("$s", one.Source), ("$a", one.Account) })
            : ("item_verdict v", []);
        using (var cmd = Cmd(c, $"""
            SELECT v.source, v.external_id, v.kept, ia.account_id, a.path FROM {from}
            CROSS JOIN item_account ia ON ia.source = v.source AND ia.external_id = v.external_id
            LEFT JOIN asset a ON a.source = v.source AND a.external_id = v.external_id
            """, args))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var key = (r.GetString(0), r.GetString(1));
                if (!works.TryGetValue(key, out var work)) works[key] = work = (r.GetInt32(2) != 0, Str(r, 4), []);
                work.Accounts.Add(r.GetString(3));
            }
        var tallies = new Dictionary<(string Source, string Account), Tally>();
        foreach (var ((source, _), work) in works)
        {
            foreach (var account in Foremost(source, work.Accounts))
            {
                if (!tallies.TryGetValue((source, account), out var tally)) tallies[(source, account)] = tally = new();
                if (work.Kept) tally.Kept++; else tally.Deleted++;
                if (CreatorFolders.SiteNameIn(source, work.Path) is { } folder) tally.Folders.Add(folder);
            }
        }
        return tallies;
    }
}
