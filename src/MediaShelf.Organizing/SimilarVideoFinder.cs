using System.Collections.Concurrent;

namespace MediaShelf.Organizing;

/// <summary>比べる動画の 1 本。</summary>
public sealed record VideoCandidate(string Key, double Seconds);

/// <summary>似ている 2 本。PartAt は、短いほう（Short）が長いほう（Long）の何秒めから始まるか（全体が似ているなら null）。</summary>
public sealed record VideoMatch(string Short, string Long, float Score, double? PartAt);

/// <summary>組の 1 本。BestScore は組のほかの動画との一致度のうち一番高いもの。PartAt は、ほかの動画の一部なら、その何秒めからか。</summary>
public sealed record SimilarVideoMember(string Key, float BestScore, double? PartAt);

/// <summary>似ている動画の組（2 本以上）。</summary>
public sealed record SimilarVideoGroup(IReadOnlyList<SimilarVideoMember> Members, float MinScore, float MaxScore);

/// <summary>
/// 似ている動画（docs/design/features/video-duplicates.md）。長さの近いものは決まった割合の 5 枚で、長さの違うものは 10 秒ごとのコマの並びで比べる。
/// どちらも全部の組は比べない（前者は長さで並べた窓の中だけ、後者は目印の 3 か所が合ったものだけ）。
/// コマのベクトルは長さ 1 にそろえたもので、使えないコマ（黒・白・フェードなど）は null。
/// </summary>
public static class SimilarVideoFinder
{
    public const float DefaultThreshold = SimilarImageFinder.DefaultThreshold;

    /// <summary>長さが同じとみなす差（秒）。</summary>
    public const double DefaultGap = 3;

    /// <summary>全体を比べるコマの位置（長さに対する割合）。</summary>
    public static readonly IReadOnlyList<double> Positions = [0.1, 0.3, 0.5, 0.7, 0.9];

    /// <summary>「一部が同じ」を探すコマの間隔（秒）と、その枚数の上限。</summary>
    public const int GridStep = 10;
    public const int MaxGrid = 120;

    /// <summary>「一部が同じ」にする、続けて合うコマの数。</summary>
    public const int LeastRun = 6;

    /// <summary>短いほうのコマのうち、合わなければならない割合（オープニングだけが同じ別の回を組にしない）。</summary>
    public const double LeastCover = 0.7;

    /// <summary>全体を比べるのに要る、両方とも使えるコマの数。</summary>
    private const int LeastCommon = 3;

    /// <summary>10 秒ごとのコマの枚数（短くて「一部が同じ」を探せない動画は 0）。</summary>
    public static int GridCount(double seconds)
    {
        var count = Math.Min(MaxGrid, (int)(Math.Max(0, seconds - 0.5) / GridStep) + 1);
        return count < LeastRun ? 0 : count;
    }

