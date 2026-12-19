using MediaShelf.Recovery.Carving;
using MediaShelf.Recovery.Ntfs;
using MediaShelf.Recovery.Salvage;

namespace MediaShelf.Recovery.Found;

/// <summary>
/// 見つけたもの 1 つ（ごみ箱・消したファイル・形で探したもの）。Path は書き出すときの場所（元のフォルダーの形。ドライブは除く）。
/// Value は読むときの番号（<see cref="ReadArgs"/> の Reference と同じ）。Note は、持ち主の名前や元のドライブなど、一覧の外で出す説明。
/// </summary>
public sealed record FoundFile(string Path, SalvageKind Kind, ulong Value, long Size, DateTime ModifiedUtc, DateTime? DeletedUtc, FoundState State, bool IsFolder = false, string Note = "")
{
    public string Name => Path[(Path.LastIndexOf('\\') + 1)..];

    /// <summary>元のフォルダー（一番上なら空）。</summary>
    public string Folder => Path.LastIndexOf('\\') is > 0 and var at ? Path[..at] : "";
}

/// <summary>選んだ「見つけたもの」を、取り出せる形にする。フォルダー（ごみ箱）は、中のファイルに開く。</summary>
public sealed class FoundFiles(ISalvageDisk disk, int partition, IReadOnlyList<FoundFile> files, SalvageTree? known = null) : ISalvageFiles
{
    private readonly SalvageTree tree = known ?? new(disk, partition);

    public async IAsyncEnumerable<SalvageFile> FilesAsync(Action<string, string>? unread = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!file.IsFolder)
            {
                // 一部が上書きされたものは、中身が正しいと思われないように、名前で分かるようにする
                var path = file is { Kind: SalvageKind.Deleted, State: FoundState.Partial } ? SalvageNames.Insert(file.Path, ".partial") : file.Path;
                yield return new(path, new NtfsEntry(file.Name, new(file.Value), false, file.Size, default, file.ModifiedUtc, 0, 0), file);
                continue;
            }
            await foreach (var inside in tree.WalkAsync(file.Path, new(file.Value), _ => true, _ => true, unread, ct).ConfigureAwait(false))
                yield return inside;
        }
    }

    public async Task<ReadResult> ReadAsync(SalvageFile file, long offset, int count, CancellationToken ct)
    {
        if (file.Found is not { Kind: not SalvageKind.Live } found)
            return await tree.ReadAsync(file.Entry.Reference, offset, count, ct).ConfigureAwait(false);
        var read = await disk.ReadFoundAsync(partition, found.Kind, found.Value, found.Size, offset, count, ct).ConfigureAwait(false);
        // SSD などは、消した場所を読むと 0 が返る。大きさだけ合った空っぽのファイルを「取り出せた」ことにしない
        if (offset == 0 && read.Data.Length >= 512 && SalvageSelection.IsMedia(found.Path) && read.Data.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            throw new SalvageReadException("中身が 0 で消されています");
        return read;
    }

    /// <summary>形で探したものは、一覧の読めないパーティションのこともあるので、フォルダーではなく先頭を読んで確かめる。</summary>
    public Task PingAsync(CancellationToken ct) =>
        files.Any(f => f.Kind is SalvageKind.CarvedFree or SalvageKind.CarvedAll) ? disk.ReadFoundAsync(partition, SalvageKind.CarvedAll, 0, 512, 0, 512, ct) : tree.PingAsync(ct);
}

/// <summary>ごみ箱（<c>$Recycle.Bin</c>）の中身を、すべてのユーザーの分、元の名前と場所で出す。</summary>
public static class RecycleScan
{
    public const string UnknownFolder = "元の場所が不明";

