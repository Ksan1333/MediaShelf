using System.Text;
using Microsoft.Diagnostics.Runtime;

namespace MediaShelf.App.Services;

/// <summary>
/// 止まっている最中の画面のスレッドのスタックを読む（2026-11-21。11.6 の見張りで、印のない停止の原因を突き止めるため。
/// 前は止まっている最中に dotnet-stack を手で動かしていた）。
/// 自分のプロセスのスナップショット（PssCaptureSnapshot）を取り、ClrMD でそのスレッドのマネージドのスタックを読む。
/// スナップショットは書き込み時コピーなので、プロセスを止めるのは取る一瞬だけ。読めなければ null（見張りのせいで落とさない）。
/// </summary>
public static class UiStackSampler
{
    /// <summary>1 行に書くフレームの数（上から）。</summary>
    public const int MaxFrames = 30;

    /// <summary>
    /// スレッドのスタック（上＝今いる場所から）を「型.メソッド」の並びで返す。続けて同じ名前のフレームは 1 つにまとめる。
    /// </summary>
    public static IReadOnlyList<string>? Read(int managedThreadId)
    {
        try
        {
            using var target = DataTarget.CreateSnapshotAndAttach(Environment.ProcessId);
            using var runtime = target.ClrVersions[0].CreateRuntime();
            var thread = runtime.Threads.FirstOrDefault(t => t.ManagedThreadId == managedThreadId);
            if (thread is null)
                return null;
            var frames = new List<string>();
            foreach (var frame in thread.EnumerateStackTrace())
            {
                var name = frame.Method is { } method
                    ? $"{ShortType(method.Type?.Name)}.{method.Name}"
                    : frame.FrameName is { Length: > 0 } special ? $"[{special}]" : null;
                if (name is null || (frames.Count > 0 && frames[^1] == name))
                    continue;
                frames.Add(name);
                // ここから下は WPF の画面の処理の回し方（どの停止でも同じ）なので書かない
                if (frames.Count >= MaxFrames || name == "System.Windows.Threading.Dispatcher.ProcessQueue")
                    break;
            }
            return frames;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }

    /// <summary>
    /// crash.log の 1 行。例: 「画面の停止の場所（止まって 1.00 秒）: MediaShelf.App.ViewModels.ShellViewModel.ApplyFilter ← … 」。
    /// 最初に、いちばん上の MediaShelf のメソッド（止めている見込みが高い場所）を書く。
    /// </summary>
    public static string Describe(TimeSpan after, IReadOnlyList<string>? frames)
    {
        var text = new StringBuilder("画面の停止の場所（止まって ")
            .Append(after.TotalSeconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).Append(" 秒）: ");
        if (frames is null || frames.Count == 0)
            return text.Append("読めませんでした").ToString();
        var own = frames.FirstOrDefault(f => f.StartsWith("MediaShelf.", StringComparison.Ordinal));
        text.Append("アプリの中では ").Append(own ?? "なし").Append("・スタック ").AppendJoin(" ← ", frames);
        return text.ToString();
    }

    /// <summary>ジェネリックの引数（「&lt;…&gt;」）を落とした型の名前（コンパイラーが作った「&lt;Run&gt;d__5」などはそのまま）。</summary>
    private static string ShortType(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return "?";
        var cut = name.IndexOf("<System.", StringComparison.Ordinal);
        return cut > 0 ? name[..cut] : name;
    }
}
