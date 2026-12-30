using System.Runtime.InteropServices;

namespace MediaShelf.Platform;

/// <summary>PC がほかのことに使われているか（裏の作業を休むかを決める）。</summary>
public static class PcUse
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte AcLine;
        public byte BatteryFlag;
        public byte BatteryPercent;
        public byte SystemFlag;
        public int BatteryLife;
        public int BatteryFullLife;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    /// <summary>画面いっぱいに出している、ほかのアプリの名前（全画面のゲーム・動画・発表など。名前が分からなければ空、なければ null）。</summary>
    public static string? FullScreenAppName() => SHQueryUserNotificationState(out var state) == 0 && state is (2 or 3 or 4) ? FullScreenApp.Find() : null;

    /// <summary>電池で動いている（電池のない PC・分からないときは false）。</summary>
    public static bool IsOnBattery() => GetSystemPowerStatus(out var status) && status.AcLine == 0;
}
