using System.Runtime.InteropServices;

namespace MediaShelf.Platform;

/// <summary>
/// 長い作業の間、PC を自動で眠らせない（画面は消えてよい）。Windows の決まりで、入れたスレッドの間だけ効くので、同じスレッドで閉じる。
/// </summary>
public sealed class StayAwake : IDisposable
{
    private const uint Continuous = 0x80000000, SystemRequired = 0x00000001;

    public StayAwake() => SetThreadExecutionState(Continuous | SystemRequired);

    public void Dispose() => SetThreadExecutionState(Continuous);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