    public static async Task<IReadOnlyList<FoundFile>> ReadAsync(SalvageTree tree, Action<int>? progress = null, CancellationToken ct = default)
    {
        var bin = (await tree.ListAsync(NtfsVolume.Root, ct).ConfigureAwait(false)).Entries
            .FirstOrDefault(e => e is { IsDirectory: true, IsLink: false } && e.Name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase));
        if (bin is null)
            return [];
        var found = new List<FoundFile>();
        foreach (var user in (await tree.ListAsync(bin.Reference, ct).ConfigureAwait(false)).Entries.Where(e => e is { IsDirectory: true, IsLink: false }))
        {
            IReadOnlyList<NtfsEntry> entries;
            try
            {
                entries = (await tree.ListAsync(user.Reference, ct).ConfigureAwait(false)).Entries;
            }
            catch (SalvageReadException)
            {
                continue; // ほかのユーザーの分は出す
            }
            var infos = entries.Where(e => !e.IsDirectory && RecycleNames.IsInfo(e.Name)).GroupBy(e => RecycleNames.KeyOf(e.Name)).ToDictionary(g => g.Key, g => g.First());
            var mine = new List<FoundFile>();
            foreach (var content in entries.Where(e => RecycleNames.IsContent(e.Name) && !e.IsLink))
            {
                ct.ThrowIfCancellationRequested();
                var info = infos.TryGetValue(RecycleNames.KeyOf(content.Name), out var entry) ? await ReadInfoAsync(tree, entry, ct).ConfigureAwait(false) : null;
                var path = info is null ? "" : RecycleNames.WithoutDrive(info.OriginalPath);
                mine.Add(new(path.Length > 0 ? path : UnknownFolder + "\\" + content.Name, SalvageKind.Live, content.Reference.Value, content.IsDirectory ? info?.Size ?? 0 : content.Size,
                    content.ModifiedUtc, info?.DeletedUtc, FoundState.Good, content.IsDirectory));
                progress?.Invoke(found.Count + mine.Count);
            }
            var owner = OwnerOf(mine) ?? user.Name;
            found.AddRange(mine.Select(f => f with { Note = $"{owner} のごみ箱" }));
        }
        return found;
    }

    private static async Task<RecycleInfo?> ReadInfoAsync(SalvageTree tree, NtfsEntry entry, CancellationToken ct)
    {
        try
        {
            return RecycleInfo.Parse((await tree.ReadAsync(entry.Reference, 0, 4096, ct).ConfigureAwait(false)).Data);
        }
        catch (SalvageReadException)
        {
            return null;
        }
    }

    /// <summary>ユーザーの名前。ディスクのレジストリは読まないので、元のパスの <c>Users\名前</c> のうち、いちばん多いもの。</summary>
    private static string? OwnerOf(List<FoundFile> files) =>
        files.Select(f => f.Path.Split('\\')).Where(p => p.Length > 2 && p[0].Equals("Users", StringComparison.OrdinalIgnoreCase))
            .GroupBy(p => p[1], StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
}

/// <summary>
/// MFT を少しずつ読んだ結果（<see cref="MftChunk"/>）をためて、消したファイルの元の場所を組み立てる。
/// ごみ箱を空にしたものは <c>$R…</c> という名前で残っているので、いっしょに消えた情報（<c>$I…</c>）から、元の名前と場所へ戻す。
/// </summary>
public sealed class DeletedScan
{
    public const string UnknownFolder = "元のフォルダーが不明";
    private const long Root = 5;
    private readonly Dictionary<long, MftFolder> folders = [];
    private readonly List<MftFile> files = [];

    public int Count => files.Count;
    public long Next { get; private set; }
    public long Total { get; private set; }
    public bool IsDone { get; private set; }

    /// <summary>続きを少し読む（<see cref="IsDone"/> まで繰り返す）。</summary>
    public async Task StepAsync(ISalvageDisk disk, int partition, CancellationToken ct) => Add(await disk.ScanMftAsync(partition, Next, ct).ConfigureAwait(false));

    public void Add(MftChunk chunk)
    {
        (Next, Total, IsDone) = (chunk.Next, chunk.Total, chunk.Next >= chunk.Total);
        foreach (var folder in chunk.Folders)
            folders[folder.Number] = folder;
        files.AddRange(chunk.Files);
    }

    /// <summary>上書きされていないファイルの、中身の始まり（形で探したものから、同じものを除くため）。</summary>
    public IReadOnlySet<long> GoodStarts() => files.Where(f => f is { State: FoundState.Good, Start: >= 0 }).Select(f => f.Start).ToHashSet();

