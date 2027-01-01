using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

/// <summary>作者の登録内容（新規・編集で同じ形）。</summary>
/// <param name="Adult">R-18（成人向け）の作者か。名前で探すときに成人向けのサイトも含める。</param>
/// <param name="Circles">サークル名（null なら、今のまま変えない）。</param>
/// <param name="Aliases">別名義（null なら、今のまま変えない）。</param>
public sealed record CreatorDraft(string Name, string? Memo, bool Favorite,
    IReadOnlyList<string> Tags, IReadOnlyList<AccountRef> Accounts, bool Adult = false,
    IReadOnlyList<string>? Circles = null, IReadOnlyList<string>? Aliases = null);

/// <summary>作者の一覧の1行。</summary>
/// <param name="Checked">利用者が「確認済み」にした作者か（AI などで足した作者を確かめた印）。</param>
/// <param name="CreatedAt">登録した日時。</param>
/// <param name="LastSavedAt">この作者の作品を最後に保存した日時（まだなければ null）。</param>
public sealed record CreatorSummary(long Id, string Name, string? Memo, bool Favorite,
    IReadOnlyList<string> Tags, IReadOnlyList<AccountRef> Accounts, int SavedCount, int KnownCount, DateTimeOffset UpdatedAt,
    bool Adult = false, bool AvatarChecked = false, bool LinksChecked = false,
    DateTimeOffset? CreatedAt = null, DateTimeOffset? LastSavedAt = null, DateTimeOffset? ViewedAt = null)
{
    /// <summary>サークル名。</summary>
    public IReadOnlyList<string> Circles { get; init; } = [];

    /// <summary>別名義。</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>この人のプロフィールに載っていたのに、ほかの作者に登録してあったアカウント（同じ人かもしれない）。</summary>
    public IReadOnlyList<TakenAccount> Elsewhere { get; init; } = [];

    /// <summary>「サークル：架空の工房　別名義：架空堂」（なければ空）。</summary>
    public string OtherNamesText => string.Join("　", new[]
    {
        Circles.Count > 0 ? "サークル：" + string.Join("、", Circles) : null,
        Aliases.Count > 0 ? "別名義：" + string.Join("、", Aliases) : null,
    }.OfType<string>());
}

/// <summary>作者の作品（保存済みか、作者ページで見つけた作品）。</summary>
/// <param name="Thumb">作者ページで見つけたときのサムネイルの URL。</param>
public sealed record CreatorWork(string Source, string ExternalId, string? Title, string? Url, string? Path, DateTimeOffset? SavedAt,
    string? Thumb = null)
{
    public bool Saved => SavedAt != null;
}

/// <summary>何度も保存しているのに、まだ登録していない作者（2026-12-16。作者別の画面の知らせ）。</summary>
/// <param name="Items">保存した作品（新しい順）。</param>
public sealed record UnregisteredCreator(string Source, string AccountId, IReadOnlyList<SavedWork> Items)
{
    public int SavedCount => Items.Count;
    public DateTimeOffset LastSavedAt => Items[0].SavedAt;
}

/// <summary>保存した作品 1 つ（<see cref="UnregisteredCreator"/> の中身）。</summary>
public sealed record SavedWork(string ExternalId, string? Path, DateTimeOffset SavedAt);

/// <summary>ほかの作者に登録してあるアカウントと、その作者。</summary>
public sealed record TakenAccount(AccountRef Account, long OwnerId, string Owner);

/// <summary>ほかの作者にすでに登録されているアカウントを登録しようとした。</summary>
public sealed class AccountTakenException(IReadOnlyList<TakenAccount> taken)
    : InvalidOperationException(string.Join('\n', taken.Select(t => $"{CreatorAccounts.SiteName(t.Account.Source)} のアカウント（{t.Account.Url}）は、すでに「{t.Owner}」に登録されています。")))
{
    public IReadOnlyList<TakenAccount> Taken { get; } = taken;
    public AccountRef Account => Taken[0].Account;
    public string Owner => Taken[0].Owner;
}

public sealed partial class Store
{
    // ───────────── 作者 ─────────────

