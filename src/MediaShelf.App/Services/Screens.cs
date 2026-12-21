using System.Runtime.InteropServices;

namespace MediaShelf.App.Services;

/// <summary>
/// つないでいるディスプレイの大きさ（拡大率に左右されない、本当の画素の数）。
/// 2026-12-21: 容量を減らす変換で、動画を「画面の大きさまで縮める」ときの枠に使う。
/// </summary>
public static class Screens
{
    /// <summary>これより小さい画面でも、ここまでは残す（ノート PC の画面に合わせて縮めすぎない）。</summary>
    public static readonly ShrinkFit Smallest = new(1920, 1080);

    /// <summary>いちばん大きいディスプレイの枠（読めなければ <see cref="Smallest"/>）。</summary>
    public static ShrinkFit Largest()
    {
        var (longSide, shortSide) = (0, 0);
        try
        {
            var device = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
            for (uint i = 0; EnumDisplayDevices(null, i, ref device, 0); i++, device.cb = Marshal.SizeOf<DisplayDevice>())
            {
                if ((device.StateFlags & AttachedToDesktop) == 0)
                    continue;
                var mode = new DevMode { dmSize = (short)Marshal.SizeOf<DevMode>() };
                if (!EnumDisplaySettings(device.DeviceName, CurrentSettings, ref mode))
                    continue;
                var (a, b) = (Math.Max(mode.dmPelsWidth, mode.dmPelsHeight), Math.Min(mode.dmPelsWidth, mode.dmPelsHeight));
                if ((long)a * b > (long)longSide * shortSide)
                    (longSide, shortSide) = (a, b);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
        }
        return new(Math.Max(longSide, Smallest.Long), Math.Max(shortSide, Smallest.Short));
    }

    private const int CurrentSettings = -1;
    private const int AttachedToDesktop = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DevMode devMode);
}
