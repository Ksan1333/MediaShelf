using System.IO;
using MediaShelf.App.AiTagging;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;

namespace MediaShelf.App.Services;

/// <summary>
/// 似ている動画の組。Files の Video に長さなど、PartAt に「ほかの動画の何秒めから始まる一部か」が入る。SuggestedPath は残す提案。
/// Key は組を見分ける文字列（ファイルのパスを並べたもの）。
/// </summary>
public sealed record SimilarVideoSet(string Key, IReadOnlyList<DuplicateFile> Files, float MinScore, float MaxScore, string SuggestedPath)
{
    public bool HasPart => Files.Any(f => f.PartAt is not null);
}

/// <summary>
/// 似ている動画（docs/design/features/video-duplicates.md）。重複を探したあとに、ffmpeg で取り出したコマを似ている画像と同じモデルでベクトルにして比べる。
/// 調べた結果は index.db に覚え、大きさと更新日時が同じ間は読み直さない。
/// </summary>
public sealed partial class LibraryService
{
    /// <summary>動画を読むもの（テスト・見本の画面では偽物に替える）。ffmpeg がなければ null。</summary>
    public Func<IVideoReader?> VideoReaderFactory { get; set; } = () => null;

    private readonly Lazy<IndexStore> _index = new(() => new IndexStore(Path.Combine(store.DataDirectory, IndexStore.FileName)));

