using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.Collecting;
using MediaShelf.Reading;

namespace MediaShelf.App.Collect;

/// <summary>会場の地図の絵（2027-01-01 ユーザー希望。置き場所は <see cref="ComikeFiles.VenuePictures"/>）。</summary>
public sealed partial class ComikePage
{
    /// <summary>1 つの PDF から入れるページの数。</summary>
    const int VenuePages = 10;

    const string VenueWhat = "会場の地図の絵";

    ComikeVenueWindow? venue;

    void OnVenue(object sender, RoutedEventArgs e) => OpenVenue();

    void OpenVenue()
    {
        if (venue is { IsOpen: true })
        {
            venue.Activate();
            return;
        }
        var into = files;
        venue = new(into, paths => AddVenueFilesAsync(into, paths), () => PasteVenueAsync(into), picture => RemoveVenueAsync(into, picture), OpenVenuePost) { Undo = () => _ = UndoVenueAsync() };
        venue.Create(Window.GetWindow(this)).Show();
    }

    /// <summary>元の投稿を、この画面のサイトで開く。</summary>
    void OpenVenuePost(string url)
    {
        StartTweets(url);
        Window.GetWindow(this)?.Activate();
    }

    /// <summary>絵を足す。入れられたら true。</summary>
    /// <param name="source">元の投稿の URL（なければ null）。</param>
    internal async Task<bool> AddVenueAsync(ComikeFiles into, IReadOnlyList<BitmapSource> images, string? source)
    {
        foreach (var image in images)
            if (image.CanFreeze)
                image.Freeze();
        string? error = null;
        await writing.WaitAsync();
        try
        {
            await Run(() =>
            {
                try
                {
                    foreach (var image in images)
                        into.SetSource(ComikeCuts.SaveVenue(into, image), source);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException) { error = ex.Message; }
                return true;
            });
        }
        finally { writing.Release(); }
        venue?.Refresh(newest: true);
        ShowVenueCount();
        status(error is null ? $"会場の地図に {images.Count:N0} 枚入れました。" : "絵を保存できませんでした：" + error);
        return error is null;
    }

    /// <summary>選んだ画像と PDF（ページごとに 1 枚の絵にする）を入れる。</summary>
    internal async Task AddVenueFilesAsync(ComikeFiles into, IReadOnlyList<string> paths)
    {
        var (images, failed) = await Run(() =>
        {
            var (read, bad) = (new List<BitmapSource>(), 0);
            foreach (var path in paths)
            {
                var before = read.Count;
                read.AddRange(path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? PagesOf(path) : ComikeCuts.FromFile(path) is { } image ? [image] : []);
                bad += read.Count == before ? 1 : 0;
            }
            foreach (var image in read.Where(i => i.CanFreeze)) image.Freeze();
            return (read, bad);
        });
        if (images.Count == 0)
            status(paths.Count == 1 ? "このファイルは、画像か PDF として読めませんでした。" : "どのファイルも、画像か PDF として読めませんでした。");
        else if (await AddVenueAsync(into, images, null) && failed > 0)
            status($"会場の地図に {images.Count:N0} 枚入れました。{failed:N0} 件は、画像か PDF として読めませんでした。");
    }

    static List<BitmapSource> PagesOf(string path)
    {
        try
        {
            using var pdf = PdfPageSource.Open(path);
            return [.. Enumerable.Range(0, Math.Min(pdf.Pages.Count, VenuePages)).Select(i => pdf.RenderPage(i, 2600)).Select(p => BitmapSource.Create(p.Width, p.Height, 96, 96, PixelFormats.Bgra32, null, p.Bgra, p.Width * 4))];
        }
        catch (Exception ex) when (ex is ReadingException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    async Task PasteVenueAsync(ComikeFiles into)
    {
        if (ComikeCuts.FromClipboard() is { } image)
            await AddVenueAsync(into, [image], null);
        else
            status("クリップボードに画像がありません。");
    }

    internal async Task RemoveVenueAsync(ComikeFiles into, ComikeVenuePicture picture)
    {
        Task Again()
        {
            venue?.Refresh();
            ShowVenueCount();
            return Task.CompletedTask;
        }
        if (await shell.RecycleEventPictureAsync(picture.Path, VenueWhat, Again) is { } error)
        {
            status("絵を消せませんでした：" + error);
            return;
        }
        into.KeepNumber(picture.Path);
        await Again();
        status($"{VenueWhat}をごみ箱へ移しました（Ctrl+Z で元に戻せます）。");
    }

    /// <summary>窓の Ctrl+Z：次に戻すのがこの窓の絵のときだけ（元の画面でした操作を、知らないうちに戻さない）。</summary>
    internal Task UndoVenueAsync() => shell.UndoText.Contains(VenueWhat, StringComparison.Ordinal) ? shell.UndoCommand.ExecuteAsync(null) : Task.CompletedTask;

    /// <summary>地図の下のボタンに、入れてある枚数を出す。</summary>
    void ShowVenueCount() => VenueText.Text = files.VenuePictures().Count is > 0 and var count ? $"会場の地図（{count}）" : "会場の地図";

    // ───────────── 開いている投稿から ─────────────

    void OnTweetVenue(object sender, RoutedEventArgs e) => _ = SaveTweetVenueAsync();

    /// <summary>開いている投稿の絵を、会場の地図に入れる（種類を「保存しない」にした絵は入れない。全部そうなら、全部）。</summary>
    internal async Task SaveTweetVenueAsync()
    {
        var shots = tweetShots.Where(s => !s.IsSaved).ToList();
        if (shots.Exists(s => s.Kind is not null))
            shots.RemoveAll(s => s.Kind is null);
        if (tweetSaving || shots.Count == 0 || Tweet is not { } tweet)
            return;
        tweetSaving = true;
        ShowTweet();
        try
        {
            var (into, images) = (files, new List<BitmapSource>());
            foreach (var shot in shots)
                images.Add(shot.Large is not null ? await browser.ReadLargeAsync(shot.Large) ?? shot.Image : shot.Image); // 小さい字を読むので、元の大きさで
            if (await AddVenueAsync(into, images, (tweet with { User = tweetUser ?? tweet.User }).Url) && Tweet?.Key == tweet.Key)
            {
                (tweetSaid, tweetSeen) = ($"会場の地図に {images.Count:N0} 枚入れました。", true);
                foreach (var shot in shots)
                    shot.Kind = null;
            }
        }
        finally
        {
            tweetSaving = false;
            ShowTweet();
        }
    }
}