    /// <summary>長さの差が gap 秒以内の相手がいる動画（全体を比べるコマが要るもの）。</summary>
    public static IReadOnlySet<string> NeedPositions(IReadOnlyList<VideoCandidate> videos, double gap = DefaultGap)
    {
        var sorted = videos.OrderBy(v => v.Seconds).ToList();
        var need = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < sorted.Count; i++)
            if (sorted[i].Seconds - sorted[i - 1].Seconds <= gap)
            {
                need.Add(sorted[i - 1].Key);
                need.Add(sorted[i].Key);
            }
        return need;
    }

    /// <summary>長さの近い動画を比べる。framesOf は <see cref="Positions"/> のコマ。</summary>
    public static IReadOnlyList<VideoMatch> FindWhole(IReadOnlyList<VideoCandidate> videos, Func<string, IReadOnlyList<float[]?>?> framesOf,
        float threshold = DefaultThreshold, double gap = DefaultGap, CancellationToken cancellationToken = default)
    {
        var sorted = videos.OrderBy(v => v.Seconds).ThenBy(v => v.Key, StringComparer.Ordinal)
            .Select(v => (Video: v, Frames: framesOf(v.Key))).Where(v => v.Frames is not null).ToList();
        var found = new List<VideoMatch>();
        for (var i = 0; i < sorted.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var j = i + 1; j < sorted.Count && sorted[j].Video.Seconds - sorted[i].Video.Seconds <= gap; j++)
                if (Average(sorted[i].Frames!, sorted[j].Frames!) is { } score && score >= threshold)
                    found.Add(new(sorted[i].Video.Key, sorted[j].Video.Key, score, null));
        }
        return found;
    }

    private static float? Average(IReadOnlyList<float[]?> a, IReadOnlyList<float[]?> b)
    {
        var (sum, count) = (0f, 0);
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
            if (a[i] is { } x && b[i] is { } y)
            {
                sum += Dot(x, y);
                count++;
            }
        return count >= LeastCommon ? sum / count : null;
    }

    /// <summary>
    /// 短いほうの目印の位置（秒）。並びの 1/4・1/2・3/4 のあたりの 3 か所を、1 秒ごとに 10 秒ぶん。どこで切られていても、
    /// 1 か所につきどれか 1 枚が、長いほうの 10 秒ごとのコマとほぼ同じ時刻になる。短すぎる動画は空。
    /// </summary>
    public static IReadOnlyList<int> AnchorTimes(double seconds)
    {
        var count = GridCount(seconds);
        return count == 0 ? [] : [.. Windows(count).SelectMany(w => Enumerable.Range(w * GridStep, GridStep))];
    }

    private static int[] Windows(int count) => [count / 4, count / 2, Math.Min(count * 3 / 4, count - 2)];

    /// <summary>
    /// 短いほうが長いほうの一部かもしれない組と、そのずれ（秒。PartAt）。目印の 3 か所のうち 2 か所以上が同じずれで合ったものだけなので、
    /// このあと <see cref="CheckPart"/> で並びの全部を確かめる。gridOf は 10 秒ごとのコマ、anchorsOf は <see cref="AnchorTimes"/> のコマ（ほかのスレッドからも呼ぶ）。
    /// </summary>
    public static IReadOnlyList<VideoMatch> FindPartCandidates(IReadOnlyList<VideoCandidate> videos, Func<string, IReadOnlyList<float[]?>> gridOf,
        Func<string, IReadOnlyList<float[]?>> anchorsOf, float threshold = DefaultThreshold, double gap = DefaultGap,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        var sorted = videos.Where(v => GridCount(v.Seconds) > 0).OrderBy(v => v.Seconds).ThenBy(v => v.Key, StringComparer.Ordinal).ToList();
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        var anchors = new FrameSketch?[]?[sorted.Count]; // ベクトルのままだと、数千本で何 GB にもなる
        Parallel.For(0, sorted.Count, options, i =>
        {
            var frames = anchorsOf(sorted[i].Key);
            anchors[i] = Moves(frames, threshold) ? [.. frames.Select(FrameSketch.Of)] : null;
        });
        var found = new ConcurrentBag<VideoMatch>();
        var done = 0;
        Parallel.For(0, sorted.Count, options, j =>
        {
            var video = sorted[j];
            if (sorted[0].Seconds < video.Seconds - gap)
            {
                var grid = gridOf(video.Key);
                FrameSketch?[] rough = [.. grid.Select(FrameSketch.Of)];
                for (var i = 0; i < j && video.Seconds - sorted[i].Seconds > gap; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (windows, maxShift) = (Windows(GridCount(sorted[i].Seconds)), video.Seconds - sorted[i].Seconds + gap);
                    if (anchors[i] is { } small && MayMatch(small, windows, rough, maxShift)
                        && BestShift(anchorsOf(sorted[i].Key), windows, grid, maxShift, threshold) is { } best)
                        found.Add(new(sorted[i].Key, video.Key, best.Score, best.Shift));
                }
            }
            progress?.Report((Interlocked.Increment(ref done), sorted.Count));
        });
        return [.. found.OrderBy(m => m.Short, StringComparer.Ordinal).ThenBy(m => m.Long, StringComparer.Ordinal)];
    }

    /// <summary>3 か所が互いに似ている（ずっと同じ絵の）動画は、どのずれでも合ってしまうので比べない。</summary>
    private static bool Moves(IReadOnlyList<float[]?> anchors, float threshold)
    {
        var first = Enumerable.Range(0, anchors.Count / GridStep).Select(w => anchors.Skip(w * GridStep).Take(GridStep).FirstOrDefault(f => f is not null)).OfType<float[]>().ToList();
        return first.Count >= 2 && first.SelectMany((a, i) => first.Skip(i + 1).Select(b => Dot(a, b))).Any(score => score < threshold);
    }

    /// <summary>粗い見本だけで、2 か所以上が合うずれがありそうか（なければ、正確に比べなくてよい）。</summary>
    private static bool MayMatch(FrameSketch?[] anchors, int[] windows, FrameSketch?[] grid, double maxShift)
    {
        for (var second = 0; second < GridStep; second++)
            for (var t = windows[0] + (second > 0 ? 1 : 0); t < grid.Length && (t - windows[0]) * GridStep - second <= maxShift; t++)
            {
                var hits = 0;
                for (var w = 0; w < windows.Length; w++)
                    if (t + windows[w] - windows[0] is var at && at < grid.Length && grid[at] is { } frame && anchors[w * GridStep + second] is { } mine && mine.IsNear(frame))
                        hits++;
                if (hits >= 2)
                    return true;
            }
        return false;
    }

    private static (float Score, int Shift)? BestShift(IReadOnlyList<float[]?> anchors, int[] windows, IReadOnlyList<float[]?> grid, double maxShift, float threshold)
    {
        List<(int Hits, float Score, int Shift)>? found = null;
        for (var second = 0; second < GridStep; second++) // 目印の中の何秒めが、長いほうのコマと同じ時刻か
            for (var t = 0; t < grid.Count; t++)
            {
                // 1 か所めの second 秒めが、長いほうの t 枚めに当たるとしたときのずれ
                var shift = (t - windows[0]) * GridStep - second;
                if (shift < 0)
                    continue;
                if (shift > maxShift)
                    break;
                var (hits, sum) = (0, 0f);
                for (var w = 0; w < windows.Length; w++)
                    if (t + windows[w] - windows[0] is var at && at < grid.Count && grid[at] is { } frame && anchors[w * GridStep + second] is { } mine
                        && Dot(mine, frame) is var score && score >= threshold)
                    {
                        hits++;
                        sum += score;
                    }
                if (hits >= 2)
                    (found ??= []).Add((hits, sum / hits, shift));
            }
        if (found is null)
            return null;
        // 同じ場面が続く間は、どのずれでも同じくらい合う。いちばん合うずれの続きの真ん中を取る
        var best = found.Max();
        var same = found.Where(f => f.Hits == best.Hits && f.Score >= best.Score - SameScore).Select(f => f.Shift).ToHashSet();
        var (first, last) = (best.Shift, best.Shift);
        while (same.Contains(first - 1))
            first--;
        while (same.Contains(last + 1))
            last++;
        return (best.Score, (first + last) / 2);
    }

    private const float SameScore = 0.01f;

    /// <summary>ずれをそろえた並び（同じ番号が同じ時刻）を比べ、短いほうが長いほうの一部ならその一致度（合ったコマの平均）を返す。</summary>
    public static float? CheckPart(IReadOnlyList<float[]?> small, IReadOnlyList<float[]?> large, float threshold = DefaultThreshold)
    {
        var (run, longest, matched, usable, sum) = (0, 0, 0, 0, 0f);
        for (var i = 0; i < Math.Min(small.Count, large.Count); i++)
        {
            if (small[i] is not { } a || large[i] is not { } b)
                continue; // 黒いコマなどは、続きを切らない
            usable++;
            var score = Dot(a, b);
            if (score < threshold)
            {
                run = 0;
                continue;
            }
            longest = Math.Max(longest, ++run);
            matched++;
            sum += score;
        }
        return longest >= LeastRun && matched >= LeastCover * usable ? sum / matched : null;
    }

    /// <summary>つながったものを 1 組にする（一致度の高い組から。組の中も一致度の高い順）。</summary>
    public static IReadOnlyList<SimilarVideoGroup> Group(IEnumerable<VideoMatch> matches)
    {
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Root(string key)
        {
            while (parent.TryGetValue(key, out var up) && up != key)
                key = up;
            return key;
        }
        var list = matches.ToList();
        foreach (var m in list)
        {
            parent.TryAdd(m.Short, m.Short);
            parent.TryAdd(m.Long, m.Long);
            var (a, b) = (Root(m.Short), Root(m.Long));
            if (a != b)
                parent[a] = b;
        }
        return
        [
            .. list.GroupBy(m => Root(m.Short), StringComparer.Ordinal).Select(g =>
            {
                var members = g.SelectMany(m => new[] { m.Short, m.Long }).Distinct(StringComparer.Ordinal).Select(key =>
                {
                    var mine = g.Where(m => m.Short == key || m.Long == key).ToList();
                    // 全体が似ている相手がいるものは「一部」と言わない
                    var part = mine.Any(m => m.PartAt is null) ? null : mine.Where(m => m.Short == key).OrderByDescending(m => m.Score).FirstOrDefault();
                    return new SimilarVideoMember(key, mine.Max(m => m.Score), part?.PartAt);
                });
                return new SimilarVideoGroup([.. members.OrderByDescending(m => m.BestScore).ThenBy(m => m.Key, StringComparer.Ordinal)], g.Min(m => m.Score), g.Max(m => m.Score));
            }).OrderByDescending(g => g.MaxScore).ThenBy(g => g.Members[0].Key, StringComparer.Ordinal),
        ];
    }

    private static float Dot(float[] a, float[] b) => SimilarImageFinder.Dot(a, b, Math.Min(a.Length, b.Length));
}
