using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.Organizing;

/// <summary>まとめる 1 シリーズ: できる zip（Target）と、入れる書庫（Members。Target がすでにある巻の zip ならそれも含む）。</summary>
public sealed record VolumeBundlePlan(string Folder, string Key, string Target, bool TargetExists, IReadOnlyList<string> Members)
{
    /// <summary>まとめたあとごみ箱へ移すもの（Target のほかの Members）。</summary>
    public IReadOnlyList<string> ToRecycle => [.. Members.Where(m => !string.Equals(m, Target, StringComparison.OrdinalIgnoreCase))];
}

/// <summary>
/// まとめている途中の様子（2026-12-01 ユーザー指摘「走査中としかでてなくていまどのまんがをどこまで進めたのかがわかりにくい」）。
/// Step は「書き込み」「確認」「ごみ箱へ」、Entry は扱っている巻の名前、Done / Total はこのシリーズの仕事のバイト数（書く分と読み直す分。全体は巻の大きさの 2 倍）。
/// </summary>
public sealed record VolumeBundleProgress(string Step, string Entry, long Done, long Total);

/// <summary>まとめた結果。Error があれば、そのシリーズは変えていない（ごみ箱へ移せなかっただけのときは RecycleError）。</summary>
public sealed record VolumeBundleResult(VolumeBundlePlan Plan, int AddedEntries, string? Error, string? RecycleError = null);

