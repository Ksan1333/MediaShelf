using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaShelf.Remote.Data;

/// <summary>
/// SQLite の C の API を直接呼ぶ、いちばん小さな包み。NuGet の Microsoft.Data.Sqlite を使わずに、
/// remote.db（端末・公開フォルダー・受信の途中・転送履歴）を読み書きするためのもの。
/// 使う SQLite は、見つかった順に：e_sqlite3（MediaShelf に同梱。Microsoft.Data.Sqlite のもの）→ winsqlite3（Windows 10 以降に入っている）
/// → libsqlite3（Linux。テストと開発用）。
/// </summary>
internal static class Sqlite3
{
    private const string Lib = "sqlite3";
    public const int OK = 0, ROW = 100, DONE = 101;
    public const int OPEN_READWRITE = 0x2, OPEN_CREATE = 0x4, OPEN_FULLMUTEX = 0x10000;
    public const int INTEGER = 1, FLOAT = 2, TEXT = 3, BLOB = 4, NULL = 5;
    private static readonly IntPtr Transient = new(-1);

    static Sqlite3()
    {
        NativeLibrary.SetDllImportResolver(typeof(Sqlite3).Assembly, Resolve);
    }

    /// <summary>読み込めるか確かめる（読み込めなければ例外）。</summary>
    public static void EnsureLoaded() => _ = libversion_number();

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        string[] candidates = OperatingSystem.IsWindows()
            ? ["e_sqlite3", "winsqlite3"]
            : OperatingSystem.IsMacOS() ? ["libsqlite3.dylib", "e_sqlite3"] : ["libsqlite3.so.0", "libsqlite3.so", "e_sqlite3"];
        foreach (var c in candidates)
        {
            if (NativeLibrary.TryLoad(c, assembly, path, out var h)) return h;
        }
        throw new DllNotFoundException("SQLite が見つかりません（e_sqlite3・winsqlite3・libsqlite3 のどれもありません）");
    }

    [DllImport(Lib, EntryPoint = "sqlite3_libversion_number")] public static extern int libversion_number();
    [DllImport(Lib, EntryPoint = "sqlite3_open_v2")] private static extern int open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib, EntryPoint = "sqlite3_close_v2")] public static extern int close_v2(IntPtr db);
    [DllImport(Lib, EntryPoint = "sqlite3_errmsg")] private static extern IntPtr errmsg_raw(IntPtr db);
    [DllImport(Lib, EntryPoint = "sqlite3_busy_timeout")] public static extern int busy_timeout(IntPtr db, int ms);
    [DllImport(Lib, EntryPoint = "sqlite3_prepare_v2")] private static extern int prepare_v2(IntPtr db, byte[] sql, int nbyte, out IntPtr stmt, out IntPtr tail);
    [DllImport(Lib, EntryPoint = "sqlite3_step")] public static extern int step(IntPtr stmt);
    [DllImport(Lib, EntryPoint = "sqlite3_finalize")] public static extern int finalize(IntPtr stmt);
    [DllImport(Lib, EntryPoint = "sqlite3_bind_int64")] public static extern int bind_int64(IntPtr stmt, int index, long value);
    [DllImport(Lib, EntryPoint = "sqlite3_bind_double")] public static extern int bind_double(IntPtr stmt, int index, double value);
    [DllImport(Lib, EntryPoint = "sqlite3_bind_null")] public static extern int bind_null(IntPtr stmt, int index);
    [DllImport(Lib, EntryPoint = "sqlite3_bind_text")] private static extern int bind_text_raw(IntPtr stmt, int index, byte[] value, int n, IntPtr destructor);
    [DllImport(Lib, EntryPoint = "sqlite3_bind_blob")] private static extern int bind_blob_raw(IntPtr stmt, int index, byte[] value, int n, IntPtr destructor);
    [DllImport(Lib, EntryPoint = "sqlite3_column_count")] public static extern int column_count(IntPtr stmt);
    [DllImport(Lib, EntryPoint = "sqlite3_column_type")] public static extern int column_type(IntPtr stmt, int col);
    [DllImport(Lib, EntryPoint = "sqlite3_column_int64")] public static extern long column_int64(IntPtr stmt, int col);
    [DllImport(Lib, EntryPoint = "sqlite3_column_double")] public static extern double column_double(IntPtr stmt, int col);
    [DllImport(Lib, EntryPoint = "sqlite3_column_text")] private static extern IntPtr column_text_raw(IntPtr stmt, int col);
    [DllImport(Lib, EntryPoint = "sqlite3_column_bytes")] private static extern int column_bytes(IntPtr stmt, int col);
    [DllImport(Lib, EntryPoint = "sqlite3_column_blob")] private static extern IntPtr column_blob_raw(IntPtr stmt, int col);
    [DllImport(Lib, EntryPoint = "sqlite3_last_insert_rowid")] public static extern long last_insert_rowid(IntPtr db);
    [DllImport(Lib, EntryPoint = "sqlite3_changes")] public static extern int changes(IntPtr db);

    private static byte[] Z(string s)
    {
        var n = Encoding.UTF8.GetByteCount(s);
        var b = new byte[n + 1];
        Encoding.UTF8.GetBytes(s, b);
        return b;
    }

    public static int open(string path, out IntPtr db, int flags) => open_v2(Z(path), out db, flags, IntPtr.Zero);
    public static string errmsg(IntPtr db) => Marshal.PtrToStringUTF8(errmsg_raw(db)) ?? "";
    public static int prepare(IntPtr db, string sql, out IntPtr stmt) => prepare_v2(db, Z(sql), -1, out stmt, out _);

    public static int bind_text(IntPtr stmt, int index, string value)
    {
        var b = Encoding.UTF8.GetBytes(value);
        return bind_text_raw(stmt, index, b, b.Length, Transient);
    }

    public static int bind_blob(IntPtr stmt, int index, byte[] value) => bind_blob_raw(stmt, index, value, value.Length, Transient);

    public static string? column_text(IntPtr stmt, int col)
    {
        var p = column_text_raw(stmt, col);
        if (p == IntPtr.Zero) return null;
        var n = column_bytes(stmt, col);
        return Marshal.PtrToStringUTF8(p, n);
    }

    public static byte[]? column_blob(IntPtr stmt, int col)
    {
        var p = column_blob_raw(stmt, col);
        var n = column_bytes(stmt, col);
        if (p == IntPtr.Zero) return n == 0 ? [] : null;
        var b = new byte[n];
        Marshal.Copy(p, b, 0, n);
        return b;
    }
}

