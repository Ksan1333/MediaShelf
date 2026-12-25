using System.IO;
using System.Runtime.CompilerServices;
using MediaShelf.App.Collect;

namespace MediaShelf.Tests;

/// <summary>
/// アプリが画面に出さずに crash.log へ書くこと（裏の処理の失敗など）を、テストでも残す。全部を同時に回したときだけ落ちるテストの理由を、あとから読むため。
/// 置き場所は、仮のフォルダーの MediaShelf.Tests\log\(プロセスの番号)。3 日で消す。
/// </summary>
internal static class TestLog
{
    [ModuleInitializer]
    internal static void Start()
    {
        var all = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", "log");
        try
        {
            foreach (var old in Directory.Exists(all) ? Directory.GetDirectories(all).Where(f => Directory.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-3)) : [])
                Directory.Delete(old, recursive: true);
            CrashLog.Start(Path.Combine(all, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 残せなくても、テストは動かす
        }
    }
}
