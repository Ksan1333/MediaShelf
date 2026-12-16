using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MediaShelf.Creating;

/// <summary>
/// このプロセスが終わると、中に入れたプロセス（とその子）も終わる入れ物（Windows のジョブ オブジェクト）。
/// MediaShelf が落ちても、生成エンジンと ComfyUI が VRAM を握ったまま残らないようにする。
/// </summary>
sealed partial class KillOnCloseJob : IDisposable
{
    readonly SafeFileHandle handle;

    public KillOnCloseJob()
    {
        handle = CreateJobObjectW(0, 0);
        if (handle.IsInvalid) throw new Win32Exception();
        var info = new ExtendedLimit { Basic = { LimitFlags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(handle, 9, in info, Marshal.SizeOf<ExtendedLimit>())) throw new Win32Exception();
    }

    public void Add(Process p)
    {
        if (!AssignProcessToJobObject(handle, p.SafeHandle)) throw new Win32Exception();
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimit
    {
        public BasicLimit Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32", SetLastError = true)] static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
    [DllImport("kernel32", SetLastError = true)] static extern bool SetInformationJobObject(SafeFileHandle job, int kind, in ExtendedLimit info, int size);
    [DllImport("kernel32", SetLastError = true)] static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
