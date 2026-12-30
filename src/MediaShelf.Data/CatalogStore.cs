using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>カタログの読み書き。呼び出しごとに接続を開くので、どのスレッドからでも使える（UI スレッドからは呼ばない）。</summary>
public sealed partial class CatalogStore(CatalogDatabase database)
{
    /// <summary>DB のあるフォルダー（データの場所）。</summary>
    public string DataDirectory => Path.GetDirectoryName(database.DatabasePath)!;

    public const string TitleField = "title";
    public const string KindField = "kind";
    public const string AgeRatingField = "age_rating";

    /// <summary>作品の一覧の印（CatalogDatabase.GetWorksToken。2026-11-19 起動のキャッシュ）。</summary>
    public string? GetWorksToken() => database.GetWorksToken();

    /// <summary>作品の一覧を読む前に印を受け取る（CatalogDatabase.BeginWorksSnapshot）。</summary>
    public string? BeginWorksSnapshot() => database.BeginWorksSnapshot();

    // ---- 読み出し ----

    /// <summary>作品の一覧（タイトルの自然順）。ids を渡すとその作品だけを読む（変更した作品の読み直し）。</summary>
    /// <param name="includeMissing">
    /// false ならファイルが見つからない作品を読まない（一覧に出す分だけ。2026-11-12 ユーザー希望「全体的に動作を軽量化」:
    /// 見つからない作品は約 9 万件で、自動のタグを 200 万件持っていて、読む時間の大半がそれだった）。
    /// </param>
    public IReadOnlyList<WorkSummary> ListWorks(IReadOnlyCollection<string>? ids = null, bool includeMissing = true)
    {
        var idsJson = ids is null ? null : System.Text.Json.JsonSerializer.Serialize(ids);
        // v1.14.1: 名前の事実とタグは別の接続で同時に読む（2026-11-11 ユーザー希望「起動時の読み込みの7秒も縮めてほしい」）
        var factsTask = Task.Run(() => { using var c = database.Open(); return ReadAllFacts(c, idsJson, includeMissing); });
        var tagsTask = Task.Run(() => { using var c = database.Open(); return ReadAllTags(c, idsJson, includeMissing); });
        List<(string Id, WorkSummary Work)> rawWorks;
        if (idsJson is null)
        {
            // 全部を読むときは、作品の表を rowid の範囲で分けて、別々の接続で同時に読む
            long maxRowId;
            using (var connection = database.Open())
            using (var max = Command(connection, null, "SELECT IFNULL(MAX(rowid), 0) FROM works;"))
                maxRowId = (long)max.ExecuteScalar()!;
            var parts = maxRowId < 20_000 ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
            var size = maxRowId / parts + 1;
            var chunks = Enumerable.Range(0, parts)
                .Select(i => Task.Run(() => ReadWorkRows(null, i * size, (i + 1) * size, includeMissing)))
                .ToArray();
            rawWorks = [.. chunks.SelectMany(t => t.GetAwaiter().GetResult())];
        }
        else
            rawWorks = ReadWorkRows(idsJson, long.MinValue, long.MaxValue, includeMissing);
        var (facts, tags) = (factsTask.GetAwaiter().GetResult(), tagsTask.GetAwaiter().GetResult());
        var works = new List<WorkSummary>(rawWorks.Count);
        foreach (var (id, work) in rawWorks)
        {
            works.Add(work with
            {
                Facts = facts.TryGetValue(id, out var list) ? list : [],
                Tags = tags.TryGetValue(id, out var tagList) ? tagList : [],
            });
        }
        WorkOrdering.Sort(works);
        return works;
    }

    /// <summary>
    /// 作品の一覧の並び（<see cref="WorkOrdering"/>。2026-11-20 からエクスプローラーと同じ: フォルダーが先、名前（ファイル名・フォルダー名）の Windows の比べ方、
    /// 同じなら場所・ID の順。前はタイトルの自然順）。いつも同じ並びにする（起動のキャッシュと DB の一覧をバイト列で比べるため。2026-11-12）。
    /// 一覧の一部だけを入れ替えるときも、この並びの位置に入れる（2026-11-17）。
    /// </summary>
    public static readonly IComparer<WorkSummary> WorkOrder = WorkOrdering.Comparer;

