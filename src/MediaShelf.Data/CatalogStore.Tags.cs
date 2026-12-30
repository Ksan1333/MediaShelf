using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>タグの表（付ける・自動のタグ・名前の変更・統合・別名）。</summary>
public sealed partial class CatalogStore
{
    /// <summary>
    /// 作品のタグを names に置き換える。表記の揺れは同じタグにまとめ（TagNames.Key）、別名はその統合先のタグにする。
    /// 初めてのタグは整えた名前で作る。どの作品にも付いておらず別名もないタグは消す。
    /// </summary>
    public void SetWorkTags(string workId, IReadOnlyList<string> names) =>
        SetWorkTags(new Dictionary<string, IReadOnlyList<string>> { [workId] = names });

    /// <summary>複数の作品のタグを 1 つのトランザクションで置き換える（まとめた編集）。</summary>
    public void SetWorkTags(IReadOnlyDictionary<string, IReadOnlyList<string>> tagsByWork)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var clear = Command(connection, transaction, "DELETE FROM work_tags WHERE work_id = $id;");
        var pClear = clear.Parameters.Add("$id", SqliteType.Text);
        using var alias = Command(connection, transaction, "SELECT tag_id FROM tag_aliases WHERE alias_key = $key;");
        var pAlias = alias.Parameters.Add("$key", SqliteType.Text);
        using var upsert = Command(connection, transaction, """
            INSERT INTO tags (id, name, name_key, created_at) VALUES ($id, $name, $key, $now)
            ON CONFLICT (name_key) DO UPDATE SET name_key = excluded.name_key
            RETURNING id;
            """);
        var (pId, pName, pKey) = (upsert.Parameters.Add("$id", SqliteType.Text), upsert.Parameters.Add("$name", SqliteType.Text), upsert.Parameters.Add("$key", SqliteType.Text));
        var now = Utc(DateTime.UtcNow);
        upsert.Parameters.AddWithValue("$now", now);
        using var link = Command(connection, transaction,
            "INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at) VALUES ($work, $tag, $now);");
        var (pWork, pTag) = (link.Parameters.Add("$work", SqliteType.Text), link.Parameters.Add("$tag", SqliteType.Text));
        link.Parameters.AddWithValue("$now", now);

        var tagIds = new Dictionary<string, string>(StringComparer.Ordinal); // キー → タグ ID
        foreach (var (workId, names) in tagsByWork)
        {
            pClear.Value = workId;
            clear.ExecuteNonQuery();
            foreach (var name in names.Select(TagNames.Clean).Where(n => n.Length > 0).DistinctBy(TagNames.Key))
            {
                var key = TagNames.Key(name);
                if (!tagIds.TryGetValue(key, out var tagId))
                {
                    pAlias.Value = key;
                    if (alias.ExecuteScalar() is string aliased)
                    {
                        tagId = aliased;
                    }
                    else
                    {
                        (pId.Value, pName.Value, pKey.Value) = (NewId(), name, key);
                        tagId = (string)upsert.ExecuteScalar()!;
                    }
                    tagIds[key] = tagId;
                }
                (pWork.Value, pTag.Value) = (workId, tagId);
                link.ExecuteNonQuery();
            }
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
    }

