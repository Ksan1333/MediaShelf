using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Organizing;
using SkiaSharp;

namespace MediaShelf.App.ViewModels;

// 動く GIF の編集（docs/design/features/edit.md）。見せる絵は、書き出すのと同じコマ・同じ長さで動かす。
// 前後を切る所と速さは、動画と同じものを使う（動画では、コマの番号の代わりに 1/1000 秒の目盛り。EditViewModel.Video.cs）。
public sealed partial class EditViewModel
{
    /// <summary>全部のコマを広げて持つ大きさの上限。超えるときは、見せる絵だけを小さくする（書き出しは元の大きさから）。</summary>
    private const double MostPreviewBytes = 256d * 1024 * 1024;

    /// <summary>下の帯に並べる小さい絵の数と高さ。</summary>
    private const int MostTiles = 32, TileHeight = 96;

    private uint[][] _frames = [];
    private IReadOnlyList<(int Frame, int Length)> _plan = [];
    private FramePacer? _pacer;
    private WriteableBitmap? _screen;
    private bool _resume;
    private PictureEdit? _videoOf;

    /// <summary>動くもの（GIF か動画）。</summary>
    public bool IsMotion => IsGif || IsVideo;

    public int FrameCount => IsVideo ? VideoLength : _frames.Length;

    /// <summary>下の帯に並べる小さい絵（等しい間隔で選んだコマ）。</summary>
    public IReadOnlyList<ImageSource> Tiles { get; private set; } = [];

    /// <summary>見せているコマの番号。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AtText))]
    public partial int At { get; private set; }

    [ObservableProperty]
    public partial bool IsPlaying { get; private set; }

    /// <summary>使う最初のコマ。</summary>
    public int First
    {
        get => Edit.Motion.Skip;
        set => Trim(Edit.Motion with { Skip = Math.Clamp(value, 0, Math.Max(0, Last + 1 - Least)) }, "first");
    }

    /// <summary>使う最後のコマ。</summary>
    public int Last
    {
        get => FrameCount - 1 - Edit.Motion.Cut;
        set => Trim(Edit.Motion with { Cut = FrameCount - 1 - Math.Clamp(value, Math.Min(First + Least - 1, FrameCount - 1), FrameCount - 1) }, "last");
    }

    public double Speed => Edit.Motion.Speed;

    public MotionOrder Order => Edit.Motion.Order;

    public string FirstText => IsVideo ? $"始まり {Clock(First)}" : $"始まり {First + 1:N0} コマ目";

    public string LastText => IsVideo ? $"終わり {Clock(Last + 1)}" : $"終わり {Last + 1:N0} コマ目";

    /// <summary>できあがりのコマの数と長さ。</summary>
    public string LengthText => IsVideo ? $"長さ {Clock(Last + 1 - First)}" + (Speed != 1 ? $"（できあがり {Clock((int)((Last + 1 - First) / Speed))}）" : "")
        : $"{_plan.Count:N0} コマ・{_plan.Sum(p => p.Length) / 100d:0.0#} 秒";

    /// <summary>動画を作る（同じ編集のまま 2 回は作らない）。</summary>
    public bool CanMakeVideo => IsGif && _videoOf != Edit;

    /// <summary>動画を作り始めたことの知らせ。</summary>
    [ObservableProperty]
    public partial string? VideoNote { get; private set; }

    /// <summary>コマを広げる（重いので、作るときに裏で 1 回だけ）。</summary>
    private void ReadFrames(AnimatedImage motion)
    {
        _frames = new uint[motion.FrameCount][];
        using var cursor = motion.CreateCursor();
        using var canvas = MotionEditor.CanvasFor(motion);
        var isSmall = (_small.Width, _small.Height) != (motion.Width, motion.Height);
        List<ImageSource> tiles = [];
        var step = Math.Max(1, motion.FrameCount / (double)MostTiles);
        for (var i = 0; i < _frames.Length; i++)
        {
            if (i > 0)
                cursor.Advance();
            if (isSmall)
            {
                MotionEditor.Fill(canvas, cursor.Canvas);
                Shrink(canvas, _small);
                _frames[i] = MemoryMarshal.Cast<byte, uint>(_small.GetPixelSpan()).ToArray();
            }
            else
            {
                _frames[i] = [.. cursor.Canvas];
            }
            if (i >= tiles.Count * step)
                tiles.Add(TileOf(_frames[i]));
        }
        MotionEditor.Fill(_small, _frames[0]);
        (Tiles, _plan) = (tiles, Edit.Motion.Plan(motion.Delays));
    }

    private BitmapSource TileOf(uint[] frame)
    {
        var whole = BitmapSource.Create(_small.Width, _small.Height, 96, 96, PixelFormats.Pbgra32, null, frame, _small.Width * 4);
        var scale = Math.Min(1, TileHeight / (double)_small.Height);
        var tile = new WriteableBitmap(new TransformedBitmap(whole, new ScaleTransform(scale, scale))); // 縮めた絵だけを持つ
        tile.Freeze();
        return tile;
    }

    /// <summary>コマを見せる。画面のスレッドで呼ぶ。</summary>
    private void ShowFrame(int frame)
    {
        lock (_small)
        {
            if (_disposed)
                return;
            At = frame;
            MotionEditor.Fill(_small, _frames[frame]);
            Present(Edit with { Crop = CropArea.All, LongSide = 0 }, PixelFormats.Pbgra32);
        }
    }

