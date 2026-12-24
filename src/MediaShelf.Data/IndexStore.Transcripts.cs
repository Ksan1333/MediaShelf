namespace MediaShelf.Data;

/// <summary>話している言葉の 1 つ（動画の中の時刻つき）。</summary>
/// <param name="Words">言葉ごとの時刻（MediaShelf.Core の WordTimes の形。時刻を出せなかった行は空、2026-12-24 より前に起こしたものは null）。</param>
public sealed record SpokenLine(int StartMs, int EndMs, string Text, string? Words = null);

/// <summary>文字に起こしたファイル。ModifiedAt と Size が今のファイルと違えば、起こした後に変わっている。</summary>
/// <param name="Seconds">起こすのにかかった秒。</param>
public sealed record TranscriptInfo(string Key, string Path, long Size, string ModifiedAt, TextState State, string Model, DateTime MadeAt, double Seconds);

/// <summary>動画と音声を文字に起こした結果。探すための索引（doc_text）にも同じ文を入れる。</summary>
public sealed partial class IndexStore
{
    private const string TranscriptTables = """
        CREATE TABLE IF NOT EXISTS transcript_state (
            path_key TEXT PRIMARY KEY, path TEXT NOT NULL, size INTEGER NOT NULL, modified_at TEXT NOT NULL, state TEXT NOT NULL,
            model TEXT NOT NULL, made_at TEXT NOT NULL, seconds REAL NOT NULL);
        CREATE TABLE IF NOT EXISTS transcripts (
            path_key TEXT NOT NULL, start_ms INTEGER NOT NULL, end_ms INTEGER NOT NULL, text TEXT NOT NULL, words TEXT);
        CREATE INDEX IF NOT EXISTS ix_transcripts_path ON transcripts (path_key, start_ms);
        """;

    /// <summary>
    /// フォルダーの下で、起こした文に言葉が全部入った行（ファイルの順・時刻の順。most 行まで）。words は小文字にしておく（ASCII の大文字・小文字は区別しない）。
    /// </summary>
    public IReadOnlyList<(string Path, int StartMs, string Text)> FindSpoken(string folderKey, IReadOnlyList<string> words, int most)
    {
        if (words.Count == 0)
            return [];
        var prefix = folderKey.TrimEnd('\\') + "\\";
        var where = string.Join(" AND ", words.Select((_, i) => $"instr(lower(t.text), $w{i}) > 0"));
        var values = new List<(string, object?)> { ("$prefix", prefix), ("$most", most) };
        values.AddRange(words.Select((w, i) => ($"$w{i}", (object?)w)));
        using var connection = Open();
        using var command = Command(connection, null,
            $"SELECT s.path, t.start_ms, t.text FROM transcripts t JOIN transcript_state s ON s.path_key = t.path_key " +
            $"WHERE substr(t.path_key, 1, length($prefix)) = $prefix AND {where} ORDER BY s.path_key, t.start_ms LIMIT $most;", [.. values]);
        using var reader = command.ExecuteReader();
        var hits = new List<(string, int, string)>();
        while (reader.Read())
            hits.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
        return hits;
    }

    private const string ForgetTranscript = "DELETE FROM transcripts WHERE path_key = $key; DELETE FROM transcript_state WHERE path_key = $key;";

    public IReadOnlyDictionary<string, TranscriptInfo> GetTranscribed() => ReadTranscribed(null).ToDictionary(t => t.Key, StringComparer.Ordinal);