/// <summary>
/// 同じシリーズの巻の書庫を 1 つの zip にまとめる（ADR 0015。2026-12-01 ユーザー希望「同じ種類だけど巻が違うものが別のrarとしてばらばらになっているが、
/// 走査するたびに1つのファイルにまとめることは可能か？rarではなくzipにするのは？同名のがあれば(1)とかつけて」）。
/// zip の中には元の書庫をそのまま入れる（無圧縮。中身を作り直さない）。ビューアは ADR 0010・0012 のまとめた書庫として 1 巻ずつ開く。
/// 書き終えたら zip を読み直して元と同じかを SHA-256 で確かめ、それから元の書庫をごみ箱へ移す（ごみ箱に入らないシリーズはまとめない）。
/// </summary>
public static partial class VolumeBundles
{
    /// <summary>巻として入れる書庫の拡張子。</summary>
    public static readonly IReadOnlySet<string> ArchiveExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".rar", ".zip", ".7z", ".cbz", ".cbr", ".cb7" };

    /// <summary>書いている途中の zip に付ける名前の後ろ（落ちて残ったら、次にまとめるときに消す）。</summary>
    public const string TempSuffix = ".mediashelf-bundling";

    /// <summary>巻をほどいて書いた zip に付けるコメント（付いた zip は、巻の中をもう調べない）。</summary>
    public const string FlattenedComment = "MediaShelf: volumes flattened";

    /// <summary>
    /// ファイル名（拡張子を除く）から巻の番号などを除いた、シリーズの名前。巻の番号が読めなければ null。
    /// 「Title_v01」「Title_v02-03」「Title_01-08_」「Title_v02-04s」「Title_01b-07b」「Title_01-03w1」「Title_11_fix」「Title_12 (1)」「タイトル 第3巻」「タイトル 1~12巻」。
    /// </summary>
    public static string? SeriesKey(string stem)
    {
        var m = VolumePattern().Match(stem);
        if (!m.Success)
            m = JapaneseVolumePattern().Match(stem);
        if (!m.Success)
            return null;
        var key = m.Groups["key"].Value.TrimEnd(' ', '_', '-', '.', '　');
        return key.Length >= 2 ? key : null;
    }

    [GeneratedRegex(@"^(?<key>.+?)[ _\-.]+v?\d{1,4}[a-z]?\d?(?:[-~～]v?\d{1,4}[a-z]?\d?)?(?:[ _\-]?(?:fix|[a-z]\d?))?(?:[ _]*\(\d+\))?[ _\-]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumePattern();

    [GeneratedRegex(@"^(?<key>.+?)[ _　]*(?:第)?\d{1,4}(?:[-~～]\d{1,4})?巻.*$", RegexOptions.CultureInvariant)]
    private static partial Regex JapaneseVolumePattern();

    /// <summary>シリーズの名前を比べる形（大文字・小文字と、空白・_・- の違いは問わない）。</summary>
    public static string CompareKey(string key) => SeparatorRun().Replace(key, " ").Trim().ToUpperInvariant();

    [GeneratedRegex(@"[ _\-　]+")]
    private static partial Regex SeparatorRun();

    [GeneratedRegex(@"^(?<stem>.+?) \(\d+\)$")]
    private static partial Regex CopyNumber();

    /// <summary>
    /// フォルダーのすぐ下の書庫から、まとめるシリーズを決める（中のフォルダーは見ない）。巻が 2 つ以上あるシリーズだけ。
    /// すでにまとめた zip（中身が書庫だけの zip で、名前に巻の番号がないもの）があれば、そこへ足す。前に落ちて残った書きかけは消す。
    /// 更新から minimumAge（既定は 1 分）たっていない書庫は入れない（コピー中・落としたばかりの書庫を巻き込まない）。
    /// </summary>
    public static IReadOnlyList<VolumeBundlePlan> Plan(string folder, TimeSpan? minimumAge = null)
    {
        var newest = DateTime.UtcNow - (minimumAge ?? TimeSpan.FromMinutes(1));
        var files = new List<string>();
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) || name.Contains(TempSuffix + ".part", StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(path);
                continue;
            }
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || !ArchiveExtensions.Contains(Path.GetExtension(path)))
                continue;
            if (File.GetLastWriteTimeUtc(path) > newest)
                continue;
            files.Add(path);
        }
        files.Sort((a, b) => NaturalStringComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));

        var groups = new Dictionary<string, (string Key, List<string> Volumes, List<string> Bundles)>(StringComparer.Ordinal);
        foreach (var path in files)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var key = SeriesKey(stem);
            var bundle = false;
            if (key is null)
            {
                // 巻の番号のない zip は、まとめた zip ならそのシリーズ（「名前 (1).zip」の (1) は除く）
                if (!IsBundle(path))
                    continue;
                bundle = true;
                key = CopyNumber().Match(stem) is { Success: true } copy ? copy.Groups["stem"].Value : stem;
            }
            var compare = CompareKey(key);
            if (!groups.TryGetValue(compare, out var group))
                groups[compare] = group = (key, [], []);
            (bundle ? group.Bundles : group.Volumes).Add(path);
        }

        var plans = new List<VolumeBundlePlan>();
        foreach (var (key, volumes, bundles) in groups.Values)
        {
            if (volumes.Count == 0)
            {
                // 前にまとめた zip の巻の中に、巻の書庫がさらに入っていれば、ほどき直す（2026-12-01。下の Execute）
                if (bundles.FirstOrDefault(HasNestedVolumes) is { } nested)
                    plans.Add(new VolumeBundlePlan(folder, key, nested, true, [nested]));
                continue;
            }
            if (volumes.Count + bundles.Count < 2)
                continue;
            string target;
            var exists = bundles.Count > 0;
            if (exists)
                target = bundles.FirstOrDefault(b => string.Equals(Path.GetFileNameWithoutExtension(b), key, StringComparison.OrdinalIgnoreCase)) ?? bundles[0];
            else
                target = UniquePath(folder, key, ".zip");
            plans.Add(new VolumeBundlePlan(folder, key, target, exists, [.. bundles, .. volumes]));
        }
        return plans;
    }

    /// <summary>中身がすべて書庫の zip（フォルダーの項目は数えない）。読めない zip は false。</summary>
    public static bool IsBundle(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var files = zip.Entries.Where(e => !IsDirectory(e)).ToList();
            return files.Count > 0 && files.All(e => ArchiveExtensions.Contains(Path.GetExtension(e.Name)));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// まとめた zip の巻の中に、巻の書庫がさらに入っているか（巻の先頭のファイルが書庫か。巻の頭だけを読むので速い）。
    /// 読めない zip・7z の巻（頭からは読めない）は false。
    /// </summary>
    public static bool HasNestedVolumes(string bundlePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(bundlePath);
            return zip.Comment != FlattenedComment && zip.Entries.Where(e => !IsDirectory(e)).Any(e => StartsWithVolume(e.Open));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>書庫の頭から読んで、最初のファイルが書庫か（rar・zip。7z と読めないものは false）。</summary>
    private static bool StartsWithVolume(Func<Stream> open)
    {
        try
        {
            using var stream = open();
            using var reader = SharpCompress.Readers.ReaderFactory.Open(stream, new SharpCompress.Readers.ReaderOptions { LeaveStreamOpen = true });
            while (reader.MoveToNextEntry())
            {
                if (reader.Entry.IsDirectory)
                    continue;
                return ArchiveFormats.Of(reader.Entry.Key ?? "") != ArchiveFormat.None;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // 頭から読めない書庫（7z など）・壊れた書庫は、ほどかない
        }
        return false;
    }

    /// <summary>画像がなく、ファイルがすべて巻の書庫（ほどいてよい）。</summary>
    private static bool IsVolumesOnly(ArchiveReader reader)
    {
        var files = reader.Items.Where(i => !i.FullName.EndsWith('/') && !i.FullName.EndsWith('\\')).ToList();
        return files.Count > 0 && NestedArchives.InnerOf(files).Count == files.Count;
    }

    /// <summary>まとめた zip の中の巻の名前（zip の中の順）。</summary>
    public static IReadOnlyList<string> EntryNames(string bundlePath)
    {
        using var zip = ZipFile.OpenRead(bundlePath);
        return [.. zip.Entries.Where(e => !IsDirectory(e)).Select(e => e.FullName)];
    }

    /// <summary>
    /// 1 シリーズをまとめる。zip を書き（すでにまとめた zip があれば、その巻を先に写して足す）、読み直して確かめてから置き、元の書庫をごみ箱へ移す。
    /// 中の名前が重なったら「名前 (1).rar」にする（中身も大きさも同じものは入れない）。progress には段階・巻・進んだバイト数を渡す。
    /// </summary>
    public static VolumeBundleResult Execute(VolumeBundlePlan plan, IRecycleBin recycleBin, IProgress<VolumeBundleProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        long total;
        try
        {
            total = plan.Members.Sum(m => new FileInfo(m).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new VolumeBundleResult(plan, 0, $"ファイルを読めません: {ex.Message}");
        }
        var recycle = plan.ToRecycle;
        var recycleBytes = recycle.Sum(m => new FileInfo(m).Length);
        if (recycleBin.CheckFits(plan.Folder, recycleBytes) is { } notFit)
            return new VolumeBundleResult(plan, 0, $"元の書庫をごみ箱に入れられないため、まとめません（{notFit}）");
        if (LacksSpace(plan.Folder, total))
            return new VolumeBundleResult(plan, 0, $"ドライブの空きが足りないため、まとめません（{total / 1024 / 1024:N0} MB 必要）");

        var temp = plan.Target + TempSuffix;
        var added = 0;
        var work = total * 2; // 書く分と読み直す分
        try
        {
            var written = new List<(string Name, long Length, byte[] Hash)>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long done = 0;
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false) { Comment = FlattenedComment })
            {
                void Add(string name, long length, DateTimeOffset time, Func<Stream> open, bool checkDuplicate)
                {
                    if (checkDuplicate)
                    {
                        // 同じ名前・大きさの巻がもうあれば、中身も同じなら入れない（ごみ箱から戻したものをまたまとめたときなど）
                        var same = written.Where(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase) && w.Length == length).ToList();
                        if (same.Count > 0)
                        {
                            byte[] hash;
                            using (var check = open())
                                hash = SHA256.HashData(check);
                            if (same.Any(w => w.Hash.AsSpan().SequenceEqual(hash)))
                            {
                                done += length * 2;
                                progress?.Report(new VolumeBundleProgress("同じ巻を飛ばす", name, Math.Min(done, work), work));
                                return;
                            }
                        }
                    }
                    var entryName = UniqueName(names, name);
                    names.Add(entryName);
                    var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                    entry.LastWriteTime = time;
                    using var source = open();
                    using var target = entry.Open();
                    progress?.Report(new VolumeBundleProgress("書き込み", entryName, Math.Min(done, work), work));
                    var digest = CopyHashing(source, target, n =>
                    {
                        done += n;
                        progress?.Report(new VolumeBundleProgress("書き込み", entryName, Math.Min(done, work), work));
                    }, cancellationToken);
                    written.Add((entryName, length, digest));
                }

                // 巻の書庫の中に、さらに巻の書庫だけが入っているもの（「作品名_01-05.rar」の中に 1〜5 巻の rar）は、ほどいて中の巻を並べる
                // （2026-12-01。zip・rar・rar の 3 段になると、走査は画像のない「混在」と判定し、ビューアもその巻を開けない。中の巻はそのまま入れる）
                void AddInner(ArchiveReader reader, DateTimeOffset time)
                {
                    foreach (var inner in NestedArchives.InnerOf(reader.Items))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Add(inner.Name, inner.Length, inner.ModifiedUtc is { } modified ? new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc)) : time,
                            () => reader.OpenItem(inner), true);
                    }
                }

                void AddEntry(ZipArchiveEntry entry, bool checkDuplicate)
                {
                    if (!StartsWithVolume(entry.Open))
                    {
                        Add(entry.FullName, entry.Length, entry.LastWriteTime, entry.Open, checkDuplicate);
                        return;
                    }
                    // 書庫は読み返せる場所でないと開けないので、いったん zip の隣に取り出す（書きかけと同じ名前の後ろ。落ちて残ったら次に消す）
                    var part = $"{plan.Target}{TempSuffix}.part{Path.GetExtension(entry.Name)}";
                    TryDelete(part);
                    try
                    {
                        using (var source = entry.Open())
                        using (var target = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                            CopyHashing(source, target, null, cancellationToken);
                        using var reader = ArchiveReader.Open(part);
                        if (IsVolumesOnly(reader))
                            AddInner(reader, entry.LastWriteTime);
                        else
                            Add(entry.FullName, entry.Length, entry.LastWriteTime, entry.Open, checkDuplicate);
                    }
                    finally
                    {
                        TryDelete(part);
                    }
                }

                void AddFile(string member)
                {
                    var info = new FileInfo(member);
                    if (ArchiveFormats.Of(member) != ArchiveFormat.None)
                    {
                        ArchiveReader? reader = null;
                        try
                        {
                            reader = ArchiveReader.Open(member);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
                        {
                            // 読めない書庫は、そのまま入れる（ほどかない）
                        }
                        using (reader)
                        {
                            if (reader is not null && IsVolumesOnly(reader))
                            {
                                AddInner(reader, info.LastWriteTimeUtc);
                                return;
                            }
                        }
                    }
                    Add(info.Name, info.Length, info.LastWriteTimeUtc, () => new FileStream(member, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20), true);
                }

                if (plan.TargetExists)
                {
                    using var old = ZipFile.OpenRead(plan.Target);
                    foreach (var entry in old.Entries.Where(e => !IsDirectory(e)))
                        AddEntry(entry, false);
                }
                foreach (var member in plan.Members.Where(m => !string.Equals(m, plan.Target, StringComparison.OrdinalIgnoreCase)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var before = written.Count;
                    if (IsBundle(member))
                    {
                        using var other = ZipFile.OpenRead(member);
                        foreach (var entry in other.Entries.Where(e => !IsDirectory(e)))
                            AddEntry(entry, true);
                    }
                    else
                        AddFile(member);
                    added += written.Count - before;
                }
            }
            var checkedBytes = Math.Min(done, total); // 書き終えたら、残りは読み直す分（飛ばした巻は 2 倍で足してある）
            if (Verify(temp, written, (entry, n) =>
                {
                    checkedBytes += n;
                    progress?.Report(new VolumeBundleProgress("確認", entry, Math.Min(checkedBytes, work), work));
                }, cancellationToken) is { } bad)
            {
                TryDelete(temp);
                return new VolumeBundleResult(plan, 0, $"書いた zip を読み直すと元と違ったため、まとめません（{bad}）");
            }
            MoveIntoPlace(temp, plan.Target);
        }
        catch (OperationCanceledException)
        {
            TryDelete(temp);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            TryDelete(temp);
            return new VolumeBundleResult(plan, 0, ex.Message);
        }
        progress?.Report(new VolumeBundleProgress("ごみ箱へ", $"元の書庫 {recycle.Count} 個", work, work));
        var recycleError = recycle.Count == 0 ? null : recycleBin.MoveToRecycleBin(recycle);
        return new VolumeBundleResult(plan, added, null, recycleError);
    }

    /// <summary>まとめた zip の中の巻の名前を変える（拡張子を書かなければ前の拡張子を付ける）。失敗したら理由。</summary>
    public static string? RenameEntry(string bundlePath, string entryName, string newName, CancellationToken cancellationToken = default)
    {
        newName = newName.Trim();
        if (WorkFileOperations.ValidateName(newName) is { } invalid)
            return invalid;
        var extension = Path.GetExtension(entryName);
        if (!ArchiveExtensions.Contains(Path.GetExtension(newName)))
            newName += extension;
        if (string.Equals(newName, entryName, StringComparison.Ordinal))
            return null;
        try
        {
            var names = EntryNames(bundlePath);
            if (!names.Contains(entryName, StringComparer.Ordinal))
                return "巻が見つかりません（ほかで変わった可能性があります）";
            if (names.Any(n => !string.Equals(n, entryName, StringComparison.Ordinal) && string.Equals(n, newName, StringComparison.OrdinalIgnoreCase)))
                return $"「{newName}」はもうあります";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        return Rewrite(bundlePath, name => string.Equals(name, entryName, StringComparison.Ordinal) ? newName : name, null, cancellationToken);
    }

    /// <summary>
    /// まとめた zip から巻を消す（巻を取り出してファイルにし、ごみ箱へ移す。ごみ箱から戻せる）。最後の 1 巻は消さない。失敗したら理由。
    /// </summary>
    public static string? DeleteEntry(string bundlePath, string entryName, IRecycleBin recycleBin, CancellationToken cancellationToken = default)
    {
        var folder = Path.GetDirectoryName(bundlePath)!;
        string extracted;
        try
        {
            using var zip = ZipFile.OpenRead(bundlePath);
            var files = zip.Entries.Where(e => !IsDirectory(e)).ToList();
            var entry = files.FirstOrDefault(e => string.Equals(e.FullName, entryName, StringComparison.Ordinal));
            if (entry is null)
                return "巻が見つかりません（ほかで変わった可能性があります）";
            if (files.Count == 1)
                return "最後の巻は消せません（作品ごと削除してください）";
            if (recycleBin.CheckFits(bundlePath, entry.Length) is { } notFit)
                return $"ごみ箱に入れられないため、消しません（{notFit}）";
            if (LacksSpace(folder, new FileInfo(bundlePath).Length))
                return "ドライブの空きが足りないため、消せません";
            var name = Path.GetFileName(entry.Name);
            extracted = UniquePath(folder, Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
            using var source = entry.Open();
            using var target = new FileStream(extracted, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
            source.CopyTo(target);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        if (Rewrite(bundlePath, name => name, name => string.Equals(name, entryName, StringComparison.Ordinal), cancellationToken) is { } error)
        {
            TryDelete(extracted);
            return error;
        }
        return recycleBin.MoveToRecycleBin([extracted]) is { } recycleError
            ? $"zip からは消しましたが、取り出した巻をごみ箱へ移せませんでした（{extracted} に残っています）: {recycleError}"
            : null;
    }

    /// <summary>zip を書き直す（名前を変える・巻を除く）。読み直して確かめてから入れ替える。</summary>
    private static string? Rewrite(string bundlePath, Func<string, string> rename, Func<string, bool>? remove, CancellationToken cancellationToken)
    {
        var temp = bundlePath + TempSuffix;
        try
        {
            if (LacksSpace(Path.GetDirectoryName(bundlePath)!, new FileInfo(bundlePath).Length))
                return "ドライブの空きが足りないため、書き直せません";
            var written = new List<(string Name, long Length, byte[] Hash)>();
            using (var old = ZipFile.OpenRead(bundlePath))
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create) { Comment = old.Comment })
            {
                foreach (var entry in old.Entries.Where(e => !IsDirectory(e)))
                {
                    if (remove?.Invoke(entry.FullName) == true)
                        continue;
                    var name = rename(entry.FullName);
                    var copy = zip.CreateEntry(name, CompressionLevel.NoCompression);
                    copy.LastWriteTime = entry.LastWriteTime;
                    using var source = entry.Open();
                    using var target = copy.Open();
                    written.Add((name, entry.Length, CopyHashing(source, target, null, cancellationToken)));
                }
            }
            if (Verify(temp, written, null, cancellationToken) is { } bad)
            {
                TryDelete(temp);
                return $"書き直した zip を読み直すと元と違ったため、やめました（{bad}）";
            }
            MoveIntoPlace(temp, bundlePath);
            return null;
        }
        catch (OperationCanceledException)
        {
            TryDelete(temp);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            return ex.Message;
        }
    }

    /// <summary>書いた zip の巻が、書いたときの名前・大きさ・SHA-256 と同じか（違えば理由）。</summary>
    private static string? Verify(string path, IReadOnlyList<(string Name, long Length, byte[] Hash)> written, Action<string, int>? read,
        CancellationToken cancellationToken)
    {
        using var zip = ZipFile.OpenRead(path);
        var entries = zip.Entries.Where(e => !IsDirectory(e)).ToList();
        if (entries.Count != written.Count)
            return $"巻の数が {entries.Count} / {written.Count}";
        for (var k = 0; k < entries.Count; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (name, length, hash) = written[k];
            if (entries[k].FullName != name || entries[k].Length != length)
                return $"「{name}」の名前か大きさ";
            using var stream = entries[k].Open();
            if (!CopyHashing(stream, Stream.Null, n => read?.Invoke(name, n), cancellationToken).AsSpan().SequenceEqual(hash))
                return $"「{name}」の中身";
        }
        return null;
    }

    private static byte[] CopyHashing(Stream source, Stream target, Action<int>? copied, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
            target.Write(buffer, 0, read);
            copied?.Invoke(read);
        }
        return hash.GetHashAndReset();
    }

    /// <summary>書いた zip を置く（前の zip があれば入れ替える。ほかが一瞬開いていることがあるので少し待ってやりなおす）。</summary>
    private static void MoveIntoPlace(string temp, string target)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(300);
            }
        }
    }

    /// <summary>「名前.zip」がもうあれば「名前 (1).zip」「名前 (2).zip」…。</summary>
    public static string UniquePath(string folder, string stem, string extension)
    {
        var path = Path.Combine(folder, stem + extension);
        for (var n = 1; File.Exists(path) || Directory.Exists(path); n++)
            path = Path.Combine(folder, $"{stem} ({n}){extension}");
        return path;
    }

    /// <summary>zip の中で名前が重なったら「名前 (1).rar」…（大文字・小文字は問わない）。</summary>
    public static string UniqueName(IReadOnlySet<string> names, string name)
    {
        if (!names.Contains(name))
            return name;
        var directory = name.LastIndexOf('/') is var slash and >= 0 ? name[..(slash + 1)] : "";
        var file = name[directory.Length..];
        var stem = Path.GetFileNameWithoutExtension(file);
        var extension = Path.GetExtension(file);
        for (var n = 1; ; n++)
        {
            var candidate = $"{directory}{stem} ({n}){extension}";
            if (!names.Contains(candidate))
                return candidate;
        }
    }

    private static bool IsDirectory(ZipArchiveEntry entry) => entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');

    private static bool LacksSpace(string folder, long bytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            return root is not null && new DriveInfo(root).AvailableFreeSpace < bytes + 256L * 1024 * 1024;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
