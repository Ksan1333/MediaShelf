using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// ダウンロードの一覧の操作（取れなかったものの片付け・もう一度・自動の一時停止）。DownloadService を分ける前に足した（2026-12-17）。
/// ネットにはつながず、yt-dlp の代わりに決まった結果を返す。名前はすべて架空のもの。
/// </summary>
public sealed class DownloadListTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // collect.db を離す（Store は接続を使い回す）
        _temp.Dispose();
    }

    private Store _store = null!;

    private DownloadService Service(string stderr = "", bool attach = false)
    {
        var folder = _temp.Combine("collect");
        var saves = _temp.Combine("saves");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(saves);
        var exe = _temp.Combine("yt-dlp.exe");
        File.WriteAllText(exe, "");
        _store = new Store(Path.Combine(folder, "collect.db"));
        _store.SetSetting(SettingKeys.SaveFolderFor(Sources.YouTube), saves);
        _store.SetSetting(SettingKeys.YtDlpPath, exe);
        var service = new DownloadService(_store, Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder)
        {
            YtDlpRunner = (_, _) => Task.FromResult(new DownloadService.YtDlpRun(1, stderr, [], Downloaded: false)),
        };
        if (attach)
            service.Attach((CoreWebView2Environment)RuntimeHelpers.GetUninitializedObject(typeof(CoreWebView2Environment)), IntPtr.Zero);
        return service;
    }

    private static async Task WaitFor(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }
        Assert.Fail($"{what} にならない");
    }

    /// <summary>エラー・取得できない・完了・待機中が 1 件ずつ記録されている所から始める。</summary>
    private DownloadService WithOneOfEach()
    {
        Service();
        _store.RecordQueuedFailure(Sources.Pixiv, "1", "https://example.com/1", "架空のエラー", null, "つながりませんでした", DownloadOptions.None);
        _store.RecordUnavailable(Sources.Pixiv, "2", "架空の削除済み", "https://example.com/2", null, "削除されています");
        _store.AddDownloadLog(Sources.Pixiv, "3", "架空の完了", "https://example.com/3", _temp.Combine("saves", "3.png"));
        _store.AddQueued(Sources.Pixiv, "4", "https://example.com/4", "架空の待機中");
        return Service();
    }

    private static string States(DownloadService downloads) =>
        string.Join(" ", downloads.Jobs.OrderBy(j => j.Id, StringComparer.Ordinal).Select(j => $"{j.Id}:{j.State}"));

    [Fact]
    public void ClearingTheList_TouchesOnlyItsOwnKind_AndIsRemembered() => UiThread.Run(() =>
    {
        var downloads = WithOneOfEach();
        Assert.Equal("1:Failed 2:Unavailable 3:Completed 4:Waiting", States(downloads));

        downloads.ClearFinished();
        Assert.Equal("2:Unavailable 3:Completed 4:Waiting", States(downloads));
        downloads.ClearUnavailable();
        Assert.Equal("3:Completed 4:Waiting", States(downloads));
        downloads.ClearHistory();
        Assert.Equal("4:Waiting", States(downloads));

        Assert.Equal("4:Waiting", States(Service())); // 開き直しても戻らない
        return Task.CompletedTask;
    });

    [Fact]
    public void RetryErrors_PutsOnlyTheErrorsOfThatSiteBack_AndKeepsTheirTime() => UiThread.Run(() =>
    {
        var downloads = WithOneOfEach();
        var added = downloads.Find(Sources.Pixiv, "1")!.AddedAt;

        Assert.Equal(0, downloads.RetryErrors(Sources.X));
        Assert.Equal(1, downloads.RetryErrors(Sources.Pixiv));

        Assert.Equal("1:Waiting 2:Unavailable 3:Completed 4:Waiting", States(downloads));
        var job = downloads.Find(Sources.Pixiv, "1")!;
        Assert.Equal(("架空のエラー", null, added), (job.Title, job.Error, job.AddedAt));
        Assert.Equal(0, downloads.RetryErrors(null));
        return Task.CompletedTask;
    });

    [Fact]
    public void BlockedByTheSite_PausesIt_AndTheReasonSurvivesARestart() => UiThread.Run(async () =>
    {
        var downloads = Service("ERROR: [youtube] AAAAAAAAAAA: Sign in to confirm you’re not a bot.", attach: true);
        var told = new List<string>();
        downloads.AutoPaused += (source, message) => told.Add(source + message);
        downloads.Enqueue(Sources.YouTube, "AAAAAAAAAAA", "https://www.youtube.com/watch?v=AAAAAAAAAAA", "架空の動画");
        var job = downloads.Find(Sources.YouTube, "AAAAAAAAAAA")!;
        await WaitFor(() => downloads.IsPaused(Sources.YouTube) && job.State == DownloadState.Waiting, "一時停止");

        var reason = downloads.PauseReason(Sources.YouTube);
        Assert.Contains("に停止", reason);
        Assert.Equal([Sources.YouTube + reason], told);
        Assert.True(job.SitePaused);

        var again = Service();
        Assert.True(again.IsPaused(Sources.YouTube));
        Assert.Equal(reason, again.PauseReason(Sources.YouTube));
        again.SetPaused(Sources.YouTube, false); // 再開したら理由も消える
        Assert.Null(again.PauseReason(Sources.YouTube));
        Assert.Null(Service().PauseReason(Sources.YouTube));
    });

    [Fact]
    public void FailureOfTheTool_StaysAsAnError_AfterARestart() => UiThread.Run(async () =>
    {
        var downloads = Service("ERROR: [youtube] BBBBBBBBBBB: Requested format is not available", attach: true);
        downloads.Enqueue(Sources.YouTube, "BBBBBBBBBBB", "https://www.youtube.com/watch?v=BBBBBBBBBBB", "架空の動画");
        var job = downloads.Find(Sources.YouTube, "BBBBBBBBBBB")!;
        await WaitFor(() => job.State == DownloadState.Failed, "エラー");
        await WaitFor(() => _store.GetQueued().Any(q => q.Error != null), "エラーの記録");

        var restored = Service().Find(Sources.YouTube, "BBBBBBBBBBB")!;
        Assert.Equal((DownloadState.Failed, job.Error), (restored.State, restored.Error));
        Assert.False(string.IsNullOrEmpty(restored.Error));
    });
}
