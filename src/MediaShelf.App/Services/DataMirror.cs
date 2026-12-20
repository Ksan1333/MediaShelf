using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>起動時に決めたデータの置き場。<see cref="MirrorTo"/> があれば、終わるときに作業用（SSD）からそこ（HDD）へ書き戻す。</summary>
public sealed record DataPlacement(string WorkDirectory, string? MirrorTo, bool Seeded = false);

/// <summary>
/// データを SSD と HDD の両方に置く（2026-11-12 ユーザー希望「SSDとHDDの両方においてほしい」）。
/// .ksanhub が USB の HDD にあると、サムネイル 1 枚に 0.3 秒ほど、DB の読み出しにも時間がかかり、動作が重かった。
/// そこで、データの場所（.ksanhub\MediaShelf）が %LOCALAPPDATA% と別のドライブにあるときは、
/// %LOCALAPPDATA%\ksanhub-ssd\MediaShelf に写したもの（作業用）で動かし、終わるたびに .ksanhub\MediaShelf へ書き戻す。
/// KsanHub のバックアップ・場所の移動は、これまでどおり .ksanhub\MediaShelf を見る。
/// <list type="bullet">
/// <item>「作る」のデータ（create。ComfyUI とモデルで数十 GB になる）は写さず、いつも .ksanhub 側を使う。</item>
/// <item>初めて（作業用がない）: .ksanhub\MediaShelf を丸ごと写す（ブラウザーのキャッシュは写さない）。</item>
/// <item>書き戻した時点の library.db の大きさと日時を作業用に控える。.ksanhub 側の library.db がそれと違えば
/// （KsanHub で戻したなど）、作業用を .old に退けて写し直す。</item>
/// <item>書き戻しは、終わったあとに別のプロセス（<see cref="MirrorArg"/>）で行う（閉じる処理を待たせない）。
/// 変わったファイルだけ写し、.ksanhub 側のファイルは消さない。DB は SQLite のバックアップで、次に開いた MediaShelf と重なっても壊れない形で写す。</item>
/// </list>
/// </summary>
public static class DataMirror
{
    public const string MirrorArg = "--mirror-data";
    public const string StampFile = ".mirror-stamp";
    public const string LogFile = "mirror.log";
    /// <summary>
    /// 書き戻し中を知らせる名前付きミューテックス。テストでは別の名前にする
    /// （入れてある MediaShelf が裏で書き戻している間に、テストが「書き戻し中」と見て落ちたため。2026-11-13）。
    /// </summary>
    public static string MutexName { get; set; } = @"Local\MediaShelf.DataMirror";
    private const string DatabaseName = "library.db";

