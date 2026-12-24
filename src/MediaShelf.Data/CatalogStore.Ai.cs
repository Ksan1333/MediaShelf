using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>AI が付けたタグと年齢区分（作品・ライブラリの外のファイル）。</summary>
public sealed partial class CatalogStore
{
    /// <summary>
    /// AI のタグを付ける（v0.68.0。「AI:」は付けない。ai_tags に信頼率と、足したかを残す）。作品ごとに、まだ AI が付けたことのない
    /// 名前だけを付ける（手で外したタグは付け直さない）。同じ名前のタグが前から付いていれば足さず、信頼率だけを残す。別名は統合先のタグにする。
    /// ratings は AI が決めた年齢区分（2026-11-21。works.ai_age_rating に書く。手で決めた区分はそのまま）。作品に足したタグの数を返す。
    /// </summary>
    public int ApplyAiTags(IReadOnlyDictionary<string, IReadOnlyList<(string Name, double Score)>> tagsByWork,
        IReadOnlyDictionary<string, AgeRating>? ratings = null)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var applied = new HashSet<(string, string)>();
        using (var read = Command(connection, transaction, "SELECT tag_key FROM ai_tags WHERE work_id = $work;"))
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
        using var alias = Command(connection, transaction, "SELECT t.id, t.name_key FROM tag_aliases a JOIN tags t ON t.id = a.tag_id WHERE a.alias_key = $key;");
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
            INSERT OR IGNORE INTO ai_tags (work_id, tag_key, score, added, created_at)
            SELECT $work, $key, $score, $added, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        var (pRememberWork, pRememberKey, pScore, pAdded) = (remember.Parameters.Add("$work", SqliteType.Text), remember.Parameters.Add("$key", SqliteType.Text),
            remember.Parameters.Add("$score", SqliteType.Real), remember.Parameters.Add("$added", SqliteType.Integer));
        remember.Parameters.AddWithValue("$now", now);

        var tagIds = new Dictionary<string, (string Id, string Key)>(StringComparer.Ordinal);
        var added = 0;
        foreach (var (workId, tags) in tagsByWork)
        {
            foreach (var (name, score) in tags.Select(t => (Name: TagNames.Clean(t.Name), t.Score)).Where(t => t.Name.Length > 0).DistinctBy(t => TagNames.Key(t.Name)))
            {
                var key = TagNames.Key(name);
                if (!tagIds.TryGetValue(key, out var tag))
                {
                    pAlias.Value = key;
                    using (var aliased = alias.ExecuteReader())
                        tag = aliased.Read() ? (aliased.GetString(0), aliased.GetString(1)) : default;
                    if (tag.Id is null)
                    {
                        (pId.Value, pName.Value, pKey.Value) = (NewId(), name, key);
                        tag = ((string)upsert.ExecuteScalar()!, key);
                    }
                    tagIds[key] = tag;
                }
                if (!applied.Add((workId, tag.Key)))
                    continue;
                (pWork.Value, pTag.Value) = (workId, tag.Id);
                var linked = link.ExecuteNonQuery();
                added += linked;
                (pRememberWork.Value, pRememberKey.Value, pScore.Value, pAdded.Value) = (workId, tag.Key, score, linked);
                remember.ExecuteNonQuery();
            }
        }
        if (ratings is { Count: > 0 })
        {
            using var rate = Command(connection, transaction, "UPDATE works SET ai_age_rating = $rating WHERE id = $work;");
            var (pRateWork, pRating) = (rate.Parameters.Add("$work", SqliteType.Text), rate.Parameters.Add("$rating", SqliteType.Text));
            foreach (var (workId, rating) in ratings)
            {
                (pRateWork.Value, pRating.Value) = (workId, EnumText.ToText(rating));
                rate.ExecuteNonQuery();
            }
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
        return added;
    }

