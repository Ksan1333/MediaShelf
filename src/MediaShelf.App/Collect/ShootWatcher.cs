using System.IO;
using System.Net.Http;
using MediaShelf.App.Services;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>画面に出す日程 1 つ。</summary>
/// <param name="People">名前が入っている、登録した人（作者の ID）。</param>
/// <param name="IsNew">前に画面を見たあとに増えたもの。</param>
internal sealed record ShootItem(ShootSource Source, Shoot Shoot, IReadOnlyList<long> People, bool IsNew)
{
    public ShootEntry Entry => Shoot.Entry;
}

/// <summary>登録した主催者と、これからの日程。</summary>
internal sealed record ShootState(IReadOnlyList<ShootSource> Sources, IReadOnlyList<ShootItem> Items)
{
    public static ShootState Empty { get; } = new([], []);

    /// <summary>まだ見ていない、登録した人が出る日程。</summary>
    public IReadOnlyList<ShootItem> NewWithPeople => [.. Items.Where(i => i.IsNew && i.People.Count > 0)];
}

/// <summary>撮影会とコスプレイベントの日程を、1 日に 1 回読む（2026-12-23 ユーザー決定）。裏のスレッドで使う。</summary>
internal sealed class ShootWatcher(string dataDirectory, HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null)
{
    private const string SeenKey = "shoots_seen_at", ReaderKey = "shoots_reader";

    /// <summary>読み取り方の版。上げると、1 日たっていなくても 1 回読み直す（2: 絵も読む）。</summary>
    private const string Reader = "2";

    /// <summary>絵を置くフォルダー（集めるのフォルダーの中）。</summary>
    public const string PictureFolder = "shoot-pictures";

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _noPicture = new();

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private readonly ShootFinder _finder = new(handler, now);
    private readonly SemaphoreSlim _reading = new(1, 1);

    /// <summary>集めるを引き継いだあとだけ使える。</summary>
    private Store? OpenStore() => CollectTakeover.IsOwned(dataDirectory) ? new Store(Path.Combine(dataDirectory, CollectImport.FileName)) : null;

    /// <summary>1 日たったページを読む。読んだら true。</summary>
    /// <param name="force">1 日たっていなくても読む（画面の「今すぐ読む」）。</param>
    public async Task<bool> CheckAsync(bool force, CancellationToken ct)
    {
        if (OpenStore() is not { } store) return false;
        await _reading.WaitAsync(ct);
        try
        {
            var read = false;
            force |= store.GetSetting(ReaderKey) != Reader;
            foreach (var source in store.GetShootSources().Where(s => force || _finder.IsDue(s)))
            {
                try { store.SaveShoots(source.Id, await _finder.ReadAsync(source, ct)); }
                catch (Exception e) when (e is HttpRequestException or FormatException || e is TaskCanceledException && !ct.IsCancellationRequested)
                {
                    store.SaveShootError(source.Id, e is FormatException ? e.Message : "つながりませんでした。", clear: e is ShootAgeException);
                }
                read = true;
            }
            store.SetSetting(ReaderKey, Reader);
            if (read)
            {
                _noPicture.Clear(); // 前に取れなかった絵も、もう一度だけ試す
                DropOldPictures(store);
            }
            return read;
        }
        finally { _reading.Release(); }
    }

    private string PicturePath(string url) => Path.Combine(CollectView.CollectFolder(dataDirectory), PictureFolder,
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)))[..40] + ".img");

    /// <summary>絵のファイル（まだなければ 1 回だけ取る）。取れなければ null。</summary>
    /// <param name="fetch">取りに行ってよいか（設定で日程を読まないときは、取ってある絵だけを使う）。</param>
    public async Task<string?> PictureAsync(string url, CancellationToken ct, bool fetch = true)
    {
        var path = PicturePath(url);
        if (File.Exists(path)) return path;
        if (!fetch || _noPicture.ContainsKey(url)) return null;
        try
        {
            if (await _finder.PictureAsync(url, ct) is { } bytes)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path + ".tmp", bytes, ct);
                File.Move(path + ".tmp", path, overwrite: true);
                return path;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        _noPicture[url] = 0; // 次に日程を読むまで、取りに行かない
        return null;
    }

    /// <summary>もう出さない日程の絵を消す（このフォルダーには、自分で保存した絵しかない）。</summary>
    private void DropOldPictures(Store store)
    {
        var folder = Path.Combine(CollectView.CollectFolder(dataDirectory), PictureFolder);
        if (!Directory.Exists(folder)) return;
        var used = store.GetShoots(DateOnly.FromDateTime(_now().LocalDateTime)).Select(s => s.Entry.Image).Where(i => i.Length > 0).Select(PicturePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(folder, "*.img").Where(p => !used.Contains(p)).ToList())
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 次に読んだときに消す
    }

    public ShootState Load()
    {
        if (OpenStore() is not { } store) return ShootState.Empty;
        var sources = store.GetShootSources();
        if (sources.Count == 0) return ShootState.Empty;
        var byId = sources.ToDictionary(s => s.Id);
        var people = new ShootPeople(store.GetCreators());
        var seen = DateTimeOffset.TryParse(store.GetSetting(SeenKey), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : DateTimeOffset.MinValue;
        return new(sources, [.. store.GetShoots(DateOnly.FromDateTime(_now().LocalDateTime)).Where(s => byId.ContainsKey(s.SourceId))
            .Select(s => new ShootItem(byId[s.SourceId], s, people.In(s.Entry.Title), s.FirstAt > seen && s.FirstAt > byId[s.SourceId].AddedAt))]);
    }

    /// <summary>主催者を登録する。登録できなければ、理由を <see cref="FormatException"/> で返す。</summary>
    public async Task<string> AddAsync(string url, string? name, string? rulesUrl, CancellationToken ct)
    {
        if (OpenStore() is not { } store) throw new FormatException("「集める › サイト」を始めると使えます。");
        var (title, statement, entries) = await _finder.TryAsync(url, name, rulesUrl, ct);
        store.SaveShoots(store.AddShootSource(ShootKind.Studio, title, url.Trim(), statement), entries);
        return title;
    }

    /// <summary>コスプレイベントの一覧を足して読む（初めて「コスプレイベント」を開いたとき）。もうあれば何もしない。</summary>
    public async Task AddCosplayAsync(CancellationToken ct)
    {
        if (OpenStore() is not { } store || store.GetShootSources().Any(s => s.Kind == ShootKind.Cosplay)) return;
        store.AddShootSource(ShootKind.Cosplay, ShootFinder.CosplayName, ShootFinder.CosplayUrl, null);
        await CheckAsync(force: false, ct);
    }

    public void Remove(long sourceId) => OpenStore()?.DeleteShootSource(sourceId);

    /// <summary>画面を見た（次に開いたとき、今あるものは新着にしない）。</summary>
    public void MarkSeen() => OpenStore()?.SetSetting(SeenKey, _now().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
}
