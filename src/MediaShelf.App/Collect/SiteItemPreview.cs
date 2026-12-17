using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace MediaShelf.App.Collect;

/// <summary>タイルの絵の代わりに見せているもの（動画か、ページの絵）。label は右下に出す（「12 / 24」）。</summary>
internal sealed record SiteMoving(ImageSource? Image, MediaPlayer? Video, string Label = "");

/// <summary>
/// サイトの作品に少しの間マウスを乗せていると、短い動画（Rule34Video）か、中のページの絵を何枚か（hitomi.la）見せる。
/// 動かすのは 1 つだけで、離れたらやめて手放す。音は出さない。
/// </summary>
internal sealed class SiteItemPreview
{
    /// <summary>乗せてから始めるまで（通り過ぎただけのものは取りに行かない）。</summary>
    internal static TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(350);

    /// <summary>ページの絵 1 枚を見せる長さ。</summary>
    internal static TimeSpan PageTime { get; set; } = TimeSpan.FromMilliseconds(900);

    private CancellationTokenSource? _stop;
    private SiteItemTile? _tile;
    private MediaPlayer? _player;

    /// <summary>短い動画のファイルを取ってくる（なければ null）。</summary>
    public Func<SiteItem, CancellationToken, Task<string?>>? FetchTeaser { get; set; }

    /// <summary>ページの絵のファイルを、1 枚ずつ取ってくる。</summary>
    public Func<SiteItem, CancellationToken, IAsyncEnumerable<(string Path, string Label)>>? FetchPages { get; set; }

    /// <summary>絵を読む幅（画素）。</summary>
    public int PictureWidth { get; set; } = 400;

    public SiteItemTile? Tile => _tile;

    public void Start(SiteItemTile tile)
    {
        if (_tile == tile)
            return;
        Stop();
        _tile = tile;
        _stop = new CancellationTokenSource();
        _ = RunAsync(tile, _stop.Token);
    }

    public void Stop()
    {
        _stop?.Cancel();
        _stop = null;
        if (_player is { } player)
        {
            _player = null;
            player.Close();
        }
        _tile?.Moving = null;
        _tile = null;
    }

    private async Task RunAsync(SiteItemTile tile, CancellationToken ct)
    {
        try
        {
            await Task.Delay(Delay, ct);
            if (FetchTeaser is not null && await FetchTeaser(tile.Item, ct) is { } video)
            {
                ct.ThrowIfCancellationRequested();
                Play(tile, video);
            }
            else if (FetchPages is not null)
                await TurnAsync(tile, ct);
        }
        catch (OperationCanceledException) { }
    }

    private void Play(SiteItemTile tile, string path)
    {
        var player = _player = new MediaPlayer { IsMuted = true, Volume = 0 };
        player.MediaOpened += (_, _) =>
        {
            if (_player == player && player.NaturalVideoWidth > 0)
                tile.Moving = new SiteMoving(null, player);
        };
        player.MediaEnded += (_, _) =>
        {
            player.Position = TimeSpan.Zero; // 乗せている間は繰り返す
            player.Play();
        };
        player.MediaFailed += (_, _) =>
        {
            if (_player == player)
                tile.Moving = null; // 読めない形式なら、絵のまま
        };
        player.Open(new Uri(path));
        player.Play();
    }

    private async Task TurnAsync(SiteItemTile tile, CancellationToken ct)
    {
        var pages = new List<SiteMoving>();
        var shown = Task.CompletedTask; // 前の 1 枚を見せ終わるまで
        await foreach (var (path, label) in FetchPages!(tile.Item, ct).WithCancellation(ct))
        {
            if (await Task.Run(() => SitePicture.Load(path, PictureWidth), ct) is not { } image)
                continue;
            await shown;
            ct.ThrowIfCancellationRequested();
            pages.Add(new SiteMoving(image, null, label));
            tile.Moving = pages[^1];
            shown = Task.Delay(PageTime, ct);
        }
        if (pages.Count == 0)
            return;
        pages.Insert(0, new SiteMoving(null, null)); // 表紙に戻ってから、もう一度
        for (var i = 0; ; i = (i + 1) % pages.Count)
        {
            await shown;
            ct.ThrowIfCancellationRequested();
            tile.Moving = pages[i];
            shown = Task.Delay(PageTime, ct);
        }
    }
}