    /// <summary>作者を登録（<paramref name="id"/> が null）または更新して、その ID を返す。</summary>
    /// <param name="take">ほかの作者に登録してあるアカウントを、その作者から外して、こちらに付ける。</param>
    /// <exception cref="AccountTakenException">アカウントがほかの作者に登録済み（<paramref name="take"/> でないとき）。</exception>
    public long SaveCreator(long? id, CreatorDraft draft, bool take = false)
    {
        var name = draft.Name.Trim();
        if (name.Length == 0) throw new ArgumentException("名前を入れてください。", nameof(draft));
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Iso(Now);
        var taken = Taken(c, id, draft.Accounts);
        if (taken.Count > 0 && !take) throw new AccountTakenException(taken);
        foreach (var t in taken) Release(c, t.OwnerId, t.Account);
        long cid;
        if (id is { } existing)
        {
            if (Exec(c, "UPDATE creator SET name=$n, memo=$m, favorite=$f, adult=$ad, updated_at=$now WHERE id=$id",
                    ("$n", name), ("$m", Blank(draft.Memo)), ("$f", draft.Favorite ? 1 : 0),
                    ("$ad", draft.Adult ? 1 : 0), ("$now", now), ("$id", existing)) == 0)
                throw new InvalidOperationException("作者が見つかりません（削除された可能性があります）。");
            cid = existing;
            // アカウントが変わったら、作者のアイコンとリンクを調べ直す。外したアカウントは覚えて、リンクから自動で足し直さない
            var before = new List<(string, string)>();
            using (var cmd = Cmd(c, "SELECT source, account_id FROM creator_account WHERE creator_id=$id ORDER BY position", ("$id", cid)))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) before.Add((r.GetString(0), r.GetString(1)));
            var after = draft.Accounts.DistinctBy(a => (a.Source, a.AccountId)).Select(a => (a.Source, a.AccountId)).ToList();
            if (!before.SequenceEqual(after)) Exec(c, "UPDATE creator SET avatar_checked_at=NULL, links_checked_at=NULL WHERE id=$id", ("$id", cid));
            foreach (var (s, a) in before.Except(after))
                Exec(c, "INSERT OR IGNORE INTO creator_account_removed(creator_id, source, account_id) VALUES($c, $s, $a)", ("$c", cid), ("$s", s), ("$a", a));
            Exec(c, "DELETE FROM creator_account WHERE creator_id=$id", ("$id", cid));
            Exec(c, "DELETE FROM creator_tag WHERE creator_id=$id", ("$id", cid));
        }
        else
        {
            Exec(c, "INSERT INTO creator(name, memo, favorite, adult, created_at, updated_at) VALUES($n, $m, $f, $ad, $now, $now)",
                ("$n", name), ("$m", Blank(draft.Memo)), ("$f", draft.Favorite ? 1 : 0),
                ("$ad", draft.Adult ? 1 : 0), ("$now", now));
            cid = (long)Scalar(c, "SELECT last_insert_rowid()")!;
        }
        int pos = 0;
        foreach (var a in draft.Accounts.DistinctBy(a => (a.Source, a.AccountId)))
        {
            Exec(c, "DELETE FROM creator_account_removed WHERE creator_id=$c AND source=$s AND account_id=$a", ("$c", cid), ("$s", a.Source), ("$a", a.AccountId));
            Exec(c, "INSERT INTO creator_account(creator_id, source, account_id, url, position) VALUES($c, $s, $a, $u, $p)",
                ("$c", cid), ("$s", a.Source), ("$a", a.AccountId), ("$u", a.Url), ("$p", pos++));
        }
        foreach (var t in NormalizeTags(draft.Tags))
            Exec(c, "INSERT INTO creator_tag(creator_id, tag) VALUES($c, $t)", ("$c", cid), ("$t", t));
        if (draft.Circles is { } circles)
            Exec(c, "UPDATE creator SET circles=$n WHERE id=$id", ("$n", Names(NormalizeNames(circles))), ("$id", cid));
        if (draft.Aliases is { } aliases)
            Exec(c, "UPDATE creator SET aliases=$n WHERE id=$id", ("$n", Names(NormalizeNames(aliases, name))), ("$id", cid));
        tx.Commit();
        return cid;
    }

    /// <summary>アカウントのうち、ほかの作者（<paramref name="id"/> のほか）に登録してあるもの。</summary>
    public List<TakenAccount> TakenAccounts(IEnumerable<AccountRef> accounts, long? id = null)
    {
        using var c = Open();
        return Taken(c, id, accounts);
    }

    static List<TakenAccount> Taken(SqliteConnection c, long? id, IEnumerable<AccountRef> accounts)
    {
        var list = new List<TakenAccount>();
        foreach (var a in accounts.DistinctBy(a => (a.Source, a.AccountId)))
        {
            using var cmd = Cmd(c, """
                SELECT cr.id, cr.name FROM creator_account ca JOIN creator cr ON cr.id = ca.creator_id
                WHERE ca.source=$s AND ca.account_id=$a AND ca.creator_id IS NOT $id
                """, ("$s", a.Source), ("$a", a.AccountId), ("$id", id));
            using var r = cmd.ExecuteReader();
            if (r.Read()) list.Add(new(a, r.GetInt64(0), r.GetString(1)));
        }
        return list;
    }

    /// <summary>アカウントを作者から外す（リンクから足し直さないように覚える）。</summary>
    static void Release(SqliteConnection c, long id, AccountRef a)
    {
        Exec(c, "DELETE FROM creator_account WHERE creator_id=$c AND source=$s AND account_id=$a", ("$c", id), ("$s", a.Source), ("$a", a.AccountId));
        Exec(c, "INSERT OR IGNORE INTO creator_account_removed(creator_id, source, account_id) VALUES($c, $s, $a)", ("$c", id), ("$s", a.Source), ("$a", a.AccountId));
    }

    /// <summary>別の人のものだったアカウントと、その人の催しから付いたタグ・メモの行を、作者から外す。</summary>
    public void RemoveFromCreator(long id, IEnumerable<AccountRef> accounts, IEnumerable<string> tags, string memoLine)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var a in accounts) Release(c, id, a);
        foreach (var tag in tags)
            Exec(c, "DELETE FROM creator_tag WHERE creator_id=$c AND tag=$t COLLATE NOCASE", ("$c", id), ("$t", tag));
        if (Scalar(c, "SELECT memo FROM creator WHERE id=$id", ("$id", id)) is string memo && memo.Split('\n') is var lines && lines.Any(l => l.Trim() == memoLine.Trim()))
            Exec(c, "UPDATE creator SET memo=$m WHERE id=$id", ("$m", Blank(string.Join('\n', lines.Where(l => l.Trim() != memoLine.Trim())))), ("$id", id));
        tx.Commit();
    }

    /// <summary>登録の窓に書いたものを、前からの作者に足す（名前・お気に入りは変えない。違う名前は別名義にする）。ほかの作者のアカウントは足さない。</summary>
    public void JoinCreator(long id, CreatorDraft draft)
    {
        AddToCreator(id, draft.Tags);
        foreach (var line in (draft.Memo ?? "").Split('\n').Where(l => l.Trim().Length > 0)) AddToCreator(id, [], line);
        AddFoundCreatorAccounts(id, draft.Accounts, chosen: true);
        AddCreatorCircles(id, draft.Circles ?? []);
        AddCreatorAliases(id, [draft.Name, .. draft.Aliases ?? []]);
    }

    /// <summary>
    /// 作者をまとめる（2026-11-13 ユーザー希望「アーティストを統合できるようにしたい（アーティストの紐づけも統合）」）。
    /// <paramref name="fromId"/> のアカウント（つながる作品も一緒に移る）・外したアカウント・タグを <paramref name="intoId"/> へ移し、
    /// お気に入り・R-18 はどちらかが付いていれば付け、メモは足す。最後に <paramref name="fromId"/> の登録を消す。名前は <paramref name="intoId"/> のまま。
    /// </summary>
    public void MergeCreators(long fromId, long intoId)
    {
        if (fromId == intoId) throw new ArgumentException("同じ作者です。", nameof(intoId));
        using var c = Open();
        using var tx = c.BeginTransaction();
        if (Scalar(c, "SELECT COUNT(*) FROM creator WHERE id IN ($a, $b)", ("$a", fromId), ("$b", intoId)) is not 2L)
            throw new InvalidOperationException("作者が見つかりません（削除された可能性があります）。");
        var last = Scalar(c, "SELECT COALESCE(MAX(position), -1) FROM creator_account WHERE creator_id=$id", ("$id", intoId)) is long p ? p : -1;
        Exec(c, "UPDATE creator_account SET creator_id=$into, position=position+$off WHERE creator_id=$from",
            ("$into", intoId), ("$from", fromId), ("$off", last + 1));
        Exec(c, """
            INSERT OR IGNORE INTO creator_account_removed(creator_id, source, account_id)
            SELECT $into, source, account_id FROM creator_account_removed r WHERE r.creator_id=$from
              AND NOT EXISTS (SELECT 1 FROM creator_account a WHERE a.creator_id=$into AND a.source=r.source AND a.account_id=r.account_id)
            """, ("$into", intoId), ("$from", fromId));
        Exec(c, "INSERT OR IGNORE INTO creator_tag(creator_id, tag) SELECT $into, tag FROM creator_tag WHERE creator_id=$from", ("$into", intoId), ("$from", fromId));
        Exec(c, "UPDATE comike_circle SET creator_id=$into WHERE creator_id=$from", ("$into", intoId), ("$from", fromId));
        Exec(c, "UPDATE OR IGNORE event_circle SET creator_id=$into WHERE creator_id=$from", ("$into", intoId), ("$from", fromId));
        MergeNames(c, fromId, intoId);
        Exec(c, """
            UPDATE creator SET
              favorite = MAX(favorite, (SELECT favorite FROM creator WHERE id=$from)),
              adult = MAX(adult, (SELECT adult FROM creator WHERE id=$from)),
              memo = CASE WHEN (SELECT memo FROM creator WHERE id=$from) IS NULL THEN memo
                          WHEN memo IS NULL THEN (SELECT memo FROM creator WHERE id=$from)
                          ELSE memo || char(10) || (SELECT memo FROM creator WHERE id=$from) END,
              viewed_at = NULLIF(MAX(COALESCE(viewed_at, ''), COALESCE((SELECT viewed_at FROM creator WHERE id=$from), '')), ''),
              avatar_checked_at = NULL, links_checked_at = NULL, updated_at = $now
            WHERE id=$into
            """, ("$into", intoId), ("$from", fromId), ("$now", Iso(Now)));
        Exec(c, "DELETE FROM creator WHERE id=$id", ("$id", fromId));
        tx.Commit();
    }

    /// <summary>まとめる作者のサークル名と別名義を足し、違う名前だったなら、その名前も別名義として残す。</summary>
    static void MergeNames(SqliteConnection c, long fromId, long intoId)
    {
        (string Name, List<string> Circles, List<string> Aliases) Read(long id)
        {
            using var cmd = Cmd(c, "SELECT name, circles, aliases FROM creator WHERE id=$id", ("$id", id));
            using var r = cmd.ExecuteReader();
            return r.Read() ? (r.GetString(0), SplitNames(Str(r, 1)), SplitNames(Str(r, 2))) : ("", [], []);
        }
        var (from, into) = (Read(fromId), Read(intoId));
        Exec(c, "UPDATE creator SET circles=$c, aliases=$a WHERE id=$id", ("$c", Names(NormalizeNames([.. into.Circles, .. from.Circles]))),
            ("$a", Names(NormalizeNames([.. into.Aliases, from.Name, .. from.Aliases], [into.Name, .. into.Circles, .. from.Circles]))), ("$id", intoId));
    }

    /// <summary>作者の名前だけを変える（統合で、フォルダーだけの作者の名前に合わせるとき）。</summary>
    public void RenameCreator(long id, string name)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("名前を入れてください。", nameof(name));
        using var c = Open();
        Exec(c, "UPDATE creator SET name=$n, updated_at=$now WHERE id=$id", ("$n", name), ("$now", Iso(Now)), ("$id", id));
    }

    /// <summary>
    /// 保存した作品の場所のうち、<paramref name="fromFolder"/> そのものとその下のものを <paramref name="toFolder"/> に書き換える（フォルダーを移したあと）。
    /// 書き換えた数を返す。作者に登録していない作者の作品も書き換える（2026-11-29: DLsite の「[サークル名] 作品名」は、作品のフォルダーそのものを覚えている）。
    /// </summary>
    public int MoveAssetFolder(string fromFolder, string toFolder)
    {
        var from = fromFolder.TrimEnd('\\');
        var to = toFolder.TrimEnd('\\');
        var count = 0;
        foreach (var a in GetAssetPaths())
        {
            var same = string.Equals(a.Path.TrimEnd('\\'), from, StringComparison.OrdinalIgnoreCase);
            if (!same && !a.Path.StartsWith(from + "\\", StringComparison.OrdinalIgnoreCase))
                continue;
            var moved = same ? to : to + a.Path[from.Length..];
            // 同じ名前が先にあって移さなかったものは、元の場所のまま
            if (File.Exists(a.Path) || Directory.Exists(a.Path) || !(File.Exists(moved) || Directory.Exists(moved)))
                continue;
            MoveAssetPath(a.Source, a.ExternalId, a.Path, moved);
            count++;
        }
        return count;
    }

    public void DeleteCreator(long id)
    {
        using var c = Open();
        Exec(c, "DELETE FROM creator WHERE id=$id", ("$id", id));
    }

    /// <summary>作者のアイコンを取りに行った（取れなかったときも記録して、毎回は取りに行かない）。</summary>
    public void MarkCreatorAvatarChecked(long id)
    {
        using var c = Open();
        Exec(c, "UPDATE creator SET avatar_checked_at=$now WHERE id=$id", ("$now", Iso(Now)), ("$id", id));
    }

    /// <summary>作者のプロフィールのリンクと Pawchive を調べた（見つからなかったときも記録する）。</summary>
    public void MarkCreatorLinksChecked(long id)
    {
        using var c = Open();
        Exec(c, "UPDATE creator SET links_checked_at=$now WHERE id=$id", ("$now", Iso(Now)), ("$id", id));
    }

    /// <summary>
    /// リンクなどから見つけたアカウントを作者の最後に足し、足したものを返す。ほかの作者に登録済みのもの・
    /// 利用者がこの作者から外したもの・すでにあるものは足さない。
    /// </summary>
    /// <param name="chosen">利用者が自分で選んだもの（前に外したものでも足す）。</param>
    public List<AccountRef> AddFoundCreatorAccounts(long id, IEnumerable<AccountRef> accounts, bool chosen = false)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var added = new List<AccountRef>();
        if (Scalar(c, "SELECT id FROM creator WHERE id=$id", ("$id", id)) is null) return added;
        var pos = Convert.ToInt32(Scalar(c, "SELECT COALESCE(MAX(position), -1) + 1 FROM creator_account WHERE creator_id=$id", ("$id", id)));
        foreach (var a in accounts.DistinctBy(a => (a.Source, a.AccountId)))
        {
            if (Scalar(c, "SELECT 1 FROM creator_account WHERE source=$s AND account_id=$a", ("$s", a.Source), ("$a", a.AccountId)) != null) continue;
            if (chosen)
                Exec(c, "DELETE FROM creator_account_removed WHERE creator_id=$c AND source=$s AND account_id=$a", ("$c", id), ("$s", a.Source), ("$a", a.AccountId));
            else if (IsRemoved(c, id, a)) continue;
            Exec(c, "INSERT INTO creator_account(creator_id, source, account_id, url, position) VALUES($c, $s, $a, $u, $p)",
                ("$c", id), ("$s", a.Source), ("$a", a.AccountId), ("$u", a.Url), ("$p", pos++));
            added.Add(a);
        }
        tx.Commit();
        return added;
    }

    /// <summary>
    /// 作者のプロフィールに載っていたアカウントのうち、ほかの作者に登録してあって足せなかったものを覚え、それを返す（前に覚えたものは入れ替える）。
    /// この作者から外したもの（別の人のもの）は除く。黙って飛ばすと、登録しても何も足されない理由が分からない（2026-12-31 ユーザー指摘）。
    /// </summary>
    public List<TakenAccount> NoteElsewhere(long id, IEnumerable<AccountRef> profile)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        if (Scalar(c, "SELECT id FROM creator WHERE id=$id", ("$id", id)) is null) return [];
        var taken = Taken(c, id, profile.Where(a => !IsRemoved(c, id, a)));
        Exec(c, "DELETE FROM creator_account_elsewhere WHERE creator_id=$id", ("$id", id));
        foreach (var t in taken)
            Exec(c, "INSERT INTO creator_account_elsewhere(creator_id, source, account_id) VALUES($c, $s, $a)", ("$c", id), ("$s", t.Account.Source), ("$a", t.Account.AccountId));
        tx.Commit();
        return taken;
    }

    /// <summary>「別の人」：ほかの作者に登録してあったアカウントは、この作者のものではない（もう知らせず、リンクからも足さない）。</summary>
    public void DismissElsewhere(long id)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, "INSERT OR IGNORE INTO creator_account_removed(creator_id, source, account_id) SELECT creator_id, source, account_id FROM creator_account_elsewhere WHERE creator_id=$id", ("$id", id));
        Exec(c, "DELETE FROM creator_account_elsewhere WHERE creator_id=$id", ("$id", id));
        tx.Commit();
    }

    /// <summary>ほかの作者のアカウントか、この作者から外したアカウントか。</summary>
    public bool IsOthersAccount(long id, AccountRef account)
    {
        using var c = Open();
        return Taken(c, id, [account]).Count > 0 || IsRemoved(c, id, account);
    }

    static bool IsRemoved(SqliteConnection c, long id, AccountRef a) =>
        Scalar(c, "SELECT 1 FROM creator_account_removed WHERE creator_id=$c AND source=$s AND account_id=$a", ("$c", id), ("$s", a.Source), ("$a", a.AccountId)) != null;

    /// <summary>まだ付いていないタグだけを足す（大文字と小文字の違いは見ない）。</summary>
    static void AddTags(SqliteConnection c, long id, IEnumerable<string> tags)
    {
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = Cmd(c, "SELECT tag FROM creator_tag WHERE creator_id=$id", ("$id", id)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) have.Add(r.GetString(0));
        foreach (var tag in NormalizeTags(tags))
            if (have.Add(tag)) Exec(c, "INSERT INTO creator_tag(creator_id, tag) VALUES($c, $t)", ("$c", id), ("$t", tag));
    }

    /// <summary>
    /// 作者に足すだけの変更（2026-12-15: コミケの参加者・ジャンル）。今あるタグ・メモ・名前は変えない。メモの行は、同じ行がなければ最後に足す。
    /// </summary>
    public void AddToCreator(long id, IEnumerable<string> tags, string? memoLine = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        if (Scalar(c, "SELECT id FROM creator WHERE id=$id", ("$id", id)) is null) return;
        AddTags(c, id, tags);
        if (Blank(memoLine) is string line)
        {
            var memo = Scalar(c, "SELECT memo FROM creator WHERE id=$id", ("$id", id)) as string;
            if (memo is null || !memo.Split('\n').Any(l => l.Trim() == line.Trim()))
                Exec(c, "UPDATE creator SET memo=$m WHERE id=$id", ("$m", memo is null ? line : memo + "\n" + line), ("$id", id));
        }
        tx.Commit();
    }

    /// <summary>作者のアイコンを取り直す（次に一覧を出したときに取りに行く）。</summary>
    public void ResetCreatorAvatar(long id)
    {
        using var c = Open();
        Exec(c, "UPDATE creator SET avatar_checked_at=NULL WHERE id=$id", ("$id", id));
    }

    /// <summary>作者のページを見た（登録の内容は変えない）。</summary>
    public void RecordCreatorViewed(long id)
    {
        using var c = Open();
        Exec(c, "UPDATE creator SET viewed_at=$now WHERE id=$id", ("$now", Iso(Now)), ("$id", id));
    }

    /// <summary>お気に入りだけを切り替える。</summary>
    public void SetCreatorFavorite(long id, bool favorite)
    {
        using var c = Open();
        Exec(c, "UPDATE creator SET favorite=$f WHERE id=$id", ("$f", favorite ? 1 : 0), ("$id", id));
    }

    /// <summary>登録した作者の一覧（お気に入り → 名前の順）。保存済みの作品数・見つけた作品数つき。</summary>
    public List<CreatorSummary> GetCreators()
    {
        using var c = Open();
        var accounts = new Dictionary<long, List<AccountRef>>();
        using (var cmd = Cmd(c, "SELECT creator_id, source, account_id, url FROM creator_account ORDER BY creator_id, position"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) Add(accounts, r.GetInt64(0), new AccountRef(r.GetString(1), r.GetString(2), r.GetString(3)));
        var tags = new Dictionary<long, List<string>>();
        using (var cmd = Cmd(c, "SELECT creator_id, tag FROM creator_tag ORDER BY creator_id, tag"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) Add(tags, r.GetInt64(0), r.GetString(1));
        // もう移した・まとめた・消したものは、持ち主が変わっているので出ない
        var elsewhere = new Dictionary<long, List<TakenAccount>>();
        using (var cmd = Cmd(c, """
            SELECT e.creator_id, ca.source, ca.account_id, ca.url, cr.id, cr.name FROM creator_account_elsewhere e
            JOIN creator_account ca ON ca.source = e.source AND ca.account_id = e.account_id AND ca.creator_id <> e.creator_id
            JOIN creator cr ON cr.id = ca.creator_id ORDER BY e.creator_id, cr.id, ca.position
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) Add(elsewhere, r.GetInt64(0), new TakenAccount(new(r.GetString(1), r.GetString(2), r.GetString(3)), r.GetInt64(4), r.GetString(5)));
        var counts = new Dictionary<long, (int Saved, int Known, string? Last)>();
        using (var cmd = Cmd(c, """
            SELECT w.creator_id, COUNT(a.source), COUNT(*), MAX(a.completed_at) FROM (
                SELECT DISTINCT ca.creator_id, ia.source, ia.external_id
                FROM creator_account ca JOIN item_account ia ON ia.source = ca.source AND ia.account_id = ca.account_id) w
            LEFT JOIN asset a ON a.source = w.source AND a.external_id = w.external_id
            GROUP BY w.creator_id
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) counts[r.GetInt64(0)] = (r.GetInt32(1), r.GetInt32(2), Str(r, 3));

        var list = new List<CreatorSummary>();
        using (var cmd = Cmd(c, "SELECT id, name, memo, favorite, updated_at, adult, avatar_checked_at, links_checked_at, created_at, viewed_at, circles, aliases FROM creator ORDER BY favorite DESC, name COLLATE NOCASE, id"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var id = r.GetInt64(0);
                counts.TryGetValue(id, out var n);
                list.Add(new(id, r.GetString(1), Str(r, 2), r.GetInt32(3) != 0,
                    tags.GetValueOrDefault(id) ?? [], accounts.GetValueOrDefault(id) ?? [], n.Saved, n.Known, Dto(r, 4)!.Value,
                    r.GetInt32(5) != 0, !r.IsDBNull(6), !r.IsDBNull(7), Dto(r, 8),
                    n.Last is { } last && DateTimeOffset.TryParse(last, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : null, Dto(r, 9))
                {
                    Circles = SplitNames(Str(r, 10)), Aliases = SplitNames(Str(r, 11)), Elsewhere = elsewhere.GetValueOrDefault(id) ?? [],
                });
            }
        return list;
    }

    /// <summary>そのアカウントを登録している作者の ID と名前。未登録なら null。</summary>
    public (long Id, string Name)? FindCreatorByAccount(string source, string accountId)
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT cr.id, cr.name FROM creator_account ca JOIN creator cr ON cr.id = ca.creator_id
            WHERE ca.source=$s AND ca.account_id=$a
            """, ("$s", source), ("$a", accountId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), r.GetString(1)) : null;
    }

    /// <summary>
    /// 作品の投稿者として登録している作者の名前（作者ごとのフォルダに保存するのに使う）。未登録なら null。
    /// 複数の作者につながる作品（合作など）は、先に登録した作者にする。
    /// </summary>
    public string? CreatorNameOfItem(string source, string id)
    {
        using var c = Open();
        return Scalar(c, """
            SELECT cr.name FROM item_account ia
            JOIN creator_account ca ON ca.source = ia.source AND ca.account_id = ia.account_id
            JOIN creator cr ON cr.id = ca.creator_id
            WHERE ia.source=$s AND ia.external_id=$id
            ORDER BY cr.id LIMIT 1
            """, ("$s", source), ("$id", id)) as string;
    }

    /// <summary>
    /// 作者のページからまとめて保存した作品に、その作者と名前を記録する。共作でも、相手ではなくこの作者のフォルダーに入れる
    /// （<see cref="CreatorFolders.FolderOf"/>）。前にほかの作者で頼んでいたら、あとから頼んだ作者に替える。
    /// </summary>
    public void RecordBulkAuthor(string source, string accountId, string name, IEnumerable<string> ids)
    {
        if (!CreatorFolders.TakesBulkAuthor(source) || accountId.Length == 0 || Blank(name) is not { } folder) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Iso(Now)!;
        foreach (var id in ids)
        {
            InsertItemAccount(c, source, id, accountId, null, null, null, now);
            Exec(c, "UPDATE item_account SET bulk_name = CASE WHEN account_id = $a THEN $n END WHERE source = $s AND external_id = $id",
                ("$a", accountId), ("$n", folder), ("$s", source), ("$id", id));
        }
        tx.Commit();
        ForgetTallies();
    }

    /// <summary>まとめて保存したときの作者（なければ null）。</summary>
    public BulkAuthor? BulkAuthorOf(string source, string id)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT account_id, bulk_name FROM item_account WHERE source=$s AND external_id=$id AND bulk_name IS NOT NULL LIMIT 1", ("$s", source), ("$id", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetString(0), r.GetString(1)) : null;
    }

    /// <summary>英字の作者名（「artist/sample-artist」。hitomi.la と nhentai で同じ人）の、日本語の名前。分からなければ null。</summary>
    public string? LocalNameOf(string accountId) => GetSetting(LocalNameKey(accountId));

    /// <summary>作者の日本語の名前を覚える（先に覚えたものを変えない）。新しく覚えたら true。</summary>
    public bool RememberLocalName(string accountId, string name)
    {
        if (LocalNameOf(accountId) is not null || name.Trim().Length == 0) return false;
        SetSetting(LocalNameKey(accountId), name);
        return true;
    }

    /// <summary>hitomi.la は「%20」、nhentai は「-」で区切る。</summary>
    static string LocalNameKey(string accountId) => "local_name_" + Uri.UnescapeDataString(accountId).Replace('-', ' ').ToLowerInvariant();

    /// <summary>登録していない作者の作品で、英字の名前のフォルダー（「@tmp\sample artist」）にある nhentai の作品と、そのアカウント。</summary>
    public IReadOnlyList<(CreatorAsset Asset, IReadOnlyList<AccountRef> Accounts)> GetNhentaiInRomaji()
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT a.external_id, a.path, i.account_id FROM asset a JOIN item_account i ON i.source = a.source AND i.external_id = a.external_id
            WHERE a.source = $s AND a.path IS NOT NULL ORDER BY a.external_id, i.account_id
            """, ("$s", Sources.Nhentai));
        using var r = cmd.ExecuteReader();
        var rows = new List<(string Id, string Path, string Account)>();
        while (r.Read())
            rows.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        return [.. rows.GroupBy(w => (w.Id, w.Path)).Select(g => (Folder: CreatorFolders.SiteNameIn(Sources.Nhentai, g.Key.Path), Work: g))
            .Where(w => w.Folder is { } folder && folder.All(char.IsAscii))
            .Select(w => (new CreatorAsset(Sources.Nhentai, w.Work.Key.Id, w.Work.Key.Path, w.Folder!), (IReadOnlyList<AccountRef>)[.. w.Work.Select(a => CreatorAccounts.FromId(Sources.Nhentai, a.Account)).OfType<AccountRef>()]))];
    }

    /// <summary>
    /// 保存済みで、登録した作者につながる作品（作者ごとのフォルダに振り分けるのに使う）。作者は先に登録したほう。
    /// まとめて保存した作品は、頼んだ作者だけ（登録していなければ入れない。共作の相手のフォルダーへ移さないように）。
    /// </summary>
    public List<CreatorAsset> GetCreatorAssets()
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT a.source, a.external_id, a.path, cr.name, cr.id
            FROM asset a
            JOIN creator cr ON cr.id = (SELECT ca.creator_id FROM item_account ia
                    JOIN creator_account ca ON ca.source = ia.source AND ca.account_id = ia.account_id
                    WHERE ia.source = a.source AND ia.external_id = a.external_id
                      AND (ia.bulk_name IS NOT NULL OR NOT EXISTS (SELECT 1 FROM item_account b
                        WHERE b.source = a.source AND b.external_id = a.external_id AND b.bulk_name IS NOT NULL))
                    ORDER BY ca.creator_id LIMIT 1)
            WHERE a.path IS NOT NULL
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<CreatorAsset>();
        while (r.Read())
            list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4)));
        return list;
    }

    /// <summary>作品番号で見分ける音声作品（DLsite・ASMR Online）の、保存した場所と番号。</summary>
    public IReadOnlyList<(string Path, string Id)> GetDlsiteFiles() =>
        [.. GetAssetPaths().Where(a => a.Source is Sources.Dlsite or Sources.AsmrOne).Select(a => (a.Path, a.ExternalId))];

    /// <summary>
    /// DLsite で調べた作品のサークルを、作者別に足す。同じ名前か、同じサークルのページを登録した作者がいれば足さない。足した数を返す。
    /// </summary>
    public int AddDlsiteCircles(IEnumerable<DlsiteWork> works)
    {
        var creators = GetCreators();
        var names = creators.SelectMany(c => c.Circles.Concat(c.Aliases).Append(c.Name)).Select(CreatorSiteSearch.Key).ToHashSet(StringComparer.Ordinal);
        var makers = creators.SelectMany(c => c.Accounts).Where(a => a.Source == Sources.Dlsite).Select(a => a.AccountId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var work in works)
        {
            if (work is not { MakerId: { } maker, MakerName: { Length: > 0 } name } || CreatorAccounts.Parse(Dlsite.CircleUrl(maker)) is not { } account
                || !makers.Add(account.AccountId) || !names.Add(CreatorSiteSearch.Key(name)))
                continue;
            SaveCreator(null, new(name, null, false, [], [account], work.AgeCategory == 3, [name]));
            added++;
        }
        return added;
    }

    /// <summary>保存済みの作品すべての場所（提供元・作品の ID・場所）。</summary>
    List<(string Source, string ExternalId, string Path)> GetAssetPaths()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT source, external_id, path FROM asset WHERE path IS NOT NULL");
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, string)>();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    /// <summary>
    /// <paramref name="atLeast"/> 作品以上を保存しているのに、まだ登録していない作者（保存した数の多い順）。登録した作者のアカウントが 1 つでも付いている作品
    /// （合作など）は数えない。アカウントがいくつも付いている作品（モデルと投稿者など）は、作者らしい 1 人の分として 1 回だけ数える。
    /// </summary>
    public List<UnregisteredCreator> GetUnregisteredCreators(int atLeast)
    {
        var works = new Dictionary<(string Source, string Id), (SavedWork Work, List<string> Accounts)>();
        using (var c = Open())
        using (var cmd = Cmd(c, """
            SELECT ia.source, ia.external_id, ia.account_id, a.path, a.completed_at
            FROM item_account ia JOIN asset a ON a.source = ia.source AND a.external_id = ia.external_id
            WHERE NOT EXISTS (SELECT 1 FROM item_account other
                JOIN creator_account ca ON ca.source = other.source AND ca.account_id = other.account_id
                WHERE other.source = ia.source AND other.external_id = ia.external_id)
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var key = (r.GetString(0), r.GetString(1));
                if (!works.TryGetValue(key, out var work))
                    works[key] = work = (new SavedWork(r.GetString(1), Str(r, 3), Dto(r, 4) ?? DateTimeOffset.MinValue), []);
                work.Accounts.Add(r.GetString(2));
            }
        var count = works.SelectMany(w => w.Value.Accounts.Select(a => (w.Key.Source, Account: a))).CountBy(a => a).ToDictionary();
        return [.. works
            .GroupBy(w => (w.Key.Source, Account: w.Value.Accounts
                .OrderBy(a => w.Key.Source == Sources.Dlsite && !a.StartsWith("RG", StringComparison.Ordinal)) // サークルが先（声優などより）
                .ThenBy(a => CreatorFolders.AuthorRank(w.Key.Source, a))
                .ThenByDescending(a => count[(w.Key.Source, a)]).ThenBy(a => a, StringComparer.Ordinal).First()), w => w.Value.Work)
            .Select(g => new UnregisteredCreator(g.Key.Source, g.Key.Account, [.. g.OrderByDescending(w => w.SavedAt)]))
            .Where(u => u.SavedCount >= atLeast)
            .OrderByDescending(u => u.SavedCount).ThenByDescending(u => u.LastSavedAt)];
    }

    /// <summary>
    /// DLsite で保存した作品（作品番号と、保存済みとして覚えている場所）。ASMR Online で保存した作品は除く
    /// （ASMR Online の保存は、同じ場所を DLsite の作品としても覚えている）。<see cref="DlsiteMoves"/> が使う。
    /// </summary>
    public List<(string Id, string Path)> GetDlsiteSavedFolders()
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT external_id, path FROM asset
            WHERE source = $d AND path IS NOT NULL
              AND path NOT IN (SELECT path FROM asset WHERE source = $a AND path IS NOT NULL)
              AND path NOT IN (SELECT path FROM download_log WHERE source = $a AND path IS NOT NULL)
            ORDER BY path
            """, ("$d", Sources.Dlsite), ("$a", Sources.AsmrOne));
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string)>();
        while (r.Read())
            list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    /// <summary>
    /// 指定したサイトで since 以降に保存し終えた作品の保存先（同じ場所は 1 つ。場所を覚えていない記録は除く）。
    /// 集めるで保存した音声作品を、確かめるまで新着の整理に出すのに使う（2026-11-29 ユーザー回答「音声に関しては1で」。MediaShelf の ADR 0013）。
    /// </summary>
    public List<string> GetSavedPathsSince(IReadOnlyCollection<string> sources, DateTimeOffset since)
    {
        if (sources.Count == 0)
            return [];
        var names = sources.Select((source, i) => (Name: "$s" + i, Value: (object?)source)).ToArray();
        using var c = Open();
        using var cmd = Cmd(c, $"SELECT path, completed_at FROM asset WHERE path IS NOT NULL AND source IN ({string.Join(", ", names.Select(n => n.Name))})",
            names);
        using var r = cmd.ExecuteReader();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        while (r.Read())
        {
            // 保存した日時は時差付きの ISO 8601（"o"）。文字列では比べずに日時で比べる
            if (DateTimeOffset.TryParse(r.GetString(1), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                && at >= since && paths.Add(r.GetString(0)))
                list.Add(r.GetString(0));
        }
        return list;
    }

    /// <summary>保存したファイルを動かしたあと、保存済み・履歴の場所を書き換える。</summary>
    public void MoveAssetPath(string source, string id, string oldPath, string newPath)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, "UPDATE asset SET path=$n WHERE source=$s AND external_id=$id AND path=$o",
            ("$n", newPath), ("$s", source), ("$id", id), ("$o", oldPath));
        Exec(c, "UPDATE download_log SET path=$n WHERE source=$s AND external_id=$id AND path=$o",
            ("$n", newPath), ("$s", source), ("$id", id), ("$o", oldPath));
        tx.Commit();
    }

    /// <summary>作者の作品。保存済み（新しい順）→ 見つけただけの作品（見つけた新しい順）。</summary>
    public List<CreatorWork> GetCreatorWorks(long creatorId)
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT ia.source, ia.external_id, COALESCE(MAX(i.title), MAX(ia.title)), COALESCE(MAX(i.url), MAX(ia.url)),
                   MAX(a.path), MAX(a.completed_at), MAX(ia.seen_at), MAX(ia.thumb)
            FROM creator_account ca
            JOIN item_account ia ON ia.source = ca.source AND ia.account_id = ca.account_id
            LEFT JOIN item i ON i.source = ia.source AND i.external_id = ia.external_id
            LEFT JOIN asset a ON a.source = ia.source AND a.external_id = ia.external_id
            WHERE ca.creator_id = $c
            GROUP BY ia.source, ia.external_id
            ORDER BY MAX(a.completed_at) IS NULL, MAX(a.completed_at) DESC, MAX(ia.seen_at) DESC
            """, ("$c", creatorId));
        using var r = cmd.ExecuteReader();
        var list = new List<CreatorWork>();
        while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), Str(r, 2), Str(r, 3), Str(r, 4), Dto(r, 5), Str(r, 7)));
        return list;
    }

    /// <summary>登録済みのタグ（重複なし、名前順）。</summary>
    public List<string> GetCreatorTags()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT DISTINCT tag FROM creator_tag ORDER BY tag COLLATE NOCASE");
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    // ───────────── 作品の投稿者 ─────────────

    /// <summary>
    /// 作品の投稿者（作者ページで見つけた・作品ページに載っていたアカウント）を記録する。作者を登録していなくても記録し、
    /// あとから作者を登録したときに過去の作品もつながるようにする。
    /// </summary>
    /// <param name="items">作品の ID・投稿者の識別子・題名・URL・サムネイルの URL（作者の画面の作品欄に出す）。</param>
    public void RecordItemAccounts(string source, IEnumerable<(string Id, string AccountId, string? Title, string? Url, string? Thumb)> items)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Iso(Now)!;
        foreach (var (id, account, title, url, thumb) in items)
            if (id.Length > 0 && account.Length > 0) InsertItemAccount(c, source, id, account, title, url, thumb, now);
        tx.Commit();
        ForgetTallies();
    }

    /// <summary>保存した場所から、その作品の投稿者のアカウントを引く（記録がなければ空）。</summary>
    public List<AccountRef> AccountsOfFiles(IEnumerable<string> paths)
    {
        using var c = Open();
        var list = new List<AccountRef>();
        foreach (var path in paths)
        {
            using var cmd = Cmd(c, "SELECT DISTINCT i.source, i.account_id FROM asset a JOIN item_account i ON i.source = a.source AND i.external_id = a.external_id WHERE a.path = $p COLLATE NOCASE",
                ("$p", path));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (CreatorAccounts.FromId(r.GetString(0), r.GetString(1)) is { } account && !list.Contains(account)) list.Add(account);
        }
        return list;
    }

    static void InsertItemAccount(SqliteConnection c, string source, string id, string account, string? title, string? url, string? thumb, string now) =>
        Exec(c, """
            INSERT INTO item_account(source, external_id, account_id, title, url, thumb, seen_at) VALUES($s, $id, $a, $t, $u, $th, $now)
            ON CONFLICT(source, external_id, account_id) DO UPDATE SET
                title = COALESCE(excluded.title, title), url = COALESCE(excluded.url, url), thumb = COALESCE(excluded.thumb, thumb)
            """, ("$s", source), ("$id", id), ("$a", account), ("$t", Blank(title)), ("$u", url), ("$th", HttpUrl(thumb)), ("$now", now));

    /// <summary>http(s) の URL だけを残す（ページの中身は信用しない）。</summary>
    static string? HttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? url : null;

    /// <summary>空白・カンマ・読点で区切ったタグを、重複なしの一覧にする。</summary>
    public static List<string> SplitTags(string? text) =>
        NormalizeTags((text ?? "").Split([' ', '　', ',', '、', '，', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    static List<string> NormalizeTags(IEnumerable<string> tags) =>
        tags.Select(t => t.Trim().TrimStart('#', '＃')).Where(t => t.Length > 0).Select(t => t.Cut(40))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    static void Add<T>(Dictionary<long, List<T>> map, long key, T value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(value);
    }
}