    /// <summary>「集める」の設定の ffmpeg（なければ null）。</summary>
    public static string? FfmpegOf(string dataDirectory)
    {
        var tools = Path.Combine(dataDirectory, "collect", "tools", "ffmpeg.exe");
        try
        {
            if (CollectTakeover.IsOwned(dataDirectory)
                && new Store(Path.Combine(dataDirectory, CollectImport.FileName)).GetSetting(SettingKeys.FfmpegPath) is { Length: > 0 } chosen && File.Exists(chosen))
                return chosen;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
        return File.Exists(tools) ? tools : null;
    }

    /// <summary>重複を探した結果のファイルから、似ている動画を探す（ファイルは読むだけ。UI スレッドの外で呼ぶ）。</summary>
    public DuplicateScan FindSimilarVideos(DuplicateScan scan, IProgress<DuplicateProgress>? progress = null, CancellationToken cancellationToken = default, JobReads? reads = null) =>
        scan.FindVideos?.Invoke(progress, cancellationToken, reads) ?? scan;

    private DuplicateScan FindSimilarVideos(DuplicateScan scan, IReadOnlyList<DuplicateCandidate> candidates, IReadOnlyList<DuplicateGroup> exactGroups,
        IReadOnlyList<string> bases, Func<string, string, DuplicateFile> fileOf, IProgress<DuplicateProgress>? progress, CancellationToken cancel, JobReads? reads)
    {
        // 中身がまったく同じものは 1 本だけ比べる（ほかは中身が同じ組に出る）
        var exactOf = exactGroups.SelectMany(g => g.Files.Select(f => (f.Key, Group: g))).ToDictionary(f => f.Key, f => f.Group, StringComparer.Ordinal);
        var all = candidates.Where(c => FileClassifier.Classify(c.FullPath) == FileCategory.Video).ToList();
        var videos = all.Where(c => !exactOf.TryGetValue(c.Key, out var group) || group.Files.First(f => all.Any(v => v.Key == f.Key)).Key == c.Key).ToList();
        if (videos.Count < 2)
            return scan with { SearchedSimilarVideos = true, SimilarVideos = videos.Count };
        if (VideoReaderFactory() is not { } reader)
            return scan with { SimilarVideoProblem = "ffmpeg が見つからないので、動画は比べていません（設定の「集める」（なければ「機能」でオンにします）の「yt-dlp と ffmpeg を自動で入手」で入ります）" };
        using var embedder = ImageEmbedderFactory();
        if (embedder is null)
            return scan with { SimilarVideoProblem = "動画を調べるモデルが見つからないので、動画は比べていません" };
        var index = _index.Value;

        void Read(string path, Action read)
        {
            if (reads is null)
                read();
            else
                reads.ReadHeavy(path, read);
        }

        try
        {
            // ① 長さ・縦横・形式
            var known = index.GetVideoProbes();
            var present = candidates.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
            if (scan.Unreadable.Count == 0) // 読めないフォルダーがあるときは、なくなったのか分からない
                index.ForgetVideos([.. known.Keys.Where(k => !present.Contains(k) && bases.Any(b => IsUnderFolder(k, b)))]);
            var probes = new Dictionary<string, VideoProbe>(StringComparer.Ordinal);
            var unread = new List<DuplicateCandidate>();
            foreach (var video in videos)
                if (known.TryGetValue(video.Key, out var probe) && probe.Size == video.Size && probe.ModifiedAt == video.Stamp)
                    probes[video.Key] = probe;
                else
                    unread.Add(video);
            for (var i = 0; i < unread.Count; i++)
            {
                var video = unread[i];
                progress?.Report(new DuplicateProgress("動画の長さを読む", i, unread.Count, 0, 0, video.FullPath));
                VideoInfo? info = null;
                Read(video.FullPath, () => info = reader.Probe(video.FullPath, cancel));
                var probe = new VideoProbe(video.Key, video.Size, video.Stamp, info?.Seconds ?? 0, info?.Width ?? 0, info?.Height ?? 0, info?.BitRate ?? 0, info?.Codec ?? "");
                if (info is not null || CanOpen(video.FullPath))
                    index.SaveVideoProbe(probe);
                probes[video.Key] = probe;
            }

            // ② 要るコマだけを取り出してベクトルにする
            var compared = videos.Where(v => probes[v.Key].Seconds > 0).Select(v => new VideoCandidate(v.Key, probes[v.Key].Seconds)).ToList();
            var positions = SimilarVideoFinder.NeedPositions(compared, VideoLengthGap);
            var grids = compared.Where(v => SimilarVideoFinder.GridCount(v.Seconds) > 0).ToList();
            var hasParts = grids.Count > 1 && grids.Max(v => v.Seconds) - grids.Min(v => v.Seconds) > VideoLengthGap;
            static int[] PositionTimes(double seconds) => [.. SimilarVideoFinder.Positions.Select(p => (int)(p * seconds * 1000))];
            static int[] GridTimes(double seconds) => [.. Enumerable.Range(0, SimilarVideoFinder.GridCount(seconds)).Select(i => i * SimilarVideoFinder.GridStep * 1000)];
            static int[] AnchorTimes(double seconds) => [.. SimilarVideoFinder.AnchorTimes(seconds).Select(s => s * 1000)];
            var pathOf = videos.ToDictionary(v => v.Key, v => v.FullPath, StringComparer.Ordinal);
            var work = new List<(string Key, int[] Times)>();
            foreach (var video in compared)
            {
                cancel.ThrowIfCancellationRequested();
                IEnumerable<int> times = positions.Contains(video.Key) ? PositionTimes(video.Seconds) : [];
                if (hasParts)
                    times = times.Concat(GridTimes(video.Seconds)).Concat(AnchorTimes(video.Seconds));
                if (Missing(video.Key, times) is { Length: > 0 } missing)
                    work.Add((video.Key, missing));
            }
            int[] Missing(string key, IEnumerable<int> times) => [.. times.Distinct().Except(index.GetFrameTimes(key, embedder.ModelName)).Order()];
            for (var i = 0; i < work.Count; i++)
            {
                progress?.Report(new DuplicateProgress("動画のコマを調べる", i, work.Count, 0, 0, pathOf[work[i].Key]));
                Extract(work[i].Key, work[i].Times);
            }
            void Extract(string key, int[] times) => Read(pathOf[key], () =>
            {
                var frames = reader.Frames(pathOf[key], [.. times.Select(t => t / 1000.0)], cancel);
                var vectors = new FrameVector[times.Length];
                Parallel.For(0, times.Length, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
                    n => vectors[n] = new(times[n], frames[n] is { } rgb && IsUsableFrame(rgb) ? embedder.EmbedFrame(rgb) : null));
                if (frames.Any(f => f is not null) || CanOpen(pathOf[key]))
                    index.SaveFrames(key, embedder.ModelName, vectors);
            });

            // ③ 比べる
            progress?.Report(new DuplicateProgress("似ている動画を比べる", 0, compared.Count, 0, 0, ""));
            IReadOnlyList<float[]?> Load(string key, IReadOnlyList<int> times)
            {
                var frames = index.GetFrames(key, embedder.ModelName);
                return [.. times.Select(t => frames.GetValueOrDefault(t))];
            }
            var matches = SimilarVideoFinder.FindWhole([.. compared.Where(v => positions.Contains(v.Key))], k => Load(k, PositionTimes(probes[k].Seconds)),
                SimilarThreshold, VideoLengthGap, cancel).ToList();
            if (hasParts)
            {
                var found = SimilarVideoFinder.FindPartCandidates(grids, k => Load(k, GridTimes(probes[k].Seconds)), k => Load(k, AnchorTimes(probes[k].Seconds)), SimilarThreshold, VideoLengthGap,
                    progress is null ? null : new Progress<(int Done, int Total)>(p => progress.Report(new DuplicateProgress("似ている動画を比べる", p.Done, p.Total, 0, 0, ""))), cancel);
                for (var i = 0; i < found.Count; i++)
                {
                    // 長いほうの 10 秒ごとのコマと同じ時刻のコマを、短いほうから取り出して確かめる
                    var part = found[i];
                    progress?.Report(new DuplicateProgress("一部が同じかを確かめる", i, found.Count, 0, 0, pathOf[part.Short]));
                    var shift = (int)part.PartAt!.Value * 1000;
                    int[] large = [.. GridTimes(probes[part.Long].Seconds).Where(t => t >= shift && t - shift < (probes[part.Short].Seconds - 0.5) * 1000)];
                    int[] small = [.. large.Select(t => t - shift)];
                    if (Missing(part.Short, small) is { Length: > 0 } missing)
                        Extract(part.Short, missing);
                    if (SimilarVideoFinder.CheckPart(Load(part.Short, small), Load(part.Long, large), SimilarThreshold) is { } score)
                        matches.Add(part with { Score = score });
                }
            }

            var stampOf = videos.ToDictionary(v => v.Key, v => v.Stamp, StringComparer.Ordinal);
            var sets = SimilarVideoFinder.Group(matches).Select(g =>
            {
                var files = g.Members.Select(m => fileOf(m.Key, stampOf[m.Key]) with
                {
                    Similarity = m.BestScore,
                    PartAt = m.PartAt,
                    Video = probes[m.Key],
                    PixelWidth = probes[m.Key].Width,
                    PixelHeight = probes[m.Key].Height,
                    SameContent = exactOf.TryGetValue(m.Key, out var same) ? [.. same.Files.Where(f => f.Key != m.Key).Select(f => f.FullPath)] : [],
                }).Where(f => File.Exists(f.FullPath)).ToList(); // 調べている間に、ごみ箱へ移したもの
                return files.Count < 2 ? null : new SimilarVideoSet(string.Join("|", files.Select(f => f.FullPath.ToUpperInvariant()).Order(StringComparer.Ordinal)), files, g.MinScore, g.MaxScore,
                    SuggestVideoToKeep(files).FullPath);
            }).OfType<SimilarVideoSet>().ToList();
            return scan with { SimilarVideoSets = sets, SearchedSimilarVideos = true, SimilarVideos = compared.Count, SimilarVideoUnreadable = videos.Count - compared.Count };
        }
        catch (OperationCanceledException)
        {
            return scan with { Cancelled = true };
        }
    }

    /// <summary>今開けるか。読めなかったのが、ドライブが外れた・使用中のためなら、「読めない動画」とは覚えない（次に調べ直す）。</summary>
    private static bool CanOpen(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return file.ReadByte() >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>長さが同じとみなす差（秒）。</summary>
    public double VideoLengthGap { get; set; } = SimilarVideoFinder.DefaultGap;

    /// <summary>黒・白・フェードの途中など、明るさのばらつきが小さいコマは使わない（どの動画でも似てしまう）。</summary>
    internal static bool IsUsableFrame(ReadOnlySpan<byte> rgb)
    {
        const double Least = 10; // 明るさ 0〜255 の標準偏差
        double sum = 0, squares = 0;
        var count = rgb.Length / 3;
        for (var i = 0; i < rgb.Length; i += 3)
        {
            var light = 0.299 * rgb[i] + 0.587 * rgb[i + 1] + 0.114 * rgb[i + 2];
            sum += light;
            squares += light * light;
        }
        var mean = sum / count;
        return squares / count - mean * mean >= Least * Least;
    }

    /// <summary>残す提案: 一部だけのものより全体、そのなかで解像度 → ビットレート → 新しい形式の順。</summary>
    public static DuplicateFile SuggestVideoToKeep(IEnumerable<DuplicateFile> files) => files
        .OrderBy(f => f.PartAt is null ? 0 : 1)
        .ThenByDescending(f => (long)f.PixelWidth * f.PixelHeight)
        .ThenByDescending(f => f.Video?.BitRate ?? 0)
        .ThenByDescending(f => f.Video?.Codec switch { "av1" => 3, "hevc" or "vp9" => 2, "h264" or "vp8" => 1, _ => 0 })
        .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
        .First();
}
