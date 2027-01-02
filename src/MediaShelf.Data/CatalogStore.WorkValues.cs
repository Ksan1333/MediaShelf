using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>作品ごとに手で決めた値と使った記録（題名・年齢区分・お気に入り・評価・続きから・しおり・ゲームの設定・名前の履歴・訳）。</summary>
public sealed partial class CatalogStore
{
    // ---- 手動編集 ----

    public void SetTitleManually(string workId, string title) => SetLockedField(workId, TitleField, "title", title);

    public void SetKindManually(string workId, MediaKind kind) => SetLockedField(workId, KindField, "kind", EnumText.ToText(kind));

    private void SetLockedField(string workId, string field, string column, string value)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, $"""
            UPDATE works SET {column} = $value, updated_at = $now WHERE id = $id;
            INSERT OR IGNORE INTO field_locks (work_id, field) VALUES ($id, $field);
            """);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$field", field);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>保存したページに載っていた値の印（ファイルの名前からは読み直せないので、走査・移動・名前の変更のあとも残す）。</summary>
    public const string PagePattern = "page";

    /// <summary>保存したページに載っていた作者を付ける。手で直した作者は変えない。変わった作品の数を返す。</summary>
    public int SetPageAuthors(IReadOnlyDictionary<string, IReadOnlyList<string>> authorsByWork) => SetPageFacts("author", authorsByWork);

    /// <summary>サイトに投稿した日（yyyy-MM-dd）を付ける。名前から日付が読める作品では、そちらを先に出す。手で直した日付は変えない。</summary>
    public int SetPageDates(IReadOnlyDictionary<string, string> dateByWork) => SetPageFacts("date", dateByWork.ToDictionary(d => d.Key, d => (IReadOnlyList<string>)[d.Value]));

    private int SetPageFacts(string field, IReadOnlyDictionary<string, IReadOnlyList<string>> valuesByWork)
    {
        if (valuesByWork.Count == 0)
            return 0;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        // 名前から読めた値と同じでも、付けた値にする（名前を変えたり場所を移したりしても残るように）
        using var insert = Command(connection, transaction, """
            INSERT INTO work_facts (work_id, field, value, pattern)
            SELECT $id, $field, $value, $pattern
            WHERE EXISTS (SELECT 1 FROM works WHERE id = $id) AND NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = $id AND field = 'fact:' || $field)
            ON CONFLICT (work_id, field, value) DO UPDATE SET pattern = excluded.pattern WHERE pattern NOT IN ('manual', excluded.pattern);
            """);
        var (pId, pValue) = (insert.Parameters.Add("$id", SqliteType.Text), insert.Parameters.Add("$value", SqliteType.Text));
        insert.Parameters.AddWithValue("$pattern", PagePattern);
        insert.Parameters.AddWithValue("$field", field);
        var changed = 0;
        foreach (var (id, values) in valuesByWork)
        {
            pId.Value = id;
            var added = 0;
            foreach (var value in values)
            {
                pValue.Value = value;
                added += insert.ExecuteNonQuery();
            }
            changed += added > 0 ? 1 : 0;
        }
        if (changed > 0)
            transaction.Commit();
        return changed;
    }

    /// <summary>作品に付けた作者（<see cref="SetPageAuthors"/>）の名前を変える（作者の名前の変更・統合）。変わった作品の ID を返す。</summary>
    public IReadOnlyList<string> RenamePageAuthor(string from, string to)
    {
        var key = AuthorFolders.Key(from);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var found = new List<(string WorkId, string Value)>();
        using (var read = Command(connection, transaction, "SELECT work_id, value FROM work_facts WHERE field = 'author' AND pattern = $pattern AND value <> $to;"))
        {
            read.Parameters.AddWithValue("$pattern", PagePattern);
            read.Parameters.AddWithValue("$to", to);
            using var reader = read.ExecuteReader();
            while (reader.Read())
                if (AuthorFolders.Key(reader.GetString(1)) == key)
                    found.Add((reader.GetString(0), reader.GetString(1)));
        }
        using var rename = Command(connection, transaction, """
            INSERT INTO work_facts (work_id, field, value, pattern) VALUES ($id, 'author', $to, $pattern)
            ON CONFLICT (work_id, field, value) DO UPDATE SET pattern = excluded.pattern WHERE pattern NOT IN ('manual', excluded.pattern);
            DELETE FROM work_facts WHERE work_id = $id AND field = 'author' AND value = $value AND pattern = $pattern;
            """);
        var (pId, pValue) = (rename.Parameters.Add("$id", SqliteType.Text), rename.Parameters.Add("$value", SqliteType.Text));
        rename.Parameters.AddWithValue("$to", to);
        rename.Parameters.AddWithValue("$pattern", PagePattern);
        foreach (var (id, value) in found)
        {
            (pId.Value, pValue.Value) = (id, value);
            rename.ExecuteNonQuery();
        }
        transaction.Commit();
        return [.. found.Select(f => f.WorkId).Distinct()];
    }

    /// <summary>項目の値を手動で置き換える（空なら値なし）。以後の再走査で自動検出値に戻さない。</summary>
    public void SetFactsManually(string workId, string field, IReadOnlyList<string> values)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var clear = Command(connection, transaction, """
            DELETE FROM work_facts WHERE work_id = $id AND field = $field;
            INSERT OR IGNORE INTO field_locks (work_id, field) VALUES ($id, 'fact:' || $field);
            UPDATE works SET updated_at = $now WHERE id = $id;
            """))
        {
            clear.Parameters.AddWithValue("$id", workId);
            clear.Parameters.AddWithValue("$field", field);
            clear.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
            clear.ExecuteNonQuery();
        }
        using var insert = Command(connection, transaction,
            "INSERT OR IGNORE INTO work_facts (work_id, field, value, pattern) VALUES ($id, $field, $value, 'manual');");
        insert.Parameters.AddWithValue("$id", workId);
        insert.Parameters.AddWithValue("$field", field);
        var pValue = insert.Parameters.Add("$value", SqliteType.Text);
        foreach (var value in values.Select(v => v.Trim()).Where(v => v.Length > 0))
        {
            pValue.Value = value;
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// 調べた題名と作者を入れる（pattern は、その作者の値の印）。手で直した題名・作者と、名前から読めた作者は変えない。変わった作品の ID を返す。
    /// </summary>
    public IReadOnlyList<string> SetSeriesNames(IReadOnlyList<(string WorkId, string Title, IReadOnlyList<string> Authors)> works, string pattern) =>
        SetFound([.. works.Select(w => new FoundInfo(w.WorkId, w.Title, w.Authors))], pattern);

    /// <summary>
    /// 外で調べた題名・作者などを入れる（pattern は、その値の印）。手で直した値と、名前から読めた値は変えない。変わった作品の ID を返す。
    /// </summary>
    public IReadOnlyList<string> SetFound(IReadOnlyList<FoundInfo> works, string pattern)
    {
        if (works.Count == 0)
            return [];
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var now = Utc(DateTime.UtcNow);
        int Run(string sql, params (string, object?)[] values)
        {
            using var command = Command(connection, transaction, sql);
            foreach (var (name, value) in values)
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return command.ExecuteNonQuery();
        }

        bool SetFacts(string id, string field, IReadOnlyList<string> values)
        {
            using var taken = Command(connection, transaction, """
                SELECT EXISTS (SELECT 1 FROM work_facts WHERE work_id = $id AND field = $field AND pattern <> $pattern)
                    OR EXISTS (SELECT 1 FROM field_locks WHERE work_id = $id AND field = 'fact:' || $field)
                    OR NOT EXISTS (SELECT 1 FROM works WHERE id = $id);
                """);
            taken.Parameters.AddWithValue("$id", id);
            taken.Parameters.AddWithValue("$field", field);
            taken.Parameters.AddWithValue("$pattern", pattern);
            IReadOnlyList<string> wanted = Convert.ToInt32(taken.ExecuteScalar(), CultureInfo.InvariantCulture) != 0 ? [] : values;
            var had = new List<string>();
            using (var read = Command(connection, transaction, "SELECT value FROM work_facts WHERE work_id = $id AND field = $field AND pattern = $pattern ORDER BY rowid;"))
            {
                read.Parameters.AddWithValue("$id", id);
                read.Parameters.AddWithValue("$field", field);
                read.Parameters.AddWithValue("$pattern", pattern);
                using var reader = read.ExecuteReader();
                while (reader.Read())
                    had.Add(reader.GetString(0));
            }
            if (had.SequenceEqual(wanted))
                return false;
            Run("DELETE FROM work_facts WHERE work_id = $id AND field = $field AND pattern = $pattern;", ("$id", id), ("$field", field), ("$pattern", pattern));
            foreach (var value in wanted)
                Run("INSERT OR IGNORE INTO work_facts (work_id, field, value, pattern) VALUES ($id, $field, $value, $pattern);", ("$id", id), ("$field", field), ("$value", value), ("$pattern", pattern));
            return true;
        }

        var changed = new List<string>();
        foreach (var work in works)
        {
            var isChanged = Run($"""
                UPDATE works SET title = $title, updated_at = $now
                WHERE id = $id AND title <> $title AND NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = $id AND field = '{TitleField}');
                """, ("$id", work.WorkId), ("$title", work.Title), ("$now", now)) > 0;
            var hasNewFacts = SetFacts(work.WorkId, "author", work.Authors);
            if (work.Site is { } site)
            {
                hasNewFacts |= SetFacts(work.WorkId, "date", site.Date is { } date ? [date] : []);
                hasNewFacts |= SetFacts(work.WorkId, "circle", site.Circles);
                var age = site.Age is { } rating ? EnumText.ToText(rating) : null;
                hasNewFacts |= Run("UPDATE works SET site_age_rating = $age WHERE id = $id AND site_age_rating IS NOT $age;", ("$id", work.WorkId), ("$age", age)) > 0;
                hasNewFacts |= Run("UPDATE works SET thumb_path = $thumb, thumb_mode = $mode WHERE id = $id AND (thumb_path IS NOT $thumb OR thumb_mode <> $mode);",
                    ("$id", work.WorkId), ("$thumb", site.ThumbnailPath), ("$mode", EnumText.ToText(site.ThumbnailMode))) > 0;
            }
            if (hasNewFacts)
                Run("UPDATE works SET updated_at = $now WHERE id = $id;", ("$id", work.WorkId), ("$now", now));
            if (isChanged || hasNewFacts)
                changed.Add(work.WorkId);
        }
        transaction.Commit();
        return changed;
    }

    /// <summary>作品の年齢区分を直接付ける。null ならフォルダーの既定に戻す（§5.9）。</summary>
    public void SetAgeRatingManually(string workId, AgeRating? rating) => SetAgeRatingManually([workId], rating);

    /// <summary>複数の作品の年齢区分を 1 つのトランザクションで変える（まとめた編集）。</summary>
    public void SetAgeRatingManually(IReadOnlyCollection<string> workIds, AgeRating? rating)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, rating is null
            ? """
              UPDATE works SET age_rating = 'unrated', updated_at = $now WHERE id = $id;
              DELETE FROM field_locks WHERE work_id = $id AND field = $field;
              """
            : """
              UPDATE works SET age_rating = $value, updated_at = $now WHERE id = $id;
              INSERT OR IGNORE INTO field_locks (work_id, field) VALUES ($id, $field);
              """);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.Parameters.AddWithValue("$field", AgeRatingField);
        if (rating is { } value)
            command.Parameters.AddWithValue("$value", EnumText.ToText(value));
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // ---- お気に入り・タグ（§5.3） ----

    public WorkProgress? GetProgress(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT page, position_ms, updated_at FROM work_progress WHERE work_id = $id;");
        command.Parameters.AddWithValue("$id", workId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new WorkProgress(reader.IsDBNull(0) ? null : reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), ParseUtc(reader.GetString(2)));
    }

    /// <summary>開いたことのある作品の場所と、最後に開いた日時（画像の作品は、続きからの位置がないので入らない）。</summary>
    public List<(string Path, DateTime OpenedAt)> GetOpenedWorks()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT w.source_path, p.updated_at FROM work_progress p JOIN works w ON w.id = p.work_id;");
        using var reader = command.ExecuteReader();
        var opened = new List<(string, DateTime)>();
        while (reader.Read())
            opened.Add((reader.GetString(0), ParseUtc(reader.GetString(1))));
        return opened;
    }

    /// <summary>
    /// 続きからの位置を保存する（作品が消えていれば何もしない）。unlessAfter より後に書かれた記録があれば、そちらを残す
    /// （開いたままだった画面の古い位置で、スマホで進めた分を消さない）。
    /// </summary>
    public void SaveProgress(string workId, int? page, long? positionMs, DateTime? at = null, DateTime? unlessAfter = null)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO work_progress (work_id, page, position_ms, updated_at)
            SELECT $id, $page, $position, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET page = excluded.page, position_ms = excluded.position_ms, updated_at = excluded.updated_at
                WHERE $seen IS NULL OR work_progress.updated_at <= $seen;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$page", page is { } p ? p : DBNull.Value);
        command.Parameters.AddWithValue("$position", positionMs is { } ms ? ms : DBNull.Value);
        command.Parameters.AddWithValue("$now", Utc(at ?? DateTime.UtcNow));
        command.Parameters.AddWithValue("$seen", unlessAfter is { } seen ? Utc(seen) : DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>既定で流す別版のフォルダー（v0.28.0。決めていなければ null）。</summary>
    public string? GetPreferredVariant(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT variant FROM play_settings WHERE work_id = $id;");
        command.Parameters.AddWithValue("$id", workId);
        return command.ExecuteScalar() as string;
    }

    /// <summary>既定で流す別版のフォルダーを決める（null で最初のフォルダーに戻す）。作品が消えていれば何もしない。</summary>
    public void SetPreferredVariant(string workId, string? variant)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO play_settings (work_id, variant, updated_at)
            SELECT $id, $variant, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET variant = excluded.variant, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$variant", variant is null ? DBNull.Value : variant);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>片側だけの音を、両方から出す作品か。</summary>
    public bool GetBothSides(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT both_sides FROM play_settings WHERE work_id = $id;");
        command.Parameters.AddWithValue("$id", workId);
        return command.ExecuteScalar() is long and not 0;
    }

    /// <summary>片側だけの音を、両方から出すかを決める。作品が消えていれば何もしない。</summary>
    public void SetBothSides(string workId, bool on)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO play_settings (work_id, both_sides, updated_at)
            SELECT $id, $on, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET both_sides = excluded.both_sides, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$on", on ? 1 : 0);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    // ---- しおり（v0.31.0） ----

    /// <summary>作品のしおりのページ（小さい順）。</summary>
    public IReadOnlyList<int> GetBookmarks(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT page FROM bookmarks WHERE work_id = $id ORDER BY page;");
        command.Parameters.AddWithValue("$id", workId);
        using var reader = command.ExecuteReader();
        var pages = new List<int>();
        while (reader.Read())
            pages.Add(reader.GetInt32(0));
        return pages;
    }

    /// <summary>しおりを挟む（on）・外す。作品が消えていれば何もしない。</summary>
    public void SetBookmark(string workId, int page, bool on)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, on
            ? "INSERT OR IGNORE INTO bookmarks (work_id, page, created_at) SELECT $id, $page, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id);"
            : "DELETE FROM bookmarks WHERE work_id = $id AND page = $page;");
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$page", page);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    // ---- ゲーム（§5.8） ----

    public GameSettings? GetGameSettings(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT exe_path, arguments, working_dir FROM game_settings WHERE work_id = $id;");
        command.Parameters.AddWithValue("$id", workId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        string[] arguments;
        try
        {
            arguments = System.Text.Json.JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            arguments = [];
        }
        return new GameSettings(reader.GetString(0), arguments, reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public void SaveGameSettings(string workId, GameSettings settings)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO game_settings (work_id, exe_path, arguments, working_dir, updated_at)
            SELECT $id, $exe, $args, $dir, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET exe_path = excluded.exe_path, arguments = excluded.arguments,
                working_dir = excluded.working_dir, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$exe", settings.ExePath);
        command.Parameters.AddWithValue("$args", System.Text.Json.JsonSerializer.Serialize(settings.Arguments));
        command.Parameters.AddWithValue("$dir", (object?)settings.WorkingDirectory ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>遊んだ時間を足す（v0.37.0）。作品が消えていれば何もしない。</summary>
    public void AddPlayTime(string workId, TimeSpan played)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO play_time (work_id, total_ms, sessions, updated_at)
            SELECT $id, $ms, 1, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET total_ms = total_ms + excluded.total_ms, sessions = sessions + 1, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$ms", (long)Math.Max(0, played.TotalMilliseconds));
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>★評価を付ける（2026-11-22。0 で外す）。</summary>
    public void SetRating(IReadOnlyCollection<string> workIds, int rating) =>
        UpdateWorks(workIds, "UPDATE works SET rating = $value WHERE id = $id;", Math.Clamp(rating, 0, 5));

    /// <summary>色ラベルを付ける（2026-11-22。None で外す）。</summary>
    public void SetColorLabel(IReadOnlyCollection<string> workIds, ColorLabel label) =>
        UpdateWorks(workIds, "UPDATE works SET color_label = $value WHERE id = $id;", label == ColorLabel.None ? DBNull.Value : EnumText.ToText(label));

    private void UpdateWorks(IReadOnlyCollection<string> workIds, string sql, object value)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, sql);
        command.Parameters.AddWithValue("$value", value);
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void SetFavorite(IReadOnlyCollection<string> workIds, bool favorite)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "UPDATE works SET favorite = $value WHERE id = $id;");
        command.Parameters.AddWithValue("$value", favorite ? 1 : 0);
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>受信箱の「残す」: 確認した日時を記録する（null で未確認に戻す）。ファイルは変えない。</summary>
    public void SetReviewed(IReadOnlyCollection<string> workIds, DateTime? reviewedAt)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "UPDATE works SET reviewed_at = $value WHERE id = $id;");
        command.Parameters.AddWithValue("$value", reviewedAt is { } at ? Utc(at) : DBNull.Value);
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // ---- 名前の履歴（v0.25.0。ユーザー決定 2026-10-29: 古い名前はアプリ内に残す） ----

    /// <summary>名前を変えたことを残す（名前はファイル名・フォルダー名。拡張子を含む）。</summary>
    public void AddNameHistory(string workId, string oldName, string newName)
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "INSERT INTO name_history (work_id, old_name, new_name, renamed_at) VALUES ($work, $old, $new, $now);");
        command.Parameters.AddWithValue("$work", workId);
        command.Parameters.AddWithValue("$old", oldName);
        command.Parameters.AddWithValue("$new", newName);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>作品の名前の履歴（新しい順）。</summary>
    public IReadOnlyList<NameHistoryEntry> GetNameHistory(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT old_name, new_name, renamed_at FROM name_history WHERE work_id = $work ORDER BY id DESC;");
        command.Parameters.AddWithValue("$work", workId);
        using var reader = command.ExecuteReader();
        var entries = new List<NameHistoryEntry>();
        while (reader.Read())
            entries.Add(new NameHistoryEntry(reader.GetString(0), reader.GetString(1), ParseUtc(reader.GetString(2))));
        return entries;
    }

    // ---- 外国語の名前の訳（v0.26.0） ----

    /// <summary>覚えている訳（元の文字 → 訳）。</summary>
    public IReadOnlyDictionary<string, string> GetTranslations()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT source, translated FROM translations;");
        using var reader = command.ExecuteReader();
        var translations = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
            translations[reader.GetString(0)] = reader.GetString(1);
        return translations;
    }

    /// <summary>訳を覚える（同じ元の文字があれば置き換える）。engine は訳したもの（「Ollama: モデル名」など）。</summary>
    public void SetTranslation(string source, string translated, string engine)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO translations (source, translated, engine, created_at) VALUES ($source, $translated, $engine, $now)
            ON CONFLICT (source) DO UPDATE SET translated = excluded.translated, engine = excluded.engine, created_at = excluded.created_at;
            """);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$translated", translated);
        command.Parameters.AddWithValue("$engine", engine);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>覚えている訳をすべて消す（件数を返す）。</summary>
    public int ClearTranslations()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM translations;");
        return command.ExecuteNonQuery();
    }
}