    private List<TranscriptInfo> ReadTranscribed(string? key)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT path_key, path, size, modified_at, state, model, made_at, seconds FROM transcript_state WHERE $key IS NULL OR path_key = $key;", ("$key", key));
        using var reader = command.ExecuteReader();
        var found = new List<TranscriptInfo>();
        while (reader.Read())
            found.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), Enum.Parse<TextState>(reader.GetString(4)), reader.GetString(5),
                DateTime.Parse(reader.GetString(6), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind), reader.GetDouble(7)));
        return found;
    }

    /// <summary>
    /// 日本語にも英語にも見えない起こした文のキー: ハングルが入っているか、かなも英字も 1 つもない（日本語を韓国語などと取り違えて起こしたもの）。
    /// 英字だけのもの（英語の動画か、日本語を英語と取り違えたもの）と、文のないものは入れない。
    /// </summary>
    public HashSet<string> TranscriptsInWrongLanguage()
    {
        using var connection = Open();
        using var command = Command(connection, null,
            "SELECT path_key FROM transcripts GROUP BY path_key HAVING max(text GLOB '*[가-힣]*') = 1 OR (max(text GLOB '*[ぁ-ゖァ-ヺ]*') = 0 AND max(text GLOB '*[A-Za-z]*') = 0);");
        using var reader = command.ExecuteReader();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            keys.Add(reader.GetString(0));
        return keys;
    }

    /// <summary>起こした文（まだ起こしていなければ null）。</summary>
    public (TranscriptInfo Info, IReadOnlyList<SpokenLine> Lines)? GetTranscript(string key)
    {
        if (ReadTranscribed(key).FirstOrDefault() is not { } info)
            return null;
        using var connection = Open();
        using var command = Command(connection, null, "SELECT start_ms, end_ms, text, words FROM transcripts WHERE path_key = $key ORDER BY start_ms, rowid;", ("$key", key));
        using var reader = command.ExecuteReader();
        var lines = new List<SpokenLine>();
        while (reader.Read())
            lines.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return (info, lines);
    }

    public void SaveTranscript(TranscriptInfo info, IReadOnlyList<SpokenLine> lines)
    {
        using (var connection = Open())
        {
            using var transaction = connection.BeginTransaction();
            using (var state = Command(connection, transaction, ForgetTranscript + "INSERT INTO transcript_state VALUES ($key, $path, $size, $at, $state, $model, $made, $seconds);",
                       ("$key", info.Key), ("$path", info.Path), ("$size", info.Size), ("$at", info.ModifiedAt), ("$state", info.State.ToString()), ("$model", info.Model),
                       ("$made", info.MadeAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("$seconds", info.Seconds)))
                state.ExecuteNonQuery();
            using var insert = Command(connection, transaction, "INSERT INTO transcripts (path_key, start_ms, end_ms, text, words) VALUES ($key, $start, $end, $text, $words);",
                ("$key", info.Key), ("$start", 0), ("$end", 0), ("$text", ""), ("$words", null));
            foreach (var line in lines)
            {
                (insert.Parameters["$start"].Value, insert.Parameters["$end"].Value, insert.Parameters["$text"].Value) = (line.StartMs, line.EndMs, line.Text);
                insert.Parameters["$words"].Value = (object?)line.Words ?? DBNull.Value;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        SaveText(new(info.Key, info.Path, info.Size, info.ModifiedAt, info.State), lines.Select(l => (l.StartMs, l.Text)));
    }

    /// <summary>なくなったファイルの分を消す。</summary>
    public void ForgetTranscripts(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return;
        using (var connection = Open())
        {
            using var transaction = connection.BeginTransaction();
            foreach (var key in keys)
            {
                using var command = Command(connection, transaction, ForgetTranscript, ("$key", key));
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        ForgetTexts(keys);
    }

    /// <summary>話している中身は同じままファイルを変換した: 大きさと更新日時だけ合わせる（起こし直さない）。</summary>
    public void RestampTranscript(string key, long size, string modifiedAt)
    {
        using var connection = Open();
        using var command = Command(connection, null, "UPDATE transcript_state SET size = $size, modified_at = $at WHERE path_key = $key;", ("$key", key), ("$size", size), ("$at", modifiedAt));
        command.ExecuteNonQuery();
    }

    /// <summary>移した・名前を変えたファイルとフォルダーの文字と、調べた結果（画像の意味・写真の日時と場所・動画の長さ）を、新しい場所へ引き継ぐ（やり直すと長くかかるため）。</summary>
    public void RelocateTexts(IReadOnlyCollection<(string From, string To)> moves)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var defer = Command(connection, transaction, "PRAGMA defer_foreign_keys = ON;"))
            defer.ExecuteNonQuery();
        foreach (var (from, to) in moves)
        {
            var (fromKey, toKey) = (from.ToUpperInvariant(), to.ToUpperInvariant());
            // '\' の次の文字は ']' なので、フォルダーの中は from\ 以上 from] 未満
            const string Inside = "path_key = $fromKey OR (path_key >= $fromKey || '\\' AND path_key < $fromKey || ']')";
            const string NewKey = "path_key = $toKey || substr(path_key, length($fromKey) + 1)";
            const string NewPath = "path = $to || substr(path, length($fromKey) + 1)";
            if (string.Equals(fromKey, toKey, StringComparison.Ordinal))
                continue; // 大文字・小文字だけの違い
            // 移した先に前の文字が残っていたら（上書きしたファイル）、先に消す
            using var command = Command(connection, transaction, $"""
                CREATE TEMP TABLE IF NOT EXISTS taken (path_key TEXT PRIMARY KEY);
                DELETE FROM taken;
                INSERT OR IGNORE INTO taken SELECT $toKey || substr(path_key, length($fromKey) + 1) FROM text_index_state WHERE {Inside};
                INSERT OR IGNORE INTO taken SELECT $toKey || substr(path_key, length($fromKey) + 1) FROM transcript_state WHERE {Inside};
                DELETE FROM doc_text WHERE rowid IN (SELECT id FROM doc_page WHERE path_key IN (SELECT path_key FROM taken));
                DELETE FROM doc_page WHERE path_key IN (SELECT path_key FROM taken);
                DELETE FROM text_index_state WHERE path_key IN (SELECT path_key FROM taken);
                DELETE FROM transcripts WHERE path_key IN (SELECT path_key FROM taken);
                DELETE FROM transcript_state WHERE path_key IN (SELECT path_key FROM taken);
                UPDATE doc_page SET {NewKey} WHERE {Inside};
                UPDATE text_index_state SET {NewKey}, {NewPath} WHERE {Inside};
                UPDATE transcripts SET {NewKey} WHERE {Inside};
                UPDATE transcript_state SET {NewKey}, {NewPath} WHERE {Inside};
                UPDATE OR REPLACE clip_vectors SET {NewKey} WHERE {Inside};
                UPDATE OR REPLACE video_probe SET {NewKey} WHERE {Inside};
                DELETE FROM frame_vectors WHERE path_key IN (SELECT $toKey || substr(path_key, length($fromKey) + 1) FROM frame_vectors WHERE {Inside});
                UPDATE OR REPLACE frame_vectors SET {NewKey} WHERE {Inside};
                """, ("$fromKey", fromKey), ("$toKey", toKey), ("$to", to));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
