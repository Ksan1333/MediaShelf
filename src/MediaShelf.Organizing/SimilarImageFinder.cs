using System.Numerics;

namespace MediaShelf.Organizing;

/// <summary>似ている画像を探す対象の 1 枚。Vector は長さ 1 にそろえた画像のベクトル（MediaShelf Pocket と同じ MobileNetV3 の画像ベクトル）。</summary>
public sealed record SimilarCandidate(string Key, float[] Vector);

/// <summary>組の 1 枚と、組のほかの画像との一致度のうち一番高いもの（0〜1）。</summary>
public sealed record SimilarMember(string Key, float BestScore);

/// <summary>似ている画像の組（2 枚以上）。MinScore・MaxScore は組の中でつながった 2 枚の一致度の小さいほうと大きいほう。</summary>
public sealed record SimilarGroup(IReadOnlyList<SimilarMember> Members, float MinScore, float MaxScore);

/// <summary>
/// 似ている画像（2026-11-24 ユーザー希望「MediaShelf の重複だが、Pocket 版のベクトル分析で一致度 90% 以上のも候補に出してほしい」）。
/// 2 枚のベクトルの内積（長さ 1 なのでコサイン類似度。Pocket の VectorSearchService.cosineSimilarity と同じ）がしきい値以上なら似ているとし、
/// つながったもの（A と B、B と C が似ている）を 1 組にする。中身がまったく同じファイルは呼ぶ側で 1 枚にまとめてから渡す。
/// </summary>
public static class SimilarImageFinder
{
    /// <summary>一致度のしきい値（90%）。</summary>
    public const float DefaultThreshold = 0.90f;

    /// <summary>
    /// 似ている組を、一致度の高い組から順に返す（組の中は一致度の高い順）。全部の 2 枚の組み合わせを比べる（n² / 2 回の内積）ので、
    /// 外側の行ごとに並列にする。progress は比べ終えた行の数と行の数。
    /// </summary>
    public static IReadOnlyList<SimilarGroup> Find(IReadOnlyList<SimilarCandidate> candidates, float threshold = DefaultThreshold,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        var count = candidates.Count;
        if (count < 2)
            return [];
        var dimension = candidates.Min(c => c.Vector.Length);
        // 行ごとに、自分より後ろで似ているものを集める（並列でも重ならない）
        var edges = new List<(int Other, float Score)>?[count];
        var done = 0;
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, count, options, i =>
        {
            var a = candidates[i].Vector;
            List<(int, float)>? found = null;
            for (var j = i + 1; j < count; j++)
            {
                var score = Dot(a, candidates[j].Vector, dimension);
                if (score >= threshold)
                    (found ??= []).Add((j, score));
            }
            edges[i] = found;
            var now = Interlocked.Increment(ref done);
            if (progress is not null && (now & 255) == 0)
                progress.Report((now, count));
        });
        progress?.Report((count, count));

        // つながったものを 1 組にする
        var parent = new int[count];
        for (var i = 0; i < count; i++)
            parent[i] = i;
        int Root(int x)
        {
            while (parent[x] != x)
                x = parent[x] = parent[parent[x]];
            return x;
        }
        var best = new float[count];
        for (var i = 0; i < count; i++)
        {
            if (edges[i] is not { } list)
                continue;
            foreach (var (j, score) in list)
            {
                best[i] = Math.Max(best[i], score);
                best[j] = Math.Max(best[j], score);
                var (ri, rj) = (Root(i), Root(j));
                if (ri != rj)
                    parent[Math.Max(ri, rj)] = Math.Min(ri, rj);
            }
        }
        var groups = new Dictionary<int, List<int>>();
        var scores = new Dictionary<int, (float Min, float Max)>();
        for (var i = 0; i < count; i++)
        {
            if (best[i] <= 0)
                continue;
            var root = Root(i);
            if (!groups.TryGetValue(root, out var members))
                groups[root] = members = [];
            members.Add(i);
            if (edges[i] is { } list)
                foreach (var (_, score) in list)
                    scores[root] = scores.TryGetValue(root, out var s) ? (Math.Min(s.Min, score), Math.Max(s.Max, score)) : (score, score);
        }
        return groups
            .Select(g => new SimilarGroup(
                [.. g.Value.OrderByDescending(i => best[i]).ThenBy(i => candidates[i].Key, StringComparer.Ordinal).Select(i => new SimilarMember(candidates[i].Key, best[i]))],
                scores[g.Key].Min, scores[g.Key].Max))
            .OrderByDescending(g => g.MaxScore).ThenBy(g => g.Members[0].Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>2 つのベクトルの内積（長さ 1 なのでコサイン類似度。-1〜1 に収める）。</summary>
    public static float Dot(float[] a, float[] b, int length)
    {
        var sum = Vector<float>.Zero;
        var i = 0;
        var width = Vector<float>.Count;
        for (; i <= length - width; i += width)
            sum += new Vector<float>(a, i) * new Vector<float>(b, i);
        var total = Vector.Dot(sum, Vector<float>.One);
        for (; i < length; i++)
            total += a[i] * b[i];
        return Math.Clamp(total, -1f, 1f);
    }
}
