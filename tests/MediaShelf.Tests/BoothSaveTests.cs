using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// BOOTH で買った商品の保存（商品・ショップ・ファイルはどれも架空）。ネットにはつながず、ファイルを取る部分だけを差し替える。
/// </summary>
public sealed class BoothSaveTests : IDisposable
{
    private const string Id = "1000001";
    private readonly TempDirectory _temp = new();
    private readonly List<string> _asked = [];
    private Store _store = null!;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Media(string kind) => _temp.Combine("media", kind);

    private string[] Saved(string kind) => !Directory.Exists(Media(kind)) ? []
        : [.. Directory.EnumerateFileSystemEntries(Media(kind), "*", SearchOption.AllDirectories).Where(f => File.Exists(f) || !Directory.EnumerateFileSystemEntries(f).Any())
            .Select(f => Path.GetRelativePath(Media(kind), f)).Order(StringComparer.Ordinal)];

    /// <param name="files">ダウンロードの番号 → 届くファイルの名前と、それを書く処理。</param>
    private DownloadService Service(Dictionary<string, (string Name, Action<string> Write)> files)
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        _store = new Store(Path.Combine(folder, "collect.db")) { MediaFolder = (source, _) => Media(source == Sources.Booth ? "本" : source == "booth_audio" ? "音声" : "動画") };
        var service = new DownloadService(_store, Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder)
        {
            BoothGap = TimeSpan.FromMilliseconds(10),
            BoothFileGetter = async (url, path, ct) =>
            {
                _asked.Add(url);
                await Task.Delay(5, ct);
                var (name, write) = files[url[(url.LastIndexOf('/') + 1)..]];
                write(path);
                return name;
            },
        };
        service.Attach((CoreWebView2Environment)RuntimeHelpers.GetUninitializedObject(typeof(CoreWebView2Environment)), IntPtr.Zero);
        return service;
    }

    private static void Zip(string path, params string[] names)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in names)
            using (var entry = zip.CreateEntry(name).Open())
                entry.Write([1, 2, 3]);
    }

    private static BoothItem Item(string title, params string[] names) =>
        new(Id, title, "架空の絵描き", "sample-artist", null, [.. names.Select((n, i) => new BoothFile($"{501 + i}", n))]);

    private async Task<DownloadJob> SaveAsync(DownloadService downloads, BoothItem item)
    {
        _store.RecordBooth([item]);
        Assert.Equal(EnqueueResult.Added, downloads.Enqueue(Sources.Booth, item.Id, Booth.ItemUrl(item.Id), item.Title));
        return await FinishAsync(downloads);
    }

    private static async Task<DownloadJob> FinishAsync(DownloadService downloads)
    {
        // サイトを止めたときは、いったん取り消しになってから、待機中に戻る
        for (var i = 0; i < 500 && downloads.Find(Sources.Booth, Id) is { } job && (job.IsActive || job.PauseRequested) && !(job.State == DownloadState.Waiting && downloads.IsPaused(Sources.Booth)); i++)
            await Task.Delay(20);
        return downloads.Find(Sources.Booth, Id)!;
    }

    [Fact]
    public void OneZip_IsOpenedIntoTheFolderOfTheItem() => UiThread.Run(async () =>
    {
        var downloads = Service(new() { ["501"] = ("本.zip", p => Zip(p, "架空の漫画/001.jpg", "架空の漫画/002.jpg")) });
        var job = await SaveAsync(downloads, Item("架空の漫画", "本.zip"));
        Assert.Equal((DownloadState.Completed, null), (job.State, job.Detail));
        Assert.Equal([@"Booth\[架空の絵描き] 架空の漫画\001.jpg", @"Booth\[架空の絵描き] 架空の漫画\002.jpg"], Saved("本"));
        Assert.Equal(["https://booth.pm/downloadables/501"], _asked);
        Assert.Equal(Path.Combine(Media("本"), "Booth", "[架空の絵描き] 架空の漫画"), _store.GetSavedPath(Sources.Booth, Id));
        Assert.Null(_store.BoothProgressOf(Id));
        Assert.Equal((Sources.Booth, "sample-artist"), _store.AccountsOfFiles([job.Path!]) is [var account] ? (account.Source, account.AccountId) : default);
    });

    [Fact]
    public void SeveralFiles_StayApart_AndSoundGoesToTheSoundMedia() => UiThread.Run(async () =>
    {
        // 題名からは本に見えるが、中身は音声
        var downloads = Service(new() { ["501"] = ("本編.zip", p => Zip(p, "01.mp3", "02.mp3")), ["502"] = ("", p => File.WriteAllText(p, "台本")), ["503"] = ("特典.zip", p => Zip(p, "a/おまけ.mp3", "b/絵.jpg")) });
        var job = await SaveAsync(downloads, Item("架空の夜", "本編.zip", "台本.pdf", "特典.zip"));
        Assert.Equal(DownloadState.Completed, job.State);
        Assert.DoesNotContain(Saved("本"), f => f != "Booth");
        const string work = @"Booth\[架空の絵描き] 架空の夜\";
        Assert.Equal([work + "台本.pdf", work + @"本編\01.mp3", work + @"本編\02.mp3", work + @"特典\a\おまけ.mp3", work + @"特典\b\絵.jpg"], Saved("音声").Order(StringComparer.Ordinal));
        Assert.Equal(Path.Combine(Media("音声"), work.TrimEnd('\\')), job.Path);
    });

    [Fact]
    public void AfterAFailure_OnlyTheRestIsFetched() => UiThread.Run(async () =>
    {
        var broken = true;
        var downloads = Service(new()
        {
            ["501"] = ("1巻.zip", p => Zip(p, "001.jpg")),
            ["502"] = ("2巻.zip", p =>
            {
                File.WriteAllText(p, "届きかけ");
                if (broken) throw new HttpRequestException("つながらない", null, HttpStatusCode.Unauthorized);
                File.Delete(p);
                Zip(p, "001.jpg");
            }),
        });
        var job = await SaveAsync(downloads, Item("架空の漫画", "1巻.zip", "2巻.zip"));
        Assert.Equal(DownloadState.Failed, job.State);
        Assert.Equal([@"Booth\[架空の絵描き] 架空の漫画\1巻.zip"], Saved("本")); // 届きかけは残さない

        broken = false;
        _asked.Clear();
        downloads.Retry(job);
        job = await FinishAsync(downloads);
        Assert.Equal(DownloadState.Completed, job.State);
        Assert.Equal(["https://booth.pm/downloadables/502"], _asked);
        Assert.Equal([@"Booth\[架空の絵描き] 架空の漫画\1巻\001.jpg", @"Booth\[架空の絵描き] 架空の漫画\2巻\001.jpg"], Saved("本"));
    });

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void WhenTheSiteIsBusy_ItRestsForAnHour(HttpStatusCode code) => UiThread.Run(async () =>
    {
        var downloads = Service(new() { ["501"] = ("", _ => throw new HttpRequestException("混み合っている", null, code)) });
        var job = await SaveAsync(downloads, Item("架空の漫画", "a.zip"));
        Assert.Equal((DownloadState.Waiting, true), (job.State, downloads.IsPaused(Sources.Booth)));
        Assert.Single(_asked);
        Assert.Contains("混み合っている", downloads.PauseReason(Sources.Booth), StringComparison.Ordinal);
        Assert.InRange(downloads.ResumesAt(Sources.Booth)!.Value - DateTimeOffset.Now, TimeSpan.FromMinutes(58), TimeSpan.FromMinutes(61));
        Assert.DoesNotContain(Saved("本"), f => f != "Booth");
    });

    [Fact]
    public void WhenSignedOut_ItStopsAndSaysSo() => UiThread.Run(async () =>
    {
        var downloads = Service(new() { ["501"] = ("", _ => throw new DownloadService.BoothSignedOutException()) });
        var job = await SaveAsync(downloads, Item("架空の漫画", "a.zip"));
        Assert.Equal((DownloadState.Waiting, true), (job.State, downloads.IsPaused(Sources.Booth)));
        Assert.Contains("ログインが切れています", downloads.PauseReason(Sources.Booth), StringComparison.Ordinal);
        Assert.Null(downloads.ResumesAt(Sources.Booth)); // ログインするまで再開しない
    });

    [Fact]
    public void ABrokenZip_IsKeptAsItIs() => UiThread.Run(async () =>
    {
        var downloads = Service(new() { ["501"] = ("本.zip", p => File.WriteAllText(p, "zip ではない")) });
        var job = await SaveAsync(downloads, Item("架空の漫画", "本.zip"));
        Assert.Equal((DownloadState.Completed, "展開できない zip（1 個）は、そのまま残しました"), (job.State, job.Detail));
        Assert.Equal([@"Booth\[架空の絵描き] 架空の漫画\本.zip"], Saved("本"));
    });

    [Fact]
    public void AnItemThatIsNotInTheLibrary_IsNotFetched() => UiThread.Run(async () =>
    {
        var downloads = Service([]);
        downloads.Enqueue(Sources.Booth, Id, Booth.ItemUrl(Id), "買っていない架空の商品");
        var job = await FinishAsync(downloads);
        Assert.Equal(DownloadState.Failed, job.State);
        Assert.Contains("ライブラリで読んだ商品ではありません", job.Error, StringComparison.Ordinal);
        Assert.Empty(_asked);
    });

    [Fact]
    public void TheRegisteredAuthorOfTheShop_IsTheAuthorOfTheWork() => UiThread.Run(async () =>
    {
        var downloads = Service(new() { ["501"] = ("本.pdf", p => File.WriteAllText(p, "本")) });
        _store.SaveCreator(null, new CreatorDraft("架空の別名", null, false, [], [CreatorAccounts.Parse("https://sample-artist.booth.pm/")!]));
        var job = await SaveAsync(downloads, Item("架空の画集", "本.pdf"));
        Assert.Equal(Path.Combine(Media("本"), "Booth", "[架空の別名] 架空の画集"), job.Path); // 作者別は、[ ] の中の名前で人を見分ける
    });
}
