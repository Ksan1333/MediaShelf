using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaShelf.App.Services;

/// <summary>
/// 画面のスレッドが、何も処理していないのに起きてこないとき（2026-12-23 ユーザー報告「今謎に固まってる」。GetMessage の中で 150 秒）の手当て。
/// 何を待っているかを Windows に聞いて crash.log に残し（<see cref="Describe"/>）、起こし直す（<see cref="Rouse"/>）。
/// 残すのは部品と状態の名前だけで、窓の題名は残さない。
/// </summary>
internal static class UiWait
{
    /// <summary>スタックのいちばん上が、合図を待つ所か（アプリの処理で止まっているのではないか）。</summary>
    public static bool IsIdle(IReadOnlyList<string>? frames) =>
        frames is not null && frames.FirstOrDefault(f => !f.StartsWith('[') && !f.Contains("IL_STUB", StringComparison.Ordinal))
            is "System.Windows.Threading.Dispatcher.GetMessage" or "System.Windows.Threading.Dispatcher.PushFrameImpl";

    /// <summary>
    /// 起こし直す: 空の合図を送り、一瞬だけ止めて動かす（どちらも、待ちを数え直させるだけ）。画面のスレッドの外で呼ぶ。
    /// </summary>
    public static void Rouse(uint thread)
    {
        PostThreadMessage(thread, 0, 0, 0);
        var handle = OpenThread(ThreadSuspendResume, false, thread);
        if (handle == 0)
            return;
        // 2 つの呼び出しの間で GC を待つと、止めたスレッドと待ち合いになるので、GC との切り替えをしない呼び方にする
        if (SuspendThread(handle) != uint.MaxValue)
            ResumeThread(handle);
        CloseHandle(handle);
    }

    /// <summary>待っている相手の並びと、いま前にある窓・つながっている窓（ほかのプログラムのもの）の様子。</summary>
    public static string Describe(uint thread)
    {
        var text = new StringBuilder("待っている相手: ").Append(Chain(thread));
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (GetGUIThreadInfo(thread, ref info))
            text.Append("・状態 ").Append(info.Flags).Append("・フォーカス ").Append(Window(info.Focus)).Append("・つかんでいる窓 ").Append(Window(info.Capture));
        text.Append("・前の窓 ").Append(Window(GetForegroundWindow()));
        var others = new List<string>();
        EnumThreadWindows(thread, (window, _) =>
        {
            EnumChildWindows(window, (child, _) =>
            {
                if (GetWindowThreadProcessId(child, out uint _) != thread && others.Count < 8)
                    others.Add(Window(child));
                return true;
            }, 0);
            return true;
        }, 0);
        return text.Append("・中にあるほかの窓 ").Append(others.Count == 0 ? "なし" : string.Join(" ", others.Distinct())).ToString();
    }

    private static string Window(nint window)
    {
        if (window == 0)
            return "なし";
        var name = new char[80];
        var length = GetClassName(window, name, name.Length);
        GetWindowThreadProcessId(window, out var process);
        return $"{ProcessName(process)}/{new string(name, 0, length).Split('[', ';')[0]}{(IsHungAppWindow(window) ? "（固まっている）" : "")}";
    }

    private static string ProcessName(uint id)
    {
        try
        {
            using var process = Process.GetProcessById((int)id);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return "?";
        }
    }

    /// <summary>Wait Chain Traversal: スレッド → 待っているもの → それを持っているスレッド → …</summary>
    private static string Chain(uint thread)
    {
        var session = OpenThreadWaitChainSession(0, 0);
        if (session == 0)
            return "聞けない";
        try
        {
            var nodes = new WaitNode[16];
            var count = (uint)nodes.Length;
            if (!GetThreadWaitChain(session, 0, OutOfProcess, thread, ref count, nodes, out var cycle))
                return $"聞けない（{Marshal.GetLastPInvokeError()}）";
            var parts = nodes.Take((int)Math.Min(count, nodes.Length)).Select(n => n.Type == ThreadNode
                ? $"{ProcessName(n.Process)}:{n.Thread}（{Name(States, n.Status)}・{n.WaitTime / 1000.0:0.0} 秒）"
                : $"{Name(Kinds, n.Type)}（{Name(States, n.Status)}）");
            return string.Join(" → ", parts) + (cycle ? "（待ち合いの輪）" : "");
        }
        finally
        {
            CloseThreadWaitChainSession(session);
        }
    }

    private static string Name(string[] names, int value) => value > 0 && value < names.Length ? names[value] : value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static readonly string[] Kinds = ["", "CriticalSection", "SendMessage", "Mutex", "ALPC", "COM", "スレッドの終わり", "プロセスの終わり", "スレッド", "COM の起動", "不明", "ソケット", "SMB"];
    private static readonly string[] States = ["", "見られない", "動いている", "待っている", "PID だけ", "PID だけ", "持ち主あり", "持ち主なし", "捨てられた", "不明", "エラー"];

    private const int ThreadNode = 8;
    private const uint OutOfProcess = 0x7, ThreadSuspendResume = 0x2;

    [StructLayout(LayoutKind.Explicit, Size = 280)]
    private struct WaitNode
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(4)] public int Status;
        [FieldOffset(8)] public uint Process;
        [FieldOffset(12)] public uint Thread;
        [FieldOffset(16)] public uint WaitTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    private delegate bool EachWindow(nint window, nint state);

    [DllImport("advapi32.dll", SetLastError = true)] private static extern nint OpenThreadWaitChainSession(uint flags, nint callback);
    [DllImport("advapi32.dll")] private static extern void CloseThreadWaitChainSession(nint session);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetThreadWaitChain(nint session, nint context, uint flags, uint thread, ref uint count, [In, Out] WaitNode[] nodes, out bool cycle);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, [Out] char[] name, int length);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EachWindow each, nint state);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EachWindow each, nint state);
    [DllImport("kernel32.dll")] private static extern nint OpenThread(uint access, bool inherit, uint thread);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll"), SuppressGCTransition] private static extern uint SuspendThread(nint handle);
    [DllImport("kernel32.dll"), SuppressGCTransition] private static extern uint ResumeThread(nint handle);
    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
}
