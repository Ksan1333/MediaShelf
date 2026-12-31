using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>ASMR Online の作品のファイルを、3 つずつ並べて取る（2026-12-24 ユーザー「音声のダウンロードが時間かかる」）。作品は架空。</summary>
public sealed class AsmrOneSaveTests : IDisposable
{
    private const string Id = "RJ01000001";
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Saves => _temp.Combine("saves");

    private string[] Saved() => [.. Directory.EnumerateFiles(Saves, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private async Task<DownloadJob> SaveAsync(int count, Func<int, CancellationToken, Task> receive, Action<DownloadService>? started = null)
    {
        var folder = _temp.Combine("collect" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Saves);
        var store = new Store(Path.Combine(folder, "collect.db"));
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.AsmrOne), Saves);
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.Dlsite), Saves);
        var tracks = JsonSerializer.Serialize(new object[]
        {
            new { type = "folder", title = "wav", children = Enumerable.Range(1, count).Select(i => new { type = "audio", title = $"{i:00}.wav", mediaDownloadUrl = $"https://files.example.invalid/{i}", size = 4 }) },
            new { type = "image", title = "絵.png", mediaDownloadUrl = "https://files.example.invalid/0", size = 4 },
        });
        var service = new DownloadService(store, Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder)
        {
            AsmrOneText = (url, _) => Task.FromResult(url.Contains("/tracks/", StringComparison.Ordinal) ? tracks
                : """{"id":1000001,"title":"架空の音声作品","source_id":"RJ01000001","vas":[],"circle":{"name":"架空サークル","source_id":"RG01000009"}}"""),
            AsmrOneFile = async (url, path, report, ct) =>
            {
                await File.WriteAllBytesAsync(path, [1, 2], ct); // 届いている途中
                await receive(int.Parse(url[(url.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture), ct);
                await File.WriteAllBytesAsync(path, [1, 2, 3, 4], ct);
                report(4);
            },
        };
        service.Attach((CoreWebView2Environment)RuntimeHelpers.GetUninitializedObject(typeof(CoreWebView2Environment)), IntPtr.Zero);
        service.Enqueue(Sources.AsmrOne, Id, "https://asmr.one/work/RJ01000001", "架空の音声作品");
        var job = service.Find(Sources.AsmrOne, Id)!;
        started?.Invoke(service);
        for (var i = 0; i < 500 && job.State is not (DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled); i++)
            await Task.Delay(20);
        for (var i = 0; i < 250 && Directory.EnumerateFiles(Saves, "*.part", SearchOption.AllDirectories).Any(); i++) // 取りかけは、状態が変わったあとに裏で消す
            await Task.Delay(20);
        return job;
    }

    [Fact]
    public void Files_AreReceivedThreeAtATime() => UiThread.Run(async () =>
    {
        int now = 0, peak = 0;
        var job = await SaveAsync(8, async (_, ct) =>
        {
            peak = Math.Max(peak, ++now);
            await Task.Delay(30, ct);
            now--;
        });
        Assert.True(job.State == DownloadState.Completed, job.Error);
        Assert.Equal(3, peak);
        Assert.Equal(100, job.Progress);
        Assert.Equal(["01.wav", "02.wav", "03.wav", "04.wav", "05.wav", "06.wav", "07.wav", "08.wav", "絵.png"], Saved());
    });

    [Fact]
    public void OneFailure_StopsTheOthers_AndTheNextTryFetchesOnlyTheRest() => UiThread.Run(async () =>
    {
        var failed = await SaveAsync(8, async (i, ct) =>
        {
            if (i == 5)
            {
                while (!Saved().Contains("03.wav")) await Task.Delay(5, ct); // 並んで取っている 3 が終わってから
                throw new InvalidOperationException("架空の失敗");
            }
            await Task.Delay(i < 4 ? 1 : 30_000, ct); // 5 が失敗したとき、4 はまだ途中
        });
        Assert.Equal(DownloadState.Failed, failed.State);
        Assert.Contains("架空の失敗", failed.Error);
        Assert.Equal(["01.wav", "02.wav", "03.wav"], Saved()); // 取りかけは残さない

        var asked = new List<int>();
        var again = await SaveAsync(8, (i, _) => { asked.Add(i); return Task.CompletedTask; }, s => s.Find(Sources.AsmrOne, Id)!.FileBase = failed.FileBase);
        Assert.True(again.State == DownloadState.Completed, again.Error);
        Assert.Equal([0, 4, 5, 6, 7, 8], asked.Order());
        Assert.Equal(9, Saved().Length);
    });

    [Fact]
    public void Cancel_StopsAllOfThem() => UiThread.Run(async () =>
    {
        var begun = 0;
        DownloadService? service = null;
        var job = await SaveAsync(8, async (_, ct) =>
        {
            if (++begun == 3)
                service!.Cancel(service.Find(Sources.AsmrOne, Id)!);
            await Task.Delay(30_000, ct);
        }, s => service = s);
        Assert.Equal(DownloadState.Canceled, job.State);
        Assert.Equal(3, begun);
        Assert.Empty(Saved());
    });
}
