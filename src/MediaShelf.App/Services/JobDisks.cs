using System.Collections.Concurrent;
using System.IO;
using MediaShelf.Core.Jobs;
using MediaShelf.Platform;

namespace MediaShelf.App.Services;

/// <summary>フォルダーの乗っている物理ディスクを、裏の作業の「使うもの」にする。ドライブの文字が違っても、同じディスクなら同じ札になる。</summary>
public static class JobDisks
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<JobResource>> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>ディスクに聞くので、画面のスレッドでは呼ばない。</summary>
    public static IReadOnlyList<JobResource> For(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? path;
        // 外付けはつなぎ直すと番号が変わるので、覚えるのは作業 1 回の間だけにする（Forget）
        return Known.GetOrAdd(root, static r =>
        {
            var name = r.TrimEnd('\\');
            var numbers = PhysicalDisks.NumbersOf(r);
            if (numbers.Count == 0)
                return [new JobResource($"disk:{name.ToUpperInvariant()}", 1, name)]; // ネットワークなど
            return [.. numbers.Select(n => Describe(n, name))];
        });
    }

    private static JobResource Describe(int number, string name)
    {
        var solid = PhysicalDisks.IsSolidState(number);
        return JobResource.Disk(number, solid, $"ディスク {name}{solid switch { true => "（SSD）", false => "（HDD）", null => "" }}");
    }

    public static void Forget() => Known.Clear();
}

/// <summary>ライブラリの長い処理が、ファイルを読む前に列から順番をもらう窓口（列に乗せずに呼ぶときは null を渡す）。</summary>
public sealed class JobReads(JobTurns turns)
{
    /// <summary>path のあるディスクの順番をもらって読む。止めると OperationCanceledException。</summary>
    public void Read(string path, Action read) => turns.Run(JobDisks.For(path), read);

    /// <summary>2 台を使うもの（写す・読み比べる）は、両方のディスクの順番を同時にもらう。</summary>
    public void Read(IEnumerable<string> paths, Action read) => turns.Run([.. paths.SelectMany(JobDisks.For).DistinctBy(r => r.Key)], read);

    /// <summary>重複をごみ箱へ移すもの。先に押した分が終わってから、次の分を移す（作品への影響は、その順で数えて確かめている）。</summary>
    public void Recycle(IEnumerable<string> paths, Action move) => turns.Run([RecycleBin, .. paths.SelectMany(JobDisks.For).DistinctBy(r => r.Key)], move);

    private static readonly JobResource RecycleBin = new("recycle-bin", 1, "ごみ箱");

    /// <summary>読んだあとの計算も重いもの（画像を並べて縮めるなど）。</summary>
    public void ReadHeavy(string path, Action read) => turns.Run([.. JobDisks.For(path), JobResource.HeavyCpu], read);
}
