namespace MediaShelf.Remote.Data;

public sealed record RemoteRoot(long Id, string Name, string Path, bool Writable)
{
    /// <summary>いちばん上で開けるファイルの名前（整理のファイルの束の作品。隣の作品は開けない）。null なら全部。</summary>
    public IReadOnlySet<string>? Only { get; init; }

    /// <summary>見せないファイル・フォルダー（鍵付きのコレクションの作品。<see cref="RemoteOptions.Hidden"/>）。</summary>
    public Func<Func<string, bool>>? Hidden { get; init; }

    /// <summary>実在するファイル・フォルダーを開くときのパス。このフォルダーの外・見せないもの・Only にないものは断る。</summary>
    public string Resolve(string rel)
    {
        if (Only is not null && !Only.Contains(rel)) throw new Files.RemotePathException(Files.PathErrorKind.NotFound);
        var path = Files.RemotePaths.ResolveExisting(Path, rel);
        return Hidden?.Invoke()(path) == true ? throw new Files.RemotePathException(Files.PathErrorKind.NotFound) : path;
    }
}

public sealed record RemoteDevice(long Id, string Name, long CreatedAt, long? LastSeen, bool Revoked);

public sealed record CacheRow(long Size, long Mtime, long? Taken, string? TakenSrc, string? Sha256);

public sealed record UploadRow(string Id, long DeviceId, long RootId, string Dir, string Name, long Size, string Sha256, long Modified, long? Taken, long CreatedAt);

public sealed record HistoryRow(long Id, long At, string? DeviceName, string Direction, string Name, string? Rel, long? RootId, string Status, string? Detail);

public sealed record NewHistory(long? DeviceId, string? DeviceName, string Direction, string Name, string? Rel, long? RootId, string Status, string? Detail);

