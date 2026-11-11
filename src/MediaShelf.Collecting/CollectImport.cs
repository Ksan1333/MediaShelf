using System.Globalization;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

/// <summary>取り込みの結果。表ごとの件数（元と取り込んだあと）と、作者の画像の数。</summary>
public sealed record CollectImportResult(bool Imported, string Message, IReadOnlyDictionary<string, (long Source, long Copied)> Counts, int Avatars)
{
    public bool CountsMatch => Counts.Values.All(c => c.Source == c.Copied);
}

/// <summary>
/// MediaPick のデータを MediaShelf へ取り込む（統合の段階2。2026-11-11）。
/// MediaPick の DB（%USERPROFILE%\.ksanhub\MediaPick\mediadesk.db）を、MediaShelf のデータ領域の collect.db へ写す。元の DB は消さない。
/// 作者の画像（creators フォルダー）も写す。サムネイル・キャッシュは作り直せるので写さない。ログイン状態（browser）と道具（tools）は段階3 で扱う。
/// MediaShelf の集める画面ができる（段階3）までは MediaPick を使い続けるので、MediaPick の DB が前に取り込んだときより新しければ取り込み直す。
/// MediaShelf が collect.db に書き始めたら（<see cref="OwnerKey"/> を付けたら）、もう取り込まない。
/// </summary>
public static class CollectImport
{
    /// <summary>MediaShelf での集めるの DB の名前。</summary>
    public const string FileName = "collect.db";

    /// <summary>MediaPick の DB の名前。</summary>
    public const string SourceFileName = "mediadesk.db";

    /// <summary>作者の画像のフォルダー（MediaPick のデータ領域と、MediaShelf の collect フォルダーの下）。</summary>
    public const string AvatarFolder = "creators";

    /// <summary>取り込んだときの写し（VACUUM INTO の結果）のハッシュ。</summary>
    public const string ImportedKey = "mediapick_imported";

    /// <summary>MediaShelf が collect.db を使い始めた印。付いていれば取り込み直さない。</summary>
    public const string OwnerKey = "collect_owner";

    /// <summary>件数を比べる表（MediaPick の表すべて）。</summary>
    public static readonly IReadOnlyList<string> Tables =
    [
        "meta", "item", "review_batch", "batch_item", "job", "asset", "playlist", "membership", "sync_run", "download_log",
        "download_queue", "download_unavailable", "playlist_meta", "creator", "creator_account", "creator_tag",
        "creator_account_removed", "item_account",
    ];

    /// <summary>MediaPick のデータ領域（%USERPROFILE%\.ksanhub\MediaPick）。</summary>
    public static string MediaPickFolder(string home) => DataFolder.NewPath(home);