    /// <summary>
    /// 自動のタグを付ける（v0.40.0）。作品ごとに、まだ自動で付けたことのない名前だけを付けて覚える
    /// （一度付けた名前は、手で外した・名前を変えた・消したあとも付け直さない）。別名はその統合先のタグにする。付けた数を返す。
    /// </summary>
    public int ApplyAutoTags(IReadOnlyDictionary<string, IReadOnlyList<string>> tagsByWork)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        // v0.53.3: 付けたことのある名前は、その作品の分だけ読む（以前は毎回すべての作品の分を読み、AI のタグが増えるほど遅くなっていた）
        var applied = new HashSet<(string, string)>();
        if (tagsByWork.Count > 5000)
        {
            // v1.14.1: 作品が多いときは 1 回で読む（作品ごとに 24 万回問い合わせるより速い）。
            // 2026-11-12: 表全体（見つからない作品の分を含めて 160 万件）ではなく、渡した作品の分だけを ID の一覧で引く
            using var all = Command(connection, transaction, "SELECT a.work_id, a.tag_key FROM json_each($ids) j JOIN auto_tags a ON a.work_id = j.value;");
            all.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(tagsByWork.Keys));
            using var rows = all.ExecuteReader();
            while (rows.Read())
                applied.Add((rows.GetString(0), rows.GetString(1)));
        }
        else
        using (var read = Command(connection, transaction, "SELECT tag_key FROM auto_tags WHERE work_id = $work;"))
        {
            var pReadWork = read.Parameters.Add("$work", SqliteType.Text);
            foreach (var workId in tagsByWork.Keys)
            {
                pReadWork.Value = workId;
                using var rows = read.ExecuteReader();
                while (rows.Read())
                    applied.Add((workId, rows.GetString(0)));
            }
        }
        using var alias = Command(connection, transaction, "SELECT tag_id FROM tag_aliases WHERE alias_key = $key;");
        var pAlias = alias.Parameters.Add("$key", SqliteType.Text);
        using var upsert = Command(connection, transaction, """
            INSERT INTO tags (id, name, name_key, created_at) VALUES ($id, $name, $key, $now)
            ON CONFLICT (name_key) DO UPDATE SET name_key = excluded.name_key
            RETURNING id;
            """);
        var (pId, pName, pKey) = (upsert.Parameters.Add("$id", SqliteType.Text), upsert.Parameters.Add("$name", SqliteType.Text), upsert.Parameters.Add("$key", SqliteType.Text));
        var now = Utc(DateTime.UtcNow);
        upsert.Parameters.AddWithValue("$now", now);
        using var link = Command(connection, transaction, """
            INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at)
            SELECT $work, $tag, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        var (pWork, pTag) = (link.Parameters.Add("$work", SqliteType.Text), link.Parameters.Add("$tag", SqliteType.Text));
        link.Parameters.AddWithValue("$now", now);
        using var remember = Command(connection, transaction, """
            INSERT OR IGNORE INTO auto_tags (work_id, tag_key, created_at)
            SELECT $work, $key, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        var (pRememberWork, pRememberKey) = (remember.Parameters.Add("$work", SqliteType.Text), remember.Parameters.Add("$key", SqliteType.Text));
        remember.Parameters.AddWithValue("$now", now);

        var tagIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var added = 0;
        var changed = false;
        foreach (var (workId, names) in tagsByWork)
        {
            foreach (var name in names.Select(TagNames.Clean).Where(n => n.Length > 0).DistinctBy(TagNames.Key))
            {
                var key = TagNames.Key(name);
                if (!applied.Add((workId, key)))
                    continue;
                if (!tagIds.TryGetValue(key, out var tagId))
                {
                    pAlias.Value = key;
                    if (alias.ExecuteScalar() is string aliased)
                        tagId = aliased;
                    else
                    {
                        (pId.Value, pName.Value, pKey.Value) = (NewId(), name, key);
                        tagId = (string)upsert.ExecuteScalar()!;
                    }
                    tagIds[key] = tagId;
                }
                (pWork.Value, pTag.Value) = (workId, tagId);
                added += link.ExecuteNonQuery();
                (pRememberWork.Value, pRememberKey.Value) = (workId, key);
                remember.ExecuteNonQuery();
                changed = true;
            }
        }
        if (!changed)
            return 0; // 付けるものがなかった（起動のたびに書き込まない。v1.14.1）
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
        return added;
    }

    /// <summary>作品に自動で付けたタグのうち、今も付いているもの（付けた順）。</summary>
    public IReadOnlyList<string> GetAutoTags(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT t.name FROM auto_tags a
            LEFT JOIN tag_aliases ta ON ta.alias_key = a.tag_key
            JOIN tags t ON t.id = ta.tag_id OR t.name_key = a.tag_key
            JOIN work_tags wt ON wt.work_id = a.work_id AND wt.tag_id = t.id
            WHERE a.work_id = $work ORDER BY a.rowid;
            """);
        command.Parameters.AddWithValue("$work", workId);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    private static void DeleteUnusedTags(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var orphans = Command(connection, transaction, """
            DELETE FROM tags WHERE NOT EXISTS (SELECT 1 FROM work_tags WHERE tag_id = tags.id)
                AND NOT EXISTS (SELECT 1 FROM tag_aliases WHERE tag_id = tags.id);
            """);
        orphans.ExecuteNonQuery();
    }

    /// <summary>タグの付け方ごとの数（自動・AI。<see cref="TagOriginCounts"/>）。実データ（自動 160 万・AI 73 万）で 2 秒ほど。</summary>
    /// <summary>
    /// 走査のときにフォルダー名・ファイル名から自動で付けたタグを、作品からすべて外す（2026-11-24 ユーザー希望「フォルダーによる自動タグ付けは削除し、既存のも削除してほしい」）。
    /// 外すのは auto_tags に覚えている組（名前のキーか、統合した別名のキー）だけで、AI が足したタグ（ai_tags の added = 1）は残す。
    /// 自動で付けたものだけだったタグ（どの作品にも付かず、別名もない）はタグごと消す。外した組の数を返す。
    /// </summary>
    public int RemoveAutoTags()
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        void Run(string sql)
        {
            using var command = Command(connection, transaction, sql);
            command.CommandTimeout = 0;
            command.ExecuteNonQuery();
        }
        Run("""
            CREATE TEMP TABLE auto_pairs AS
                SELECT a.work_id, t.id AS tag_id, t.name_key AS tag_key FROM auto_tags a JOIN tags t ON t.name_key = a.tag_key
                UNION
                SELECT a.work_id, ta.tag_id, t.name_key FROM auto_tags a JOIN tag_aliases ta ON ta.alias_key = a.tag_key JOIN tags t ON t.id = ta.tag_id;
            """);
        Run("DELETE FROM auto_pairs WHERE EXISTS (SELECT 1 FROM ai_tags ai WHERE ai.work_id = auto_pairs.work_id AND ai.tag_key = auto_pairs.tag_key AND ai.added = 1);");
        int removed;
        using (var delete = Command(connection, transaction, "DELETE FROM work_tags WHERE (work_id, tag_id) IN (SELECT work_id, tag_id FROM auto_pairs);"))
        {
            delete.CommandTimeout = 0;
            removed = delete.ExecuteNonQuery();
        }
        Run("""
            DELETE FROM tags WHERE id IN (SELECT DISTINCT tag_id FROM auto_pairs)
                AND NOT EXISTS (SELECT 1 FROM work_tags wt WHERE wt.tag_id = tags.id)
                AND NOT EXISTS (SELECT 1 FROM tag_aliases ta WHERE ta.tag_id = tags.id);
            """);
        Run("DELETE FROM auto_tags;");
        Run("DROP TABLE auto_pairs;");
        transaction.Commit();
        return removed;
    }

    public TagOriginCounts GetTagOriginCounts()
    {
        using var connection = database.Open();
        Dictionary<string, int> Read(string sql)
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            using var command = Command(connection, null, sql);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                map[reader.GetString(0)] = reader.GetInt32(1);
            return map;
        }
        return new TagOriginCounts(
            Read("SELECT tag_key, COUNT(*) FROM auto_tags GROUP BY tag_key;"),
            Read("SELECT tag_key, COUNT(*) FROM ai_tags WHERE added = 1 GROUP BY tag_key;"));
    }

    /// <summary>タグの管理画面の一覧（作品数の多い順、同数なら名前順）。別名だけが残っているタグは 0 件で出す。</summary>
    /// <param name="withCounts">
    /// false なら件数を数えない（0 のまま。名前の順）。起動のキャッシュから出すときは、件数を手元の作品から数える
    /// （230 万件のタグを DB で数えると 3 秒かかる。2026-11-12）。
    /// </param>
    public IReadOnlyList<TagInfo> GetTagInfos(bool withCounts = true)
    {
        using var connection = database.Open();
        var aliases = new Dictionary<string, List<string>>();
        using (var command = Command(connection, null, "SELECT tag_id, alias FROM tag_aliases ORDER BY alias;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!aliases.TryGetValue(reader.GetString(0), out var list))
                    aliases[reader.GetString(0)] = list = [];
                list.Add(reader.GetString(1));
            }
        }
        using var tags = Command(connection, null, withCounts
            ? """
              SELECT t.id, t.name, COUNT(wt.work_id) AS n FROM tags t LEFT JOIN work_tags wt ON wt.tag_id = t.id
              GROUP BY t.id ORDER BY n DESC, t.name;
              """
            : "SELECT t.id, t.name, 0 FROM tags t ORDER BY t.name;");
        using var rows = tags.ExecuteReader();
        var result = new List<TagInfo>();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            result.Add(new TagInfo(id, rows.GetString(1), rows.GetInt32(2), aliases.TryGetValue(id, out var list) ? list : []));
        }
        return result;
    }

    /// <summary>タグの名前を変える（表記の揺れの直しを含む）。新しい名前が自分の別名なら、その別名は外す。</summary>
    public void RenameTag(string tagId, string newName)
    {
        var name = TagNames.Clean(newName);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        RenameTagInRules(connection, transaction, TagNameOf(connection, transaction, tagId), name);
        using (var unalias = Command(connection, transaction, "DELETE FROM tag_aliases WHERE alias_key = $key AND tag_id = $id;"))
        {
            unalias.Parameters.AddWithValue("$key", TagNames.Key(name));
            unalias.Parameters.AddWithValue("$id", tagId);
            unalias.ExecuteNonQuery();
        }
        // v0.68.0: AI の信頼率の記録も新しいキーへ
        using (var ai = Command(connection, transaction, """
            UPDATE OR REPLACE ai_tags SET tag_key = $key WHERE tag_key = (SELECT name_key FROM tags WHERE id = $id);
            """))
        {
            ai.Parameters.AddWithValue("$key", TagNames.Key(name));
            ai.Parameters.AddWithValue("$id", tagId);
            ai.ExecuteNonQuery();
        }
        using (var update = Command(connection, transaction, "UPDATE tags SET name = $name, name_key = $key WHERE id = $id;"))
        {
            update.Parameters.AddWithValue("$name", name);
            update.Parameters.AddWithValue("$key", TagNames.Key(name));
            update.Parameters.AddWithValue("$id", tagId);
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// タグ source を target に統合する。source の作品は target を持つようになり、
    /// source の名前と別名は target の別名になる（あとで source の名前で付けても target になる）。
    /// </summary>
    public void MergeTag(string sourceId, string targetId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var now = Utc(DateTime.UtcNow);
        RenameTagInRules(connection, transaction, TagNameOf(connection, transaction, sourceId), TagNameOf(connection, transaction, targetId));
        foreach (var sql in new[]
        {
            "INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at) SELECT work_id, $target, added_at FROM work_tags WHERE tag_id = $source;",
            "UPDATE tag_aliases SET tag_id = $target WHERE tag_id = $source;",
            "INSERT OR REPLACE INTO tag_aliases (alias_key, alias, tag_id, created_at) SELECT name_key, name, $target, $now FROM tags WHERE id = $source;",
            // v0.68.0: AI の信頼率の記録も target のキーへ（target にもあればそちらを残す）
            "UPDATE OR IGNORE ai_tags SET tag_key = (SELECT name_key FROM tags WHERE id = $target) WHERE tag_key = (SELECT name_key FROM tags WHERE id = $source);",
            "DELETE FROM ai_tags WHERE tag_key = (SELECT name_key FROM tags WHERE id = $source);",
            "DELETE FROM tags WHERE id = $source;",
        })
        {
            using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$source", sourceId);
            command.Parameters.AddWithValue("$target", targetId);
            command.Parameters.AddWithValue("$now", now);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>タグを消す（全作品から外し、別名も消す）。</summary>
    public void DeleteTag(string tagId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM tags WHERE id = $id;");
        command.Parameters.AddWithValue("$id", tagId);
        command.ExecuteNonQuery();
    }

    /// <summary>タグの別名をすべて外す。どの作品にも付いていなければタグも消える。</summary>
    public void RemoveTagAliases(string tagId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = Command(connection, transaction, "DELETE FROM tag_aliases WHERE tag_id = $id;"))
        {
            command.Parameters.AddWithValue("$id", tagId);
            command.ExecuteNonQuery();
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
    }

    /// <summary>使われているタグと作品数（多い順、同数なら名前順）。</summary>
    public IReadOnlyList<(string Name, int Count)> GetTags()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT t.name, COUNT(*) FROM tags t JOIN work_tags wt ON wt.tag_id = t.id
            GROUP BY t.id ORDER BY COUNT(*) DESC, t.name;
            """);
        using var reader = command.ExecuteReader();
        var tags = new List<(string, int)>();
        while (reader.Read())
            tags.Add((reader.GetString(0), reader.GetInt32(1)));
        return tags;
    }
}