/// <summary>
/// remote.db（設計書 3.2）。ファイルの本体はフォルダーにそのまま置き、DB には公開フォルダー・端末・日時のキャッシュ・
/// 受信中のファイル・転送履歴だけを入れる。日時のキャッシュは「サイズと更新日時が同じとき」だけ使う
/// （正はファイルシステム。エクスプローラーで動かしても食い違わない）。MediaRelay の mediarelay.db と同じ形。
/// </summary>
public sealed class RemoteDb : IDisposable
{
    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS roots(
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            path TEXT NOT NULL UNIQUE,
            writable INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS devices(
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            token_hash TEXT NOT NULL UNIQUE,
            created_at INTEGER NOT NULL,
            last_seen INTEGER,
            revoked INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS media_cache(
            root_id INTEGER NOT NULL,
            rel TEXT NOT NULL,
            size INTEGER NOT NULL,
            mtime INTEGER NOT NULL,
            taken INTEGER,
            taken_src TEXT,
            sha256 TEXT,
            PRIMARY KEY(root_id, rel)
        );
        CREATE TABLE IF NOT EXISTS uploads(
            id TEXT PRIMARY KEY,
            device_id INTEGER NOT NULL,
            root_id INTEGER NOT NULL,
            dir TEXT NOT NULL,
            name TEXT NOT NULL,
            size INTEGER NOT NULL,
            sha256 TEXT NOT NULL,
            modified INTEGER NOT NULL,
            taken INTEGER,
            created_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS history(
            id INTEGER PRIMARY KEY,
            at INTEGER NOT NULL,
            device_id INTEGER,
            device_name TEXT,
            direction TEXT NOT NULL,
            name TEXT NOT NULL,
            rel TEXT,
            root_id INTEGER,
            status TEXT NOT NULL,
            detail TEXT
        );
        CREATE INDEX IF NOT EXISTS history_at ON history(at DESC);
        CREATE TABLE IF NOT EXISTS removed_roots(
            id INTEGER PRIMARY KEY
        )
        """;

    private readonly SqliteConnection _c;

    private RemoteDb(SqliteConnection c)
    {
        _c = c;
        _c.Query("PRAGMA journal_mode=WAL", r => r.Text(0));
        _c.ExecuteBatch(Schema);
    }

    public static RemoteDb Open(string path) => new(new SqliteConnection(path));

    public static RemoteDb OpenInMemory() => new(new SqliteConnection(":memory:"));

    public void Dispose() => _c.Dispose();

    // ---- 公開フォルダー ----

    private static RemoteRoot RootOf(SqlRow r) => new(r.Long(0), r.Text(1), r.Text(2), r.Bool(3));

    public List<RemoteRoot> Roots() => _c.Query("SELECT id, name, path, writable FROM roots ORDER BY id", RootOf);

    public RemoteRoot? Root(long id) => _c.QueryFirst("SELECT id, name, path, writable FROM roots WHERE id = ?", RootOf, id);

    /// <summary>
    /// 公開する。外したフォルダーの番号は使い回さない（スマホは、保存したファイル・続きの位置を「番号とパス」で覚えているので、
    /// 使い回すと、前のフォルダーの同じ名前のファイルと取り違える）。
    /// </summary>
    public long AddRoot(string name, string path, bool writable)
        => _c.Insert("""
            INSERT INTO roots(id, name, path, writable, created_at) VALUES (
                1 + MAX((SELECT IFNULL(MAX(id), 0) FROM roots), (SELECT IFNULL(MAX(id), 0) FROM removed_roots), (SELECT IFNULL(MAX(root_id), 0) FROM history)),
                ?, ?, ?, ?)
            """, name, path, writable, NowMs());

    public bool UpdateRoot(long id, string? name, bool? writable)
    {
        var n = 0;
        if (name is not null) n += _c.Execute("UPDATE roots SET name = ? WHERE id = ?", name, id);
        if (writable is bool w) n += _c.Execute("UPDATE roots SET writable = ? WHERE id = ?", w, id);
        return n > 0;
    }

    public bool RemoveRoot(long id)
    {
        _c.Execute("DELETE FROM media_cache WHERE root_id = ?", id);
        _c.Execute("DELETE FROM uploads WHERE root_id = ?", id);
        if (_c.Execute("DELETE FROM roots WHERE id = ?", id) == 0)
            return false;
        _c.Execute("INSERT OR IGNORE INTO removed_roots(id) VALUES (?)", id);
        return true;
    }

    // ---- 端末 ----

    private static RemoteDevice DeviceOf(SqlRow r) => new(r.Long(0), r.Text(1), r.Long(2), r.LongOrNull(3), r.Bool(4));

    public long AddDevice(string name, string tokenHash)
        => _c.Insert("INSERT INTO devices(name, token_hash, created_at) VALUES (?, ?, ?)", name, tokenHash, NowMs());

    /// <summary>使える（無効にしていない）端末をトークンのハッシュで探す。</summary>
    public RemoteDevice? DeviceByToken(string tokenHash)
        => _c.QueryFirst("SELECT id, name, created_at, last_seen, revoked FROM devices WHERE token_hash = ? AND revoked = 0", DeviceOf, tokenHash);

    public void TouchDevice(long id) => _c.Execute("UPDATE devices SET last_seen = ? WHERE id = ?", NowMs(), id);

    public List<RemoteDevice> Devices() => _c.Query("SELECT id, name, created_at, last_seen, revoked FROM devices ORDER BY id", DeviceOf);

    public bool SetDeviceRevoked(long id, bool revoked) => _c.Execute("UPDATE devices SET revoked = ? WHERE id = ?", revoked, id) > 0;

    public bool RemoveDevice(long id) => _c.Execute("DELETE FROM devices WHERE id = ?", id) > 0;

    // ---- 日時のキャッシュ ----

    public CacheRow? Cache(long rootId, string rel)
        => _c.QueryFirst("SELECT size, mtime, taken, taken_src, sha256 FROM media_cache WHERE root_id = ? AND rel = ?",
            r => new CacheRow(r.Long(0), r.Long(1), r.LongOrNull(2), r.TextOrNull(3), r.TextOrNull(4)), rootId, rel);

    public void PutCache(long rootId, string rel, CacheRow row)
        => _c.Execute("""
            INSERT INTO media_cache(root_id, rel, size, mtime, taken, taken_src, sha256) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)
            ON CONFLICT(root_id, rel) DO UPDATE SET size = ?3, mtime = ?4, taken = ?5, taken_src = ?6, sha256 = ?7
            """, rootId, rel, row.Size, row.Mtime, row.Taken, row.TakenSrc, row.Sha256);

    public void PutCache(long rootId, IReadOnlyList<(string Rel, CacheRow Row)> rows)
        => _c.InTransaction(() => { foreach (var (rel, row) in rows) PutCache(rootId, rel, row); });

    /// <summary>日時のキャッシュを maxRows 行までに減らす（古く入れたものから消す）。消した行数を返す。</summary>
    public int PruneCache(long maxRows)
    {
        var count = _c.Scalar("SELECT COUNT(*) FROM media_cache");
        if (count <= maxRows) return 0;
        return _c.Execute("DELETE FROM media_cache WHERE rowid IN (SELECT rowid FROM media_cache ORDER BY rowid LIMIT ?)", count - maxRows);
    }

    // ---- 受信中のファイル ----

    private const string UploadCols = "id, device_id, root_id, dir, name, size, sha256, modified, taken, created_at";

    private static UploadRow UploadOf(SqlRow r)
        => new(r.Text(0), r.Long(1), r.Long(2), r.Text(3), r.Text(4), r.Long(5), r.Text(6), r.Long(7), r.LongOrNull(8), r.Long(9));

    public void AddUpload(UploadRow u)
        => _c.Execute($"INSERT INTO uploads({UploadCols}) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
            u.Id, u.DeviceId, u.RootId, u.Dir, u.Name, u.Size, u.Sha256, u.Modified, u.Taken, u.CreatedAt);

    public UploadRow? Upload(string id) => _c.QueryFirst($"SELECT {UploadCols} FROM uploads WHERE id = ?", UploadOf, id);

    /// <summary>同じ端末から、同じ場所・同じ名前・同じ中身の受信が途中なら、それを返す（続きから受け取る）。</summary>
    public UploadRow? FindUpload(long deviceId, long rootId, string dir, string name, string sha256)
        => _c.QueryFirst($"SELECT {UploadCols} FROM uploads WHERE device_id = ? AND root_id = ? AND dir = ? AND name = ? AND sha256 = ?",
            UploadOf, deviceId, rootId, dir, name, sha256);

    public List<UploadRow> UploadsOf(long rootId) => _c.Query($"SELECT {UploadCols} FROM uploads WHERE root_id = ?", UploadOf, rootId);

    public void RemoveUpload(string id) => _c.Execute("DELETE FROM uploads WHERE id = ?", id);

    /// <summary>beforeMs より前に始まった受信。</summary>
    public List<UploadRow> StaleUploads(long beforeMs) => _c.Query($"SELECT {UploadCols} FROM uploads WHERE created_at < ?", UploadOf, beforeMs);

    // ---- 転送履歴 ----

    public void AddHistory(NewHistory h)
    {
        _c.Execute("""
            INSERT INTO history(at, device_id, device_name, direction, name, rel, root_id, status, detail)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
            """, NowMs(), h.DeviceId, h.DeviceName, h.Direction, h.Name, h.Rel, h.RootId, h.Status, h.Detail);
        // 古い履歴は 5000 件を超えた分だけ消す
        _c.Execute("DELETE FROM history WHERE id NOT IN (SELECT id FROM history ORDER BY at DESC, id DESC LIMIT 5000)");
    }

    public List<HistoryRow> History(long limit)
        => _c.Query("SELECT id, at, device_name, direction, name, rel, root_id, status, detail FROM history ORDER BY at DESC, id DESC LIMIT ?",
            r => new HistoryRow(r.Long(0), r.Long(1), r.TextOrNull(2), r.Text(3), r.Text(4), r.TextOrNull(5), r.LongOrNull(6), r.Text(7), r.TextOrNull(8)), limit);
}
