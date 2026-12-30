using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using SkiaSharp;

namespace MediaShelf.App.ViewModels;

/// <summary>編集の画面（docs/design/features/edit.md）。直した値の積み重ねを持ち、見せる絵は縮めたものを裏で作る。</summary>
public sealed partial class EditViewModel : ObservableObject, IDisposable
{
    /// <summary>見せる絵の長い辺。色を直すたびに作り直すので、元の大きさでは作らない。</summary>
    private const int PreviewLong = 1600;

    /// <summary>自由に動かせる枠。</summary>
    public const string Free = "free";

    public const string Original = "original";

    private readonly SKBitmap _small;
    private readonly List<(PictureEdit Edit, string Ratio)> _history = [];
    private string? _lastGroup;
    private int _drawn;
    private bool _disposed;

    public EditViewModel(EditSource source, string path, WorkRow? row = null)
    {
        (Source, FullPath, Row) = (source, path, row);
        if (source.Video is { } video)
        {
            _small = PrepareVideo(video);
            Picture = Draw(PictureEdit.None with { Turns = video.Turns });
        }
        else
        {
            _small = MakeSmall(source);
            if (source.Motion is not null)
                ReadFrames(source.Motion);
            Picture = Draw(PictureEdit.None);
            IsPlaying = IsGif;
        }
        SaveText = $"元の{Noun}は残し、「{System.IO.Path.GetFileName(LibraryService.EditedPath(path, source.ExtensionFor(path)))}」を同じフォルダーに作ります"
            + (source.Video is { HasSubtitles: true } ? "。字幕は入りません" : "");
    }

    private static SKBitmap MakeSmall(EditSource source)
    {
        var size = source.Bitmap.Info;
        var scale = Math.Min(1, PreviewLong / (double)Math.Max(size.Width, size.Height));
        if (source.Motion is { } motion)
            scale = Math.Min(scale, Math.Sqrt(MostPreviewBytes / (4d * size.Width * size.Height * motion.FrameCount)));
        using var srgb = SKColorSpace.CreateSrgb();
        var small = new SKBitmap(new SKImageInfo(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul, srgb));
        Shrink(source.Bitmap, small);
        return small;
    }