    /// <summary>
    /// AI で読んで年齢区分を決めた作品（2026-11-21）。AI で読み直さない作品。これより前の版で AI のタグだけを付けた作品は入らない
    /// （もう一度読んで区分を決める。タグは付けた覚えがあるので増えない）。
    /// </summary>
    public IReadOnlySet<string> GetAiRatedWorkIds()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT id FROM works WHERE ai_age_rating IS NOT NULL;");
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>AI のタグを付けた覚えのある作品（v0.54.0。v0.68.0 から ai_tags）。手で外したタグの覚えも含む。</summary>
    public IReadOnlySet<string> GetAiTaggedWorkIds()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT DISTINCT work_id FROM ai_tags;");
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>作品の AI のタグの信頼率（タグのキー → 0〜1。前の版で付けた分は null）。AI が付けて今も付いているタグだけ。</summary>
    public IReadOnlyDictionary<string, double?> GetAiTagScores(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT a.tag_key, a.score FROM ai_tags a
            WHERE a.work_id = $work AND EXISTS (SELECT 1 FROM work_tags wt JOIN tags t ON t.id = wt.tag_id WHERE wt.work_id = a.work_id AND t.name_key = a.tag_key);
            """);
        command.Parameters.AddWithValue("$work", workId);
        using var reader = command.ExecuteReader();
        var scores = new Dictionary<string, double?>(StringComparer.Ordinal);
        while (reader.Read())
            scores[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetDouble(1);
        return scores;
    }

    /// <summary>
    /// AI が足したタグを作品からまとめて外す（v0.51.0。v0.68.0 から ai_tags で見分ける）。workIds が null ならすべての作品。
    /// 前から自分で付けていた同じ名前のタグは外さない。付けた覚えも消すので、あとでもう一度付けるよう指示すれば付け直す。外したタグの数を返す。
    /// AI が決めた年齢区分も消す（2026-11-21。手で決めた区分はそのまま。区分はフォルダーの既定に戻る）。
    /// </summary>
    public int RemoveAiTags(IReadOnlyCollection<string>? workIds = null)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var unlink = Command(connection, transaction, """
            DELETE FROM work_tags WHERE ($all OR work_id = $work)
                AND EXISTS (SELECT 1 FROM ai_tags a JOIN tags t ON t.name_key = a.tag_key
                            WHERE a.work_id = work_tags.work_id AND t.id = work_tags.tag_id AND a.added = 1);
            """);
        using var forget = Command(connection, transaction, "DELETE FROM ai_tags WHERE ($all OR work_id = $work);");
        using var unrate = Command(connection, transaction,
            "UPDATE works SET ai_age_rating = NULL WHERE ($all OR id = $work) AND ai_age_rating IS NOT NULL;");
        var removed = 0;
        foreach (var command in new[] { unlink, forget, unrate })
        {
            command.Parameters.AddWithValue("$all", workIds is null);
            command.Parameters.Add("$work", SqliteType.Text).Value = "";
        }
        foreach (var workId in workIds ?? [""])
        {
            unlink.Parameters["$work"].Value = workId;
            forget.Parameters["$work"].Value = workId;
            unrate.Parameters["$work"].Value = workId;
            removed += unlink.ExecuteNonQuery();
            forget.ExecuteNonQuery();
            unrate.ExecuteNonQuery();
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
        return removed;
    }

    // ---- ライブラリの外のファイルの AI の結果（2026-11-22 ユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」。Schema v37）----

    private const string FileAiSelect = "SELECT volume_guid, path, size_bytes, mtime_ticks, age_rating, tags_json FROM file_ai_results";

    /// <summary>結果を残す（同じファイルの前の結果は置き換える）。</summary>
    public void SaveFileAiResults(IReadOnlyCollection<FileAiResult> results)
    {
        if (results.Count == 0)
            return;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var upsert = Command(connection, transaction, """
            INSERT INTO file_ai_results (volume_guid, path_key, path, parent_key, size_bytes, mtime_ticks, age_rating, tags_json, analyzed_at)
            VALUES ($volume, $key, $path, $parent, $size, $mtime, $rating, $tags, $now)
            ON CONFLICT (volume_guid, path_key) DO UPDATE SET path = excluded.path, parent_key = excluded.parent_key, size_bytes = excluded.size_bytes,
                mtime_ticks = excluded.mtime_ticks, age_rating = excluded.age_rating, tags_json = excluded.tags_json, analyzed_at = excluded.analyzed_at;
            """);
        var (pVolume, pKey, pPath, pParent) = (upsert.Parameters.Add("$volume", SqliteType.Text), upsert.Parameters.Add("$key", SqliteType.Text),
            upsert.Parameters.Add("$path", SqliteType.Text), upsert.Parameters.Add("$parent", SqliteType.Text));
        var (pSize, pMtime, pRating, pTags) = (upsert.Parameters.Add("$size", SqliteType.Integer), upsert.Parameters.Add("$mtime", SqliteType.Integer),
            upsert.Parameters.Add("$rating", SqliteType.Text), upsert.Parameters.Add("$tags", SqliteType.Text));
        upsert.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        foreach (var result in results)
        {
            (pVolume.Value, pKey.Value, pPath.Value, pParent.Value) = (result.VolumeId, PathKey(result.Path), result.Path, PathKey(Path.GetDirectoryName(result.Path) ?? ""));
            (pSize.Value, pMtime.Value, pRating.Value) = (result.SizeBytes, result.ModifiedUtc.ToUniversalTime().Ticks, EnumText.ToText(result.Rating));
            pTags.Value = System.Text.Json.JsonSerializer.Serialize(result.Tags.Select(t => new object[] { t.Name, t.Score }));
            upsert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>フォルダーの直下のファイルの結果（folder はマウント先からの相対パス。"" はいちばん上。ボリュームの分からない場所はフルパス）。</summary>
    public IReadOnlyList<FileAiResult> GetFileAiResultsIn(string volumeId, string folder)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, FileAiSelect + " WHERE volume_guid = $volume AND parent_key = $parent;");
        command.Parameters.AddWithValue("$volume", volumeId);
        command.Parameters.AddWithValue("$parent", PathKey(folder));
        return ReadFileAiResults(command);
    }

    /// <summary>決まったファイルの結果（結果のないファイルは返さない）。</summary>
    public IReadOnlyList<FileAiResult> GetFileAiResults(IReadOnlyCollection<(string VolumeId, string Path)> files)
    {
        if (files.Count == 0)
            return [];
        using var connection = database.Open();
        using var command = Command(connection, null, FileAiSelect + " WHERE volume_guid = $volume AND path_key = $key;");
        var (pVolume, pKey) = (command.Parameters.Add("$volume", SqliteType.Text), command.Parameters.Add("$key", SqliteType.Text));
        var results = new List<FileAiResult>();
        foreach (var (volume, path) in files)
        {
            (pVolume.Value, pKey.Value) = (volume, PathKey(path));
            results.AddRange(ReadFileAiResults(command));
        }
        return results;
    }

    /// <summary>結果が 1 つでもあるか（走査のあと、作品へ移す結果を探すかに使う）。</summary>
    public bool HasFileAiResults()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT EXISTS (SELECT 1 FROM file_ai_results);");
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>結果のあるファイルの場所（すべて。フォルダーの右クリックに「AI のタグと年齢区分を外す」を出すかに使う）。</summary>
    public IReadOnlyList<(string VolumeId, string Path)> GetFileAiPaths()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT volume_guid, path FROM file_ai_results;");
        using var reader = command.ExecuteReader();
        var paths = new List<(string, string)>();
        while (reader.Read())
            paths.Add((reader.GetString(0), reader.GetString(1)));
        return paths;
    }

    /// <summary>決まったファイルの結果を消す（消した数）。</summary>
    public int RemoveFileAiResults(IReadOnlyCollection<(string VolumeId, string Path)> files)
    {
        if (files.Count == 0)
            return 0;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "DELETE FROM file_ai_results WHERE volume_guid = $volume AND path_key = $key;");
        var (pVolume, pKey) = (command.Parameters.Add("$volume", SqliteType.Text), command.Parameters.Add("$key", SqliteType.Text));
        var removed = 0;
        foreach (var (volume, path) in files)
        {
            (pVolume.Value, pKey.Value) = (volume, PathKey(path));
            removed += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return removed;
    }

    /// <summary>フォルダーの中（下のフォルダーも）の結果を消す（folder が "" ならそのボリュームのすべて。消した数）。</summary>
    public int RemoveFileAiResultsUnder(string volumeId, string folder)
    {
        var key = PathKey(folder);
        using var connection = database.Open();
        using var command = Command(connection, null, key.Length == 0
            ? "DELETE FROM file_ai_results WHERE volume_guid = $volume;"
            : "DELETE FROM file_ai_results WHERE volume_guid = $volume AND path_key >= $from AND path_key < $to;");
        command.Parameters.AddWithValue("$volume", volumeId);
        if (key.Length > 0)
        {
            command.Parameters.AddWithValue("$from", key + "\\");
            command.Parameters.AddWithValue("$to", key + "]"); // 「\」の次の文字（キーは大文字なので、中のパスはすべてこの間）
        }
        return command.ExecuteNonQuery();
    }

    /// <summary>ライブラリの外のファイルの記録（AI の結果・コレクションに入れたファイル）が 1 つでもあるか。</summary>
    public bool HasOutsideFiles()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT EXISTS (SELECT 1 FROM file_ai_results) OR EXISTS (SELECT 1 FROM collection_items WHERE path_key IS NOT NULL);");
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>名前を変えた・移したファイル（フォルダーなら中のものも）の、AI の結果とコレクションの行を、新しい場所へ付け替える。</summary>
    public void RelocateOutsideFiles(IReadOnlyCollection<((string VolumeId, string Path) From, (string VolumeId, string Path) To)> moves)
    {
        const string Inside = "volume_guid = $fromVolume AND (path_key = $fromKey OR (path_key >= $fromKey || '\\' AND path_key < $fromKey || ']'))";
        const string NewPlace = "volume_guid = $toVolume, path_key = $toKey || substr(path_key, length($fromKey) + 1), path = $to || substr(path, length($fromKey) + 1)";
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var (from, to) in moves)
        {
            using var command = Command(connection, transaction, $"""
                UPDATE OR REPLACE file_ai_results SET {NewPlace},
                    parent_key = CASE WHEN path_key = $fromKey THEN $toParent ELSE $toKey || substr(parent_key, length($fromKey) + 1) END WHERE {Inside};
                UPDATE OR REPLACE collection_items SET {NewPlace} WHERE {Inside};
                """);
            command.Parameters.AddWithValue("$fromVolume", from.VolumeId);
            command.Parameters.AddWithValue("$fromKey", PathKey(from.Path));
            command.Parameters.AddWithValue("$toVolume", to.VolumeId);
            command.Parameters.AddWithValue("$toKey", PathKey(to.Path));
            command.Parameters.AddWithValue("$to", to.Path);
            command.Parameters.AddWithValue("$toParent", PathKey(Path.GetDirectoryName(to.Path) ?? ""));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>すべての結果を消す（消した数）。</summary>
    public int RemoveAllFileAiResults()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM file_ai_results;");
        return command.ExecuteNonQuery();
    }

    private static List<FileAiResult> ReadFileAiResults(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var results = new List<FileAiResult>();
        while (reader.Read())
        {
            using var tags = System.Text.Json.JsonDocument.Parse(reader.GetString(5));
            results.Add(new FileAiResult(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), new DateTime(reader.GetInt64(3), DateTimeKind.Utc),
                EnumText.Parse<AgeRating>(reader.GetString(4)),
                [.. tags.RootElement.EnumerateArray().Select(t => (t[0].GetString() ?? "", t[1].GetDouble()))]));
        }
        return results;
    }
}