    /// <summary>
    /// 要れば取り込む。<paramref name="sourceFolder"/> は MediaPick のデータ領域、<paramref name="dataFolder"/> は MediaShelf のデータ領域。
    /// 取り込まなかったときは Imported が false（MediaPick がない・前に取り込んだときから変わっていない・MediaShelf が使い始めた）。
    /// </summary>
    public static CollectImportResult Run(string sourceFolder, string dataFolder)
    {
        var source = Path.Combine(sourceFolder, SourceFileName);
        var target = Path.Combine(dataFolder, FileName);
        var empty = new Dictionary<string, (long, long)>();
        if (!File.Exists(source))
            return new(false, "MediaPick のデータはありません", empty, 0);
        string? imported = null;
        if (File.Exists(target))
        {
            (var owner, imported) = ReadMarks(target);
            if (owner is not null)
                return new(false, "集めるのデータは MediaShelf で使っています（取り込み直しません）", empty, 0);
        }

        Directory.CreateDirectory(dataFolder);
        var temp = target + ".importing";
        DeleteDb(temp);
        try
        {
            // VACUUM INTO は読み取りのつなぎで、書きかけ（WAL）も含めた 1 時点の写しを作る。MediaPick が動いていてもよい。
            // 写したあと元と件数を比べ、写している間に MediaPick が書き足して合わなければ、写し直す（3 回まで）
            var counts = new Dictionary<string, (long Source, long Copied)>();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                DeleteDb(temp);
                using (var c = OpenReadOnly(source))
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "VACUUM INTO $t";
                    cmd.Parameters.AddWithValue("$t", temp);
                    cmd.ExecuteNonQuery();
                }
                using (var src = OpenReadOnly(source))
                using (var copy = OpenReadOnly(temp))
                {
                    foreach (var table in Tables)
                        counts[table] = (Count(src, table), Count(copy, table));
                }
                if (counts.Values.All(c => c.Source == c.Copied))
                    break;
            }
            // 前に取り込んだ写しと中身が同じなら、取り込み直さない。変わったかは写しのハッシュで比べる
            // （更新日時は、読むだけ・つなぎを閉じるだけでも変わるので当てにならない）
            var hash = Hash(temp);
            if (hash == imported)
            {
                DeleteDb(temp);
                return new(false, "MediaPick のデータは取り込み済みです", empty, 0);
            }
            // MediaShelf の作り（足した列など）にそろえ、取り込んだ印を付ける
            _ = new Store(temp);
            SqliteConnection.ClearAllPools();
            // 印は自分のつなぎで書き、書きかけ（-wal）を本体へ書き戻してから動かす（本体だけ動かして印が消えないように）
            using (var copied = Open(temp))
            {
                using (var cmd = copied.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value;"
                        + "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;";
                    cmd.Parameters.AddWithValue("$k", ImportedKey);
                    cmd.Parameters.AddWithValue("$v", hash);
                    cmd.ExecuteNonQuery();
                }
                foreach (var table in Tables)
                    counts[table] = (counts[table].Source + (table == "meta" ? 1 : 0), Count(copied, table));
            }
            var avatars = CopyAvatars(Path.Combine(sourceFolder, AvatarFolder), Path.Combine(dataFolder, "collect", AvatarFolder));
            DeleteDb(target);
            File.Move(temp, target);
            var result = new CollectImportResult(true, "", counts, avatars);
            return result with
            {
                Message = result.CountsMatch
                    ? $"MediaPick のデータを取り込みました（作者 {counts["creator"].Copied:N0} 人、保存済み {counts["asset"].Copied:N0} 件）"
                    : "MediaPick のデータを取り込みましたが、件数が合いません",
            };
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            SqliteConnection.ClearAllPools();
            DeleteDb(temp);
            return new(false, $"MediaPick のデータを取り込めませんでした: {ex.Message}", empty, 0);
        }
    }

    /// <summary>MediaShelf が collect.db を使い始めた印を付ける（段階3 の集める画面で書き始めるとき）。</summary>
    public static void MarkOwned(Store store) => store.SetSetting(OwnerKey, "MediaShelf");

    /// <summary>
    /// 写しのハッシュ。先頭 100 バイト（SQLite のファイルの見出し）は比べない。見出しには、元の DB を書き戻した回数
    /// （file change counter など）が入り、中身が同じでも変わるため。
    /// </summary>
    static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        stream.Seek(Math.Min(100, stream.Length), SeekOrigin.Begin);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    static (string? Owner, string? Imported) ReadMarks(string db)
    {
        try
        {
            using var c = OpenReadOnly(db);
            string? Get(string key)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key=$k";
                cmd.Parameters.AddWithValue("$k", key);
                return cmd.ExecuteScalar() as string;
            }
            return (Get(OwnerKey), Get(ImportedKey));
        }
        catch (SqliteException)
        {
            return (null, null); // 壊れていれば取り込み直す
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    static SqliteConnection OpenReadOnly(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    static SqliteConnection Open(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    static long Count(SqliteConnection c, string table)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM \"{table}\"";
        try { return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture); }
        catch (SqliteException) { return 0; } // 古い MediaPick でまだない表
    }

    static void DeleteDb(string path)
    {
        foreach (var p in new[] { path, path + "-wal", path + "-shm" })
            if (File.Exists(p))
                File.Delete(p);
    }

    /// <summary>作者の画像を写す（同じ名前で同じ大きさのものは写し直さない）。写した数を返す。</summary>
    static int CopyAvatars(string from, string to)
    {
        if (!Directory.Exists(from))
            return 0;
        Directory.CreateDirectory(to);
        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var dest = Path.Combine(to, Path.GetFileName(file));
            if (File.Exists(dest) && new FileInfo(dest).Length == new FileInfo(file).Length)
                continue;
            try
            {
                File.Copy(file, dest, overwrite: true);
                copied++;
            }
            catch (IOException) { } // 使用中の画像は次の取り込みで
        }
        return copied;
    }
}
