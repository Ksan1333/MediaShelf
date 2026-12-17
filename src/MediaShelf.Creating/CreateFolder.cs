using Microsoft.Data.Sqlite;

namespace MediaShelf.Creating;

/// <summary>
/// 「作る」のデータの置き場（kiln.db・生成した画像と動画・ComfyUI）。MediaShelf のデータの中（&lt;.ksanhub&gt;\MediaShelf\create）に置く。
/// 4.0.0 までは、統合前の Kiln と同じ &lt;.ksanhub&gt;\Kiln だった。そこにあれば、起動時にフォルダーごと移す（同じドライブなので名前を変えるだけ）。
/// 使用中などで移せなければ、今回は前の場所を使い、次に開いたときにまた試す。
/// </summary>
public static class CreateFolder
{
    /// <summary>MediaShelf のデータの中での名前（<c>DataMirror</c> は、ここを写さない）。</summary>
    public const string Name = "create";

    public static string NewPath(string ksanHome) => Path.Combine(ksanHome, "MediaShelf", Name);

    public static string OldPath(string ksanHome) => Path.Combine(ksanHome, "Kiln");

    /// <summary>今使う場所（移さない）。</summary>
    public static string Current(string ksanHome) =>
        !Directory.Exists(NewPath(ksanHome)) && Directory.Exists(OldPath(ksanHome)) ? OldPath(ksanHome) : NewPath(ksanHome);

    /// <summary>
    /// 前の場所にあれば移し、記録に残った前の場所の絶対パスを直す（前に取ったバックアップを戻したあとも、ここで直る）。移したら true。
    /// 記録を直せなければ、移したフォルダーを元に戻す。
    /// </summary>
    public static bool Prepare(string ksanHome)
    {
        var (from, to) = (OldPath(ksanHome), NewPath(ksanHome));
        var moved = false;
        // MediaShelf のデータがまだ前の場所にあるとき（移せなかった回）は、ここで新しいフォルダーを作らない（作ると、次から本体が移らなくなる）
        if (!Directory.Exists(to) && Directory.Exists(from) && Directory.Exists(Path.GetDirectoryName(to)))
        {
            try { Directory.Move(from, to); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            moved = true;
        }
        try
        {
            RepairPaths(ksanHome);
            return moved;
        }
        catch (SqliteException)
        {
            if (moved)
            {
                try { Directory.Move(to, from); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 戻せなければ新しい場所のまま。次の起動でまた直す
            }
            return false;
        }
    }

    /// <summary>新しい場所の kiln.db に残った、前の場所の絶対パスを直す（そのままの文字と、JSON の中の両方）。直した数を返す。</summary>
    public static int RepairPaths(string ksanHome)
    {
        var (from, to) = (OldPath(ksanHome), NewPath(ksanHome));
        var file = Path.Combine(to, "kiln.db");
        if (!File.Exists(file)) return 0;
        static string Json(string path) => path.Replace(@"\", @"\\", StringComparison.Ordinal);

        // フォルダーを元に戻せるように、つながりを残さない
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 5 }.ToString());
        db.Open();
        var columns = new List<(string Table, string Column)>();
        using (var list = db.CreateCommand())
        {
            list.CommandText = """
                SELECT t.name, c.name FROM sqlite_master t, pragma_table_info(t.name) c
                WHERE t.type = 'table' AND t.name NOT LIKE 'sqlite~_%' ESCAPE '~' AND t.sql NOT LIKE 'CREATE VIRTUAL%' AND upper(c.type) LIKE '%TEXT%'
                """;
            using var r = list.ExecuteReader();
            while (r.Read()) columns.Add((r.GetString(0), r.GetString(1)));
        }

        static string Q(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        const string Plain = "({0} LIKE @oldLike ESCAPE '~' AND substr({0}, length(@old) + 1, 1) IN ('', '\\'))";
        const string InJson = "instr({0}, @oldJson) > 0";
        int Run(SqliteTransaction? t, string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = t;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@old", from);
            cmd.Parameters.AddWithValue("@oldLike", from.Replace("~", "~~", StringComparison.Ordinal).Replace("_", "~_", StringComparison.Ordinal).Replace("%", "~%", StringComparison.Ordinal) + "%");
            cmd.Parameters.AddWithValue("@new", to);
            cmd.Parameters.AddWithValue("@oldJson", Json(from));
            cmd.Parameters.AddWithValue("@newJson", Json(to));
            return sql.StartsWith("SELECT", StringComparison.Ordinal) ? Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) : cmd.ExecuteNonQuery();
        }

        // ふだんは直すものがない。書き込みの鍵を取らずに、表ごとに 1 回だけ読んで確かめる（起動のたびに通る）
        var found = columns.GroupBy(c => c.Table).Where(g => Run(null, $"SELECT EXISTS(SELECT 1 FROM {Q(g.Key)} WHERE "
            + string.Join(" OR ", g.Select(c => string.Format(null, Plain, Q(c.Column)) + " OR " + string.Format(null, InJson, Q(c.Column)))) + ")") == 1)
            .SelectMany(g => g).ToList();
        if (found.Count == 0) return 0;

        using var tx = db.BeginTransaction(deferred: false);
        var n = 0;
        foreach (var (table, column) in found)
        {
            var (t, c) = (Q(table), Q(column));
            n += Run(tx, $"UPDATE {t} SET {c} = @new || substr({c}, length(@old) + 1) WHERE " + string.Format(null, Plain, c));
            n += Run(tx, $$"""UPDATE {{t}} SET {{c}} = replace(replace({{c}}, @oldJson || '\\', @newJson || '\\'), @oldJson || '"', @newJson || '"') WHERE """ + string.Format(null, InJson, c));
        }
        tx.Commit();
        return n;
    }
}
