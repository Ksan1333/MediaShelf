using System.Runtime.InteropServices;

namespace MediaShelf.Platform;

/// <summary>
/// PC の画面（ディスプレイ）の電源（2026-12-23 ユーザー「GOでゲームを起動するときPCがスリープだとなんか画面が前に出ない」）。
/// 画面が消えている間は、窓を前に出すのを Windows に断られたり、全画面のゲームが窓を作れなかったりする。スマホからゲームを始める前に点け、遊んでいる間は消さない。
/// </summary>
public static partial class ScreenPower
{
    private const uint SystemRequired = 0x00000001, DisplayRequired = 0x00000002, MouseMove = 0x0001, Callback = 2;

    /// <summary>自動で消える・眠るまでの時間を、今から数え直す（点いている画面を、点けたままにする）。</summary>
    public static void KeepOn() => SetThreadExecutionState(SystemRequired | DisplayRequired);

    /// <summary>画面が消えていれば点けて、点くのを待つ（長くて <paramref name="wait"/>）。点いていれば、消えるまでの時間を数え直すだけ。</summary>
    public static void Wake(TimeSpan wait)
    {
        KeepOn();
        if (!IsOff())
            return;
        // 時間を数え直すだけでは、消えた画面は点かない。マウスを 1 画素動かして戻す（場所は変わらない）
        mouse_event(MouseMove, 1, 0, 0, 0);
        mouse_event(MouseMove, unchecked((uint)-1), 0, 0, 0);
        for (var until = DateTime.UtcNow + wait; DateTime.UtcNow < until && IsOff();)
            Thread.Sleep(200);
    }

    /// <summary>画面が消えているか（分からなければ、点いているとみなす）。</summary>
    public static bool IsOff() => State() == 0;

    /// <summary>画面の状態（0 消えている・1 点いている・2 暗くしている。分からなければ null）。知らせを頼むと、今の状態がすぐ 1 回届く。</summary>
    internal static uint? State()
    {
        uint? state = null;
        using var told = new ManualResetEventSlim();
        PowerCallback callback = (_, _, setting) =>
        {
            // POWERBROADCAST_SETTING：GUID（16）・長さ（4）・中身
            if (setting != 0 && Marshal.ReadInt32(setting, 16) >= 4)
                state = (uint)Marshal.ReadInt32(setting, 20);
            told.Set();
            return 0;
        };
        var recipient = new Subscribe { Callback = Marshal.GetFunctionPointerForDelegate(callback) };
        var display = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47"); // GUID_CONSOLE_DISPLAY_STATE
        if (PowerSettingRegisterNotification(ref display, Callback, ref recipient, out var handle) != 0)
            return null;
        told.Wait(500);
        PowerSettingUnregisterNotification(handle); // 知らせの途中なら、終わるのを待ってから戻る
        GC.KeepAlive(callback);
        return state;
    }

    private delegate uint PowerCallback(nint context, uint type, nint setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct Subscribe
    {
        public nint Callback, Context;
    }

    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);
    [DllImport("powrprof.dll")] private static extern uint PowerSettingRegisterNotification(ref Guid setting, uint flags, ref Subscribe recipient, out nint handle);
    [DllImport("powrprof.dll")] private static extern uint PowerSettingUnregisterNotification(nint handle);
}