    /// <summary>写さないフォルダー（WebView2 のキャッシュ。消えても作り直される）。</summary>
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "ShaderCache", "Crashpad",
    };

    /// <summary>作業用の場所。データの場所が %LOCALAPPDATA% と同じドライブなら null（写さずにそのまま使う）。</summary>
    public static string? FastDirectory(string dataDirectory, string localAppData)
    {
        var data = Path.GetPathRoot(RealPath(dataDirectory));
        var local = Path.GetPathRoot(RealPath(localAppData));
        if (string.IsNullOrEmpty(data) || string.IsNullOrEmpty(local) || string.Equals(data, local, StringComparison.OrdinalIgnoreCase))
            return null;
        return Path.Combine(localAppData, "ksanhub-ssd", "MediaShelf");
    }

    /// <summary>ジャンクション（.ksanhub を移したあとの %USERPROFILE%\.ksanhub など）をたどった本当の場所。</summary>
    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                var info = new DirectoryInfo(current);
                if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                    current = target.FullName;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return current;
    }

    /// <summary>
    /// 起動時に、使う場所を決める。作業用が使えなければ（写せない・空きが足りない・<paramref name="allowSeed"/> が false で写し直しが要る）、
    /// .ksanhub 側をそのまま使う。<paramref name="progress"/> には写した量と全体の量（バイト）を渡す。
    /// </summary>
    public static DataPlacement Prepare(string dataDirectory, string? fastDirectory, bool allowSeed = true, IProgress<(long Done, long Total)>? progress = null)
    {
        if (fastDirectory is null)
            return new DataPlacement(dataDirectory, null);
        var ready = File.Exists(Path.Combine(fastDirectory, StampFile));
        if (ready && (IsMirroring() || !Directory.Exists(dataDirectory) || StampMatches(dataDirectory, fastDirectory)))
            return new DataPlacement(fastDirectory, dataDirectory);
        if (!allowSeed)
            return new DataPlacement(dataDirectory, null);
        try
        {
            Seed(dataDirectory, fastDirectory, progress);
            return new DataPlacement(fastDirectory, dataDirectory, Seeded: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log(fastDirectory, $"写せなかったので .ksanhub 側をそのまま使う: {e.Message}");
            return new DataPlacement(dataDirectory, null);
        }
    }

    /// <summary>ほかの MediaShelf（前回の終わりの書き戻し）が今書き戻しているか。</summary>
    private static bool IsMirroring()
    {
        using var mutex = new Mutex(false, MutexName, out _);
        try
        {
            if (!mutex.WaitOne(0))
                return true;
            mutex.ReleaseMutex();
            return false;
        }
        catch (AbandonedMutexException)
        {
            mutex.ReleaseMutex();
            return false;
        }
    }

    /// <summary>.ksanhub 側の library.db が、最後に書き戻した（写した）ときのままか。</summary>
    public static bool StampMatches(string dataDirectory, string fastDirectory)
    {
        try
        {
            return File.ReadAllLines(Path.Combine(fastDirectory, StampFile)).Contains(Stamp(dataDirectory));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Stamp(string dataDirectory) => StampOf(Path.Combine(dataDirectory, DatabaseName));

    private static string StampOf(string database)
    {
        var db = new FileInfo(database);
        return db.Exists ? $"{db.Length}|{db.LastWriteTimeUtc.Ticks}" : "none";
    }

    /// <summary>印を書く。library.db を置き換える間は、前の印と次の印（<paramref name="next"/>）のどちらでも合うことにする。</summary>
    private static void WriteStamp(string dataDirectory, string fastDirectory, string? next = null)
    {
        var path = Path.Combine(fastDirectory, StampFile);
        File.WriteAllLines(path + ".tmp", next is null ? [Stamp(dataDirectory)] : [Stamp(dataDirectory), next]);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>.ksanhub 側を作業用へ丸ごと写す。前の作業用は .old に退ける（書き戻せていない変更があったときのため。1 つだけ残す）。</summary>
    private static void Seed(string dataDirectory, string fastDirectory, IProgress<(long Done, long Total)>? progress)
    {
        progress?.Report((0, 0)); // 数えている間も窓を出す
        var files = Directory.Exists(dataDirectory) ? Files(dataDirectory, seeding: true).ToList() : [];
        var total = files.Sum(f => f.Length);
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(fastDirectory))!).AvailableFreeSpace;
        if (free < total + (5L << 30))
            throw new IOException($"{Path.GetPathRoot(fastDirectory)} の空きが足りない（要るのは {total >> 30} GB と余裕 5 GB）");

        var seeding = fastDirectory + ".seeding";
        if (Directory.Exists(seeding))
            Directory.Delete(seeding, recursive: true);
        Directory.CreateDirectory(seeding);
        long done = 0;
        progress?.Report((0, total));
        foreach (var file in files)
        {
            var to = Path.Combine(seeding, Path.GetRelativePath(dataDirectory, file.FullName));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            file.CopyTo(to);
            done += file.Length;
            progress?.Report((done, total));
        }
        WriteStamp(dataDirectory, seeding);

        var old = fastDirectory + ".old";
        if (Directory.Exists(fastDirectory))
        {
            if (Directory.Exists(old))
                Directory.Delete(old, recursive: true);
            Directory.Move(fastDirectory, old);
        }
        Directory.Move(seeding, fastDirectory);
        Log(fastDirectory, $"{dataDirectory} から {files.Count:N0} 個（{total / (1024.0 * 1024 * 1024):0.0} GB）を写した");
    }

    /// <summary>写すファイル。キャッシュのフォルダーと、DB の一時ファイル・控えは除く（写し始めるときは library.db-wal も写す）。</summary>
    private static IEnumerable<FileInfo> Files(string directory, bool seeding)
    {
        var pending = new Stack<DirectoryInfo>();
        var top = new DirectoryInfo(directory);
        pending.Push(top);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = current.EnumerateFileSystemInfos().ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo sub)
                {
                    if (!SkippedDirectories.Contains(sub.Name) && sub.LinkTarget is null
                        && !(current == top && sub.Name.Equals(MediaShelf.Creating.CreateFolder.Name, StringComparison.OrdinalIgnoreCase)))
                        pending.Push(sub);
                }
                else if (entry is FileInfo file && Copies(file.Name, seeding))
                    yield return file;
            }
        }
    }

    private static bool Copies(string name, bool seeding) =>
        !name.Equals(StampFile, StringComparison.OrdinalIgnoreCase)
        && !name.Equals(LogFile, StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith(".copying", StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
        && (seeding || !name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase))
        && !name.Equals("LOCK", StringComparison.OrdinalIgnoreCase)
        && !name.Equals("lockfile", StringComparison.OrdinalIgnoreCase);

    private static int _launched;

    /// <summary>終わるときに一度だけ、書き戻すプロセスを裏で起こす（このプロセスが終わるのを待ってから写す）。</summary>
    public static void LaunchMirror(DataPlacement placement)
    {
        if (placement.MirrorTo is not { } target || Interlocked.Exchange(ref _launched, 1) == 1 || Environment.ProcessPath is not { } exe)
            return;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { MirrorArg, placement.WorkDirectory, target, Environment.ProcessId.ToString() })
                start.ArgumentList.Add(arg);
            Process.Start(start);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Log(placement.WorkDirectory, $"書き戻しを始められなかった: {e.Message}");
        }
    }

    /// <summary><see cref="MirrorArg"/> で起こされたときの処理（Program.Main から）。書き戻したら 0。</summary>
    public static int RunMirrorProcess(IReadOnlyList<string> args)
    {
        var at = args.ToList().IndexOf(MirrorArg);
        if (at < 0 || args.Count < at + 3)
            return 2;
        var (from, to) = (args[at + 1], args[at + 2]);
        if (args.Count > at + 3 && int.TryParse(args[at + 3], out var pid))
        {
            try
            {
                using var parent = Process.GetProcessById(pid);
                parent.WaitForExit(TimeSpan.FromMinutes(2));
            }
            catch (ArgumentException) { } // もう終わっている
        }
        using var mutex = new Mutex(false, MutexName, out _);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromMinutes(30)))
                return 3;
        }
        catch (AbandonedMutexException) { }
        try
        {
            return Mirror(from, to) ? 0 : 1;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>
    /// 作業用（<paramref name="from"/>）で変わったファイルを、.ksanhub 側（<paramref name="to"/>）へ写す。
    /// .ksanhub のドライブがなければ（HDD を外している）何もしない。使用中で写せなかったファイルは飛ばして、次回また写す。
    /// </summary>
    public static bool Mirror(string from, string to)
    {
        if (!Directory.Exists(from))
            return false;
        if (Path.GetPathRoot(Path.GetFullPath(to)) is not { } root || !Directory.Exists(root))
        {
            Log(from, $"{to} のドライブが見つからないので書き戻さなかった");
            return false;
        }
        var watch = Stopwatch.StartNew();
        int copied = 0, skipped = 0;
        long bytes = 0;
        foreach (var file in Files(from, seeding: false))
        {
            var target = new FileInfo(Path.Combine(to, Path.GetRelativePath(from, file.FullName)));
            var isDatabase = file.Name.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
            var walPending = isDatabase && new FileInfo(file.FullName + "-wal") is { Exists: true, Length: > 0 };
            if (target.Exists && target.Length == file.Length && target.LastWriteTimeUtc == file.LastWriteTimeUtc && !walPending)
                continue;
            try
            {
                Directory.CreateDirectory(target.DirectoryName!);
                var temp = target.FullName + ".copying";
                var modified = file.LastWriteTimeUtc;
                if (isDatabase)
                    BackupDatabase(file.FullName, temp);
                else
                    file.CopyTo(temp, overwrite: true);
                if (isDatabase && !walPending)
                    File.SetLastWriteTimeUtc(temp, modified); // 次回、変わっていなければ写さない
                // 置き換えたあと、終わる前に PC の電源が切れても、次の起動で書き戻していない変更（設定など）を古いもので上書きしない
                if (target.FullName.Equals(Path.Combine(Path.GetFullPath(to), DatabaseName), StringComparison.OrdinalIgnoreCase))
                    WriteStamp(to, from, StampOf(temp));
                File.Move(temp, target.FullName, overwrite: true);
                if (isDatabase)
                {
                    File.Delete(target.FullName + "-wal");
                    File.Delete(target.FullName + "-shm");
                }
                copied++;
                bytes += file.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
            {
                skipped++;
                try { File.Delete(target.FullName + ".copying"); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            }
        }
        try
        {
            WriteStamp(to, from);
            var old = from + ".old";
            if (Directory.Exists(old))
                Directory.Delete(old, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Log(from, $"{to} へ {copied:N0} 個（{bytes / (1024.0 * 1024):0} MB）を書き戻した（{watch.Elapsed.TotalSeconds:0.0} 秒）"
            + (skipped > 0 ? $"。使用中などで {skipped} 個は次回" : ""));
        return true;
    }

    /// <summary>DB を、開いている MediaShelf があっても崩れない形（SQLite のバックアップ）で写す。</summary>
    private static void BackupDatabase(string source, string destination)
    {
        File.Delete(destination);
        using (var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString()))
        {
            from.Open();
            to.Open();
            from.BackupDatabase(to);
            using var command = to.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE";
            command.ExecuteNonQuery();
        }
    }

    private static void Log(string directory, string text)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, LogFile);
            var lines = File.Exists(path) ? File.ReadAllLines(path).TakeLast(199).ToList() : [];
            lines.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}");
            File.WriteAllLines(path, lines, Encoding.UTF8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
