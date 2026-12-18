using System.Runtime.InteropServices;

namespace MediaShelf.Platform;

/// <summary>
/// ゲームの音だけを拾う（2026-12-18 ユーザー「音を送る」。ADR 0022）。Windows 10 2004 からの「プロセスの音を拾う」仕組み（WASAPI の
/// プロセス ループバック）で、ゲームのプロセスとその子のプロセス（NW.js は音を子のプロセスで鳴らす）の音だけを拾う。PC のほかの音（通知・動画）は入らない。
/// 拾った音は Windows に 24 kHz・16 ビット・ステレオへ直してもらい、少しずつ渡す。
/// </summary>
public static class GameAudio
{
    /// <summary>拾う音の形（スマホへ送る量を抑えるため 24 kHz。ゲームの音楽・効果音には十分）。</summary>
    public const int SampleRate = 24000, Channels = 2, BytesPerFrame = 4;

    /// <summary>
    /// processId とその子のプロセスの音を拾い、拾えるたびに chunk へ渡す。ct で止めるまで戻らない（別のスレッドで呼ぶ）。
    /// 拾えなければ（古い Windows など）false を返す。
    /// </summary>
    public static bool Capture(uint processId, Action<byte[]> chunk, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return false;
        IAudioClient? client;
        try
        {
            client = Activate(processId);
        }
        catch (Exception e) when (e is COMException or InvalidCastException or TimeoutException)
        {
            return false;
        }
        if (client is null)
            return false;
        using var wake = new AutoResetEvent(false);
        try
        {
            var format = new WaveFormatEx
            {
                FormatTag = 1, Channels = Channels, SamplesPerSec = SampleRate, AvgBytesPerSec = SampleRate * BytesPerFrame,
                BlockAlign = BytesPerFrame, BitsPerSample = 16, Size = 0,
            };
            const uint flags = StreamLoopback | StreamEventCallback | StreamAutoConvertPcm | StreamSrcDefaultQuality;
            if (client.Initialize(0, flags, 1_000_000 /* 100 ms */, 0, ref format, 0) < 0
                || client.SetEventHandle(wake.SafeWaitHandle.DangerousGetHandle()) < 0
                || client.GetService(typeof(IAudioCaptureClient).GUID, out var service) < 0
                || service is not IAudioCaptureClient capture)
                return false;
            if (client.Start() < 0)
                return false;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    wake.WaitOne(100);
                    while (capture.GetNextPacketSize(out var frames) >= 0 && frames > 0)
                    {
                        if (capture.GetBuffer(out var data, out var got, out var bufferFlags, out _, out _) < 0)
                            break;
                        var bytes = new byte[got * BytesPerFrame];
                        if ((bufferFlags & BufferSilent) == 0 && data != 0)
                            Marshal.Copy(data, bytes, 0, bytes.Length);
                        capture.ReleaseBuffer(got);
                        chunk(bytes);
                    }
                }
            }
            finally
            {
                client.Stop();
                Marshal.FinalReleaseComObject(capture);
            }
            return true;
        }
        finally
        {
            Marshal.FinalReleaseComObject(client);
        }
    }

    private static IAudioClient? Activate(uint processId)
    {
        var parameters = new ActivationParams { ActivationType = 1 /* プロセスの音 */, TargetProcessId = processId, LoopbackMode = 0 /* 子のプロセスも含める */ };
        var size = Marshal.SizeOf<ActivationParams>();
        var blob = Marshal.AllocHGlobal(size);
        var variant = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(parameters, blob, false);
            Marshal.StructureToPtr(new PropVariantBlob { Type = 65 /* VT_BLOB */, Size = (uint)size, Data = blob }, variant, false);
            var done = new Completion();
            var hr = ActivateAudioInterfaceAsync("VAD\\Process_Loopback", typeof(IAudioClient).GUID, variant, done, out _);
            if (hr < 0)
                return null;
            if (!done.Wait.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException();
            return done.Client;
        }
        finally
        {
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(blob);
        }
    }

    /// <summary>音の仕組みを開き終えたら呼ばれる（どのスレッドから呼ばれてもよい）。</summary>
    [ComVisible(true)]
    private sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Wait = new(false);
        public IAudioClient? Client;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                if (operation.GetActivateResult(out var hr, out var unknown) >= 0 && hr >= 0)
                    Client = unknown as IAudioClient;
            }
            finally
            {
                Wait.Set();
            }
            return 0;
        }
    }

    private const uint StreamLoopback = 0x00020000, StreamEventCallback = 0x00040000, StreamAutoConvertPcm = 0x80000000, StreamSrcDefaultQuality = 0x08000000;
    private const uint BufferSilent = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams { public int ActivationType; public uint TargetProcessId; public int LoopbackMode; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob { public ushort Type, Reserved1, Reserved2, Reserved3; public uint Size; public nint Data; }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx { public ushort FormatTag, Channels; public uint SamplesPerSec, AvgBytesPerSec; public ushort BlockAlign, BitsPerSample, Size; }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, nint activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler, out IActivateAudioInterfaceAsyncOperation operation);

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, ref WaveFormatEx format, nint sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, nint format, out nint closest);
        [PreserveSig] int GetMixFormat(out nint format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint handle);
        [PreserveSig] int GetService([MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
