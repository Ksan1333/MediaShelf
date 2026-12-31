using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// まとめて集めた X・Misskey の投稿を、投稿のページを開き直さずに保存する（投稿・名前はどれも架空）。
/// ネットにはつながず、ファイルを取る部分だけを差し替える。
/// </summary>
public sealed class PostSaveTests : IDisposable
{
    private const string Id = "1900000000000000001";
    private readonly TempDirectory _temp = new();
    private readonly List<string> _asked = [];
    private Store _store = null!;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Saves => _temp.Combine("saves");

    private string[] Saved() => [.. Directory.EnumerateFiles(Saves, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Saves, f)).Order(StringComparer.Ordinal)];

    private DownloadService Service(Func<string, string, CancellationToken, Task>? get = null)
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Saves);
        _store = new Store(Path.Combine(folder, "collect.db"));
        _store.SetSetting(SettingKeys.SaveFolder, Saves);
        var service = new DownloadService(_store, Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder)
        {
            PostFileGetter = async (url, path, ct) =>
            {
                _asked.Add(url);
                await Task.Yield();
                if (get is not null)
                    await get(url, path, ct);
                await File.WriteAllTextAsync(path, url, ct);
            },
        };
        service.Attach((CoreWebView2Environment)RuntimeHelpers.GetUninitializedObject(typeof(CoreWebView2Environment)), IntPtr.Zero);
        return service;
    }

    private static PostFile Picture(string name) => new($"https://pbs.twimg.com/media/{name}?format=jpg&name=orig", ".jpg");

    private static SitePost Post(string source, string id, params PostFile[] files) =>
        new(source, id, Sources.CanonicalUrl(source, id), source == Sources.X ? "sample_artist" : "sample@misskey.io", "架空の絵描き", "新しい絵", new DateTimeOffset(2026, 12, 30, 1, 0, 0, TimeSpan.Zero), files);

    private async Task<DownloadJob> SaveAsync(DownloadService downloads, SitePost post)
    {
        _store.RecordPosts([post]);
        Assert.Equal(EnqueueResult.Added, downloads.Enqueue(post.Source, post.Id, post.Url, post.Title));
        return await FinishAsync(downloads, post);
    }

    private static async Task<DownloadJob> FinishAsync(DownloadService downloads, SitePost post)
    {
        for (var i = 0; i < 500 && downloads.Find(post.Source, post.Id) is { IsActive: true }; i++)
            await Task.Delay(20);
        return downloads.Find(post.Source, post.Id)!;
    }

    [Fact]
    public void AllThePicturesAndVideos_GoIntoTheFolderOfTheAuthor() => UiThread.Run(async () =>
    {
        var downloads = Service();
        var job = await SaveAsync(downloads, Post(Sources.X, Id, Picture("A"), Picture("B"), new("https://video.twimg.com/c.mp4", ".mp4", IsVideo: true)));

        Assert.Equal((DownloadState.Completed, "画像2枚・動画1本"), (job.State, job.Detail));
        Assert.Equal([$@"@tmp\架空の絵描き\20261230-{Id}_1.jpg", $@"@tmp\架空の絵描き\20261230-{Id}_2.jpg", $@"@tmp\架空の絵描き\20261230-{Id}_3.mp4"], Saved());
        Assert.Equal(Path.Combine(Saves, "@tmp", "架空の絵描き", $"20261230-{Id}_1.jpg"), job.Path);
        Assert.Equal("https://pbs.twimg.com/media/A?format=jpg&name=orig", File.ReadAllText(job.Path!));
        Assert.Equal("@sample_artist 新しい絵", job.Title);
        // だれの投稿かを覚え、保存し終えた投稿の中身は忘れる
        Assert.Equal((Sources.X, "sample_artist"), _store.AccountsOfFiles([job.Path!]) is [var account] ? (account.Source, account.AccountId) : default);
        Assert.Null(_store.FindPost(Sources.X, Id));
    });

    [Fact]
    public void OnePicture_HasNoNumber_AndMisskeyNamesLeaveOutTheServer() => UiThread.Run(async () =>
    {
        var downloads = Service();
        var job = await SaveAsync(downloads, Post(Sources.Misskey, "note00000001@misskey.io", new PostFile("https://media.example.com/files/one.webp", ".webp")));
        Assert.Equal((DownloadState.Completed, null), (job.State, job.Detail));
        Assert.Equal([@"@tmp\架空の絵描き\20261230-note00000001.webp"], Saved());
    });

    [Fact]
    public void WhenTheOriginalSizeIsMissing_TheNextLargestIsSaved() => UiThread.Run(async () =>
    {
        var downloads = Service((url, _, _) => url.EndsWith("name=orig", StringComparison.Ordinal) ? throw new HttpRequestException("ない", null, HttpStatusCode.NotFound) : Task.CompletedTask);
        var job = await SaveAsync(downloads, Post(Sources.X, Id, Picture("A")));
        Assert.Equal(DownloadState.Completed, job.State);
        Assert.Equal(["https://pbs.twimg.com/media/A?format=jpg&name=orig", "https://pbs.twimg.com/media/A?format=jpg&name=4096x4096"], _asked);
    });

    [Fact]
    public void AfterAFailure_OnlyTheRestIsFetched() => UiThread.Run(async () =>
    {
        var broken = true;
        var downloads = Service((url, path, _) =>
        {
            if (!broken || !url.Contains("/B?", StringComparison.Ordinal))
                return Task.CompletedTask;
            File.WriteAllText(path, "届きかけ");
            throw new HttpRequestException("つながらない", null, HttpStatusCode.Unauthorized);
        });
        var post = Post(Sources.X, Id, Picture("A"), Picture("B"));
        var job = await SaveAsync(downloads, post);
        Assert.Equal(DownloadState.Failed, job.State);
        await CollectWindow.WaitAsync(() => Saved().Count() == 1, "届きかけのファイルが消える"); // 消すのは、失敗を知らせたあと
        Assert.Equal([$@"@tmp\架空の絵描き\20261230-{Id}_1.jpg"], Saved()); // 届きかけのファイルは残さない
        Assert.NotNull(_store.FindPost(Sources.X, Id)); // もう一度保存するときに要る

        broken = false;
        _asked.Clear();
        downloads.Retry(job);
        job = await FinishAsync(downloads, post);
        Assert.Equal((DownloadState.Completed, "2枚・前回保存した1件は飛ばしました"), (job.State, job.Detail));
        Assert.Equal(["https://pbs.twimg.com/media/B?format=jpg&name=orig"], _asked);
    });

    [Fact]
    public void WhenTheSiteIsBusy_ItIsPaused_AndThePostWaits() => UiThread.Run(async () =>
    {
        var downloads = Service((_, _, _) => throw new HttpRequestException("多すぎる", null, HttpStatusCode.TooManyRequests));
        _store.RecordPosts([Post(Sources.X, Id, Picture("A"))]);
        downloads.Enqueue(Sources.X, Id, Sources.CanonicalUrl(Sources.X, Id), null);
        for (var i = 0; i < 500 && !downloads.IsPaused(Sources.X); i++)
            await Task.Delay(20);
        Assert.True(downloads.IsPaused(Sources.X));
        for (var i = 0; i < 500 && downloads.Find(Sources.X, Id)!.State != DownloadState.Waiting; i++)
            await Task.Delay(20);
        Assert.Equal(DownloadState.Waiting, downloads.Find(Sources.X, Id)!.State);
        Assert.Empty(Saved());
    });

    [Fact]
    public void ThePostsOfARegisteredAuthor_GoIntoTheirFolder() => UiThread.Run(async () =>
    {
        var downloads = Service();
        _store.SaveCreator(null, new CreatorDraft("サンプル作者", null, false, [], [CreatorAccounts.Parse("https://x.com/Sample_Artist")!]));
        await SaveAsync(downloads, Post(Sources.X, Id, Picture("A")));
        Assert.Equal([$@"作者^サンプル作者\20261230-{Id}.jpg"], Saved());
    });
}