public sealed class SqliteError(string message) : Exception(message);

/// <summary>1 行の値を読む。</summary>
public readonly struct SqlRow(IntPtr stmt)
{
    public bool IsNull(int i) => Sqlite3.column_type(stmt, i) == Sqlite3.NULL;
    public long Long(int i) => Sqlite3.column_int64(stmt, i);
    public long? LongOrNull(int i) => IsNull(i) ? null : Sqlite3.column_int64(stmt, i);
    public bool Bool(int i) => Sqlite3.column_int64(stmt, i) != 0;
    public double Double(int i) => Sqlite3.column_double(stmt, i);
    public string Text(int i) => Sqlite3.column_text(stmt, i) ?? "";
    public string? TextOrNull(int i) => IsNull(i) ? null : Sqlite3.column_text(stmt, i);
    public byte[]? Blob(int i) => IsNull(i) ? null : Sqlite3.column_blob(stmt, i);
}

/// <summary>
/// 1 つの SQLite の接続。同時に 1 つの処理だけが使う（中で lock する）。値は ? の位置で渡す
/// （long・int・bool・string・double・byte[]・null）。
/// </summary>
public sealed class SqliteConnection : IDisposable
{
    private IntPtr _db;
    private readonly object _lock = new();   // Insert の中で Execute を呼ぶので、入れ子にできる Monitor を使う

    public SqliteConnection(string path)
    {
        Sqlite3.EnsureLoaded();
        var rc = Sqlite3.open(path, out _db, Sqlite3.OPEN_READWRITE | Sqlite3.OPEN_CREATE | Sqlite3.OPEN_FULLMUTEX);
        if (rc != Sqlite3.OK)
        {
            var msg = _db != IntPtr.Zero ? Sqlite3.errmsg(_db) : $"コード {rc}";
            if (_db != IntPtr.Zero) Sqlite3.close_v2(_db);
            throw new SqliteError($"DB を開けません（{path}）: {msg}");
        }
        Sqlite3.busy_timeout(_db, 5000);
    }

