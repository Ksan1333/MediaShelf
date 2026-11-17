using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- 起動のキャッシュ（2026-11-12）----
// ユーザー希望「ライブラリを開くと読み込みに時間がかかるため、フォルダはキャッシュから読み込んで、順次サムネを読み込む形にしてほしい。
// 基本、ファイル数とサイズとサムネはキャッシュしておいて、中身だけ都度読み込む」。
// 作品の一覧（件数・容量・フォルダーの中身はここから数える）を前回 DB から読んだ形でファイルに残し、起動したらまずそれを出す。
// サムネイルは前からファイルにキャッシュしていて、見えたカードから順に読む。
// そのあと裏で DB を読み直し、違っていたときだけ一覧を差し替える（同じなら何もしない）。
public sealed partial class ShellViewModel
{
    /// <summary>キャッシュのファイルの中身（最後に読んだ・書いたもの）。</summary>
    private byte[]? _worksCacheBytes;

    /// <summary>今の一覧はキャッシュから出したもので、まだ DB で確かめていない。</summary>
    public bool IsShowingCachedWorks { get; private set; }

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
        _worksCacheBytes = snapshot.Bytes;
        Apply(snapshot.Data);
        IsShowingCachedWorks = true;
        return true;
    }

    private ((IReadOnlyList<RootStatus>, IReadOnlyList<WorkSummary>, FolderPolicyResolver, IReadOnlyList<TagInfo>, IReadOnlyList<FolderFormat>) Data, byte[] Bytes)?
        LoadCachedSnapshot(string directory)
    {
        if (WorksCache.ReadFile(directory) is not { } bytes)
            return null;
        if (WorksCache.Deserialize(bytes) is not { } raw)
            return null;
        // 見つからない作品は出さない（前の版で書いたキャッシュには入っている。LoadSnapshot と同じ）
        var works = _library.WithPolicies([.. raw.Where(w => w.Availability != MediaShelf.Core.Model.Availability.Missing)]);
        var index = WorkTagIndex.Build(works);
        Volatile.Write(ref _tagIndex, index);
        // タグの件数は DB で数えず、出す作品から数える（DB の件数は読み直したときに入る）
        var counts = index.Counts.ToDictionary(c => TagNames.Key(c.Name), c => c.Count, StringComparer.Ordinal);
        return ((_library.GetRoots(), works, _library.GetFolderPolicies(), _library.GetTagInfos(counts), _library.GetFolderFormats()), bytes);
    }

    /// <summary>キャッシュを書くのは 1 つずつ（新しい一覧で頼まれたら、古い一覧のものは書かない）。</summary>
    private readonly SemaphoreSlim _worksCacheGate = new(1, 1);

    private int _worksCacheRequest;

    /// <summary>
    /// 出した一覧で、キャッシュのファイルを裏で書き換える（中身が同じなら書かない）。
    /// delay のあいだに次の書き換えを頼まれたら、新しいほうだけを書く（集めるの保存が続くときにまとめる。2026-11-17）。
    /// </summary>
    private void UpdateWorksCacheLater(IReadOnlyList<WorkSummary> works, TimeSpan delay = default)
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
                var bytes = WorksCache.Serialize(works);
                if (Volatile.Read(ref _worksCacheBytes) is { } cached && bytes.AsSpan().SequenceEqual(cached))
                    return;
                Volatile.Write(ref _worksCacheBytes, bytes);
                WorksCache.WriteFile(directory, bytes);
            }
            finally
            {
                _worksCacheGate.Release();
            }
        });
    }

    /// <summary>DB から読んだ一覧をキャッシュの形にする（データの場所がなければ null）。</summary>
    private byte[]? CacheBytesOf(IReadOnlyList<WorkSummary> works) =>
        _dataDirectory is { Length: > 0 } ? WorksCache.Serialize(works) : null;

    /// <summary>
    /// DB から読み直した一覧を出す前に: キャッシュから出している一覧と同じなら、差し替えずに済ませる（true）。
    /// 違えばキャッシュを書き換える（裏で）。
    /// </summary>
    private bool SameAsCache(byte[]? bytes, WorkTagIndex? shownIndex)
    {
        var showingCache = IsShowingCachedWorks;
        IsShowingCachedWorks = false;
        if (bytes is null)
            return false;
        if (_worksCacheBytes is { } cached && bytes.AsSpan().SequenceEqual(cached))
        {
            if (!showingCache)
                return false; // フォルダーの設定などが変わったかもしれないので、ふつうの読み直しは出し直す
            if (shownIndex is not null && ReferenceEquals(shownIndex.Works, _allWorks))
                Volatile.Write(ref _tagIndex, shownIndex); // 読み直しで作った索引は DB の一覧のもの。出している一覧の索引に戻す
            return true;
        }
        Volatile.Write(ref _worksCacheBytes, bytes);
        if (_dataDirectory is { Length: > 0 } directory)
        {
            var request = Interlocked.Increment(ref _worksCacheRequest);
            _ = Task.Run(async () =>
            {
                await _worksCacheGate.WaitAsync();
                try
                {
                    if (request == Volatile.Read(ref _worksCacheRequest))
                        WorksCache.WriteFile(directory, bytes);
                }
                finally
                {
                    _worksCacheGate.Release();
                }
            });
        }
        return false;
    }
}
