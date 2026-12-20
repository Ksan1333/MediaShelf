using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- 起動のキャッシュ（2026-11-12）----
// ユーザー希望「ライブラリを開くと読み込みに時間がかかるため、フォルダはキャッシュから読み込んで、順次サムネを読み込む形にしてほしい。
// 基本、ファイル数とサイズとサムネはキャッシュしておいて、中身だけ都度読み込む」。
// 作品の一覧（件数・容量・フォルダーの中身はここから数える）を前回 DB から読んだ形でファイルに残し、起動したらまずそれを出す。
// サムネイルは前からファイルにキャッシュしていて、見えたカードから順に読む。
// そのあと裏で DB を読み直し、違っていたときだけ一覧を差し替える（同じなら何もしない）。
// 2026-11-19: キャッシュに DB の印（CatalogDatabase.BeginWorksSnapshot）を書く。起動したとき DB の印が同じなら、
// そのあと DB に書き込みはないので、読み直さない（28 万件で 9 秒・数百 MB 使っていた）。
// キャッシュの中身は持ち続けず、比べるための指紋（SHA-256）だけを持つ。
public sealed partial class ShellViewModel
{
    /// <summary>キャッシュのファイルの今の中身の指紋と、ファイルに書いてある DB の印。</summary>
    private sealed record WorksCacheState(byte[] Hash, string? Token);

    private WorksCacheState? _worksCacheState;

    /// <summary>今の一覧はキャッシュから出したもので、まだ DB で確かめていない。</summary>
    public bool IsShowingCachedWorks { get; private set; }

    /// <summary>DB から作品の一覧を全部読んだ回数（テスト用。印が同じ起動では増えない）。</summary>
    public int FullLoadCount => Volatile.Read(ref _fullLoadCount);

    private int _fullLoadCount;

    /// <summary>
    /// 起動したとき: 前回の作品の一覧をキャッシュから出す（ルート・フォルダーの設定・タグの一覧は DB から。速い）。
    /// キャッシュがない・読めなければ false（ふつうに ReloadAsync で読む）。
    /// </summary>
    public async Task<bool> ShowCachedLibraryAsync()
    {
        if (_dataDirectory is not { Length: > 0 } directory)
            return false;
        var version = Interlocked.Increment(ref _worksVersion);
        var cached = await Task.Run(() => LoadCachedSnapshot(directory));
        if (cached is not { } snapshot || version != Volatile.Read(ref _worksVersion))
            return false;
        Volatile.Write(ref _worksCacheState, snapshot.State);
        Apply(snapshot.Data, snapshot.Rows);
        IsShowingCachedWorks = true;
        return true;
    }

    private ((IReadOnlyList<RootStatus>, IReadOnlyList<WorkSummary>, FolderPolicyResolver, IReadOnlyList<TagInfo>, IReadOnlyList<FolderFormat>) Data, WorksCacheState State, PreparedRows? Rows)?
        LoadCachedSnapshot(string directory)
    {
        if (WorksCache.ReadFile(directory) is not { } file)
            return null;
        if (WorksCache.Deserialize(file.Payload) is not { } raw)
            return null;
        var state = new WorksCacheState(WorksCache.Hash(file.Payload), file.Token);
        // 集めるで保存した音声作品の印は、保存の記録を読んでから付ける（LoadSnapshot と同じ。ADR 0013）
        var roots = _library.GetRoots();
        RefreshReviewSaves(roots);
        // 見つからない作品は出さない（前の版で書いたキャッシュには入っている。LoadSnapshot と同じ）
        var works = _library.WithoutLocked(LibraryService.WithoutMissingFolders(_library.WithPolicies([.. raw.Where(w => w.Availability != MediaShelf.Core.Model.Availability.Missing)]), roots));
        var rows = Task.Run(() => PrepareRows(roots, works)); // 2026-12-15: タグを数えるあいだに、一覧の行も並べて作っておく
        var index = WorkTagIndex.Build(works);
        Volatile.Write(ref _tagIndex, index);
        // タグの件数は DB で数えず、出す作品から数える（DB の件数は読み直したときに入る）
        var counts = index.Counts.ToDictionary(c => TagNames.Key(c.Name), c => c.Count, StringComparer.Ordinal);
        return ((roots, works, _library.GetFolderPolicies(), _library.GetTagInfos(counts), _library.GetFolderFormats()), state, rows.GetAwaiter().GetResult());
    }

    /// <summary>
    /// 起動のキャッシュから出している一覧を、DB を読まずにそのまま使えるか（キャッシュを書いたあと DB に書き込みがない）。
    /// 裏で DB の印を 1 つ読むだけ。
    /// </summary>
    private async Task<bool> CacheStillMatchesDatabaseAsync()
    {
        if (Volatile.Read(ref _worksCacheState) is not { Token: { } token })
            return false;
        var current = await Task.Run(_library.GetWorksToken);
        return current == token;
    }