    /// <summary>_small の絵を、向きを直して出す。</summary>
    private void Present(PictureEdit edit, PixelFormat format)
    {
        var (width, height) = edit.Turned(_small.Width, _small.Height);
        if (_screen is null || (_screen.PixelWidth, _screen.PixelHeight) != (width, height))
            _screen = new(width, height, 96, 96, format, null);
        _screen.Lock();
        try
        {
            using var to = new SKBitmap();
            to.InstallPixels(_small.Info.WithSize(width, height), _screen.BackBuffer, _screen.BackBufferStride);
            PictureEditor.Render(_small, edit, to);
            _screen.AddDirtyRect(new Int32Rect(0, 0, width, height));
        }
        finally
        {
            _screen.Unlock();
        }
        Picture = _screen;
    }

    /// <summary>画面を描くたびに呼ぶ。時間の来たコマへ進める。</summary>
    /// <param name="now">どこかから数えた、進み続ける時間。</param>
    public void Tick(TimeSpan now)
    {
        if (!IsPlaying || _disposed || IsVideo)
            return;
        _pacer ??= new([.. _plan.Select(p => TimeSpan.FromMilliseconds(p.Length * 10))], _plan.Index().MinBy(p => Math.Abs(p.Item.Frame - At)).Index);
        if (_pacer.Advance(now) > 0)
            ShowFrame(_plan[_pacer.Index].Frame);
    }

    private void SetPlaying(bool playing)
    {
        var before = IsPlaying;
        (IsPlaying, _pacer, _resume) = (playing && IsMotion && !_disposed, null, false);
        if (IsPlaying != before)
            TellPlaying();
    }

    [RelayCommand]
    private void Play() => SetPlaying(!IsPlaying);

    /// <summary>そのコマで止める（GIF は、使う範囲の外へは出ない。動画は、外の場面も見て決められるように出る）。</summary>
    public void Seek(int frame)
    {
        if (!IsMotion)
            return;
        SetPlaying(false);
        if (IsVideo)
            MovePlayer(Math.Clamp(frame, 0, FrameCount - 1));
        else
            ShowFrame(Math.Clamp(frame, First, Last));
    }

    /// <summary>前後を切る。動かしている間は、切る所のコマを止めて見せ、離したら GIF は続きを流す（動画は、切った所で止めておく）。</summary>
    private void Trim(MotionEdit next, string side)
    {
        if (!IsMotion || next == Edit.Motion)
            return;
        var resume = _resume || IsPlaying;
        SetPlaying(false);
        Apply(Edit with { Motion = next }, Ratio, side);
        if (IsVideo)
        {
            ShowEdge(last: side == "last");
            return;
        }
        ShowFrame(side == "first" ? First : Last);
        _resume = resume;
    }

    private void Resume()
    {
        if (!_resume)
            return;
        ShowFrame(_plan[0].Frame);
        SetPlaying(true);
    }

    [RelayCommand]
    private void SetSpeed(string speed) => Apply(Edit with { Motion = Edit.Motion with { Speed = double.Parse(speed, System.Globalization.CultureInfo.InvariantCulture) } }, Ratio, null);

    [RelayCommand]
    private void SetOrder(string order) => Apply(Edit with { Motion = Edit.Motion with { Order = Enum.Parse<MotionOrder>(order) } }, Ratio, null);

    /// <summary>コマの出し方が変わった。</summary>
    private void Replan()
    {
        (_plan, _pacer) = (Edit.Motion.Plan(Source.Motion!.Delays), null);
        if (At < First || At > Last)
            ShowFrame(Math.Clamp(At, First, Last));
    }

    /// <summary>できあがりの容量の見込み（コマの数と切り抜いた広さから）。縮めると、中間の色が増えて元より大きくなることもあり、見込めない。</summary>
    private string MotionSizeText()
    {
        var (w, h) = Edit.Result(Size.Width, Size.Height);
        var crop = Edit.CropPixels(Size.Width, Size.Height);
        if ((w, h) != (crop.Width, crop.Height))
            return $"　元は {MoveExecutor.FormatBytes(Source.Bytes.Length)}（縮めても、容量はあまり減らないことがあります）";
        var part = _plan.Count / (double)FrameCount * (w * (double)h / (Size.Width * (double)Size.Height));
        return $"　およそ {MoveExecutor.FormatBytes((long)(Source.Bytes.Length * part))}（元は {MoveExecutor.FormatBytes(Source.Bytes.Length)}）";
    }

    /// <summary>頼んだ動画が終わった（作れなかった・止めたなら、同じ編集のまま、もう一度頼める）。</summary>
    internal void EndedVideo(PictureEdit edit, bool made)
    {
        if (_videoOf != edit)
            return; // もう別の編集で作っている
        if (!made || IsVideo) // GIF は、同じ編集のまま別の大きさでも作れる
            _videoOf = null;
        VideoNote = made ? $"「{System.IO.Path.GetFileNameWithoutExtension(FullPath)}」の{(IsVideo ? " GIF " : "動画")}ができました。" : null;
        OnPropertyChanged(nameof(CanMakeVideo));
        OnPropertyChanged(nameof(CanMakeGif));
    }

    /// <summary>今の編集で、GIF から動画（動画から GIF）を作り始めた。</summary>
    internal void StartedVideo()
    {
        _videoOf = Edit;
        VideoNote = $"「{System.IO.Path.GetFileNameWithoutExtension(FullPath)}」の{(IsVideo ? " GIF " : "動画")}を裏で作っています。この画面は閉じてもかまいません";
        OnPropertyChanged(nameof(CanMakeVideo));
        OnPropertyChanged(nameof(CanMakeGif));
    }
}
