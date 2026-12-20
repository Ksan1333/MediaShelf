using System.Diagnostics.CodeAnalysis;
using System.IO;
using MediaShelf.Core.Platform;

namespace MediaShelf.Tests;

/// <summary>テスト専用の一時フォルダー。終了時に削除する。</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MediaShelf.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public string WriteFile(string relativePath, string content = "x")
    {
        var full = Combine(relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    /// <summary>画面の切り替えで裏の読み込み（設定画面のパターン等）が DB を開いたままのことがあるので、少し待って再試行する。</summary>
    public void Dispose()
    {
        MediaShelf.App.Services.ViewSettingsStore.Flush(); // 設定は裏で書く。消したあとに書いて、フォルダーを作り直さないように
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 100) // WebView2 のプロセスは、混んでいると閉じてから数秒残る
            {
                Thread.Sleep(100);
            }
        }
    }
}

/// <summary>任意のフォルダーを「ボリュームのマウント先」に見立てる偽のボリューム一覧。</summary>
internal sealed class FakeVolumeCatalog : IVolumeCatalog
{
    public List<VolumeInfo> Volumes { get; } = [];

    public IReadOnlyList<VolumeInfo> GetMountedVolumes() => Volumes;

    public bool TryLocate(string fullPath, [NotNullWhen(true)] out VolumeInfo? volume, out string relativePath)
    {
        var probe = fullPath.TrimEnd('\\') + "\\"; // マウント先そのもの（ドライブのいちばん上）も、本物と同じく見つける
        volume = Volumes
            .Where(v => probe.StartsWith(v.MountPath, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(v => v.MountPath.Length)
            .FirstOrDefault();
        relativePath = volume is null ? "" : probe[volume.MountPath.Length..].Trim('\\');
        return volume is not null;
    }

    public void Set(string volumeId, string mountPath)
    {
        Volumes.RemoveAll(v => v.VolumeId == volumeId);
        Volumes.Add(new VolumeInfo(volumeId, 1234, "TEST", mountPath.TrimEnd('\\') + "\\"));
    }
}

/// <summary>
/// アプリと同じく、画面のスレッド（await のあとも同じスレッドに戻る）で動かす（v0.55.0。FormatPageTests と同じ作り）。
/// 左の一覧などの CollectionView は、作ったスレッドでしか変えられない。
/// </summary>
internal static class UiThread
{
    public static void Run(Func<Task> body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            var frame = new System.Windows.Threading.DispatcherFrame();
            Task running;
            try { running = body(); }
            catch (Exception ex) { running = Task.FromException(ex); } // async でない中身が投げても、テストの実行ごと落ちないように
            running.ContinueWith(t => { error = t.Exception?.GetBaseException(); frame.Continue = false; }, TaskScheduler.FromCurrentSynchronizationContext());
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    /// <summary>
    /// 窓を出さずに画面を並べる。WPF は、並べるのに 0.3 秒より長くかかると残りをあとに回して戻るので
    /// （混んでいるときに、途中の画面を確かめてしまう）、残りが済むまで待つ。
    /// </summary>
    public static void Layout(System.Windows.FrameworkElement view, double width, double height)
    {
        view.Measure(new System.Windows.Size(width, height));
        view.Arrange(new System.Windows.Rect(0, 0, width, height));
        for (var i = 0; i < 3; i++)
        {
            view.UpdateLayout();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        }
    }
}

/// <summary>
/// v0.69.0 で一覧の既定が「フォルダーにまとめる」（「すべて」はメディアのカード）になった。
/// 並び方を確かめるのでないテストは、前の既定（見出しで分ける。作品がそのまま並ぶ）で作る。
/// </summary>
internal static class TestShell
{
    /// <summary>続けて操作しても連打とみなさない（1 回ごとに 1 秒たったことにする）。</summary>
    public static MediaShelf.App.ViewModels.ShellViewModel Unhurried(MediaShelf.App.ViewModels.ShellViewModel shell)
    {
        var now = 0L;
        shell.PressClock = () => now += 1000;
        return shell;
    }

    public static MediaShelf.App.ViewModels.ShellViewModel Flat(MediaShelf.App.ViewModels.ShellViewModel shell)
    {
        if (shell.IsChoosingFeatures)
            shell.ChooseFeaturesCommand.Execute("all"); // 設定ファイルのない始まり（新しく入れた人）でも、全部の画面を出す
        shell.MediaHubShowsCards = false; // 「メディア別」はいつもメディアのカードから（2026-11-11）。すべての作品を並べて確かめるテストは切る
        // 2026-11-22: 共通の表示の既定はフォルダーの階層になった（おまかせなどはメニューからなくした）。作品を見出しで並べて確かめるテストは、前の既定（おまかせ）で並べる
        if (shell.GroupBy == MediaShelf.App.Services.GroupBy.Tree)
            shell.GroupBy = MediaShelf.App.Services.GroupBy.Auto;
        if (shell.GroupDisplay == MediaShelf.App.Services.GroupDisplay.Folders)
            shell.GroupDisplay = MediaShelf.App.Services.GroupDisplay.Sections;
        return shell;
    }

    /// <summary>
    /// 新着の整理のメディアのカードに入る。2026-11-23 からカードが 1 枚だけなら開いたときにもう入っているので、そのときは何もしない。
    /// </summary>
    public static void EnterInboxMedia(MediaShelf.App.ViewModels.ShellViewModel shell, Func<MediaShelf.App.ViewModels.GroupCard, bool>? which = null)
    {
        if (shell.Items.OfType<MediaShelf.App.ViewModels.GroupCard>().FirstOrDefault(c => c.MediaId is not null && (which?.Invoke(c) ?? true)) is { } card)
            shell.OpenItemCommand.Execute(card);
    }

    /// <summary>
    /// v0.72.0 から「すべて」は、隠したメディア（既定で画像・ゲーム）だけに入る作品を出さない。
    /// すべての作品を並べて確かめるテストは、読み込んだあとに隠したメディアを出しておく。
    /// </summary>
    public static MediaShelf.App.ViewModels.ShellViewModel ShowAllMedia(MediaShelf.App.ViewModels.ShellViewModel shell)
    {
        foreach (var row in shell.MediaRows.Where(r => r.Media.Hidden).ToList())
            shell.SetMediaShown(row.Media.Id, true);
        return shell;
    }
}
