using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Collect.Creators;

/// <summary>作者の丸い顔（アイコン。まだ取れていなければ、名前から決まる色の丸に頭文字）。</summary>
internal sealed class FaceMark : FrameworkElement
{
    public static readonly DependencyProperty FaceProperty = DependencyProperty.Register(nameof(Face), typeof(CreatorFace), typeof(FaceMark),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, e) => ((FaceMark)d).Watch((CreatorFace?)e.OldValue, (CreatorFace?)e.NewValue)));

    /// <summary>大きく見せるとき（作者のページ）の、細かいアイコン。なければ、ふだんのアイコンを使う。</summary>
    public static readonly DependencyProperty PictureProperty = DependencyProperty.Register(nameof(Picture), typeof(ImageSource), typeof(FaceMark),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>まわりの白い輪の太さ。</summary>
    public static readonly DependencyProperty RingProperty = DependencyProperty.Register(nameof(Ring), typeof(double), typeof(FaceMark),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush RingBrush = SiteMark.Frozen(new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)));

    public FaceMark() => RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

    public CreatorFace? Face { get => (CreatorFace?)GetValue(FaceProperty); set => SetValue(FaceProperty, value); }
    public ImageSource? Picture { get => (ImageSource?)GetValue(PictureProperty); set => SetValue(PictureProperty, value); }
    public double Ring { get => (double)GetValue(RingProperty); set => SetValue(RingProperty, value); }

    private void Watch(CreatorFace? old, CreatorFace? now)
    {
        // 一覧の行より長く残る顔（取り直したアイコンを知らせる先）から、この部品を引き止めない
        if (old is not null)
            PropertyChangedEventManager.RemoveHandler(old, OnFaceChanged, nameof(CreatorFace.Avatar));
        if (now is not null)
            PropertyChangedEventManager.AddHandler(now, OnFaceChanged, nameof(CreatorFace.Avatar));
    }

    private void OnFaceChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        if (Face is not { } face || ActualWidth <= 0)
            return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = Math.Min(ActualWidth, ActualHeight) / 2;
        if (Ring > 0)
            dc.DrawEllipse(RingBrush, null, center, radius, radius);
        Draw(dc, face, Picture ?? face.Avatar, center, radius - Ring, TextElementFont(this), VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    internal static FontFamily TextElementFont(DependencyObject element) => System.Windows.Documents.TextElement.GetFontFamily(element);

    /// <summary>丸く切り抜いたアイコンか、頭文字を描く。</summary>
    public static void Draw(DrawingContext dc, CreatorFace face, ImageSource? picture, Point center, double radius, FontFamily font, double pixelsPerDip)
    {
        if (picture is not null)
        {
            dc.PushClip(new EllipseGeometry(center, radius, radius));
            dc.DrawImage(picture, Cover(picture, new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2)));
            dc.Pop();
            return;
        }
        dc.DrawEllipse(SiteMark.ColorBrush(face.Color), null, center, radius, radius);
        var letter = new FormattedText(face.Initial.ToUpperInvariant(), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(font, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), Math.Max(1, Math.Round(radius * 0.84)), Brushes.White, pixelsPerDip);
        dc.DrawText(letter, new Point(center.X - letter.Width / 2, center.Y - letter.Height / 2));
    }

    /// <summary>形を変えずに、枠いっぱいに見せる置き場所（はみ出す分は切れる。縦長の絵は、顔のある上寄りを残す）。</summary>
    public static Rect Cover(ImageSource picture, Rect area)
    {
        var scale = Math.Max(area.Width / picture.Width, area.Height / picture.Height);
        if (!double.IsFinite(scale))
            return area;
        var (width, height) = (picture.Width * scale, picture.Height * scale);
        return new Rect(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) * 0.35, width, height);
    }
}

/// <summary>何度も保存しているのに登録していない人を知らせる帯の、丸い絵の重なり（アイコンはまだないので、保存した作品の絵）。</summary>
internal sealed class FaceStack : FrameworkElement
{
    private const int Most = 5;
    private const double Face = 30, Step = 22, Edge = 2;

    private static readonly Brush EdgeBrush = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x18, 0x33, 0x4E)));

    private IReadOnlyList<ArtistRow> _people = [];

    public FaceStack()
    {
        Height = Face + Edge * 2;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    public void Show(IReadOnlyList<ArtistRow> people)
    {
        foreach (var cover in _people.SelectMany(p => p.Covers.Take(1)))
            cover.PropertyChanged -= OnCoverChanged;
        _people = [.. people.Take(Most)];
        foreach (var cover in _people.SelectMany(p => p.Covers.Take(1)))
            cover.PropertyChanged += OnCoverChanged;
        Width = _people.Count == 0 ? 0 : Face + Edge * 2 + Step * (_people.Count - 1);
        InvalidateVisual();
    }

    private void OnCoverChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkRow.Thumbnail) or nameof(WorkRow.IsBlurred))
            InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var i = _people.Count - 1; i >= 0; i--) // 左の人が上に重なる
        {
            var person = _people[i];
            var center = new Point(Edge + Face / 2 + Step * i, ActualHeight / 2);
            dc.DrawEllipse(EdgeBrush, null, center, Face / 2 + Edge, Face / 2 + Edge);
            var cover = person.Covers is [{ IsIconThumbnail: false, IsBlurred: false } first, ..] ? first.Thumbnail : null;
            FaceMark.Draw(dc, person, person.Avatar ?? cover, center, Face / 2, FaceMark.TextElementFont(this), dpi);
        }
    }
}