    public static int Version => Sqlite3.libversion_number();

    private IntPtr Prepare(string sql, object?[] args)
    {
        if (Sqlite3.prepare(_db, sql, out var stmt) != Sqlite3.OK) throw new SqliteError($"{Sqlite3.errmsg(_db)}（{sql}）");
        for (var i = 0; i < args.Length; i++)
        {
            var rc = args[i] switch
            {
                null => Sqlite3.bind_null(stmt, i + 1),
                long l => Sqlite3.bind_int64(stmt, i + 1, l),
                int n => Sqlite3.bind_int64(stmt, i + 1, n),
                bool b => Sqlite3.bind_int64(stmt, i + 1, b ? 1 : 0),
                double d => Sqlite3.bind_double(stmt, i + 1, d),
                string s => Sqlite3.bind_text(stmt, i + 1, s),
                byte[] bytes => Sqlite3.bind_blob(stmt, i + 1, bytes),
                _ => throw new ArgumentException($"SQLite に渡せない値です: {args[i]!.GetType().Name}"),
            };
            if (rc != Sqlite3.OK)
            {
                Sqlite3.finalize(stmt);
                throw new SqliteError(Sqlite3.errmsg(_db));
            }
        }
        return stmt;
    }

    /// <summary>行を返さない文。変わった行の数を返す。</summary>
    public int Execute(string sql, params object?[] args)
    {
        lock (_lock)
        {
            var stmt = Prepare(sql, args);
            try
            {
                int rc;
                while ((rc = Sqlite3.step(stmt)) == Sqlite3.ROW) { }
                if (rc != Sqlite3.DONE) throw new SqliteError($"{Sqlite3.errmsg(_db)}（{sql}）");
                return Sqlite3.changes(_db);
            }
            finally { Sqlite3.finalize(stmt); }
        }
    }

    /// <summary>work の中の書き込みを 1 つにまとめる（たくさん書くときに速い。途中で失敗したら全部なかったことにする）。</summary>
    public void InTransaction(Action work)
    {
        lock (_lock)
        {
            Execute("BEGIN");
            try
            {
                work();
                Execute("COMMIT");
            }
            catch
            {
                try { Execute("ROLLBACK"); } catch (SqliteError) { /* もう戻っている */ }
                throw;
            }
        }
    }

    /// <summary>セミコロンで区切った複数の文（スキーマ）。値は渡せない。</summary>
    public void ExecuteBatch(string sql)
    {
        foreach (var part in sql.Split(';'))
        {
            if (!string.IsNullOrWhiteSpace(part)) Execute(part);
        }
    }

    public List<T> Query<T>(string sql, Func<SqlRow, T> map, params object?[] args)
    {
        lock (_lock)
        {
            var stmt = Prepare(sql, args);
            try
            {
                var list = new List<T>();
                int rc;
                while ((rc = Sqlite3.step(stmt)) == Sqlite3.ROW) list.Add(map(new SqlRow(stmt)));
                if (rc != Sqlite3.DONE) throw new SqliteError($"{Sqlite3.errmsg(_db)}（{sql}）");
                return list;
            }
            finally { Sqlite3.finalize(stmt); }
        }
    }

    public T? QueryFirst<T>(string sql, Func<SqlRow, T> map, params object?[] args) where T : class
        => Query(sql, map, args).FirstOrDefault();

    public long Scalar(string sql, params object?[] args) => Query(sql, r => r.Long(0), args).FirstOrDefault();

    /// <summary>INSERT して、入れた行の rowid を返す（同じ lock の中で読む）。</summary>
    public long Insert(string sql, params object?[] args)
    {
        lock (_lock)
        {
            Execute(sql, args);
            return Sqlite3.last_insert_rowid(_db);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_db == IntPtr.Zero) return;
            Sqlite3.close_v2(_db);
            _db = IntPtr.Zero;
        }
    }
}
