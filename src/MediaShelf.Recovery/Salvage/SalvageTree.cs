using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using MediaShelf.Recovery.Carving;
using MediaShelf.Recovery.Found;
using MediaShelf.Recovery.Ntfs;

namespace MediaShelf.Recovery.Salvage;

/// <summary>
/// 開いた読み出し元（Helper の向こう）。読むことしかできない。1 つのものが読めないときは <see cref="SalvageReadException"/>、
/// ディスクや Helper ごと使えなくなったときは <see cref="SalvageSourceLostException"/> を投げる。
/// </summary>
public interface ISalvageDisk
{
    Task<NtfsListing> ListAsync(int partition, NtfsReference folder, CancellationToken ct);

    Task<ReadResult> ReadAsync(int partition, NtfsReference file, long offset, int count, CancellationToken ct);

    /// <summary>消したファイルを、from のレコードから少し探す。</summary>
    Task<MftChunk> ScanMftAsync(int partition, long from, CancellationToken ct);

    /// <summary>from から少し、形で探す。partition が 0 ならディスク全体。</summary>
    Task<CarveChunk> CarveAsync(int partition, bool all, long from, CancellationToken ct);

    /// <summary>消したファイルか、形で見つけたもの（length が大きさ）を読む。</summary>
    Task<ReadResult> ReadFoundAsync(int partition, SalvageKind kind, ulong value, long length, long offset, int count, CancellationToken ct);
}

/// <summary>取り出すファイルの並びと、その読み方（残っているファイルから選んだもの・見つけたもの）。</summary>
public interface ISalvageFiles
{
    /// <summary>取り出すファイルを順に返す。読めないフォルダーは unread に知らせて続ける。</summary>
    IAsyncEnumerable<SalvageFile> FilesAsync(Action<string, string>? unread = null, CancellationToken ct = default);

    Task<ReadResult> ReadAsync(SalvageFile file, long offset, int count, CancellationToken ct);

    /// <summary>覚えたものを使わずに、ディスクがまだ答えるかを確かめる。</summary>
    Task PingAsync(CancellationToken ct);
}

public static class SalvageFilesExtensions
{
    public static async Task<SalvageCount> CountAsync(this ISalvageFiles source, IProgress<SalvageCount>? progress, CancellationToken ct)
    {
        long files = 0, bytes = 0;
        var unread = 0;
        await foreach (var file in source.FilesAsync((_, _) => unread++, ct).ConfigureAwait(false))
        {
            files++;
            bytes += file.Entry.Size;
            if (files % 200 == 0)
                progress?.Report(new(files, bytes, unread));
        }
        return new(files, bytes, unread);
    }
}

/// <summary>そのファイル・フォルダーだけが読めない。</summary>
public sealed class SalvageReadException(string message) : Exception(message);

/// <summary>読み出し元が使えなくなった（ディスクが外れた・Helper が終わった）。続けても 1 つも読めない。</summary>
public sealed class SalvageSourceLostException(string message) : Exception(message);

/// <summary>取り出すファイル 1 つ。Path はパーティションの一番上から（<c>\</c> 区切り）。Found は、見つけたもの（残っているファイルなら null）。</summary>
public sealed record SalvageFile(string Path, NtfsEntry Entry, FoundFile? Found = null);

/// <summary>選んだものの数。Unread は、中を読めなかったフォルダーの数。</summary>
public readonly record struct SalvageCount(long Files, long Bytes, int Unread);

/// <summary>パーティション 1 つのフォルダーの木。読んだ一覧は覚えておき、選び直すたびにディスクを読み直さない。</summary>
public sealed class SalvageTree(ISalvageDisk disk, int partition)
{
    private readonly ConcurrentDictionary<ulong, Task<NtfsListing>> listings = new();

