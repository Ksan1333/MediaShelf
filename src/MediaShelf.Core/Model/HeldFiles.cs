using System.Runtime.CompilerServices;

namespace MediaShelf.Core.Model;

/// <summary>
/// アプリが開いたままにしている本のファイル（ビューア・ほかのタブ・分けた窓・小さいビューア・スマホで読んでいる本）。
/// Windows は、中のファイルが 1 つでも開いているフォルダーを、名前の変更も移動もさせない（削除を許して開いていても）。
/// フォルダーを動かす操作をここに包むと、その間だけ中のファイルを手放し、次に読むときに開き直す（動かした先で読み続ける）。
/// </summary>
public static class HeldFiles
{
    /// <summary>動かし終わるのを待つ長さの上限（ドライブが応答しないときに、読む側まで止めない）。</summary>
    private const int LongestWait = 30_000;

    private static readonly object Gate = new();
    /// <summary>開いているファイル（閉じ忘れても、使われなくなれば消える）。</summary>
    private static readonly ConditionalWeakTable<FileRangeStream, object> Opened = [];
    private static readonly List<string> Moving = [];

    /// <summary>フォルダーの名前を変える・同じドライブの中で移す。</summary>
    public static void MoveFolder(string from, string to) => While([from], () =>
    {
        Directory.Move(from, to);
        foreach (var file in Under([from]))
            file.Moved(Path.Combine(to, Path.GetRelativePath(from, file.FilePath)));
        return true;
    });

    /// <summary>paths（フォルダー）の中のファイルを手放してから、move を行う。</summary>
    public static T While<T>(IReadOnlyList<string> paths, Func<T> move)
    {
        lock (Gate)
            Moving.AddRange(paths);
        try
        {
            foreach (var file in Under(paths))
                file.LetGo();
            return move();
        }
        finally
        {
            lock (Gate)
            {
                foreach (var path in paths)
                    Moving.Remove(path);
                Monitor.PulseAll(Gate);
            }
        }
    }

    private static List<FileRangeStream> Under(IReadOnlyList<string> folders)
    {
        lock (Gate)
            return [.. Opened.Select(o => o.Key).Where(f => folders.Any(folder => IsUnder(f.FilePath, folder)))];
    }

    private static bool IsUnder(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static void Add(FileRangeStream file)
    {
        lock (Gate)
            Opened.Add(file, Gate);
    }

    internal static void Remove(FileRangeStream file)
    {
        lock (Gate)
            Opened.Remove(file);
    }

    internal static bool IsMoving(string path)
    {
        lock (Gate)
            return Moving.Exists(folder => IsUnder(path, folder));
    }

    /// <summary>path の入ったフォルダーを動かしている間は待つ。</summary>
    internal static void WaitWhileMoving(string path)
    {
        var until = Environment.TickCount64 + LongestWait;
        lock (Gate)
        {
            while (Moving.Exists(folder => IsUnder(path, folder)) && until - Environment.TickCount64 is > 0 and var left)
                Monitor.Wait(Gate, (int)left);
        }
    }
}
