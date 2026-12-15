using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// コミケモードの作品のサムネイル。画面に出たものだけを、一度に 4 枚まで、後から出たものを先に取りに行く
/// （「すべて」を速く送ったときに、通り過ぎた分まで取りに行かない。待ちがたまりすぎた古いものは取りやめ、また出たときに頼み直してもらう）。
/// 取ったものは回ごとのフォルダー（collect\comike\C109\thumbs）に残すので、同じ絵を 2 回は取らない。
/// </summary>
public sealed class ComikeThumbnails(Func<ComikeWork, Task<ImageSource?>> fetch)
{
    const int AtOnce = 4;
    const int MostWaiting = 60;

    readonly LinkedList<(ComikeWork Work, TaskCompletionSource<(ImageSource?, bool)> Done)> waiting = [];
    int running;

    /// <summary>本物の取り方：そのページを Referer にして 1 枚（pixiv は pixiv のページ）。</summary>
    public static ComikeThumbnails For(ComikeFiles files)
    {
        var cache = new ThumbnailCache(files.ThumbFolder);
        return new(work => Task.Run(() => cache.GetAsync(work.Site, IdOf(work), work.Thumbnail, RefererOf(work))));
    }

    /// <summary>絵を置いているサイトに伝える、元のページ。</summary>
    internal static string RefererOf(ComikeWork work) => work.Site == Sources.Pixiv ? "https://www.pixiv.net/" : work.Url;

    /// <summary>しまうときの番号（pixiv は絵の番号、ほかはページの URL から決まる値）。</summary>
    internal static string IdOf(ComikeWork work) =>
        work.Site == Sources.Pixiv && Sources.TryParseUrl(work.Url, out _, out var id) ? id : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(work.Url)))[..16];

    /// <summary>サムネイルを頼む（画面のスレッドで呼ぶ）。Dropped なら取りやめたので、また出たときに頼み直す。</summary>
    public Task<(ImageSource? Image, bool Dropped)> GetAsync(ComikeWork work)
    {
        var done = new TaskCompletionSource<(ImageSource?, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting.AddFirst((work, done));
        while (waiting.Count > MostWaiting)
        {
            waiting.Last!.Value.Done.SetResult((null, true));
            waiting.RemoveLast();
        }
        Next();
        return done.Task;
    }

    async void Next()
    {
        if (running >= AtOnce || waiting.First is not { } first)
            return;
        waiting.RemoveFirst();
        running++;
        ImageSource? image = null;
        try { image = await fetch(first.Value.Work); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { } // 絵が 1 枚取れないだけ。どんな失敗でも、アプリは落とさず次へ進む
        finally
        {
            running--;
            first.Value.Done.SetResult((image, false));
            Next();
        }
    }
}
