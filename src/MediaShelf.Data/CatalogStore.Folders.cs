using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>フォルダーの設定・形式と、名前の読み取り（パターン辞書）の設定。</summary>
public sealed partial class CatalogStore
{
    // ---- フォルダー設定（§5.1） ----

    public IReadOnlyList<FolderSetting> GetFolderSettings()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT root_id, relative_path, handling, age_rating, is_music, format_id, grouping, merge_volumes FROM folder_settings;");
        using var reader = command.ExecuteReader();
        var settings = new List<FolderSetting>();
        while (reader.Read())
        {
            settings.Add(new FolderSetting(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : EnumText.Parse<FolderHandling>(reader.GetString(2)),
                reader.IsDBNull(3) ? null : EnumText.Parse<AgeRating>(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetInt64(4) != 0,
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : FolderGrouping.Parse(reader.GetString(6)),
                reader.IsDBNull(7) ? null : reader.GetInt64(7) != 0));
        }
        return settings;
    }

    /// <summary>
    /// 形式・音楽フォルダーを付けたあと、まだ走査し終えていないルート（v0.52.0。作品の分け方が変わる設定のあと、走査が途中で終わったもの）。
    /// </summary>
    public IReadOnlyList<string> GetRootsScannedBeforeFormatChange()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT DISTINCT f.root_id FROM folder_settings f JOIN library_roots r ON r.id = f.root_id
            WHERE (f.format_id IS NOT NULL OR f.is_music IS NOT NULL OR f.grouping IS NOT NULL) AND (r.last_scan_at IS NULL OR f.updated_at > r.last_scan_at);
            """);
        using var reader = command.ExecuteReader();
        var roots = new List<string>();
        while (reader.Read())
            roots.Add(reader.GetString(0));
        return roots;
    }

    /// <summary>フォルダーに設定を付ける（null の項目は親から受け継ぐ）。すべて null なら設定を外す。</summary>
    public void SetFolderSetting(FolderSetting setting)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, setting.IsEmpty
            ? "DELETE FROM folder_settings WHERE root_id = $root AND path_key = $key;"
            : """
              INSERT INTO folder_settings (root_id, relative_path, path_key, handling, age_rating, is_music, format_id, grouping, merge_volumes, updated_at)
              VALUES ($root, $path, $key, $handling, $age, $music, $format, $grouping, $merge, $now)
              ON CONFLICT (root_id, path_key) DO UPDATE SET
                  relative_path = excluded.relative_path, handling = excluded.handling,
                  age_rating = excluded.age_rating, is_music = excluded.is_music, format_id = excluded.format_id,
                  grouping = excluded.grouping, merge_volumes = excluded.merge_volumes, updated_at = excluded.updated_at;
              """);
        var path = setting.RelativePath.Replace('/', '\\').Trim('\\');
        command.Parameters.AddWithValue("$root", setting.RootId);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$key", PathKey(path));
        command.Parameters.AddWithValue("$handling", setting.Handling is { } h ? EnumText.ToText(h) : DBNull.Value);
        command.Parameters.AddWithValue("$age", setting.AgeRating is { } a ? EnumText.ToText(a) : DBNull.Value);
        command.Parameters.AddWithValue("$music", setting.IsMusic is { } m ? (m ? 1 : 0) : DBNull.Value);
        command.Parameters.AddWithValue("$format", (object?)setting.FormatId ?? DBNull.Value);
        command.Parameters.AddWithValue("$grouping", (object?)setting.Grouping?.ToText() ?? DBNull.Value);
        command.Parameters.AddWithValue("$merge", setting.MergeVolumes is { } v ? (v ? 1 : 0) : DBNull.Value);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// relativePath のフォルダーが入っている、フォルダーの作品（そのフォルダー自身が作品のときも）。なければ null。
    /// 作品の中にさらに作品があれば（前の走査の残り）、外側のもの。
    /// </summary>
    public string? FolderWorkAround(string rootId, string relativePath)
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT source_path FROM works WHERE root_id = $root AND path_key = $key AND unit = 'folder' AND availability <> 'missing';");
        command.Parameters.AddWithValue("$root", rootId);
        var key = command.Parameters.Add("$key", SqliteType.Text);
        for (var end = relativePath.IndexOf('\\'); ; end = relativePath.IndexOf('\\', end + 1))
        {
            key.Value = PathKey(end < 0 ? relativePath : relativePath[..end]);
            if (command.ExecuteScalar() is string found)
                return found;
            if (end < 0)
                return null;
        }
    }

    /// <summary>
    /// フォルダーに「このフォルダーで 1 作品」を付ける（ほかの設定は変えない）。今の作品の分け方を保つためのものなので、
    /// 走査し直す印（GetRootsScannedBeforeFormatChange）は付けない。
    /// </summary>
    public void KeepAsOneWork(string rootId, string relativePath)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO folder_settings (root_id, relative_path, path_key, grouping, updated_at)
            VALUES ($root, $path, $key, $grouping, COALESCE((SELECT last_scan_at FROM library_roots WHERE id = $root), $now))
            ON CONFLICT (root_id, path_key) DO UPDATE SET grouping = excluded.grouping;
            """);
        command.Parameters.AddWithValue("$root", rootId);
        command.Parameters.AddWithValue("$path", relativePath);
        command.Parameters.AddWithValue("$key", PathKey(relativePath));
        command.Parameters.AddWithValue("$grouping", FolderGrouping.Whole.ToText());
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    // ---- フォルダーの形式（v0.44.0） ----

    /// <summary>自分で作った形式（作った順）。用意した形式（FolderFormats.BuiltIn）は含まない。</summary>
    public IReadOnlyList<FolderFormat> GetFolderFormats()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT id, name, templates FROM folder_formats ORDER BY created_at, name;");
        using var reader = command.ExecuteReader();
        var formats = new List<FolderFormat>();
        while (reader.Read())
            formats.Add(new FolderFormat(reader.GetString(0), reader.GetString(1), reader.GetString(2).Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        return formats;
    }

    public FolderFormat AddFolderFormat(string name, IReadOnlyList<string> templates)
    {
        var format = new FolderFormat(NewId(), name, templates);
        using var connection = database.Open();
        using var command = Command(connection, null, "INSERT INTO folder_formats (id, name, templates, created_at) VALUES ($id, $name, $templates, $now);");
        command.Parameters.AddWithValue("$id", format.Id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$templates", string.Join("\n", templates));
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
        return format;
    }

    /// <summary>形式を消す。その形式を付けたフォルダーは形式なし（親に従う）に戻す。</summary>
    public void DeleteFolderFormat(string formatId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            UPDATE folder_settings SET format_id = NULL WHERE format_id = $id;
            DELETE FROM folder_settings WHERE handling IS NULL AND age_rating IS NULL AND is_music IS NULL AND format_id IS NULL AND grouping IS NULL AND merge_volumes IS NULL;
            DELETE FROM folder_formats WHERE id = $id;
            """);
        command.Parameters.AddWithValue("$id", formatId);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    // ---- パターン辞書の設定 ----

    /// <summary>無効にした組み込みパターンの ID と、ユーザー定義パターン。</summary>
    public (IReadOnlyList<string> DisabledBuiltins, IReadOnlyList<(string Id, string Name, string Regex, bool Enabled)> UserPatterns) GetNamingPatterns()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT id, name, regex, enabled, builtin FROM naming_patterns ORDER BY created_at, id;");
        using var reader = command.ExecuteReader();
        var disabled = new List<string>();
        var user = new List<(string, string, string, bool)>();
        while (reader.Read())
        {
            var enabled = reader.GetInt64(3) != 0;
            if (reader.GetInt64(4) != 0)
            {
                if (!enabled)
                    disabled.Add(reader.GetString(0));
            }
            else if (!reader.IsDBNull(2))
            {
                user.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), enabled));
            }
        }
        return (disabled, user);
    }

    /// <summary>組み込みパターン（"P5" 等）の有効/無効を切り替える。次の走査から反映する。</summary>
    public void SetBuiltinPatternEnabled(string patternId, bool enabled)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO naming_patterns (id, name, enabled, builtin, created_at) VALUES ($id, $id, $enabled, 1, $now)
            ON CONFLICT (id) DO UPDATE SET enabled = excluded.enabled;
            """);
        command.Parameters.AddWithValue("$id", patternId);
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>ユーザー定義パターンを追加して ID を返す。正規表現の検査は呼び出し側で行う。</summary>
    public string AddUserPattern(string name, string regex)
    {
        using var connection = database.Open();
        var id = NewId();
        using var command = Command(connection, null, """
            INSERT INTO naming_patterns (id, name, regex, enabled, builtin, created_at) VALUES ($id, $name, $regex, 1, 0, $now);
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$regex", regex);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
        return id;
    }
}
