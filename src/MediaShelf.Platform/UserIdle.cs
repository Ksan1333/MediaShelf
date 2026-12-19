using System.Runtime.InteropServices;

namespace MediaShelf.Platform;

/// <summary>最後にマウス・キーボードを触ってからの時間（Windows 全体）。</summary>
public static class UserIdle
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    /// <summary>分からなければ 0（使っている、とみなす）。</summary>
    public static TimeSpan Time()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }
}