    /// <summary>作品の表の行（rowid が from 以上 to 未満）を読む。名前の事実とタグは呼ぶ側で付ける。</summary>
    private List<(string Id, WorkSummary Work)> ReadWorkRows(string? idsJson, long from, long to, bool includeMissing)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, $"""
            SELECT w.id, w.root_id, w.source_path, w.unit, w.kind, w.title, w.age_rating, w.needs_review,
                   w.detect_reason, w.availability, w.size_bytes, w.updated_at, w.thumb_path, w.thumb_mode,
                   EXISTS (SELECT 1 FROM field_locks l WHERE l.work_id = w.id AND l.field = 'age_rating'),
                   w.created_at,
                   w.modified_at,
                   w.favorite,
                   w.reviewed_at,
                   (SELECT h.old_name FROM name_history h WHERE h.work_id = w.id ORDER BY h.id DESC LIMIT 1),
                   (SELECT p.total_ms FROM play_time p WHERE p.work_id = w.id),
                   w.main_ext,
                   EXISTS (SELECT 1 FROM ai_tags a JOIN tags t ON t.name_key = a.tag_key JOIN work_tags wt ON wt.tag_id = t.id AND wt.work_id = a.work_id
                           WHERE a.work_id = w.id AND a.added = 1),
                   w.ai_age_rating,
                   w.rating,
                   w.color_label,
                   w.site_age_rating
            FROM {WorksSource(idsJson)} JOIN library_roots r ON r.id = w.root_id
            WHERE r.enabled = 1 AND w.rowid >= $from AND w.rowid < $to AND ($missing = 1 OR w.availability <> 'missing');
            """);
        command.Parameters.AddWithValue("$missing", includeMissing ? 1 : 0);
        command.Parameters.AddWithValue("$ids", (object?)idsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$to", to);
        using var reader = command.ExecuteReader();
        var rawWorks = new List<(string Id, WorkSummary Work)>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            rawWorks.Add((id, new WorkSummary(
                id,
                reader.GetString(1),
                reader.GetString(2),
                EnumText.Parse<WorkUnit>(reader.GetString(3)),
                EnumText.Parse<MediaKind>(reader.GetString(4)),
                reader.GetString(5),
                EnumText.Parse<AgeRating>(reader.GetString(6)),
                reader.GetInt64(7) != 0,
                reader.IsDBNull(8) ? null : reader.GetString(8),
                EnumText.Parse<Availability>(reader.GetString(9)),
                reader.GetInt64(10),
                ParseUtc(reader.GetString(11)),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                EnumText.Parse<ThumbnailMode>(reader.GetString(13)))
            {
                AgeRatingIsManual = reader.GetInt64(14) != 0,
                CreatedAt = ParseUtc(reader.GetString(15)),
                ModifiedAt = reader.IsDBNull(16) ? null : ParseUtc(reader.GetString(16)),
                IsFavorite = reader.GetInt64(17) != 0,
                ReviewedAt = reader.IsDBNull(18) ? null : ParseUtc(reader.GetString(18)),
                PreviousName = reader.IsDBNull(19) ? null : reader.GetString(19),
                PlayTime = reader.IsDBNull(20) ? TimeSpan.Zero : TimeSpan.FromMilliseconds(reader.GetInt64(20)),
                MainExtension = reader.IsDBNull(21) ? null : reader.GetString(21),
                HasAiTags = reader.GetInt64(22) != 0,
                AiAgeRating = reader.IsDBNull(23) ? null : EnumText.Parse<AgeRating>(reader.GetString(23)),
                Rating = (int)reader.GetInt64(24),
                ColorLabel = reader.IsDBNull(25) ? ColorLabel.None : EnumText.Parse<ColorLabel>(reader.GetString(25)),
                SiteAgeRating = reader.IsDBNull(26) ? null : EnumText.Parse<AgeRating>(reader.GetString(26)),
            }));
        }
        return rawWorks;
    }

    /// <summary>
    /// 読む作品（別名 w）。ID の一覧があれば、その ID から作品を引く（2026-11-12: 「$ids IS NULL OR w.id IN (…)」の形では索引が使えず、
    /// 1 つの作品を読み直すだけでも作品・タグ（230 万件）・名前の事実の表を全部見ていた）。
    /// </summary>
    private static string WorksSource(string? idsJson) => idsJson is null
        ? "works w"
        : "(SELECT DISTINCT value AS id FROM json_each($ids)) j CROSS JOIN works w ON w.id = j.id";

    /// <summary>全作品のタグを作品 ID ごとに読む（名前順）。</summary>
    private static Dictionary<string, List<string>> ReadAllTags(SqliteConnection connection, string? idsJson, bool includeMissing)
    {
        // タグの名前は先に読んで、同じ名前の文字列を作品の間で使い回す（作品ごとに作ると数十万個の同じ文字列になる。2026-11-12）
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var all = Command(connection, null, "SELECT id, name FROM tags;"))
        using (var rows = all.ExecuteReader())
        {
            while (rows.Read())
                names[rows.GetString(0)] = rows.GetString(1);
        }
        // 見つからない作品を除くときは、作品の表から順に引く（CROSS JOIN で順を決める。タグの表 230 万件を順に見て作品を引くより 4 倍速い）
        using var command = Command(connection, null, idsJson is null && includeMissing
            ? "SELECT wt.work_id, wt.tag_id FROM work_tags wt;"
            : $"""
              SELECT wt.work_id, wt.tag_id FROM {WorksSource(idsJson)} CROSS JOIN work_tags wt ON wt.work_id = w.id
              WHERE $missing = 1 OR w.availability <> 'missing';
              """);
        command.Parameters.AddWithValue("$missing", includeMissing ? 1 : 0);
        command.Parameters.AddWithValue("$ids", (object?)idsJson ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var tags = new Dictionary<string, List<string>>();
        while (reader.Read())
        {
            if (!names.TryGetValue(reader.GetString(1), out var name))
                continue;
            var workId = reader.GetString(0);
            if (!tags.TryGetValue(workId, out var list))
                tags[workId] = list = [];
            list.Add(name);
        }
        // 名前順（SQL で 47 万件を並べるより、作品ごとの数件を並べるほうが速い。v1.14.1）
        foreach (var list in tags.Values)
        {
            if (list.Count > 1)
                list.Sort(string.CompareOrdinal);
        }
        return tags;
    }

    /// <summary>全作品の値を作品 ID ごとに読む（登録順）。</summary>
    private static Dictionary<string, List<NameFact>> ReadAllFacts(SqliteConnection connection, string? idsJson, bool includeMissing)
    {
        using var command = Command(connection, null, idsJson is null
            ? """
              SELECT f.work_id, f.field, f.value, f.pattern FROM work_facts f
              WHERE $missing = 1 OR NOT EXISTS (SELECT 1 FROM works w WHERE w.id = f.work_id AND w.availability = 'missing')
              ORDER BY f.rowid;
              """
            : $"""
              SELECT f.work_id, f.field, f.value, f.pattern FROM {WorksSource(idsJson)} CROSS JOIN work_facts f ON f.work_id = w.id
              WHERE $missing = 1 OR w.availability <> 'missing'
              ORDER BY f.rowid;
              """);
        command.Parameters.AddWithValue("$missing", includeMissing ? 1 : 0);
        command.Parameters.AddWithValue("$ids", (object?)idsJson ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var facts = new Dictionary<string, List<NameFact>>();
        var pages = new List<(string WorkId, NameFact Fact)>();
        while (reader.Read())
        {
            var fact = new NameFact(reader.GetString(1), reader.GetString(2), reader.GetString(3));
            if (fact.Pattern == PagePattern)
                pages.Add((reader.GetString(0), fact)); // 名前やフォルダーから読めた値を先にする
            else
                Add(reader.GetString(0), fact);
        }
        foreach (var (workId, fact) in pages)
            Add(workId, fact);
        return facts;

        void Add(string workId, NameFact fact)
        {
            if (!facts.TryGetValue(workId, out var list))
                facts[workId] = list = [];
            list.Add(fact);
        }
    }

    /// <summary>minAge より長く開いている DB のつなぎ（「DB が使用中」で書けなかったとき crash.log に残す。2026-11-22）。</summary>
    public IReadOnlyList<string> DescribeOpenConnections(TimeSpan minAge) => database.DescribeOpenConnections(minAge);

    /// <summary>Windows のパスは大文字小文字を区別しないので、照合用のキーを大文字で持つ。</summary>
    public static string PathKey(string relativePath) => relativePath.Replace('/', '\\').Trim('\\').ToUpperInvariant();

    /// <summary>ルートからの相対パスが、フォルダー（prefix。"" はルート全体）の中か（大文字・小文字と区切りの向きは問わない）。</summary>
    public static bool IsUnder(string path, string prefix)
    {
        if (prefix.Length == 0) return true;
        var key = PathKey(path);
        var prefixKey = PathKey(prefix);
        return key == prefixKey || key.StartsWith(prefixKey + "\\", StringComparison.Ordinal);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static object? ScalarWith(SqliteConnection connection, SqliteTransaction transaction, string sql, (string Name, object Value) parameter)
    {
        using var command = Command(connection, transaction, sql);
        command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command.ExecuteScalar();
    }

    private static string NewId() => Guid.NewGuid().ToString("D");

    private static string Utc(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static DateTime ParseUtc(string text) =>
        // 書いた形（Utc）ならそのまま読む（v1.14.1: 起動時に 70 万回読むので速く）。ほかの形は今までどおり
        DateTime.TryParseExact(text, "yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var value) ? value :
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}