    public IReadOnlyList<FoundFile> Build()
    {
        var originals = new Dictionary<(ulong Parent, string Key), RecycleInfo>();
        foreach (var file in files)
            if (file.RecycleInfo is { } bytes && RecycleInfo.Parse(bytes) is { } info)
                originals.TryAdd((file.Parent, RecycleNames.KeyOf(file.Name)), info);

        var known = new Dictionary<ulong, (string? Path, DateTime? Deleted)>();
        var found = new List<FoundFile>(files.Count);
        foreach (var file in files)
        {
            if (file.RecycleInfo is not null)
                continue;
            var (folder, deleted) = Original(file.Parent, file.Name) is { } original ? (original.Path, original.Deleted) : Join(PathOf(file.Parent, 0), file.Name);
            found.Add(new(folder, SalvageKind.Deleted, file.Reference, file.Size, file.ModifiedUtc, deleted, file.State));
        }
        return found;

        static (string, DateTime?) Join((string? Path, DateTime? Deleted) parent, string name) =>
            (parent.Path is not { } path ? UnknownFolder + "\\" + name : path.Length == 0 ? name : path + "\\" + name, parent.Deleted);

        // ごみ箱の中の $R… なら、元のパスと消した日時
        (string Path, DateTime? Deleted)? Original(ulong parent, string name) =>
            RecycleNames.IsContent(name) && originals.TryGetValue((parent, RecycleNames.KeyOf(name)), out var info) && RecycleNames.WithoutDrive(info.OriginalPath) is { Length: > 0 } path
                ? (path, info.DeletedUtc) : null;

        (string? Path, DateTime? Deleted) PathOf(ulong reference, int depth)
        {
            var at = new NtfsReference(reference);
            if (at.Number == Root)
                return ("", null);
            if (known.TryGetValue(reference, out var done))
                return done;
            if (depth > 256 || !folders.TryGetValue(at.Number, out var folder) || !IsSame(folder, at.Sequence))
                return known[reference] = (null, null); // 別のものに使い直されている
            if (Original(folder.Parent, folder.Name) is { } original)
                return known[reference] = original;
            known[reference] = (null, null); // 壊れた表が輪になっていても終わるように
            var parent = PathOf(folder.Parent, depth + 1);
            return known[reference] = parent.Path is null ? (null, null) : Join(parent, folder.Name);
        }
    }

    /// <summary>親の番号が指すフォルダーと同じものか。消すと、番号の使い回しの回数が 1 つ増える。</summary>
    private static bool IsSame(MftFolder folder, ushort sequence) =>
        folder.Sequence == sequence || !folder.InUse && folder.Sequence == (sequence == ushort.MaxValue ? 1 : sequence + 1);
}

/// <summary>
/// 形で探す。all なら、空いている場所だけでなく全部。known にある場所（消したファイルとして、上書きされずに残っているもの）から始まるものは出さない。
/// 途中でやめても、続きから探せる。
/// </summary>
public sealed class CarveSearch(ISalvageDisk disk, int partition, bool all, IReadOnlySet<long> known)
{
    public int Partition => partition;
    public long Next { get; private set; }
    public long Total { get; private set; }
    public bool IsDone { get; private set; }

    public async Task<IReadOnlyList<FoundFile>> StepAsync(CancellationToken ct)
    {
        var chunk = await disk.CarveAsync(partition, all, Next, ct).ConfigureAwait(false);
        (Next, Total, IsDone) = (chunk.Next, chunk.Total, chunk.Next >= chunk.Total);
        return [.. chunk.Files.Where(f => !known.Contains(f.Position)).Select(From)];
    }

    /// <summary>種類ごとのフォルダーに、ディスクの場所（16 進）を名前にして置く。</summary>
    private FoundFile From(CarvedFile file) =>
        new($"{file.Extension}\\carved_{file.Position:X}.{file.Extension}", all ? SalvageKind.CarvedAll : SalvageKind.CarvedFree, (ulong)file.Offset, file.Length, default, null, file.State);
}