    public async Task<NtfsListing> ListAsync(NtfsReference folder, CancellationToken ct)
    {
        while (true)
        {
            // 覚えるのは成功したものだけ。待つのをやめても、ほかの人のための読み出しは続ける
            var task = listings.GetOrAdd(folder.Value, _ => disk.ListAsync(partition, folder, CancellationToken.None));
            try
            {
                return await task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch when (task.IsFaulted || task.IsCanceled)
            {
                listings.TryRemove(new(folder.Value, task));
                throw;
            }
        }
    }

    /// <summary>覚えたものを使わずに、ディスクがまだ答えるかを確かめる。</summary>
    internal Task PingAsync(CancellationToken ct) => disk.ListAsync(partition, NtfsVolume.Root, ct);

    internal Task<ReadResult> ReadAsync(NtfsReference file, long offset, int count, CancellationToken ct) => disk.ReadAsync(partition, file, offset, count, ct);

    /// <summary>「ユーザーのフォルダー」を作るための、ユーザーとその中のフォルダー。Users がなければ空。</summary>
    public async Task<IReadOnlyList<(string User, IReadOnlyList<string> Folders)>> UsersAsync(CancellationToken ct)
    {
        var users = (await ListAsync(NtfsVolume.Root, ct).ConfigureAwait(false)).Entries.FirstOrDefault(e => IsFolder(e) && e.Name.Equals("Users", StringComparison.OrdinalIgnoreCase));
        if (users is null)
            return [];
        var found = new List<(string, IReadOnlyList<string>)>();
        foreach (var user in (await ListAsync(users.Reference, ct).ConfigureAwait(false)).Entries.Where(IsFolder))
        {
            try
            {
                found.Add((user.Name, [.. (await ListAsync(user.Reference, ct).ConfigureAwait(false)).Entries.Where(IsFolder).Select(e => e.Name)]));
            }
            catch (SalvageReadException)
            {
                // 読めないユーザーは飛ばす（数えるときに「読めなかったフォルダー」に入る）
            }
        }
        return found;
    }

    /// <summary>選んだファイル。リンクはたどらない。</summary>
    public ISalvageFiles Choose(SalvageSelection selection) => new Chosen(this, selection);

    private sealed class Chosen(SalvageTree tree, SalvageSelection selection) : ISalvageFiles
    {
        public IAsyncEnumerable<SalvageFile> FilesAsync(Action<string, string>? unread, CancellationToken ct) =>
            tree.WalkAsync("", NtfsVolume.Root, selection.Includes, selection.MayContain, unread, ct);

        public Task<ReadResult> ReadAsync(SalvageFile file, long offset, int count, CancellationToken ct) => tree.ReadAsync(file.Entry.Reference, offset, count, ct);

        public Task PingAsync(CancellationToken ct) => tree.PingAsync(ct);
    }

    /// <summary>start のフォルダーから下のファイルを、フォルダーの順に返す。path は start の場所。</summary>
    internal async IAsyncEnumerable<SalvageFile> WalkAsync(string path, NtfsReference start, Func<string, bool> includes, Func<string, bool> mayContain,
        Action<string, string>? unread, [EnumeratorCancellation] CancellationToken ct)
    {
        var pending = new Stack<(string Path, NtfsReference Folder)>([(path, start)]);
        var seen = new HashSet<ulong>(); // 壊れた索引が輪になっていても終わるように
        while (pending.TryPop(out var at))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(at.Folder.Value))
                continue;
            NtfsListing listing;
            try
            {
                listing = await ListAsync(at.Folder, ct).ConfigureAwait(false);
            }
            catch (SalvageReadException ex)
            {
                unread?.Invoke(at.Path, ex.Message);
                continue;
            }
            if (listing.Damaged > 0)
                unread?.Invoke(at.Path, "フォルダーの一覧の一部が壊れていて、足りないものがあるかもしれません");
            foreach (var entry in listing.Entries)
            {
                var inside = at.Path.Length == 0 ? entry.Name : at.Path + "\\" + entry.Name;
                if (entry.IsLink)
                    continue;
                if (!entry.IsDirectory)
                {
                    if (includes(inside))
                        yield return new(inside, entry);
                }
                else if (mayContain(inside))
                {
                    pending.Push((inside, entry.Reference));
                }
            }
        }
    }

    public Task<SalvageCount> CountAsync(SalvageSelection selection, IProgress<SalvageCount>? progress, CancellationToken ct) => Choose(selection).CountAsync(progress, ct);

    private static bool IsFolder(NtfsEntry e) => e is { IsDirectory: true, IsLink: false };
}
