using System.IO;

namespace MediaShelf.App.Services;

/// <summary>
/// 「裏で HDD を読まないで」の印。本体が、裏の作業をすべて休ませている間・動画を見ている間だけ立てる。
/// スマホから見るサーバー（別のプロセス）が、ページの数を数える前に見る。本体が終われば、印も消える。
/// </summary>
internal static class DiskRest
{
    private const string Name = @"Local\MediaShelf.DiskRest";

    private static readonly Lock Gate = new();
    private static EventWaitHandle? _sign;

    public static void Show(bool on)
    {
        lock (Gate)
        {
            if (on == _sign is not null)
                return;
            if (!on)
            {
                _sign!.Dispose();
                _sign = null;
                return;
            }
            try { _sign = new EventWaitHandle(false, EventResetMode.ManualReset, Name); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { } // 立てられなくても、本体は動く
        }
    }

    public static bool IsOn()
    {
        try
        {
            using var sign = EventWaitHandle.OpenExisting(Name);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
}
