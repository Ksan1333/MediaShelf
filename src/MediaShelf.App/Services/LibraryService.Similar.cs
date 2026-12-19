using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using MediaShelf.App.AiTagging;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;

namespace MediaShelf.App.Services;

/// <summary>
/// 似ている画像（2026-11-24 ユーザー希望「MediaShelf の重複だが、Pocket 版のベクトル分析で一致度 90% 以上のも候補に出してほしい。
/// あと両方の画像のサムネイルを出して、サムネをタップしたら確認できるようにもしたい。あとはサイズと日付とフォルダパスとかも見れるといいね」）。
/// 中身が同じファイルを探したあとに、探したフォルダーの画像のベクトル（MediaShelf Pocket と同じモデル。<see cref="OnnxImageEmbedder"/>）を作り、
/// 一致度（内積）が 90% 以上のものを組にする。作ったベクトルは DB に覚え、大きさと更新日時が同じ間は作り直さない。ファイルは読むだけ。
/// </summary>
public sealed partial class LibraryService
{
    /// <summary>手順 4（似ている画像）。手順の数は、似ている画像を探すときだけ 4 にする。</summary>
    public const int SimilarStep = 4;

    /// <summary>似ている画像を探す画像の拡張子（Skia か Windows で読めるもの。動画・ZIP は探さない）。</summary>
    public static readonly IReadOnlySet<string> SimilarImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".png", ".webp", ".bmp", ".gif", ".heic", ".heif", ".avif", ".tif", ".tiff",
    };

    /// <summary>
    /// 画像のベクトルを作るもの（テストでは偽物に替える）。null を返したら似ている画像は探さない（モデルがないとき）。
    /// 既定はアプリの隣の models\image_embedder.onnx。
    /// </summary>
    public Func<IImageEmbedder?> ImageEmbedderFactory { get; set; } =
        () => OnnxImageEmbedder.BundledModelPath() is { } path ? new OnnxImageEmbedder(path) : null;

    /// <summary>一致度のしきい値（0〜1。既定は 90%）。</summary>
    public float SimilarThreshold { get; set; } = SimilarImageFinder.DefaultThreshold;

    /// <summary>列から 1 回の順番で読む画像の数（並べて作る 1 コアあたり）。</summary>
    private const int EmbedBatchPerCore = 4;

    private DuplicateScan FindSimilarImages(DuplicateScan scan, IReadOnlyList<DuplicateCandidate> candidates, IReadOnlyList<DuplicateGroup> exactGroups,
        Func<string, string, DuplicateFile> fileOf, IProgress<DuplicateProgress>? progress, CancellationToken cancellationToken, JobReads? reads)
    {
        var images = candidates.Where(c => SimilarImageExtensions.Contains(Path.GetExtension(c.FullPath))).ToList();
        if (images.Count < 2)
            return scan with { SearchedSimilar = true, SimilarImages = images.Count };
        using var embedder = ImageEmbedderFactory();
        if (embedder is null)
            return scan with { SimilarProblem = "似ている画像を調べるモデルが見つからないので、似ている画像は探していません" };

        // ① 覚えたベクトルを読み、ないもの・変わったものだけを作る
        var keys = images.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var stored = store.GetImageVectors(keys);
        var vectors = new ConcurrentDictionary<string, StoredImageVector>(StringComparer.Ordinal);
        var need = new List<DuplicateCandidate>();
        foreach (var image in images)
        {
            if (stored.TryGetValue(image.Key, out var known) && known.Size == image.Size && known.ModifiedAt == image.Stamp && known.Model == embedder.ModelName)
                vectors[image.Key] = known;
            else
                need.Add(image);
        }
        var unreadable = 0;
        var cancelled = false;
        if (need.Count > 0)
        {
            var pending = new ConcurrentQueue<StoredImageVector>();
            var saveGate = new Lock();
            var clock = Stopwatch.StartNew();
            void Flush(bool force)
            {
                lock (saveGate)
                {
                    if (!force && clock.Elapsed < HashSaveInterval)
                        return;
                    var batch = new List<StoredImageVector>();
                    while (pending.TryDequeue(out var item))
                        batch.Add(item);
                    if (batch.Count > 0)
                        RetryWhileBusy(() => store.SaveImageVectors(batch));
                    clock.Restart();
                }
            }
            var done = 0;
            long doneBytes = 0;
            var totalBytes = need.Sum(c => c.Size);
            progress?.Report(new DuplicateProgress("似ている画像を調べる", 0, need.Count, 0, totalBytes, "", SimilarStep));
            try
            {
                // 読むのと縮めるのが重いので、半分のコアで並べて作る（ONNX Runtime の 1 回の計算は 1 コア）
                var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
                if (reads is null)
                    Parallel.ForEach(need, options, Embed);
                else
                {
                    // 列に乗せるときは、同じドライブの少しずつの束で順番をもらう（1 枚ずつだと並べて作れない）
                    foreach (var drive in need.GroupBy(c => Path.GetPathRoot(c.FullPath), StringComparer.OrdinalIgnoreCase))
                        foreach (var batch in drive.Chunk(options.MaxDegreeOfParallelism * EmbedBatchPerCore))
                            reads.ReadHeavy(batch[0].FullPath, () => Parallel.ForEach(batch, options, Embed));
                }

                void Embed(DuplicateCandidate image)
                {
                    try
                    {
                        var embedding = embedder.Embed(image.FullPath);
                        var item = new StoredImageVector(image.Key, image.Size, image.Stamp, embedder.ModelName, embedding.Width, embedding.Height, embedding.Vector);
                        vectors[image.Key] = item;
                        pending.Enqueue(item);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
                        or InvalidOperationException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
                    {
                        Interlocked.Increment(ref unreadable);
                    }
                    var now = Interlocked.Increment(ref done);
                    var bytes = Interlocked.Add(ref doneBytes, image.Size);
                    progress?.Report(new DuplicateProgress("似ている画像を調べる", now, need.Count, bytes, totalBytes, image.FullPath, SimilarStep));
                    Flush(false);
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            finally
            {
                Flush(true);
            }
        }
        if (cancelled)
            return scan with { Cancelled = true };

        // ② 中身がまったく同じファイルは 1 枚にまとめる（ほかは中身が同じ組に出る）
        var exactOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var copiesOf = new Dictionary<string, IReadOnlyList<DuplicateCandidate>>(StringComparer.Ordinal);
        foreach (var group in exactGroups)
        {
            copiesOf[group.Hash] = group.Files;
            foreach (var file in group.Files)
                exactOf[file.Key] = group.Hash;
        }
        var seenExact = new HashSet<string>(StringComparer.Ordinal);
        var compared = new List<SimilarCandidate>();
        var stampOf = images.ToDictionary(c => c.Key, c => c.Stamp, StringComparer.Ordinal);
        foreach (var image in images)
        {
            if (!vectors.TryGetValue(image.Key, out var vector))
                continue;
            if (exactOf.TryGetValue(image.Key, out var hash) && !seenExact.Add(hash))
                continue;
            compared.Add(new SimilarCandidate(image.Key, vector.Vector));
        }

        // ③ 比べる
        var rowProgress = progress is null ? null : new Progress<(int Done, int Total)>(p =>
            progress.Report(new DuplicateProgress("似ている画像を比べる", p.Done, p.Total, 0, 0, "", SimilarStep)));
        IReadOnlyList<SimilarGroup> groups;
        try
        {
            groups = SimilarImageFinder.Find(compared, SimilarThreshold, rowProgress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return scan with { Cancelled = true };
        }
        var sets = groups.Select(g =>
        {
            var files = g.Members.Select(m =>
            {
                var vector = vectors[m.Key];
                IReadOnlyList<string> copies = exactOf.TryGetValue(m.Key, out var hash)
                    ? [.. copiesOf[hash].Where(c => c.Key != m.Key).Select(c => c.FullPath)]
                    : [];
                return fileOf(m.Key, stampOf[m.Key]) with { Similarity = m.BestScore, PixelWidth = vector.Width, PixelHeight = vector.Height, SameContent = copies };
            }).ToList();
            return new SimilarImageSet(string.Join("|", files.Select(f => f.FullPath.ToUpperInvariant()).Order(StringComparer.Ordinal)), files, g.MinScore, g.MaxScore);
        }).ToList();
        return scan with { SimilarSets = sets, SearchedSimilar = true, SimilarImages = compared.Count, SimilarUnreadable = unreadable };
    }

    /// <summary>一致度の表記（「96%」。切り捨て。0.9 未満にならないよう、90% は 0.9 以上だけに付く）。</summary>
    public static string SimilarityText(float score) => $"{Math.Floor(score * 100 + 0.001).ToString(CultureInfo.InvariantCulture)}%";
}
