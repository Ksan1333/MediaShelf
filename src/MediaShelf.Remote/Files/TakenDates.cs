using System.Collections.Concurrent;
using System.Diagnostics;
using MediaShelf.Remote.Data;

namespace MediaShelf.Remote.Files;

/// <summary>撮影日時を読むファイル 1 つ（Rel は公開フォルダーからの道）。</summary>
internal readonly record struct DateRequest(string Rel, string Path, long Size, long? Modified);

/// <summary>
/// 写真・動画の撮影日時をファイルから読み、キャッシュ（remote.db）に入れる（2026-12-16）。ハードディスクでは 1 秒に 50 枚ほどしか読めず、
/// 何万枚もあるフォルダーでは何分もかかる。一覧を待たせるのは少しの間だけにし、残りは裏で読み続けて、次に開いたときに使う。
/// </summary>
internal sealed class TakenDates(RemoteDb db, TimeZoneInfo zone) : IDisposable
{
    private const int Batch = 64;
    /// <summary>これより多いと、待っても読み終わらない：初めに見える分だけを待つ（<see cref="Wait"/> の 1/3）。</summary>
    private const int Few = 150;
    /// <summary>サムネイルなどを送ってから、裏の読みを続けるまでに空ける長さ。</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    private readonly Lock _lock = new();
    private Reading? _now;
    private long _shown;

    /// <summary>読み終わるまで待つ長さ（テストで変える）。</summary>
    internal TimeSpan Wait { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>ファイル 1 つの読み方（テストで変える）。</summary>
    internal Func<string, Taken?> ReadOne { get; set; } = path => MediaInfo.ReadTaken(path, zone);
    /// <summary>いま読んでいるもの（テスト用）。</summary>
    internal Task Working { get { lock (_lock) return _now?.Work ?? Task.CompletedTask; } }

    /// <summary>端末がファイルやサムネイルを読みに来た：裏の読みは、それが落ち着くまで待つ（ハードディスクを取り合うと、サムネイルが倍ほど遅くなる）。</summary>
    public void GiveWay() => Volatile.Write(ref _shown, Stopwatch.GetTimestamp());

    private sealed class Reading(long rootId, string dir, IReadOnlyList<DateRequest> files, TimeSpan wait)
    {
        public long RootId => rootId;
        public string Dir => dir;
        public IReadOnlyList<DateRequest> Files => files;
        public TimeSpan Wait => wait;
        public ConcurrentDictionary<string, Taken?> Found { get; } = new(StringComparer.Ordinal);
        public Task Work { get; set; } = Task.CompletedTask;
        public volatile bool Stop;
    }

    /// <summary>
    /// files の日時を、並びの前から読む。待っている間に読めた分（Rel → 日時。日時がないものは null）を返し、残りは裏で読み続ける。
    /// 同じフォルダーを読んでいる途中なら、そこまでに読めた分をすぐ返す。ほかのフォルダーを読んでいたら、そちらはやめる（読めた分は残り、次に開いたときに続きから読む）。
    /// </summary>
    public IReadOnlyDictionary<string, Taken?> Read(long rootId, string dir, IReadOnlyList<DateRequest> files)
    {
        Reading reading;
        lock (_lock)
        {
            if (_now is { } now && now.RootId == rootId && now.Dir == dir && !now.Work.IsCompleted) return now.Found;
            if (_now is { } before) before.Stop = true;
            reading = _now = new(rootId, dir, files, files.Count > Few ? Wait / 3 : Wait);
            reading.Work = Task.Factory.StartNew(() => ReadAll(reading), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        reading.Work.Wait(reading.Wait);
        return reading.Found;
    }

    private void ReadAll(Reading r)
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            foreach (var part in r.Files.Chunk(Batch))
            {
                // 一覧を待たせている間は急ぐ。そのあとは、端末が何も読んでいないときに 1 つずつ読む
                bool Hurry() => Stopwatch.GetElapsedTime(started) < r.Wait;
                var rows = new ConcurrentBag<(string Rel, CacheRow Row)>();
                Parallel.ForEach(part, new ParallelOptions { MaxDegreeOfParallelism = Hurry() ? Math.Clamp(Environment.ProcessorCount, 1, 4) : 1 }, f =>
                {
                    while (!r.Stop && !Hurry() && Stopwatch.GetElapsedTime(Volatile.Read(ref _shown)) < Quiet) Thread.Sleep(50);
                    if (r.Stop) return;
                    var taken = One(f.Path);
                    rows.Add((f.Rel, new CacheRow(f.Size, f.Modified ?? 0, taken?.AtMs, taken?.SourceName, null)));
                    r.Found[f.Rel] = taken;
                });
                db.PutCache(r.RootId, [.. rows]);
                if (r.Stop) return;
            }
        }
        catch (SqliteError) { /* サーバーを閉じている途中など。入らなかった分は、次に開いたときに読む */ }
    }

    /// <summary>壊れたファイルが 1 つあっても、フォルダーは開けるようにする。</summary>
    private Taken? One(string path)
    {
        try { return ReadOne(path); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    public void Dispose()
    {
        Reading? last;
        lock (_lock) last = _now;
        if (last is null) return;
        last.Stop = true;
        last.Work.Wait(TimeSpan.FromSeconds(2));
    }
}
