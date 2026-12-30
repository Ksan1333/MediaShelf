using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Playback;
using SkiaSharp;

namespace MediaShelf.App.ViewModels;

// 動画の編集（docs/design/features/edit.md）。映像は、窓を持たない再生部品にメモリへ描かせ、画像や GIF と同じ枠の下に出す。
// 場所と前後を切る所は、1/1000 秒の目盛りで持つ（GIF のコマの番号と同じ所に入れる）。
public sealed partial class EditViewModel
{
    /// <summary>見せる絵の長い辺。</summary>
    private const int ScreenLong = 1280;

    /// <summary>選べるいちばん短い長さ（1/1000 秒）。</summary>
    private const int ShortestPart = 200;

    /// <summary>再生部品は、頼んだ時刻よりこれだけ手前（秒）のコマでも止まるので、その分だけ先を頼む。</summary>
    private const double Early = 0.005;

    private readonly CancellationTokenSource _leaving = new();
    private IMediaPlayer? _player;
    private SynchronizationContext? _ui;
    private int _pictureWaits, _positionWaits;
    private int _sought;
    private bool _stepped;
    private ImageSource[] _tiles = [];

    public bool IsVideo => Source.Video is not null;

    public bool IsGif => Source.Motion is not null;

    /// <summary>再生部品に描かせる所（動画だけ）。</summary>
    public VideoScreen? Screen { get; private set; }

    /// <summary>帯のつまみで残す、いちばん短い長さ（目盛りの数）。</summary>
    public int Least => IsVideo ? Math.Min(ShortestPart, FrameCount) : 2;

    /// <summary>今の場所。</summary>
    public string AtText => IsVideo ? Clock(At) : "";

    public bool IsMuted => Edit.Mute;

    private int VideoLength => Source.Video!.Length;

