using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-12-15: 保存先のディスクの操作（フォルダーを作る・空きを調べる・移す・消す）を画面のスレッドの外へ移した
/// （外付けドライブが返すまでアプリ全体が止まっていた。2026-12-01 に 71 秒）。待っている間に画面の操作が入っても、保存の流れが崩れないことを確かめる。
/// ネットにはつながず、yt-dlp を動かす部分だけを差し替える。
/// </summary>
public sealed class DownloadDiskTests : IDisposable
{
    private const string VideoId = "abcDEF12345";
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Saves => _temp.Combine("saves");

    private int _runs;

    /// <summary>
    /// YouTube の保存だけができるダウンロードの部品（ブラウザーは使わないので、環境は中身のない見せかけ）。
    /// yt-dlp の代わりに、作業フォルダーに video.mp4 を書く。
    /// </summary>
    private DownloadService Service()
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Saves);
        var exe = _temp.Combine("yt-dlp.exe");
        File.WriteAllText(exe, "");
        var store = new Store(Path.Combine(folder, "collect.db"));
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.YouTube), Saves);
        store.SetSetting(SettingKeys.YtDlpPath, exe);
        store.SetSetting(SettingKeys.YouTubeOnExisting, "number"); // 作業フォルダーに保存してから、番号を付けて移す
        var service = new DownloadService(store, Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder)
        {
            YtDlpRunner = async (job, _) =>
            {
                _runs++;
                job.State = DownloadState.Downloading;
                await Task.Delay(30);
                var file = Path.Combine(YtDlpDownload.StagingFolder(Saves, job.Id), "video.mp4");
                File.WriteAllText(file, "new"); // 作業フォルダーは先にできている
                return new DownloadService.YtDlpRun(0, "", [file], Downloaded: true, PageInfo.OfVideo("架空のチャンネル", "20261230"));
            },
        };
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

    [Fact]
    public void Save_GoesThroughPreparing_AndPlacesTheFileNextToTheOldOne() => UiThread.Run(async () =>
    {
        var downloads = Service();
        File.WriteAllText(Path.Combine(Saves, "video.mp4"), "old");

        Assert.Equal(EnqueueResult.Added, downloads.Enqueue(Sources.YouTube, VideoId, "https://www.youtube.com/watch?v=" + VideoId, "架空の動画"));
        var job = downloads.Find(Sources.YouTube, VideoId)!;
        // 空きを調べている間も「準備中」（待機中のままだと、ほかの操作で始め直したときに二重に始まる）
        Assert.Equal(DownloadState.Preparing, job.State);
        downloads.SetPaused(Sources.Pixiv, true);
        downloads.SetPaused(Sources.Pixiv, false); // ほかのサイトの操作でも、待っている作品を数え直す
        await WaitFor(() => job.State is DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled, "保存し終えた状態");

        Assert.True(job.State == DownloadState.Completed, $"{job.State}：{job.Error}");
        Assert.Equal("old", File.ReadAllText(Path.Combine(Saves, "video.mp4")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Saves, "video (2).mp4")));
        Assert.Equal(Path.Combine(Saves, "video (2).mp4"), job.Path);
        Assert.Equal("同じ名前のファイルがあったため、番号を付けました", job.Detail);
        Assert.Equal(["video (2).mp4", "video.mp4"], Directory.EnumerateFileSystemEntries(Saves).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)); // 作業フォルダーは残さない
        Assert.Equal(1, _runs); // 1 回だけ始めた
        var (_, info) = Assert.Single(new Store(_temp.Combine("collect", "collect.db")).GetSavedPageInfo(_ => true)); // チャンネルと日付は、作品に付ける
        Assert.Equal(("架空のチャンネル", new DateOnly(2026, 12, 30)), (info.Authors.Single(), info.Posted));
    });

    [Fact]
    public void CancelWhileCheckingTheDrive_StopsBeforeTheToolStarts() => UiThread.Run(async () =>
    {
        var downloads = Service();
        downloads.Enqueue(Sources.YouTube, VideoId, "https://www.youtube.com/watch?v=" + VideoId, "架空の動画");
        var job = downloads.Find(Sources.YouTube, VideoId)!;
        downloads.Cancel(job); // まだ空きを調べている
        await WaitFor(() => job.State == DownloadState.Canceled, "キャンセル");
        await Task.Delay(300);

        Assert.Equal(DownloadState.Canceled, job.State);
        Assert.Equal(0, _runs);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Saves));
    });

    [Fact]
    public void PauseWhileCheckingTheDrive_ReturnsToWaiting() => UiThread.Run(async () =>
    {
        var downloads = Service();
        downloads.Enqueue(Sources.YouTube, VideoId, "https://www.youtube.com/watch?v=" + VideoId, "架空の動画");
        var job = downloads.Find(Sources.YouTube, VideoId)!;
        downloads.SetPaused(Sources.YouTube, true);
        await WaitFor(() => job.State == DownloadState.Waiting, "待機中");
        await Task.Delay(300);

        Assert.Equal(DownloadState.Waiting, job.State);
        Assert.True(job.SitePaused);
        Assert.Equal(0, _runs);
    });

    [Fact]
    public void UnusedFolderName_ReusesAnEmptyFolder_ButAvoidsTheOneAnotherSaveChose()
    {
        Directory.CreateDirectory(Path.Combine(Saves, "空のまま残った作品"));
        Directory.CreateDirectory(Path.Combine(Saves, "中身のある作品"));
        File.WriteAllText(Path.Combine(Saves, "中身のある作品", "1.txt"), "1");
        File.WriteAllText(Path.Combine(Saves, "ファイルの名前"), "1");
        var none = new HashSet<string>();

        Assert.Equal("新しい作品", DownloadService.UnusedFolderName(Saves, "新しい作品", none));
        Assert.Equal("空のまま残った作品", DownloadService.UnusedFolderName(Saves, "空のまま残った作品", none));
        Assert.Equal("中身のある作品 (2)", DownloadService.UnusedFolderName(Saves, "中身のある作品", none));
        Assert.Equal("ファイルの名前 (2)", DownloadService.UnusedFolderName(Saves, "ファイルの名前", none));
        // ほかの保存が選んだばかりの名前は、まだフォルダーがなくても避ける
        Assert.Equal("新しい作品 (2)", DownloadService.UnusedFolderName(Saves, "新しい作品", new HashSet<string> { "新しい作品" }));
    }
}
