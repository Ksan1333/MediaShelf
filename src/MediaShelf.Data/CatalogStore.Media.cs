using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>メディアの定義と対象フォルダー。</summary>
public sealed partial class CatalogStore
{
    // ---- メディアの定義（v0.54.0。docs/design/media-definitions.md） ----

    /// <summary>メディアの定義を並び順で（対象フォルダーつき）。</summary>
    public IReadOnlyList<MediaDefinition> GetMediaDefinitions()
    {
        using var connection = database.Open();
        var folders = new Dictionary<string, List<MediaFolder>>(StringComparer.Ordinal);
        var excluded = new Dictionary<string, List<MediaFolder>>(StringComparer.Ordinal);
        using (var command = Command(connection, null, "SELECT media_id, root_id, relative_path, excluded FROM media_folders ORDER BY root_id, relative_path;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var map = reader.GetInt32(3) != 0 ? excluded : folders;
                if (!map.TryGetValue(reader.GetString(0), out var list))
                    map[reader.GetString(0)] = list = [];
                list.Add(new MediaFolder(reader.GetString(1), reader.GetString(2)));
            }
        }
        using var select = Command(connection, null, """
            SELECT id, name, icon, open_as, builtin_key, sort_order, hidden, extensions_json, grouping_json, read_ai_prompt, merge_volumes FROM media_definitions ORDER BY sort_order, name;
            """);
        using var rows = select.ExecuteReader();
        var media = new List<MediaDefinition>();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            var extensions = System.Text.Json.JsonSerializer.Deserialize<List<string>>(rows.GetString(7)) ?? [];
            media.Add(new MediaDefinition(id, rows.GetString(1), rows.GetString(2), EnumText.Parse<MediaKind>(rows.GetString(3)),
                rows.IsDBNull(4) ? null : rows.GetString(4), rows.GetInt32(5), rows.GetInt32(6) != 0, extensions,
                folders.TryGetValue(id, out var list) ? list : [])
            {
                Grouping = rows.IsDBNull(8) ? null : FolderGrouping.Parse(rows.GetString(8)),
                ReadAiPrompt = rows.GetInt32(9) != 0,
                MergeVolumes = rows.GetInt32(10) != 0,
                ExcludedFolders = excluded.TryGetValue(id, out var skip) ? skip : [],
            });
        }
        return media;
    }

    /// <summary>名前・アイコン・左の一覧に出すかを変える（名前は空・ほかのメディアと同じは不可。呼ぶ側で確かめる）。</summary>
    public void UpdateMediaDefinition(string id, string name, string icon, bool hidden)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE media_definitions SET name = $name, icon = $icon, hidden = $hidden WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$icon", icon);
        command.Parameters.AddWithValue("$hidden", hidden ? 1 : 0);
        command.ExecuteNonQuery();
    }

    /// <summary>メディアの「巻を 1 つの zip にまとめる」を変える（2026-12-01。ADR 0015）。</summary>
    public void SetMediaMergeVolumes(string id, bool on)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE media_definitions SET merge_volumes = $on WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$on", on ? 1 : 0);
        command.ExecuteNonQuery();
    }

    /// <summary>拡張子だけを変える（2026-11-28: RAR・7z を ZIP と同じメディアに足す一度だけの移行。対象フォルダーには触れない）。</summary>
    public void SetMediaExtensions(string id, IReadOnlyList<string> extensions)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE media_definitions SET extensions_json = $ext WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$ext", System.Text.Json.JsonSerializer.Serialize(extensions));
        command.ExecuteNonQuery();
    }

    /// <summary>自分のメディアを足す（v0.55.0。D7。並びはいちばん下）。名前・アイコンは呼ぶ側で確かめる。</summary>
    public MediaDefinition AddMediaDefinition(string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false, IReadOnlyList<MediaFolder>? excludedFolders = null)
    {
        var id = NewId();
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = Command(connection, transaction, """
            INSERT INTO media_definitions (id, name, icon, open_as, builtin_key, sort_order, extensions_json, grouping_json, hidden, read_ai_prompt)
            VALUES ($id, $name, $icon, $openAs, NULL, (SELECT COALESCE(MAX(sort_order), -1) + 1 FROM media_definitions), $ext, $grouping, 0, $prompt);
            """))
        {
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$icon", icon);
            command.Parameters.AddWithValue("$openAs", EnumText.ToText(openAs));
            command.Parameters.AddWithValue("$ext", System.Text.Json.JsonSerializer.Serialize(extensions));
            command.Parameters.AddWithValue("$grouping", (object?)grouping?.ToText() ?? DBNull.Value);
            command.Parameters.AddWithValue("$prompt", readAiPrompt ? 1 : 0);
            command.ExecuteNonQuery();
        }
        ReplaceMediaFolders(connection, transaction, id, folders, excludedFolders ?? []);
        transaction.Commit();
        return GetMediaDefinitions().First(m => m.Id == id);
    }

    /// <summary>
    /// メディアの中身を変える（v0.55.0。名前・アイコン・開き方・拡張子・まとめ方・対象フォルダー）。基本メディアの開き方は変えない（固定）。
    /// まとめ方は「このメディアで選んだもの」を覚えるだけで、フォルダーへの書き込みは呼ぶ側（D16。重なりの確認のあと）。
    /// excludedFolders（除外するフォルダー。2026-11-14）が null なら今のまま。
    /// </summary>
    public void SaveMediaDefinition(string id, string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false, IReadOnlyList<MediaFolder>? excludedFolders = null)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = Command(connection, transaction, """
            UPDATE media_definitions SET name = $name, icon = $icon,
                open_as = CASE WHEN builtin_key IS NULL THEN $openAs ELSE open_as END,
                extensions_json = $ext, grouping_json = $grouping, read_ai_prompt = $prompt
            WHERE id = $id;
            """))
        {
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$icon", icon);
            command.Parameters.AddWithValue("$openAs", EnumText.ToText(openAs));
            command.Parameters.AddWithValue("$ext", System.Text.Json.JsonSerializer.Serialize(extensions));
            command.Parameters.AddWithValue("$grouping", (object?)grouping?.ToText() ?? DBNull.Value);
            command.Parameters.AddWithValue("$prompt", readAiPrompt ? 1 : 0);
            command.ExecuteNonQuery();
        }
        ReplaceMediaFolders(connection, transaction, id, folders, excludedFolders);
        transaction.Commit();
    }

    /// <summary>対象フォルダーを入れ替える。excluded（除外するフォルダー）が null なら除外の行は今のまま（対象フォルダーの外になった分だけ消す）。</summary>
    private static void ReplaceMediaFolders(SqliteConnection connection, SqliteTransaction transaction, string id, IReadOnlyList<MediaFolder> folders,
        IReadOnlyList<MediaFolder>? excluded)
    {
        var keep = excluded is null
            ? ReadExcludedFolders(connection, transaction, id).Where(e => folders.Any(e.IsInside)).ToList()
            : excluded.Where(e => folders.Any(e.IsInside)).ToList();
        using (var clear = Command(connection, transaction, "DELETE FROM media_folders WHERE media_id = $id;"))
        {
            clear.Parameters.AddWithValue("$id", id);
            clear.ExecuteNonQuery();
        }
        using var insert = Command(connection, transaction,
            "INSERT OR IGNORE INTO media_folders (media_id, root_id, relative_path, excluded) VALUES ($id, $root, $path, $excluded);");
        insert.Parameters.AddWithValue("$id", id);
        var (pRoot, pPath, pExcluded) = (insert.Parameters.Add("$root", SqliteType.Text), insert.Parameters.Add("$path", SqliteType.Text),
            insert.Parameters.Add("$excluded", SqliteType.Integer));
        foreach (var (folder, isExcluded) in folders.Select(f => (f, 0)).Concat(keep.Select(f => (f, 1))))
        {
            (pRoot.Value, pPath.Value, pExcluded.Value) = (folder.RootId, folder.RelativePath.Replace('/', '\\').Trim('\\'), isExcluded);
            insert.ExecuteNonQuery();
        }
    }

    private static List<MediaFolder> ReadExcludedFolders(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        using var read = Command(connection, transaction, "SELECT root_id, relative_path FROM media_folders WHERE media_id = $id AND excluded = 1;");
        read.Parameters.AddWithValue("$id", id);
        using var reader = read.ExecuteReader();
        var list = new List<MediaFolder>();
        while (reader.Read())
            list.Add(new MediaFolder(reader.GetString(0), reader.GetString(1)));
        return list;
    }

    /// <summary>自分のメディアを消す（v0.55.0。D18: 基本メディアは消せない。作品・ファイル・フォルダーのまとめ方には触れない）。消せたら true。</summary>
    public bool DeleteMediaDefinition(string id)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM media_definitions WHERE id = $id AND builtin_key IS NULL;");
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>左の一覧の並び順（ids の順に 0, 1, 2…）。</summary>
    public void SetMediaOrder(IReadOnlyList<string> ids)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "UPDATE media_definitions SET sort_order = $order WHERE id = $id;");
        var (pOrder, pId) = (command.Parameters.Add("$order", SqliteType.Integer), command.Parameters.Add("$id", SqliteType.Text));
        for (var i = 0; i < ids.Count; i++)
        {
            (pOrder.Value, pId.Value) = (i, ids[i]);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