    private static string Clock(int at)
    {
        var time = TimeSpan.FromMilliseconds(at / 100 * 100);
        return time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss\.f" : @"m\:ss\.f", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>描く所と、まだ何も出ていない帯を用意する。</summary>
    private SKBitmap PrepareVideo(EditVideo video)
    {
        var (width, height) = video.Stored;
        var scale = Math.Min(1, ScreenLong / (double)Math.Max(width, height));
        Screen = new(Math.Max(2, (int)Math.Round(width * scale)), Math.Max(2, (int)Math.Round(height * scale)));
        using var srgb = SKColorSpace.CreateSrgb();
        var small = new SKBitmap();
        small.InstallPixels(new SKImageInfo(Screen.Width, Screen.Height, SKColorType.Bgra8888, SKAlphaType.Opaque, srgb), Screen.Pixels, Screen.Stride);

        var (tileWidth, tileHeight) = TileSizeOf(video);
        var blank = BitmapSource.Create(tileWidth, tileHeight, 96, 96, PixelFormats.Bgr32, null, new byte[tileWidth * tileHeight * 4], tileWidth * 4);
        blank.Freeze();
        _tiles = [.. Enumerable.Repeat<ImageSource>(blank, video.Width >= video.Height ? 24 : MostTiles)];
        Tiles = [.. _tiles];
        return small;
    }

    private static (int Width, int Height) TileSizeOf(EditVideo video) =>
        (Math.Clamp((int)Math.Round(TileHeight * video.Width / (double)video.Height), 8, TileHeight * 4), TileHeight);

    /// <summary>再生部品につなぎ、止めた状態で開く。画面のスレッドで呼ぶ。</summary>
    /// <param name="start">見ていた場所（秒）。</param>
    internal void Attach(IMediaPlayer player, double start = 0)
    {
        _player = player;
        _ui = SynchronizationContext.Current as DispatcherSynchronizationContext;
        Screen!.Drawn += () => Later(ref _pictureWaits, () =>
        {
            Volatile.Write(ref _pictureWaits, 0);
            ShowScreen();
        });
        player.StateChanged += () => Later(ref _positionWaits, () =>
        {
            Volatile.Write(ref _positionWaits, 0);
            FollowPlayer();
        });
        player.Ended += end => Later(() =>
        {
            if (end.Reason == PlaybackEndReason.Failed && !_disposed)
                Problem = "映像を出せません: " + end.Error;
        });
        var first = TickOf(start);
        player.FileLoaded += () => Later(() =>
        {
            if (!_disposed && _sought != first)
                MovePlayer(_sought); // 開き終わる前に頼んだ場所は、聞いてもらえない
        });
        (_sought, At) = (first, first);
        player.Load(FullPath, start, paused: true);
    }

    /// <summary>コマの出る時刻（秒）の目盛り。書き出しも、同じ決まりでコマを選ぶ（<see cref="VideoEditor.TimeOf"/>）。</summary>
    private int TickOf(double seconds) => Math.Clamp((int)Math.Round(seconds * 1000), 0, FrameCount - 1);

    /// <summary>1 コマの長さ（目盛りの数）。</summary>
    private double FrameLength => 1000 / Source.Video!.Rate;

    /// <summary>画面のスレッドで行う。たまっている間は、足さない。</summary>
    private void Later(ref int waits, Action action)
    {
        if (Interlocked.Exchange(ref waits, 1) == 0)
            Later(action);
    }

    private void Later(Action action)
    {
        if (_ui is { } ui)
            ui.Post(_ => action(), null);
        else
            action(); // テスト
    }

    /// <summary>再生部品が描いたコマを、向きを直して出す。</summary>
    private void ShowScreen()
    {
        if (_disposed || Source.Video is not { } video)
            return;
        lock (Screen!.Gate)
            Present(PictureEdit.None with { Turns = (video.Turns + Edit.Turns) % 4, Flip = Edit.Flip }, PixelFormats.Bgr32);
    }

    /// <summary>再生部品の知らせてきた場所に合わせる。続けて動かしている間の、前に頼んだ場所の知らせは見ない。</summary>
    private void FollowPlayer()
    {
        if (_disposed || _player is not { } player)
            return;
        var at = TickOf(player.Position);
        if (IsPlaying || _stepped || (at >= _sought && at <= _sought + (2 * FrameLength)))
            At = at;
    }

    /// <summary>この目盛りか、その次のコマを出す。</summary>
    private void MovePlayer(int at)
    {
        (_sought, At, _stepped) = (at, at, false);
        _player?.Seek(VideoEditor.TimeOf(at) + Early);
    }

    /// <summary>選んだ所の最初か最後のコマを出す。</summary>
    private void ShowEdge(bool last) => MovePlayer(last ? Math.Max(First, (int)Math.Ceiling(Last + 0.5 - FrameLength)) : First);

    /// <summary>流す間は、選んだ所だけを繰り返す。</summary>
    private void Loop() => _player?.SetLoop((VideoEditor.TimeOf(First) + Early, Edit.Motion.Cut == 0 ? Source.Video!.Seconds : VideoEditor.TimeOf(Last + 1)));

    /// <summary>再生・一時停止を伝える。選んだ所だけを繰り返す。</summary>
    private void TellPlaying()
    {
        if (_player is not { } player || !IsVideo)
            return;
        if (IsPlaying)
        {
            if (At < First || At >= Last - FrameLength)
                MovePlayer(First);
            Loop();
            player.SetPaused(false);
        }
        else
        {
            player.SetPaused(true);
            player.SetLoop(null); // 止めている間は、選んだ所の外も見られるように
        }
    }

    /// <summary>直した値（速さ・音・使う所）を再生部品に伝える。</summary>
    private void TellEdit(PictureEdit before)
    {
        if (_player is not { } player)
            return;
        if (before.Mute != Edit.Mute)
            player.SetMuted(Edit.Mute);
        if (before.Motion.Speed != Edit.Motion.Speed)
            player.SetSpeed(Edit.Motion.Speed);
        if (IsPlaying && before.Motion != Edit.Motion)
            Loop();
    }

    /// <summary>1 コマずつ動かす（止める）。</summary>
    public void Step(bool back)
    {
        if (!IsVideo)
        {
            Seek(At + (back ? -1 : 1));
            return;
        }
        SetPlaying(false);
        _stepped = true;
        _player?.Step(back);
    }

    /// <summary>秒の数だけ動かす（止める）。</summary>
    public void Skip(double seconds)
    {
        if (IsVideo)
            Seek(At + (int)(seconds * 1000));
    }

    /// <summary>今の場所を、使う所の始まり（first）か終わり（last）にする。今の場所のコマは残す。流していれば、そのまま続ける。</summary>
    [RelayCommand]
    private void CutHere(string side)
    {
        if (!IsVideo)
            return;
        var now = Edit.Motion;
        var last = Math.Clamp((int)Math.Round(At + FrameLength) - 1, Least - 1, FrameCount - 1); // 次のコマが出る手前まで
        Apply(Edit with
        {
            Motion = side == "first"
                ? now with { Skip = Math.Min(At, FrameCount - Least), Cut = At > Last + 1 - Least ? 0 : now.Cut } // 終わりより後ろなら、終わりを元に戻す
                : now with { Cut = FrameCount - 1 - last, Skip = last < First + Least - 1 ? 0 : now.Skip },
        }, Ratio, null);
    }

    [RelayCommand]
    private void SetMute(string mute) => Apply(Edit with { Mute = mute == "mute" }, Ratio, null);

    // ---- この動画から作る ----

    /// <summary>GIF にできる長さか。</summary>
    public bool IsShortForGif => IsVideo && VideoEditor.LengthOf(Source.Video!, Edit) <= VideoEditor.LongestGif;

    /// <summary>今の編集のまま GIF を作れる（同じ編集のまま 2 回は作らない）。</summary>
    public bool CanMakeGif => IsShortForGif && _videoOf != Edit;

    public string GifNote => IsShortForGif ? "GIF は 1 秒に 15 コマで、音は入りません" : $"GIF は {VideoEditor.LongestGif} 秒まで。前後を切ると作れます";

    /// <summary>流していれば止めて、出しているコマの場所を返す。</summary>
    internal int StopAtFrame()
    {
        if (IsPlaying)
            Seek(At);
        return At;
    }

    /// <summary>この場面の画像ができた（できなかった）。</summary>
    internal void EndedFrame(EditSaved saved)
    {
        if (saved.Path is { } path)
            (Problem, VideoNote) = (null, $"「{Path.GetFileName(path)}」を同じフォルダーに保存しました。");
        else
            Problem = "この場面を画像にできませんでした: " + saved.Problem;
    }

    /// <summary>見えなくなったので、流していれば止める。</summary>
    internal void PauseVideo()
    {
        if (IsVideo)
            SetPlaying(false);
    }

    // ---- 帯の小さい絵 ----

    private Task _reading = Task.CompletedTask;

    /// <summary>頼んだ場所のコマと、帯の小さい絵が出そろったか（画面の書き出し）。</summary>
    internal bool IsShown(int at) => _reading.IsCompleted && _screen is not null && _player is { } player && Math.Abs((player.Position * 1000) - at) < 100;

    /// <summary>帯の小さい絵を、裏で順に読む。画面のスレッドで呼ぶ。</summary>
    internal Task ReadTilesAsync(VideoEditor reader) => _reading = ReadTiles(reader);

    private Task ReadTiles(VideoEditor reader)
    {
        var video = Source.Video!;
        var size = TileSizeOf(video);
        var ui = SynchronizationContext.Current as DispatcherSynchronizationContext;
        return Task.Run(() =>
        {
            try
            {
                reader.ReadTiles(FullPath, video, _tiles.Length, size, (i, bytes) =>
                {
                    var tile = BitmapSource.Create(size.Width, size.Height, 96, 96, PixelFormats.Bgr32, null, bytes, size.Width * 4);
                    tile.Freeze();
                    if (ui is null)
                        Put(i, tile);
                    else
                        ui.Post(_ => Put(i, tile), null);
                }, _leaving.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                // 帯の絵がなくても編集はできる
            }
        });

        void Put(int i, ImageSource tile)
        {
            if (_disposed)
                return;
            _tiles[i] = tile;
            Tiles = [.. _tiles];
            OnPropertyChanged(nameof(Tiles));
        }
    }

    /// <summary>再生部品を放す（元のファイルも放す）。</summary>
    internal void ReleasePlayer()
    {
        _leaving.Cancel();
        _player?.Dispose();
        _player = null;
    }
}
