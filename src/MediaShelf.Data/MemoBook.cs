using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>控えの中で、ファイルを見分けるためのもの（名前を変えても、同じドライブの中で移しても変わらない）。</summary>
/// <param name="Size">大きさ（フォルダーは -1）。</param>
/// <param name="Modified">更新日時（フォルダーは、中身が変わるたびに動くので、作った日時）。</param>
/// <param name="Created">作った日時。</param>
public readonly record struct MemoFileId(long Size, long Modified, long Created)
{
    /// <summary>そこにあるファイルかフォルダー。なければ null。</summary>
    public static MemoFileId? Of(string path)
    {
        if (new FileInfo(path) is { Exists: true } file)
            return new(file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks);
        return new DirectoryInfo(path) is { Exists: true } folder ? new(-1, folder.CreationTimeUtc.Ticks, folder.CreationTimeUtc.Ticks) : null;
    }
}

/// <summary>
/// ファイルのメモの控え（ADR 0028）: 名前付きストリームのないドライブ（exFAT など）で、ドライブの直下に置く 1 つのファイル（SQLite）。
/// 場所は、ドライブの直下からの相対パスで覚える（ドライブ名が変わっても読める）。
/// 書くものはためておき、<see cref="Flush"/> か、書くのが途切れたときに、まとめて書いて閉じる（ドライブを外せるように、開いたままにしない）。
/// </summary>
public sealed class MemoBook : IDisposable
{
    private const int Corrupt = 11, NotADatabase = 26;

    /// <summary>これだけたまったら書く。</summary>
    private const int Batch = 1000;

    /// <summary>これだけ使わなければ、書いて閉じる。</summary>
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(3);

    private readonly string _folder, _path, _connectionString;
    private readonly Dictionary<string, (string Text, MemoFileId Id)> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();
    private readonly Timer _idle;
    private SqliteConnection? _connection;
    private IOException? _failure;

