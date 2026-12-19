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

    /// <summary>
    /// 今の形で書いた zip に付けるコメント（巻は無圧縮の zip・巻の中の巻はほどいた・範囲の巻はフォルダーごとに分けた）。
    /// 付いていないまとめた zip は、次の走査で 1 回だけ今の形に作り直す。
    /// </summary>
    public const string CurrentComment = "MediaShelf: volumes as zip v2";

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

    // 2026-12-01 ユーザー指摘「商業誌で一緒に出来てないやつある」: 「_02_06-10_14-16r」「_01_07w」のように番号がいくつも並ぶ名前（前の番号は 2 桁以上）と、
    // 「_04_fixw」「_05s-06sbsz」のように番号の後ろの文字が長い名前も、巻の番号として除く
    [GeneratedRegex(@"^(?<key>.+?)(?:[ _\-.]+v?\d{2,4}[a-z]{0,4}\d?(?:[-~～]v?\d{1,4}[a-z]{0,4}\d?)?)*[ _\-.]+v?\d{1,4}[a-z]{0,4}\d?(?:[-~～]v?\d{1,4}[a-z]{0,4}\d?)?(?:[ _\-]?(?:fix[a-z]?|[a-z]{1,4}\d?))?(?:[ _]*\(\d+\))?[ _\-]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumePattern();

    [GeneratedRegex(@"^(?<key>.+?)[ _　]*(?:第)?\d{1,4}(?:[-~～]\d{1,4})?巻.*$", RegexOptions.CultureInvariant)]
    private static partial Regex JapaneseVolumePattern();

    /// <summary>シリーズの名前を比べる形（大文字・小文字と、空白・_・- の違いは問わない）。</summary>
    public static string CompareKey(string key) => SeparatorRun().Replace(key, " ").Trim().ToUpperInvariant();

    [GeneratedRegex(@"[ _\-　]+")]
    private static partial Regex SeparatorRun();

    [GeneratedRegex(@"^(?<stem>.+?) \(\d+\)$")]
    private static partial Regex CopyNumber();

    /// <summary>この間に書庫が入ったフォルダーは、まだ入れている途中とみる。</summary>
    public static readonly TimeSpan ArrivalWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 書庫を入れている途中のフォルダーか（within の間に、まとめた zip でない書庫が入った）。途中でまとめると、同じディスクのコピーと
    /// 取り合いになって両方が遅くなる（2026-12-18 ユーザー「漫画の自動zip結合がめっちゃ時間かかってる」。外付けの HDD で 1 秒に 1〜4 MB だった）。
    /// </summary>
    public static bool IsReceiving(string folder, TimeSpan within)
    {
        if (within <= TimeSpan.Zero)
            return false;
        var since = DateTime.UtcNow - within;
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles()
                .Any(f => ArchiveExtensions.Contains(f.Extension) && ArrivedUtc(f) > since && !IsBundle(f.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>フォルダーに入った時刻（コピーは元の更新日時を引き継ぐことがあるので、作った日時も見る）。</summary>
    private static DateTime ArrivedUtc(FileInfo file) => file.CreationTimeUtc > file.LastWriteTimeUtc ? file.CreationTimeUtc : file.LastWriteTimeUtc;

    /// <summary>
    /// フォルダーのすぐ下の書庫から、まとめるシリーズを決める（中のフォルダーは見ない）。巻が 2 つ以上あるシリーズと、rar など zip でない書庫（巻が 1 つ・巻の番号がないものも。zip に詰め替える）。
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
            if (name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) || name.Contains(TempSuffix + ".", StringComparison.OrdinalIgnoreCase))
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
            if (ArrivedUtc(new FileInfo(path)) > newest)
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
                if (IsZip(path))
                {
                    if (!IsBundle(path))
                        continue;
                    bundle = true;
                    key = CopyNumber().Match(stem) is { Success: true } copy ? copy.Groups["stem"].Value : stem;
                }
                else
                    key = stem; // 巻の番号のない rar なども、その名前の zip に詰め替える（2026-12-01 ユーザー「rar を zip 化して。そうしないと開くのが遅い」）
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
                // 前の形でまとめた zip は、今の形に作り直す（2026-12-01。下の Execute）
                if (bundles.FirstOrDefault(NeedsRework) is { } nested)
                    plans.Add(new VolumeBundlePlan(folder, key, nested, true, [nested]));
                continue;
            }
            // 巻が 1 つだけのシリーズは、rar など zip でない巻だけ zip に詰め替える（2026-12-01 ユーザー「走査をすると同時に rar を zip 化して。
            // そうしないと開くのが遅いから」。前は巻が 2 つ以上のシリーズだけまとめていた）。zip の巻 1 つはそのまま
            if (volumes.Count + bundles.Count < 2 && IsZip(volumes[0]))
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

    private static bool IsZip(string path) => string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase);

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

    /// <summary>今の形（<see cref="CurrentComment"/>）でない、まとめた zip か。読めない zip は false。</summary>
    public static bool NeedsRework(string bundlePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(bundlePath);
            return zip.Comment != CurrentComment;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>書庫の中のファイル（フォルダーの項目は除く）。</summary>
    private static List<ArchiveItem> FilesOf(ArchiveReader reader) =>
        [.. reader.Items.Where(i => !i.FullName.EndsWith('/') && !i.FullName.EndsWith('\\'))];

    /// <summary>画像がなく、ファイルがすべて巻の書庫（ほどいてよい）。</summary>
    private static bool IsVolumesOnly(IReadOnlyList<ArchiveItem> files) => files.Count > 0 && NestedArchives.InnerOf(files).Count == files.Count;

    [GeneratedRegex(@"(?<a>\d{1,4})[a-z]?\d?[-~～]v?(?<b>\d{1,4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RangePattern();

    /// <summary>
    /// 名前に巻の範囲（「_v02-04」「_05-07」）がある巻の中の、巻ごとのフォルダー（巻の名前・書庫の中の場所）。分けないなら null。
    /// 巻の名前は、フォルダーの数が範囲の巻の数と同じなら元の名前の番号を 1 つずつにしたもの（「作品名_v02」。フォルダーの名前では、ほかの巻と並び順がそろわない）、
    /// 違えば「元の名前 - フォルダーの名前」
    /// （2026-12-01 ユーザー「たまに2-4のような巻がある。…それも全部解きほぐしてほしい」）。
    /// 1 つだけのフォルダーは中へ進み、画像の入ったフォルダーが 2 つ以上並んだところで分ける。そこより上に画像がある・
    /// フォルダーの数が範囲の巻の数より多い（話ごとのフォルダーなど）ときは分けない。
    /// </summary>
    public static IReadOnlyList<(string Name, string Prefix)>? SplitFolders(IReadOnlyList<string> paths, string stem)
    {
        if (RangePattern().Matches(stem).LastOrDefault() is not { } range)
            return null;
        var first = int.Parse(range.Groups["a"].Value, System.Globalization.CultureInfo.InvariantCulture);
        var last = int.Parse(range.Groups["b"].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (last <= first || last - first > 50)
            return null;
        var normalized = paths.Select(p => p.Replace('\\', '/').Trim('/')).ToList();
        var prefix = "";
        while (true)
        {
            var under = normalized.Where(p => prefix.Length == 0 || p.StartsWith(prefix + "/", StringComparison.Ordinal))
                .Select(p => prefix.Length == 0 ? p : p[(prefix.Length + 1)..]).ToList();
            if (under.Any(p => !p.Contains('/') && IsImage(p)))
                return null;
            var folders = under.Where(p => p.Contains('/')).Select(p => p[..p.IndexOf('/')]).Distinct(StringComparer.Ordinal)
                .Where(f => under.Any(p => p.StartsWith(f + "/", StringComparison.Ordinal) && IsImage(p))).ToList();
            if (folders.Count == 0)
                return null;
            if (folders.Count == 1)
            {
                prefix = prefix.Length == 0 ? folders[0] : $"{prefix}/{folders[0]}";
                continue;
            }
            if (folders.Count > last - first + 1)
                return null;
            var ordered = folders.OrderBy(f => f, NaturalStringComparer.Instance).ToList();
            var numbered = ordered.Count == last - first + 1;
            var head = stem[..range.Index];
            var width = range.Groups["a"].Value.Length;
            return [.. ordered.Select((f, k) => (
                numbered ? head + (first + k).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(width, '0') : $"{stem} - {f}",
                prefix.Length == 0 ? f : $"{prefix}/{f}"))];
        }
    }

    private static bool IsImage(string path) => FileClassifier.Classify(Path.GetFileName(path)) == FileCategory.Image;

    /// <summary>zip の中の巻の名前に使えない文字を _ にする（巻を取り出して消すときにファイル名になる）。</summary>
    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string([.. name.Select(c => invalid.Contains(c) ? '_' : c)]).Trim();
    }

    private static DateTimeOffset ZipTime(DateTime? utc, DateTimeOffset fallback)
    {
        var time = utc is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : fallback;
        return time.Year is >= 1980 and <= 2107 ? time : fallback.Year is >= 1980 and <= 2107 ? fallback : new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    /// <summary>書いたバイト数と SHA-256 を数えながら書くストリーム（作った巻の zip を、確かめるために数える）。</summary>
    private sealed class HashingWriteStream(Stream inner, Action<int>? wrote) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public long Count { get; private set; }

        public byte[] Hash() => _hash.GetHashAndReset();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Count;

        public override long Position
        {
            get => Count;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            inner.Write(buffer);
            Count += buffer.Length;
            wrote?.Invoke(buffer.Length);
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _hash.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// ファイルを頭から順に読んで SHA-256 の印（「sha256:…」）を返す。同じ巻を二度入れないために使い、RAR・7z を開く前の先読みも兼ねる
    /// （RAR の目録は書庫のあちこちに散らばっていて、HDD では 781 ページの目録を読むのに 50 秒かかった。順に読めば数秒で、中身は Windows のキャッシュに残る）。
    /// </summary>
    private static string HashTag(Func<Stream> open, CancellationToken cancellationToken)
    {
        using var stream = open();
        return Tag(CopyHashing(stream, Stream.Null, null, cancellationToken));
    }

    private static string Tag(byte[] hash) => "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();

    /// <summary>巻の印（zip の中の巻のコメント。元の書庫の SHA-256 を空白で区切って並べる）。</summary>
    private static IEnumerable<string> TagsOf(string? comment) =>
        (comment ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t.StartsWith("sha256:", StringComparison.Ordinal));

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
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false) { Comment = CurrentComment })
            {
                // 入れた巻の元の書庫の印（同じ中身の書庫を二度入れない。ごみ箱から戻したものをまたまとめたときなど）
                var known = new HashSet<string>(StringComparer.Ordinal);

                void Skip(string name, long length)
                {
                    done += length * 2;
                    progress?.Report(new VolumeBundleProgress("同じ巻を飛ばす", name, Math.Min(done, work), work));
                }

                // そのまま入れる（もう無圧縮の zip の巻・読めない書庫）。印は元の書庫のもの（なければ中身の SHA-256）
                void Add(string name, DateTimeOffset time, Func<Stream> open, IReadOnlyList<string> tags)
                {
                    var entryName = UniqueName(names, name);
                    names.Add(entryName);
                    var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                    entry.LastWriteTime = ZipTime(time.UtcDateTime, time);
                    byte[] digest;
                    long length = 0;
                    using (var source = open())
                    using (var target = entry.Open())
                    {
                        progress?.Report(new VolumeBundleProgress("書き込み", entryName, Math.Min(done, work), work));
                        digest = CopyHashing(source, target, n =>
                        {
                            done += n;
                            length += n;
                            progress?.Report(new VolumeBundleProgress("書き込み", entryName, Math.Min(done, work), work));
                        }, cancellationToken);
                    }
                    var all = tags.Count > 0 ? tags : [Tag(digest)];
                    entry.Comment = string.Join(' ', all.Distinct());
                    known.UnionWith(all);
                    written.Add((entryName, length, digest));
                }

                // 巻はすべて、画像を無圧縮で入れた zip にする（2026-12-01 ユーザー指摘「ビュワーのサイドバーでクリックしてもなかなか漫画が開かない」:
                // RAR の巻は目録を読むのに時間がかかる。zip は目録が末尾の 1 か所にあり、まとめた zip の中から取り出さずに読める）。画像は作り直さない。
                // 巻の書庫の中に巻の書庫だけが入っているもの（「作品名_01-05.rar」）はほどき、名前に範囲がある巻（「作品名_v02-04.rar」）の巻ごとのフォルダーは
                // 1 巻ずつの zip に分ける（2026-12-01 ユーザー「たまに2-4のような巻がある。…それも全部解きほぐしてほしい」）。
                void WriteConverted(ArchiveReader reader, IReadOnlyList<ArchiveItem> files, IReadOnlyList<(string Name, string Prefix)> groups, DateTimeOffset time,
                    IReadOnlyList<string> tags)
                {
                    var groupOf = new Dictionary<int, int>();
                    var relative = new Dictionary<int, string>();
                    foreach (var item in files)
                    {
                        var path = item.FullName.Replace('\\', '/').Trim('/');
                        for (var g = 0; g < groups.Count; g++)
                        {
                            var prefix = groups[g].Prefix;
                            if (prefix.Length == 0 || path.StartsWith(prefix + "/", StringComparison.Ordinal))
                            {
                                groupOf[item.Index] = g;
                                relative[item.Index] = prefix.Length == 0 ? path : path[(prefix.Length + 1)..];
                                break;
                            }
                        }
                    }
                    // 書庫の中の並びで、組ごとにまとまっていれば、頭から 1 回読むだけで書ける（ソリッドの書庫も速い）
                    var order = reader.Items.Where(i => groupOf.ContainsKey(i.Index)).Select(i => groupOf[i.Index]).ToList();
                    var contiguous = order.Where((g, k) => k == 0 || order[k - 1] != g).GroupBy(g => g).All(run => run.Count() == 1);

                    string? entryName = null;
                    ZipArchiveEntry? entry = null;
                    Stream? entryStream = null;
                    HashingWriteStream? hashing = null;
                    ZipArchive? volume = null;
                    void Begin(int g)
                    {
                        entryName = UniqueName(names, SafeName(groups[g].Name) + ".zip");
                        names.Add(entryName);
                        entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
                        entry.LastWriteTime = ZipTime(time.UtcDateTime, time);
                        entryStream = entry.Open();
                        var shown = entryName;
                        hashing = new HashingWriteStream(entryStream, n =>
                        {
                            done += n;
                            progress?.Report(new VolumeBundleProgress("書き込み", shown, Math.Min(done, work), work));
                        });
                        volume = new ZipArchive(hashing, ZipArchiveMode.Create, leaveOpen: true);
                        progress?.Report(new VolumeBundleProgress("書き込み", shown, Math.Min(done, work), work));
                    }
                    void End()
                    {
                        if (volume is null)
                            return;
                        volume.Dispose();
                        volume = null;
                        var digest = hashing!.Hash();
                        written.Add((entryName!, hashing.Count, digest));
                        hashing.Dispose();
                        hashing = null;
                        entryStream!.Dispose();
                        entryStream = null;
                        var all = tags.Count > 0 ? tags : [Tag(digest)];
                        entry!.Comment = string.Join(' ', all.Distinct());
                        known.UnionWith(all);
                    }
                    void Put(ArchiveItem item, Stream content)
                    {
                        var page = volume!.CreateEntry(relative[item.Index], CompressionLevel.NoCompression);
                        page.LastWriteTime = ZipTime(item.ModifiedUtc, time);
                        using var output = page.Open();
                        CopyHashing(content, output, null, cancellationToken);
                    }

                    try
                    {
                        if (contiguous)
                        {
                            var current = -1;
                            foreach (var (item, content) in reader.InOrder())
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (!groupOf.TryGetValue(item.Index, out var g))
                                    continue;
                                if (g != current)
                                {
                                    End();
                                    Begin(g);
                                    current = g;
                                }
                                Put(item, content);
                            }
                            End();
                        }
                        else
                        {
                            for (var g = 0; g < groups.Count; g++)
                            {
                                Begin(g);
                                foreach (var item in reader.Items.Where(i => groupOf.TryGetValue(i.Index, out var at) && at == g))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    using var content = reader.OpenItem(item);
                                    Put(item, content);
                                }
                                End();
                            }
                        }
                    }
                    finally
                    {
                        volume?.Dispose();
                        hashing?.Dispose();
                        entryStream?.Dispose();
                    }
                }

                // 1 つの巻を入れる（必要なら zip に詰め替える・ほどく・分ける）。openReader は途中へ飛べる形で書庫を開く（開けなければそのまま入れる）。
                // tags はこの巻の元の書庫の印（ほどいた巻は、外側の書庫の印も）
                void AddVolume(string name, DateTimeOffset time, Func<Stream> raw, Func<ArchiveReader> openReader, IReadOnlyList<string> tags, int depth)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ArchiveReader? reader = null;
                    try
                    {
                        reader = openReader();
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
                    {
                        // 読めない書庫は、そのまま入れる
                    }
                    using (reader)
                    {
                        if (reader is null)
                        {
                            Add(name, time, raw, tags);
                            return;
                        }
                        var files = FilesOf(reader);
                        if (depth < 3 && IsVolumesOnly(files))
                        {
                            foreach (var inner in NestedArchives.InnerOf(files))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                // 中の巻は途中へ飛べる形でないと開けないので、zip の隣に取り出す（書きかけと同じ名前の後ろ。落ちて残ったら次に消す）
                                var part = $"{plan.Target}{TempSuffix}.inner{depth}{Path.GetExtension(inner.Name)}";
                                TryDelete(part);
                                try
                                {
                                    string innerTag;
                                    using (var content = reader.OpenItem(inner))
                                    using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                                        innerTag = Tag(CopyHashing(content, output, null, cancellationToken));
                                    if (known.Contains(innerTag))
                                    {
                                        Skip(inner.Name, 0);
                                        continue;
                                    }
                                    AddVolume(inner.Name, ZipTime(inner.ModifiedUtc, time),
                                        () => new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20), () => ArchiveReader.Open(part),
                                        [innerTag, .. tags], depth + 1);
                                }
                                finally
                                {
                                    TryDelete(part);
                                }
                            }
                            return;
                        }
                        // パスワード付き・圧縮率が異常に高いものは、そのまま入れる
                        if (files.Count == 0 || files.Any(f => f.Encrypted || NestedArchives.IsTooCompressed(f, 16L * 1024 * 1024, 100)))
                        {
                            Add(name, time, raw, tags);
                            return;
                        }
                        var stem = Path.GetFileNameWithoutExtension(name);
                        var split = SplitFolders([.. files.Select(f => f.FullName)], stem);
                        if (split is null && reader.Format == ArchiveFormat.Zip && files.All(f => f.CompressedLength == f.Length))
                        {
                            Add(stem + ".zip", time, raw, tags); // もう無圧縮の zip（名前が .rar・.cbz でも .zip にする）
                            return;
                        }
                        WriteConverted(reader, files, split ?? [(stem, "")], time, tags);
                    }
                }

                // まとめた zip（前の zip・ほかのまとめた zip）の巻: 無圧縮の zip は zip の中から直接、ほかは zip の隣に取り出してから開く
                void AddFromBundle(string bundle, bool skipKnown)
                {
                    var ranges = ZipEntryRanges.Of(bundle);
                    using var source = ZipFile.OpenRead(bundle);
                    var entries = source.Entries.Where(e => !IsDirectory(e)).ToList();
                    for (var k = 0; k < entries.Count; k++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var entry = entries[k];
                        var tags = TagsOf(entry.Comment).ToList();
                        var range = k < ranges.Count ? ranges[k] : null;
                        if (range is { } inPlace && StartsWithZip(bundle, inPlace.Offset, inPlace.Length))
                        {
                            if (tags.Count == 0)
                                tags.Add(HashTag(() => new FileRangeStream(bundle, inPlace.Offset, inPlace.Length), cancellationToken));
                            if (skipKnown && tags.Any(known.Contains))
                            {
                                Skip(entry.FullName, entry.Length);
                                continue;
                            }
                            AddVolume(entry.FullName, entry.LastWriteTime, entry.Open,
                                () => ArchiveReader.Open(() => new FileRangeStream(bundle, inPlace.Offset, inPlace.Length), entry.Name), tags, 0);
                            continue;
                        }
                        var part = $"{plan.Target}{TempSuffix}.part{Path.GetExtension(entry.Name)}";
                        TryDelete(part);
                        try
                        {
                            string partTag;
                            using (var content = entry.Open())
                            using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                                partTag = Tag(CopyHashing(content, output, null, cancellationToken));
                            if (tags.Count == 0)
                                tags.Add(partTag);
                            if (skipKnown && tags.Any(known.Contains))
                            {
                                Skip(entry.FullName, entry.Length);
                                continue;
                            }
                            Func<Stream> raw = () => new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                            if (ArchiveFormats.Of(entry.Name) == ArchiveFormat.None)
                                Add(entry.FullName, entry.LastWriteTime, raw, tags);
                            else
                                AddVolume(entry.FullName, entry.LastWriteTime, raw, () => ArchiveReader.Open(part), tags, 0);
                        }
                        finally
                        {
                            TryDelete(part);
                        }
                    }
                }

                if (plan.TargetExists)
                    AddFromBundle(plan.Target, false);
                foreach (var member in plan.Members.Where(m => !string.Equals(m, plan.Target, StringComparison.OrdinalIgnoreCase)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var before = written.Count;
                    if (IsBundle(member))
                        AddFromBundle(member, true);
                    else
                    {
                        var info = new FileInfo(member);
                        Func<Stream> raw = () => new FileStream(member, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                        var tag = HashTag(raw, cancellationToken); // 先読みも兼ねる
                        if (known.Contains(tag))
                            Skip(info.Name, info.Length);
                        else if (ArchiveFormats.Of(member) == ArchiveFormat.None)
                            Add(info.Name, info.LastWriteTimeUtc, raw, [tag]);
                        else
                            AddVolume(info.Name, info.LastWriteTimeUtc, raw, () => ArchiveReader.Open(member), [tag], 0);
                    }
                    added += written.Count - before;
                }
            }
            // 書き終えたら、残りは読み直す分（詰め替えた巻は元と大きさが違うので、書いた大きさで数え直す）
            var checkedBytes = Math.Min(done, work);
            work = checkedBytes + written.Sum(w => w.Length);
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

    /// <summary>まとめた zip から巻を 1 つ消す（<see cref="DeleteEntries"/>）。</summary>
    public static string? DeleteEntry(string bundlePath, string entryName, IRecycleBin recycleBin, CancellationToken cancellationToken = default) =>
        DeleteEntries(bundlePath, [entryName], recycleBin, cancellationToken);

    /// <summary>
    /// まとめた zip から巻を消す（巻を取り出してファイルにし、ごみ箱へ移す。ごみ箱から戻せる）。何巻でも、zip を書き直すのは 1 回。
    /// 1 巻も残らなくなる消し方はしない。1 つでも見つからない・入らないものがあれば、何も消さない。失敗したら理由。
    /// </summary>
    public static string? DeleteEntries(string bundlePath, IReadOnlyCollection<string> entryNames, IRecycleBin recycleBin, CancellationToken cancellationToken = default)
    {
        var folder = Path.GetDirectoryName(bundlePath)!;
        var names = entryNames.ToHashSet(StringComparer.Ordinal);
        var extracted = new List<string>();
        string? error = null;
        try
        {
            using (var zip = ZipFile.OpenRead(bundlePath))
            {
                var files = zip.Entries.Where(e => !IsDirectory(e)).ToList();
                var entries = files.Where(e => names.Contains(e.FullName)).ToList();
                if (entries.Count == 0 || entries.Count != names.Count)
                    return "巻が見つかりません（ほかで変わった可能性があります）";
                if (files.Count == entries.Count)
                    return files.Count == 1 ? "最後の巻は消せません（作品ごと削除してください）" : "すべての巻は消せません（作品ごと削除してください）";
                if (recycleBin.CheckFits(bundlePath, entries.Sum(e => e.Length)) is { } notFit)
                    return $"ごみ箱に入れられないため、消しません（{notFit}）";
                if (LacksSpace(folder, new FileInfo(bundlePath).Length))
                    return "ドライブの空きが足りないため、消せません";
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(entry.Name);
                    var path = UniquePath(folder, Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
                    using var source = entry.Open();
                    using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
                    extracted.Add(path);
                    source.CopyTo(target);
                }
            }
            error = Rewrite(bundlePath, name => name, names.Contains, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }
        catch (OperationCanceledException)
        {
            extracted.ForEach(TryDelete);
            throw;
        }
        if (error is not null)
        {
            extracted.ForEach(TryDelete); // zip は変えていないので、取り出したものだけを片づける
            return error;
        }
        return recycleBin.MoveToRecycleBin(extracted) is { } recycleError
            ? $"zip からは消しましたが、取り出した巻をごみ箱へ移せませんでした（{(extracted.Count == 1 ? extracted[0] : folder)} に残っています）: {recycleError}"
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
                    copy.Comment = entry.Comment;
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
            try
            {
                MoveIntoPlace(temp, bundlePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(temp);
                return $"ほかの画面・スマホ・アプリがこの zip を開いているようです。閉じてからもう一度試してください（{ex.Message}）";
            }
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 10) // 入れ替える先が開かれていると、Windows は「アクセス拒否」を返す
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

    /// <summary>zip の中の場所の中身が zip か（頭が「PK」）。</summary>
    private static bool StartsWithZip(string path, long offset, long length)
    {
        if (length < 22)
            return false;
        using var stream = new FileRangeStream(path, offset, length);
        Span<byte> head = stackalloc byte[2];
        return stream.ReadAtLeast(head, 2, throwOnEndOfStream: false) == 2 && head[0] == (byte)'P' && head[1] == (byte)'K';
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
