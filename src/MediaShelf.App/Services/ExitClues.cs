using System.Windows;
using System.Windows.Threading;

namespace MediaShelf.App.Services;

/// <summary>
/// 窓を閉じたあとアプリが終わらないときの手がかりを crash.log に残す（2026-12-15）。
/// 2026-11-27 と 12-03 に、窓を閉じて保存も済んだあと、画面のスレッドが何もせずに待ったまま終わらないことがあった。
/// 記録が「終わらせた」だけで原因が分からなかったので、次に起きたときに調べられるようにする。
/// </summary>
public static class ExitClues
{
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(2);

    /// <param name="ui">画面のスレッド。</param>
    /// <param name="windows">残っている窓（画面のスレッドで呼ぶ）。</param>
    /// <param name="write">1 行ずつ書く。</param>
    public static void Write(Dispatcher ui, Func<IEnumerable<Window>> windows, Action<string> write)
    {
        // 先に今いる場所を読む（このあと窓を聞くと、待っていた画面のスレッドが動き出すことがある）
        write("終了処理 " + UiStackSampler.Describe(ExitWatchdog.Limit, UiStackSampler.Read(ui.Thread.ManagedThreadId)));
        write($"終了処理 画面のスレッド: {(ui.HasShutdownFinished ? "終わっている" : ui.HasShutdownStarted ? "終わり始めている" : "終わり始めていない")}");
        if (ui.HasShutdownStarted)
            return;
        var asked = ui.InvokeAsync(() => windows().Select(Describe).ToList(), DispatcherPriority.Send);
        write(asked.Wait(AnswerLimit) == DispatcherOperationStatus.Completed
            ? $"終了処理 残っている窓: {(asked.Result.Count == 0 ? "なし" : string.Join("、", asked.Result))}"
            : "終了処理 残っている窓: 画面のスレッドが返事をしない");
    }

    // 窓の題名には作品の名前が入るので、種類だけを書く
    private static string Describe(Window window) =>
        $"{window.GetType().Name}（{(window.IsVisible ? "見えている" : "見えていない")}）";
}
