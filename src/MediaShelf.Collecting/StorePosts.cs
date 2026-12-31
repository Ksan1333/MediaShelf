using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

// まとめて集めた X・Misskey の投稿（SitePost）。保存が済むまで覚えておき、保存のときに投稿のページを開き直さない。
public sealed partial class Store
{
    const string PostSchema = """
        CREATE TABLE IF NOT EXISTS item_post(
            source TEXT NOT NULL, external_id TEXT NOT NULL, post TEXT NOT NULL, read_at TEXT NOT NULL,
            PRIMARY KEY(source, external_id)) WITHOUT ROWID;
        """;

    /// <summary>覚えておく長さ（集めたのに保存しなかったものを、いつまでも残さない）。</summary>
    static readonly TimeSpan KeepPostsFor = TimeSpan.FromDays(90);

    /// <summary>読んだ投稿を覚える（前に覚えたものと入れ替える）。</summary>
    public void RecordPosts(IEnumerable<SitePost> posts)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, "DELETE FROM item_post WHERE read_at < $old", ("$old", Iso(Now - KeepPostsFor)));
        foreach (var post in posts)
            Exec(c, "INSERT INTO item_post(source, external_id, post, read_at) VALUES($s, $id, $p, $now) ON CONFLICT(source, external_id) DO UPDATE SET post=excluded.post, read_at=excluded.read_at",
                ("$s", post.Source), ("$id", post.Id), ("$p", post.ToJson()), ("$now", Iso(Now)));
        tx.Commit();
    }

    /// <summary>覚えている投稿。なければ null。</summary>
    public SitePost? FindPost(string source, string id)
    {
        using var c = Open();
        return Scalar(c, "SELECT post FROM item_post WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id)) is string json ? SitePost.FromJson(json) : null;
    }

    /// <summary>保存し終えた投稿を忘れる。</summary>
    public void ForgetPost(string source, string id)
    {
        using var c = Open();
        Exec(c, "DELETE FROM item_post WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id));
    }
}
