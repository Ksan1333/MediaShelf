using System.Runtime.InteropServices;
using System.Text;

namespace MediaShelf.Creating;

/// <summary>GPU の今のようす（NVML）。</summary>
public sealed record GpuReading(string Name, int TempC, int Utilization, long VramUsed, long VramTotal, string Driver, int? SlowdownC);

public enum GpuVerdict
{
    /// <summary>専用の GPU がない（作るは使えない）。</summary>
    None,
    /// <summary>VRAM 8GB 未満・NVIDIA 以外（それでも進める）。</summary>
    Risky,
    /// <summary>8GB 以上 12GB 未満（画像は作れるが、動画は難しいことがある）。</summary>
    ImagesOnly,
    Ok,
}

public sealed record GpuAdapter(string Name, uint Vendor, long DedicatedBytes, bool Software)
{
    public bool Nvidia => Vendor == 0x10DE;
}

public sealed record GpuCheck(GpuVerdict Verdict, GpuAdapter? Adapter, GpuReading? Reading, string Title, string Detail);

/// <summary>GPU を調べる。アダプターは DXGI、温度と VRAM は NVML（NVIDIA のドライバーに入っている nvml.dll）で読む。</summary>
public static class Gpu
{
    const long Gb = 1L << 30;

    /// <summary>このPCのGPUで生成できるかを 4 段で判定する。</summary>
    public static GpuCheck Check() => Judge(Adapters(), Read());

    public static GpuCheck Judge(IReadOnlyList<GpuAdapter> adapters, GpuReading? nvml)
    {
        // 内蔵 GPU の専用メモリは 128〜512MB ほど。1GB 以上を専用の GPU とみなす
        var a = adapters.Where(x => !x.Software && x.DedicatedBytes >= Gb).OrderByDescending(x => x.Nvidia).ThenByDescending(x => x.DedicatedBytes).FirstOrDefault();
        if (a is null) return new(GpuVerdict.None, null, null, "このPCでは使えません", "専用のGPUがないため、画像も動画も生成できません。ほかの画面はそのまま使えます。");
        var bytes = a.Nvidia && nvml is not null ? nvml.VramTotal : a.DedicatedBytes;
        // 表示の上の 8GB・12GB は、使える量では少し欠ける（12GB の GPU で 11.99GB など）
        var gb = (int)Math.Round(bytes / (double)Gb);
        if (!a.Nvidia) return new(GpuVerdict.Risky, a, null, "生成できない、またはとても遅い可能性があります", "NVIDIA以外のGPUです。生成に使うComfyUIは、NVIDIAのGPUを前提に入れます。");
        if (nvml is null) return new(GpuVerdict.Risky, a, null, "NVIDIAのドライバーを確かめられません", "ドライバーが古いか、入っていない可能性があります。NVIDIAのドライバーを新しくしてから試してください。");
        return gb switch
        {
            < 8 => new(GpuVerdict.Risky, a, nvml, "生成できない、またはとても遅い可能性があります", $"VRAMが{gb}GBです。8GB以上をおすすめします。"),
            < 12 => new(GpuVerdict.ImagesOnly, a, nvml, "画像は生成できます", $"VRAMが{gb}GBのため、動画（img2vid）は難しい可能性があります。"),
            _ => new(GpuVerdict.Ok, a, nvml, "使えます", "画像も動画（img2vid）も生成できます。"),
        };
    }

    // ---- NVML ----

    static readonly Lock gate = new();
    static bool? nvmlReady;

    /// <summary>1 枚目の NVIDIA の GPU の今の値。NVIDIA の GPU・ドライバーがなければ null。</summary>
    public static GpuReading? Read()
    {
        lock (gate)
        {
            try
            {
                nvmlReady ??= Nvml.Init() == 0;
                if (nvmlReady != true || Nvml.Device(0, out var d) != 0 || Nvml.Memory(d, out var mem) != 0 || Nvml.Temperature(d, 0, out var t) != 0) return null;
                var use = Nvml.Utilization(d, out var u) == 0 ? (int)u.Gpu : 0;
                var name = new byte[96];
                var driver = new byte[81];
                _ = Nvml.Name(d, name, (uint)name.Length);
                _ = Nvml.Driver(driver, (uint)driver.Length);
                return new(Text(name), (int)t, use, (long)mem.Used, (long)mem.Total, Text(driver), Nvml.Threshold(d, 1, out var s) == 0 && s > 0 ? (int)s : null);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { nvmlReady = false; return null; }
        }
        static string Text(byte[] b) => Encoding.UTF8.GetString(b, 0, Math.Max(0, Array.IndexOf(b, (byte)0)));
    }

    static class Nvml
    {
        [StructLayout(LayoutKind.Sequential)] public struct MemoryInfo { public ulong Total, Free, Used; }
        [StructLayout(LayoutKind.Sequential)] public struct UtilizationInfo { public uint Gpu, Memory; }

        // ドライバーが System32 に置く nvml.dll だけを読む（ほかの場所の同じ名前のファイルは使わない）
        const string Dll = "nvml.dll";
        [DllImport(Dll, EntryPoint = "nvmlInit_v2"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern int Init();
        [DllImport(Dll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern int Device(uint index, out nint device);
        [DllImport(Dll, EntryPoint = "nvmlDeviceGetMemoryInfo"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern int Memory(nint device, out MemoryInfo info);
        [DllImport(Dll, EntryPoint = "nvmlDeviceGetTemperature"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern int Temperature(nint device, int sensor, out uint temp);
        [DllImport(Dll, EntryPoint = "nvmlDeviceGetTemperatureThreshold"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern int Threshold(nint device, int kind, out uint temp);
        [DllImport(Dll, EntryPoint = "nvmlDeviceGetUtilizationRates"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern int Utilization(nint device, out UtilizationInfo info);
        [DllImport(Dll, EntryPoint = "nvmlDeviceGetName"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern int Name(nint device, byte[] name, uint length);
        [DllImport(Dll, EntryPoint = "nvmlSystemGetDriverVersion"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] public static extern int Driver(byte[] version, uint length);
    }

    // ---- DXGI ----

    public static unsafe List<GpuAdapter> Adapters()
    {
        var list = new List<GpuAdapter>();
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        if (CreateDXGIFactory1(in iid, out var factory) != 0) return list;
        try
        {
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(*(nint**)factory + 12));
            for (uint i = 0; i < 16; i++)
            {
                nint adapter;
                if (enumAdapters1(factory, i, &adapter) != 0) break;
                AdapterDesc1 d;
                if (((delegate* unmanaged[Stdcall]<nint, AdapterDesc1*, int>)(*(*(nint**)adapter + 10)))(adapter, &d) == 0)
                    list.Add(new(new string(d.Description), d.VendorId, (long)d.DedicatedVideoMemory, (d.Flags & 2) != 0));
                Marshal.Release(adapter);
            }
        }
        finally { Marshal.Release(factory); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct AdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long Luid;
        public uint Flags;
    }

    [DllImport("dxgi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int CreateDXGIFactory1(in Guid iid, out nint factory);
}