    /// <param name="folder">控えを置くフォルダー（ドライブの直下）。</param>
    public MemoBook(string folder)
    {
        _folder = folder;
        _path = Path.Combine(folder, MemoBookFile.Name);
        // journal_mode は既定（DELETE）のまま: 使い終われば、ファイルは 1 つだけになる
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false, DefaultTimeout = 30 }.ToString();
        _idle = new(_ => WhenIdle());
    }

    /// <summary>
    /// そのファイルのメモ。同じ場所に別のファイルが置かれていたら、その人のものではないので返さない。
    /// 場所が合わなければ（エクスプローラーで移した・名前を変えた）、大きさと更新日時と拡張子の同じものから。違うメモが 2 つあれば決めない。
    /// </summary>
    public string? Read(string relative, MemoFileId id)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(relative, out var waiting))
                return IsSame(waiting.Id, id) ? waiting.Text : null;
            if (_connection is null && !File.Exists(_path))
                return null;
            return Guard(() =>
            {
                var connection = Open();
                if (At(connection, relative) is { } here && IsSame(here.Id, id))
                    return here.Text;
                using var same = connection.CreateCommand();
                same.CommandText = "SELECT path, text FROM memos WHERE size = $size AND modified = $modified LIMIT 50;";
                same.Parameters.AddWithValue("$size", id.Size);
                same.Parameters.AddWithValue("$modified", id.Modified);
                using var others = same.ExecuteReader();
                string? found = null;
                while (others.Read())
                {
                    if (id.Size >= 0 && !Path.GetExtension(others.GetString(0)).Equals(Path.GetExtension(relative), StringComparison.OrdinalIgnoreCase))
                        continue;
                    var text = others.GetString(1);
                    if (found is not null && found != text)
                        return null;
                    found = text;
                }
                return found;
            });
        }
    }

    /// <summary>その場所の控えが、今のファイルのものか。</summary>
    public bool Has(string relative, MemoFileId id)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(relative, out var waiting))
                return waiting.Id == id;
            return (_connection is not null || File.Exists(_path)) && Guard(() => At(Open(), relative)?.Id == id);
        }
    }

    private static (string Text, MemoFileId Id)? At(SqliteConnection connection, string relative)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT text, size, modified, created FROM memos WHERE path = $path;";
        command.Parameters.AddWithValue("$path", relative);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), new(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3))) : null;
    }

    public void Write(string relative, MemoFileId id, string text)
    {
        lock (_lock)
        {
            if (_failure is { } failed)
                throw new IOException(failed.Message, failed); // 書けないと分かっている（Flush で知らせるまで）
            _pending[relative] = (text, id);
            if (_pending.Count >= Batch)
                Save();
            _idle.Change(Idle, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>ためた分を書いて閉じる。前に書けなかったものがあれば、ここで知らせる。</summary>
    public void Flush()
    {
        lock (_lock)
        {
            try
            {
                if (_failure is null)
                    Save();
                if (_failure is { } failed)
                    throw new IOException(failed.Message, failed);
            }
            finally
            {
                _failure = null;
                Close();
            }
        }
    }

    public void Dispose()
    {
        try { Flush(); }
        catch (IOException) { }
        _idle.Dispose();
    }

    private void WhenIdle()
    {
        lock (_lock)
        {
            try { Save(); }
            catch (IOException) { } // _failure に残り、次の Flush で知らせる
            Close();
        }
    }

    /// <summary>同じファイルか: 大きさと更新日時が同じか、作った日時が同じ（中身を直した）。</summary>
    private static bool IsSame(MemoFileId a, MemoFileId b) =>
        a.Size < 0 == b.Size < 0 && (a.Size == b.Size && a.Modified == b.Modified || a.Created == b.Created);

    private void Save()
    {
        if (_pending.Count == 0)
            return;
        try
        {
            Guard(() =>
            {
                var connection = Open();
                using var transaction = connection.BeginTransaction();
                using var put = Command("INSERT OR REPLACE INTO memos (path, text, size, modified, created) VALUES ($path, $text, $size, $modified, $created);", "$path", "$text", "$size", "$modified", "$created");
                using var same = Command("SELECT path FROM memos WHERE size = $size AND modified = $modified AND path <> $path;", "$size", "$modified", "$path");
                using var remove = Command("DELETE FROM memos WHERE path = $path;", "$path");
                foreach (var (path, (text, id)) in _pending)
                {
                    Set(put, path, text, id.Size, id.Modified, id.Created);
                    put.ExecuteNonQuery();
                    // 移す前・名前を変える前の場所の控えは消す
                    Set(same, id.Size, id.Modified, path);
                    var old = new List<string>();
                    using (var reader = same.ExecuteReader())
                        while (reader.Read())
                            old.Add(reader.GetString(0));
                    foreach (var gone in old.Where(o => !Path.Exists(Path.Combine(_folder, o))))
                    {
                        Set(remove, gone);
                        remove.ExecuteNonQuery();
                    }
                }
                transaction.Commit();
                return true;

                SqliteCommand Command(string sql, params string[] names)
                {
                    var command = connection.CreateCommand();
                    (command.Transaction, command.CommandText) = (transaction, sql);
                    foreach (var name in names)
                        command.Parameters.Add(new SqliteParameter { ParameterName = name });
                    return command;
                }

                static void Set(SqliteCommand command, params object[] values)
                {
                    for (var i = 0; i < values.Length; i++)
                        command.Parameters[i].Value = values[i];
                }
            });
        }
        catch (IOException ex)
        {
            _failure = ex;
            throw;
        }
        finally
        {
            _pending.Clear();
        }
    }

    private SqliteConnection Open()
    {
        _idle.Change(Idle, Timeout.InfiniteTimeSpan);
        return _connection ??= SqliteOpening.Open(_connectionString, """
            CREATE TABLE IF NOT EXISTS memos (
                path TEXT PRIMARY KEY COLLATE NOCASE, text TEXT NOT NULL, size INTEGER NOT NULL, modified INTEGER NOT NULL, created INTEGER NOT NULL) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS memos_file ON memos (size, modified);
            """);
    }

    private void Close()
    {
        _connection?.Dispose();
        _connection = null;
    }

    private T Guard<T>(Func<T> use)
    {
        try
        {
            return use();
        }
        catch (SqliteException ex)
        {
            Close();
            throw new IOException(ex.SqliteErrorCode is Corrupt or NotADatabase
                ? $"メモの控え（{_path}）が壊れています。名前を変えるか消すと、次に書くときに作り直します"
                : $"メモの控え（{_path}）を読み書きできません（{ex.Message}）", ex);
        }
    }
}