    /// <summary>キャッシュを書くのは 1 つずつ（新しい一覧で頼まれたら、古い一覧のものは書かない）。</summary>
    private readonly SemaphoreSlim _worksCacheGate = new(1, 1);

    private int _worksCacheRequest;

    /// <summary>
    /// 出した一覧で、キャッシュのファイルを裏で書き換える（中身が同じなら書かない）。
    /// delay のあいだに次の書き換えを頼まれたら、新しいほうだけを書く（集めるの保存が続くときにまとめる。2026-11-17）。
    /// token は、works を DB から読む前に受け取った印（DB から全部読んだときだけ。一部を差し替えた一覧では null にし、次の起動で DB と比べる）。
    /// </summary>
    private void UpdateWorksCacheLater(IReadOnlyList<WorkSummary> works, TimeSpan delay = default, string? token = null)
    {
        if (_dataDirectory is not { Length: > 0 } directory)
            return;
        var request = Interlocked.Increment(ref _worksCacheRequest);
        _ = Task.Run(async () =>
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay);
            if (request != Volatile.Read(ref _worksCacheRequest))
                return; // 待っている間に新しい一覧で頼まれた
            await _worksCacheGate.WaitAsync();
            try
            {
                if (request != Volatile.Read(ref _worksCacheRequest))
                    return; // もっと新しい一覧を書く
                WriteWorksCache(directory, CacheBytes(works), token);
            }
            finally
            {
                _worksCacheGate.Release();
            }
        });
    }

    /// <summary>
    /// キャッシュのファイルを書く（_worksCacheGate の中で呼ぶ）。中身が同じで、印も変わらない（または印がない）なら書かない
    /// （印がないときに書かないのは、ファイルの印が DB に残っていれば、そのまま正しいため）。
    /// </summary>
    private void WriteWorksCache(string directory, byte[] payload, string? token)
    {
        var hash = WorksCache.Hash(payload);
        if (Volatile.Read(ref _worksCacheState) is { } current && hash.AsSpan().SequenceEqual(current.Hash) && (token is null || token == current.Token))
            return;
        WorksCache.WriteFile(directory, payload, token);
        Volatile.Write(ref _worksCacheState, new WorksCacheState(hash, token));
    }

    /// <summary>DB から読んだ一覧をキャッシュの形にする（データの場所がなければ null）。</summary>
    private byte[]? CacheBytesOf(IReadOnlyList<WorkSummary> works) =>
        _dataDirectory is { Length: > 0 } ? CacheBytes(works) : null;

    /// <summary>鍵を開けている間も、鍵付きのコレクションの作品はキャッシュに書かない。</summary>
    private byte[] CacheBytes(IReadOnlyList<WorkSummary> works) =>
        WorksCache.Serialize(_library.OpenedLocks.Count > 0 && _library.LockedWorks(evenOpened: true) is var locked ? [.. works.Where(w => !locked(w))] : works);

    /// <summary>DB から読んだ一覧（キャッシュの形）が、キャッシュのファイルの中身と同じか（裏で確かめる。16 MB の指紋を取るので）。</summary>
    private bool MatchesCache(byte[] bytes) =>
        Volatile.Read(ref _worksCacheState) is { } cached && WorksCache.Hash(bytes).AsSpan().SequenceEqual(cached.Hash);

    /// <summary>
    /// DB から読み直した一覧を出す前に: キャッシュから出している一覧と同じなら（same。MatchesCache）、差し替えずに済ませる（true）。
    /// 違えば（または印が新しくなったら）キャッシュを書き換える（裏で）。
    /// </summary>
    private bool SameAsCache(byte[]? bytes, bool same, string? token, WorkTagIndex? shownIndex)
    {
        var showingCache = IsShowingCachedWorks;
        IsShowingCachedWorks = false;
        if (bytes is null)
            return false;
        // キャッシュから出していない（ほかの読み直しのあと）ときは、同じでも出し直す（フォルダーの設定などが変わったかもしれない）
        same &= showingCache;
        if (same && shownIndex is not null && ReferenceEquals(shownIndex.Works, _allWorks))
            Volatile.Write(ref _tagIndex, shownIndex); // 読み直しで作った索引は DB の一覧のもの。出している一覧の索引に戻す
        if (_dataDirectory is { Length: > 0 } directory)
        {
            var request = Interlocked.Increment(ref _worksCacheRequest);
            _ = Task.Run(async () =>
            {
                await _worksCacheGate.WaitAsync();
                try
                {
                    if (request == Volatile.Read(ref _worksCacheRequest))
                        WriteWorksCache(directory, bytes, token); // 中身が同じでも、新しい印を書く（次の起動で読み直さないように）
                }
                finally
                {
                    _worksCacheGate.Release();
                }
            });
        }
        return same;
    }
}