    private static void Shrink(SKBitmap from, SKBitmap to)
    {
        using var canvas = new SKCanvas(to);
        using var image = SKImage.FromPixels(from.PeekPixels());
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
        canvas.DrawImage(image, new SKRect(0, 0, to.Width, to.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
    }

    /// <summary>編集しているものの呼び方。</summary>
    public string Noun => IsVideo ? "動画" : IsGif ? " GIF " : "画像";

    public EditSource Source { get; }

    public string FullPath { get; }

    /// <summary>編集を始めた行（保存のあとの知らせに使う）。</summary>
    public WorkRow? Row { get; }

    public string Title => $"{System.IO.Path.GetFileName(FullPath)} を編集";

    /// <summary>どこに何という名前で作るか（ディスクを見るので、開くときに 1 回だけ決める）。</summary>
    public string SaveText { get; }

    /// <summary>向きと色を直した絵（切り抜く前。枠は画面が上に描く）。</summary>
    [ObservableProperty]
    public partial ImageSource Picture { get; private set; }

    public PictureEdit Edit { get; private set; } = PictureEdit.None;

    /// <summary>枠の比（free・original か「4:3」の形）。</summary>
    public string Ratio { get; private set; } = Free;

    /// <summary>保存している（ボタンを押せない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(CanUndo))]
    public partial bool IsSaving { get; set; }

    /// <summary>保存できなかった理由。</summary>
    [ObservableProperty]
    public partial string? Problem { get; set; }

    public bool IsDirty => Edit != PictureEdit.None;

    public bool CanSave => IsDirty && !IsSaving;

    public bool CanUndo => _history.Count > 0 && !IsSaving;

    private (int Width, int Height) Size => Source.Size;

    /// <summary>枠（向きを直したあとの絵の 0〜1）。</summary>
    public CropArea Crop
    {
        get => Edit.Crop;
        set => Apply(Edit with { Crop = value }, Ratio, "crop");
    }

    /// <summary>枠の縦横の比（点の数で、横 ÷ 縦）。自由なら 0。</summary>
    public double Aspect => AspectOf(Ratio);

    private double AspectOf(string ratio)
    {
        if (ratio == Free)
            return 0;
        var (w, h) = Edit.Turned(Size.Width, Size.Height);
        return ratio == Original ? w / (double)h
            : ratio.Split(':') is [var a, var b] ? double.Parse(a, System.Globalization.CultureInfo.InvariantCulture) / double.Parse(b, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>できあがりの縦横。選んだ大きさより元が小さければ、そのことも書く。</summary>
    public string ResultText
    {
        get
        {
            var (w, h) = Source.Video is { } video ? VideoEditor.SizeOf(video, Edit) : Edit.Result(Size.Width, Size.Height);
            return $"{w:N0} × {h:N0}" + (LongSide > Math.Max(w, h) + 1 ? $"（小さい{(IsVideo ? "動画" : "画像")}は大きくしません）" : "") + (IsGif ? MotionSizeText() : "");
        }
    }

    public int LongSide => Edit.LongSide;

    public int Brightness { get => Edit.Brightness; set => Apply(Edit with { Brightness = value }, Ratio, nameof(Brightness)); }

    public int Contrast { get => Edit.Contrast; set => Apply(Edit with { Contrast = value }, Ratio, nameof(Contrast)); }

    public int Saturation { get => Edit.Saturation; set => Apply(Edit with { Saturation = value }, Ratio, nameof(Saturation)); }

    public int Warmth { get => Edit.Warmth; set => Apply(Edit with { Warmth = value }, Ratio, nameof(Warmth)); }

    /// <summary>1 つの操作（ドラッグ）の終わり。続けて同じ所を直しても、次は別の「1 つ戻す」になる。</summary>
    public void EndStep()
    {
        _lastGroup = null;
        Resume();
    }

    [RelayCommand]
    private void SetRatio(string ratio)
    {
        if (ratio == Free)
        {
            Apply(Edit, ratio, null);
            return;
        }
        // 今の枠の真ん中に、その比で入るいちばん大きい枠を置く
        var (w, h) = Edit.Turned(Size.Width, Size.Height);
        var aspect = AspectOf(ratio) * h / w; // 0〜1 の中での比
        var (width, height) = aspect >= 1 ? (1, 1 / aspect) : (aspect, 1d);
        var (x, y) = (Edit.Crop.X + (Edit.Crop.Width / 2), Edit.Crop.Y + (Edit.Crop.Height / 2));
        Apply(Edit with { Crop = new(Math.Clamp(x - (width / 2), 0, 1 - width), Math.Clamp(y - (height / 2), 0, 1 - height), width, height) }, ratio, null);
    }

    [RelayCommand]
    private void Turn(string step) => Apply(Edit.Turn(step == "right" ? 1 : -1), Ratio is Original or "1:1" ? Ratio : Free, null);

    [RelayCommand]
    private void Mirror() => Apply(Edit.Mirror(), Ratio, null);

    [RelayCommand]
    private void SetLongSide(string size) => Apply(Edit with { LongSide = int.Parse(size, System.Globalization.CultureInfo.InvariantCulture) }, Ratio, null);

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        var (edit, ratio) = _history[^1];
        _history.RemoveAt(_history.Count - 1);
        Show(edit, ratio);
    }

    /// <summary>最初に戻す（これも「1 つ戻す」で戻せる）。</summary>
    [RelayCommand(CanExecute = nameof(CanReset))]
    private void Reset() => Apply(PictureEdit.None, Free, null);

    public bool CanReset => (IsDirty || Ratio != Free) && !IsSaving;

    /// <param name="group">続けて同じ所を直している間（スライダーのドラッグなど）は、1 つの操作として覚える。</param>
    private void Apply(PictureEdit next, string ratio, string? group)
    {
        if (IsSaving || (next == Edit && ratio == Ratio))
            return;
        if (group is null || group != _lastGroup)
            _history.Add((Edit, Ratio));
        Show(next, ratio);
        _lastGroup = group;
    }

    private void Show(PictureEdit next, string ratio)
    {
        var before = Edit;
        (Edit, Ratio, _lastGroup, Problem) = (next, ratio, null, null);
        if (IsVideo)
            TellEdit(before);
        else if (before.Motion != next.Motion)
            Replan();
        if (before.Turns != next.Turns || before.Flip != next.Flip)
        {
            // 枠と絵の向きがずれて見えないように、その場で描く
            if (IsVideo)
                ShowScreen();
            else if (IsMotion)
                ShowFrame(At);
            else
                Picture = Draw(next);
        }
        else if (!IsMotion && (before with { Crop = default, LongSide = 0 }) != (next with { Crop = default, LongSide = 0 }))
            _ = RedrawAsync();
        Refresh();
    }

    partial void OnIsSavingChanged(bool value) => Refresh();

    private void Refresh()
    {
        OnPropertyChanged(string.Empty);
        UndoCommand.NotifyCanExecuteChanged();
        ResetCommand.NotifyCanExecuteChanged();
    }

    private Task _drawing = Task.CompletedTask;

    /// <summary>見せる絵を作り終えるまで待つ（テストと画面の書き出し）。</summary>
    internal Task WhenDrawn() => _drawing;

    /// <summary>色を直した絵を裏で作る。続けて動かしている間は、いちばん新しい値だけを作る。</summary>
    private Task RedrawAsync()
    {
        _drawn++;
        if (_drawing.IsCompleted)
            _drawing = Run();
        return _drawing;

        async Task Run()
        {
            for (var done = -1; done != _drawn && !_disposed;)
            {
                done = _drawn;
                var edit = Edit;
                var picture = await Task.Run(() => Draw(edit));
                if (!_disposed && (edit.Turns, edit.Flip) == (Edit.Turns, Edit.Flip))
                    Picture = picture;
            }
        }
    }

    private BitmapSource Draw(PictureEdit edit)
    {
        lock (_small)
        {
            if (_disposed)
                return BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[4], 4);
            using var picture = PictureEditor.Render(_small, edit with { Crop = CropArea.All, LongSide = 0 });
            var shown = BitmapSource.Create(picture.Width, picture.Height, 96, 96, PixelFormats.Pbgra32, null, picture.GetPixels(), picture.ByteCount, picture.RowBytes);
            shown.Freeze();
            return shown;
        }
    }

    public void Dispose()
    {
        lock (_small)
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleasePlayer();
            _small.Dispose();
            _frames = [];
        }
        Source.Dispose();
    }
}
