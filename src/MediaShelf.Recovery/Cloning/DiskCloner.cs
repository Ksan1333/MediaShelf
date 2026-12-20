namespace MediaShelf.Recovery.Cloning;

/// <param name="Retries">読めなかったセクターを読み直す回数。</param>
public sealed record CloneOptions(int Retries = 1);

/// <param name="Pass">1 = 大きく読む、2 = 飛ばした所を小さく読む、3 = 読めないセクターを読み直す。</param>
public readonly record struct CloneProgress(int Pass, long Done, long Total, long Unreadable);

/// <summary>終わりまで読んだ結果（読めない所は 0 のまま）。</summary>
public sealed record CloneResult(long Done, long Unreadable);

/// <summary>続きから写そうとした複製が、別のディスクのものだった。</summary>
public sealed class OtherDiskException() : IOException("この複製は、別のディスクのものです。前と同じディスクをつなぐか、別の名前で写してください");

/// <summary>
/// ディスクを .img に写す（docs/design/data-recovery.md の R1）。大きく読んで読めない所は飛ばし、あとで小さく読み直す。
/// 読めない所が続くときは、持ち主に聞かずに先へ大きく飛び、傷んでいない所を先に写す（傷んだ所を読み続けると、ディスクが先に壊れるので）。
/// 読めた・読めないの地図を隣（.img.map）に残すので、止めても続きから写せる。元は読むだけ。
/// </summary>
public sealed class DiskCloner(IBlockSource source, string imagePath)
{
    internal const int Large = 1 << 20;
    private const int Middle = 64 << 10;

    /// <summary>読めない塊が続いたときに、1 回で飛ばす広さの上限。</summary>
    private const long LongestJump = 1L << 30;

    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(5);

    public static string MapPathOf(string imagePath) => imagePath + ".map";

    /// <summary>ディスクと同じ大きさを先に取る（空きが足りないことが、写し始める前に分かる）。</summary>
    private void Reserve(FileStream image)
    {
        try
        {
            image.SetLength(source.Length);
        }
        catch (IOException)
        {
            image.Dispose();
            File.Delete(imagePath); // 作ったばかりの空のファイル
            throw;
        }
    }

    /// <summary>続きから写すとき、別のディスクをつないでいないかを、写した所の初めと終わりで確かめる（混ざった複製を作らない）。</summary>
    private void CheckSameDisk(FileStream image, CloneMap map)
    {
        var done = map.Of(CloneState.Done);
        if (done.Count == 0)
            return;
        const int Check = 64 << 10;
        var last = done[^1];
        foreach (var (start, length) in new[] { (done[0].Start, Math.Min(Check, done[0].Length)), (Math.Max(last.Start, last.End - Check), Math.Min(Check, last.Length)) })
        {
            var (now, before) = (new byte[length], new byte[length]);
            try
            {
                source.ReadExactly(start, now);
            }
            catch (BadSectorException)
            {
                continue; // 前は読めた所が、傷んで読めなくなった
            }
            image.Position = start;
            image.ReadExactly(before);
            if (!now.AsSpan().SequenceEqual(before))
                throw new OtherDiskException();
        }
    }

    /// <summary>地図（始める前は null）。</summary>
    public CloneMap? Map { get; private set; }

    /// <summary>不良のセクターでないエラー（ケーブルが抜けたなど）と中止は、地図を残してから投げる。</summary>
    public CloneResult Run(CloneOptions options, IProgress<CloneProgress>? progress = null, CancellationToken cancel = default)
    {
        var mapPath = MapPathOf(imagePath);
        // 複製がないのに地図だけあるときや、長さが合わないときは、初めから
        var old = File.Exists(imagePath) && new FileInfo(imagePath).Length == source.Length ? CloneMap.Load(mapPath, source.Length) : null;
        if (old is null && File.Exists(imagePath))
            throw new IOException("同じ名前のファイルがあります。別の名前にしてください");
        Map = old ?? new CloneMap(source.Length);
        using var image = new FileStream(imagePath, old is null ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1);
        if (old is null)
            Reserve(image);
        else
            CheckSameDisk(image, old);
        var saved = System.Diagnostics.Stopwatch.StartNew();
        var buffer = new byte[Large];

        // 地図に「写した」と書くのは、中身がディスクに届いてから
        void Save()
        {
            image.Flush(flushToDisk: true);
            Map.Save(mapPath);
            saved.Restart();
        }

        bool Copy(long start, int count)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var read = source.ReadAt(start, buffer.AsSpan(0, count));
                if (read != count)
                    throw new IOException("ディスクの途中で終わりました。つながっているか確かめてください");
            }
            catch (BadSectorException)
            {
                return false;
            }
            image.Position = start;
            image.Write(buffer, 0, count);
            Map.Set(start, count, CloneState.Done);
            return true;
        }

        void Report(int pass)
        {
            if (saved.Elapsed >= SaveEvery)
                Save();
            progress?.Report(new(pass, Map.BytesOf(CloneState.Done), Map.Length, Unreadable()));
        }

        long Unreadable() => Map.Length - Map.BytesOf(CloneState.Done) - Map.BytesOf(CloneState.Untried);

        // from の様子の所を unit ずつ読む。読めなければ failed にする
        void Pass(int pass, CloneState from, int unit, CloneState failed, bool jump = false)
        {
            foreach (var region in Map.Of(from))
            {
                long skip = 0;
                for (var at = region.Start; at < region.End;)
                {
                    // 塊の境目をそろえる（途中から始めても、セクターの境目を外さない）
                    var count = (int)Math.Min(unit - (at % unit), region.End - at);
                    if (Copy(at, count))
                        skip = 0;
                    else
                    {
                        Map.Set(at, count, failed);
                        // 続けて読めないほど、先へ大きく飛ぶ（飛んだ所は「まだ」のまま残り、あとで戻る）
                        if (jump)
                        {
                            at += skip;
                            skip = skip == 0 ? unit : Math.Min(skip * 2, LongestJump);
                        }
                    }
                    at += count;
                    Report(pass);
                }
            }
        }

        try
        {
            Pass(1, CloneState.Untried, Large, CloneState.Skipped, jump: true);
            Pass(1, CloneState.Untried, Large, CloneState.Skipped); // 飛んだ所
            var sector = Math.Max(512, source.SectorSize);
            Pass(2, CloneState.Skipped, Middle, CloneState.Narrowed);
            Pass(2, CloneState.Narrowed, sector, CloneState.Bad);
            for (var i = 0; i < options.Retries && Map.Of(CloneState.Bad).Count > 0; i++)
                Pass(3, CloneState.Bad, sector, CloneState.Bad);
            return new(Map.BytesOf(CloneState.Done), Unreadable());
        }
        finally
        {
            Save();
        }
    }
}
