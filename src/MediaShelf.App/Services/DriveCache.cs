using System.Diagnostics;
using System.IO;

namespace MediaShelf.App.Services;

/// <summary>ドライブ 1 つの、読んだときの値（Root は「E:\」、Label は「MAIN (E:)」）。</summary>
public sealed record DriveSnapshot(string Root, string Label, long TotalBytes, long FreeBytes);

/// <summary>
/// ドライブの一覧・名前・空きを裏のスレッドで読んで持つ（2026-11-20 フリーズ対策 #3）。
/// 止まっている HDD は、名前・空き・準備ができているかを問い合わせると、回り出すまで（数秒〜10 秒ほど）返らない
/// （見張りの記録: フォルダー画面を開いたときに、ドライブの一覧を読む間に画面が 8.94 秒止まっていた）。
/// 画面のスレッドでは問い合わせず、ここで持っている値を使う。読み直すのは、アプリを開いたとき・ドライブの抜き差し（WM_DEVICECHANGE）・
/// 使うときに前に読んでから <see cref="MaxAge"/> たっていたとき。決まった間隔で読み続けることはしない（止まった HDD を起こし続けないため）。
/// ほかのドライブへの問い合わせ（フォルダーがあるか・ファイルを開く）も <see cref="QueryAsync{T}"/> で画面のスレッドの外で行う。
/// </summary>
/// <param name="read">ドライブを読む（テストでは偽のドライブ）。</param>
/// <param name="background">false なら、読む・問い合わせるのを呼んだスレッドで済ませる（<see cref="Inline"/>）。</param>
public sealed class DriveCache(Func<IReadOnlyList<DriveSnapshot>>? read = null, bool background = true)
{
    /// <summary>これより前に読んだ値は、使うときに裏で読み直す。</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 読む・問い合わせるのを、呼んだスレッドで済ませる（前と同じ）。テスト・見本の画面の既定
    /// （テストの仕組みは await の続きを別のスレッドで動かすので、裏で読むと、テストの操作と画面の作り直しが同時に走ることがある）。
    /// アプリは裏で読むもの（AppComposition が作る）を使う。
    /// </summary>
    public static DriveCache Inline(Func<IReadOnlyList<DriveSnapshot>>? read = null) => new(read, background: false);

    /// <summary>裏のスレッドで読む・問い合わせるか（アプリ）。false はテスト・見本の画面。</summary>
    public bool InBackground { get; } = background;

    private readonly Func<IReadOnlyList<DriveSnapshot>> _read = read ?? ReadAll;
    private readonly object _gate = new();
    private IReadOnlyList<DriveSnapshot> _drives = [];
    private long _readAt = -1; // Stopwatch の時刻。-1 はまだ読んでいない
    private bool _invalidated;
    private Task<bool>? _reading;

    /// <summary>最後に読んだドライブ（ドライブ文字の順。まだ読んでいなければ空）。</summary>
    public IReadOnlyList<DriveSnapshot> Drives => Volatile.Read(ref _drives);

    /// <summary>一度でも読み終えたか。</summary>
    public bool HasRead => Interlocked.Read(ref _readAt) >= 0;

    /// <summary>読み直したほうがよいか（まだ読んでいない・読んでから <see cref="MaxAge"/> たった・抜き差しがあった）。読んでいる途中なら false。</summary>
    public bool IsStale
    {
        get
        {
            lock (_gate)
            {
                if (_reading is { IsCompleted: false })
                    return false;
                var at = Interlocked.Read(ref _readAt);
                return at < 0 || _invalidated || Stopwatch.GetElapsedTime(at) > MaxAge;
            }
        }
    }

    /// <summary>読み込みの途中か。</summary>
    public bool IsReading
    {
        get
        {
            lock (_gate)
                return _reading is { IsCompleted: false };
        }
    }

    /// <summary>ドライブの抜き差しがあった（次に使うときに読み直す）。</summary>
    public void Invalidate()
    {
        lock (_gate)
            _invalidated = true;
    }

    /// <summary>裏で読み直す。読んでいる途中なら、その読み込みを待つ。読んだ結果が前と違えば true。</summary>
    public Task<bool> RefreshAsync()
    {
        if (!InBackground)
        {
            lock (_gate)
                _invalidated = false;
            return Task.FromResult(ReadNow());
        }
        lock (_gate)
        {
            if (_reading is { IsCompleted: false } running)
                return running;
            _invalidated = false;
            return _reading = Task.Run(ReadNow);
        }
    }

    private bool ReadNow()
    {
        var before = Drives;
        IReadOnlyList<DriveSnapshot> drives;
        try
        {
            drives = _read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            drives = before; // 読めなければ前の値のまま（読んだ時刻は進める。MaxAge たってから使うときにまた読む。すぐ読み直し続けないため）
        }
        Volatile.Write(ref _drives, drives);
        Interlocked.Exchange(ref _readAt, Stopwatch.GetTimestamp());
        return !drives.SequenceEqual(before);
    }

    /// <summary>
    /// ドライブに問い合わせる処理（フォルダーがあるか・ファイルを開くなど。止まっている HDD は回り出すまで返らない）を、画面のスレッドの外で動かす。
    /// <see cref="InBackground"/> が false なら、ここで動かす（失敗も返す Task に入れる）。
    /// </summary>
    public Task<T> QueryAsync<T>(Func<T> query)
    {
        if (InBackground)
            return Task.Run(query);
        try
        {
            return Task.FromResult(query());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    /// <summary>ドライブの名前（「MAIN (E:)」）。まだ読んでいない・ないドライブは、問い合わせずにドライブ文字だけを返す。</summary>
    public string LabelOf(string root)
    {
        var letter = root.TrimEnd('\\');
        foreach (var drive in Drives)
        {
            if (string.Equals(drive.Root.TrimEnd('\\'), letter, StringComparison.OrdinalIgnoreCase))
                return drive.Label;
        }
        return letter;
    }

    /// <summary>ドライブの名前の書き方（名前がなければ「ローカル ディスク (C:)」）。</summary>
    public static string FormatLabel(string? volumeLabel, string root) =>
        $"{(string.IsNullOrWhiteSpace(volumeLabel) ? "ローカル ディスク" : volumeLabel)} ({root.TrimEnd('\\')})";

    /// <summary>
    /// この PC の使えるドライブを読む（裏のスレッドで呼ぶ。CD・DVD と準備のできていないドライブは除く）。
    /// ドライブごとに同時に問い合わせる（止まっている HDD が 2 台あっても、待つのは回り出すいちばん遅い 1 台の分だけ）。
    /// </summary>
    public static IReadOnlyList<DriveSnapshot> ReadAll()
    {
        var drives = DriveInfo.GetDrives()
            .Where(d => d.DriveType is not (DriveType.CDRom or DriveType.NoRootDirectory or DriveType.Unknown)) // 種類はメディアに問い合わせずにわかる
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var read = new DriveSnapshot?[drives.Count];
        Parallel.For(0, drives.Count, i => read[i] = ReadOne(drives[i]));
        return [.. read.OfType<DriveSnapshot>()];
    }

    private static DriveSnapshot? ReadOne(DriveInfo drive)
    {
        try
        {
            if (!drive.IsReady)
                return null;
            var root = drive.RootDirectory.FullName;
            return new DriveSnapshot(root, FormatLabel(drive.VolumeLabel, root), drive.TotalSize, drive.TotalFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // 読んでいる間に外された・読めないドライブは出さない
        }
    }
}
