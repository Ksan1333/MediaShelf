using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの作品 1 つの絵。押すと保存し、もう一度押すと取りやめる（スマホの「集める」と同じ）。左下に様子、下に題名。
/// 乗せると、右上に押すと何が起きるかを、左上に作品のページを開くボタンを出す。たくさん並ぶので、部品を組まずに自分で描く。
/// </summary>
internal sealed class SiteItemTile : FrameworkElement, Themes.IRepaint
{
    /// <summary>絵の下の題名（2 行）の高さ。絵との間を含む。</summary>
    private const double TitleHeight = 44;

    /// <summary>絵の下の字の高さ（作者も出すなら 1 行多い）。</summary>
    public static double CaptionHeightOf(bool withAuthor) => withAuthor ? TitleHeight + 19 : TitleHeight;

    /// <summary>題名の下に、作者と投稿日を出すか（hitomi.la・Pawchive）。</summary>
    public bool ShowsAuthor { get; init; }

    private const double Corner = 10, DimLight = 0.35;

    private static Brush Ground => Themes.Palette.Brush("Surface");
    private static Brush Text => Themes.Palette.Brush("SoftText");
    private static Brush Muted => Themes.Palette.Brush("SubtleText");
    private static Pen HoverEdge => Themes.Palette.Pen("Edge", 1);
    private Pen CurrentEdge => Themes.PageAccent.Pen(this, "Accent2", 2);

    // 絵の上に重ねるものは、明るいテーマでも暗い地に明るい字（下が絵なので）
    private static readonly Brush Pill = Solid(0xE0, 0x1C, 0x1C, 0x1E), Busy = Solid(0xF0, 0x00, 0x62, 0xC4), Bad = Solid(0xF0, 0xB8, 0x00, 0x12);
    private static readonly Brush Saved = Solid(0xFF, 0x4C, 0xE0, 0x76), Track = Solid(0x8C, 0x1C, 0x1C, 0x1E), Bar = Solid(0xFF, 0x64, 0xB5, 0xFF), ButtonHover = Solid(0xFF, 0x55, 0x55, 0x5C);
    private static readonly Typeface Icons = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static Brush Solid(byte a, byte r, byte g, byte b) => SiteMark.Frozen(new SolidColorBrush(Color.FromArgb(a, r, g, b)));

    private readonly ContainerVisual _frame = new();
    private readonly DrawingVisual _picture = new(), _over = new();
    private bool _hover, _hoverOpen;

    public SiteItemTile(SiteItem item)
    {
        Item = item;
        _frame.Children.Add(_picture);
        AddVisualChild(_frame);
        AddVisualChild(_over);
        RenderOptions.SetBitmapScalingMode(_picture, BitmapScalingMode.HighQuality);
        Cursor = Cursors.Hand;
    }

    public SiteItem Item { get; }

    /// <summary>R-18 の絵のぼかし（0 なら出したまま）と、マウスを乗せたら見せるか（設定の「ぼかし」）。</summary>
    public (double Radius, bool RevealOnHover) Blur
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            DrawPicture();
        }
    }

    /// <summary>キーボードで選んでいるもの（枠を出す）。</summary>
    public bool IsCurrent
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            DrawOver();
        }
    }

    /// <summary>乗せている間、絵の代わりに見せるもの（<see cref="SiteItemPreview"/> が入れる）。</summary>
    public SiteMoving? Moving
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            DrawPicture();
            DrawOver();
        }
    }

    /// <summary>マウスが乗った・離れた。</summary>
    public event Action<SiteItemTile, bool>? HoverChanged;

    public event Action<SiteItemTile>? Pressed;

    /// <summary>左上のボタンか、ホイールのボタンで押した（作品のページを開く）。</summary>
    public event Action<SiteItemTile>? Opened;

    protected override int VisualChildrenCount => 2;

    protected override Visual GetVisualChild(int index) => index == 0 ? _frame : _over;

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override Size MeasureOverride(Size availableSize) => default;

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Repaint();
    }

    private Size PictureSize => new(ActualWidth, Math.Max(0, ActualHeight - CaptionHeightOf(ShowsAuthor)));

    public void Repaint()
    {
        DrawPicture();
        DrawOver();
        var tip = Item.Name + (Item.LengthText is { Length: > 0 } length ? $"（{length}）" : "") + (Item.Author is { } author ? "\n" + author : "")
            + (Item.Posted is { } posted ? "\n" + posted.LocalDateTime.ToString("yyyy/M/d H:mm", CultureInfo.InvariantCulture) + " に投稿" : "")
            + (Item.StopReason is { } stopped ? "\n" + stopped : "") + "\n" + (_hoverOpen ? "作品のページを開く" : ActionText is { Length: > 0 } action ? $"押すと：{action}" : Item.StatusText);
        if (ToolTip as string != tip)
            ToolTip = tip;
    }

    /// <summary>押すと起きること（保存済みなら空）。</summary>
    private string ActionText => Item.IsSaved ? "" : Item.IsBusy ? "取りやめる" : Item.IsStopped ? "それでも保存" : Item.IsFailed ? "もう一度" : "保存";

    private void DrawPicture()
    {
        if (PictureSize is not { Width: > 0, Height: > 0 } size)
            return;
        var area = new Rect(size);
        _frame.Clip = new RectangleGeometry(area, Corner, Corner);
        var blur = Blur.Radius > 0 && !(Blur.RevealOnHover && _hover) && (Item.Picture ?? Moving?.Image ?? (object?)Moving?.Video) is not null ? Blur.Radius : 0;
        _picture.Effect = blur > 0 ? new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance } : null;
        using var dc = _picture.RenderOpen();
        // ぼかすと縁が透けるので、枠の外まで敷いておく
        var paper = Rect.Inflate(area, blur * 2, blur * 2);
        dc.DrawRectangle(Ground, null, paper);
        if (Moving?.Video is { NaturalVideoWidth: > 0, NaturalVideoHeight: > 0 } video)
        {
            dc.DrawVideo(video, Cover(video.NaturalVideoWidth, video.NaturalVideoHeight, paper));
            return;
        }
        if ((Moving?.Image ?? Item.Picture) is not { } picture)
            return;
        var dimmed = Item.IsDimmed && !_hover;
        dc.PushOpacity(dimmed ? DimLight : 1);
        dc.DrawImage(dimmed ? Gray(picture) : picture, Cover(picture.Width, picture.Height, paper));
        dc.Pop();
    }

    private (ImageSource Of, ImageSource Gray)? _gray;

    private ImageSource Gray(ImageSource picture)
    {
        if (_gray is not { } made || made.Of != picture)
            _gray = made = (picture, Downloads.ArrivalPictures.GrayOf(picture as System.Windows.Media.Imaging.BitmapSource) ?? picture);
        return made.Gray;
    }

    /// <summary>形を変えずに、枠いっぱいに見せる置き場所（縦長の絵は、顔のある上寄りを残す）。</summary>
    private static Rect Cover(double pictureWidth, double pictureHeight, Rect area)
    {
        var scale = Math.Max(area.Width / pictureWidth, area.Height / pictureHeight);
        if (!double.IsFinite(scale))
            return area;
        var (width, height) = (pictureWidth * scale, pictureHeight * scale);
        return new Rect(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) * 0.35, width, height);
    }

    private static Rect OpenButton => new(7, 7, 30, 30);

    private void DrawOver()
    {
        if (PictureSize is not { Width: > 0, Height: > 0 } size)
            return;
        using var dc = _over.RenderOpen();
        var area = new Rect(size);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (Item.Picture is null && Moving is null)
            DrawGlyph(dc, "\uE8B9", Muted, 26, new Point(size.Width / 2, size.Height / 2), dpi); // 絵
        if (Item.Job == DownloadState.Downloading)
        {
            dc.PushClip(new RectangleGeometry(area, Corner, Corner));
            dc.DrawRectangle(Track, null, new Rect(0, size.Height - 5, size.Width, 5));
            dc.DrawRectangle(Bar, null, new Rect(0, size.Height - 5, size.Width * Math.Clamp(Item.Percent, 0, 100) / 100, 5));
            dc.Pop();
        }
        double statusWidth = 0;
        if (Item.StatusText is { Length: > 0 } status)
            statusWidth = DrawPill(dc, status, Item.IsSaved ? Saved : Brushes.White, Item.IsBusy ? Busy : Item.IsFailed ? Bad : Pill, new Point(7, size.Height - 12 - 24), false, dpi);
        if (Moving?.Label is { Length: > 0 } label)
            DrawPill(dc, label, Brushes.White, Pill, new Point(size.Width - 7, size.Height - 12 - 24), true, dpi);
        else if (Item.LengthText is { Length: > 0 } length)
        {
            // 再生時間・ページ数。細い絵で左下の様子と重なるなら、その上に置く
            var raised = statusWidth > 0 && statusWidth + PillWidth(length, dpi) + 7 * 3 > size.Width ? 28 : 0;
            DrawPill(dc, length, Brushes.White, Pill, new Point(size.Width - 7, size.Height - 12 - 24 - raised), true, dpi);
        }
        if (_hover || IsCurrent)
        {
            if (ActionText is { Length: > 0 } action)
                DrawPill(dc, action, Brushes.White, Item.IsBusy ? Pill : Busy, new Point(size.Width - 7, 10), true, dpi);
            var button = OpenButton;
            var center = new Point(button.X + button.Width / 2, button.Y + button.Height / 2);
            dc.DrawEllipse(_hoverOpen ? ButtonHover : Pill, null, center, button.Width / 2, button.Height / 2);
            DrawGlyph(dc, "\uE8A7", Brushes.White, 13, center, dpi); // 別の所で開く
        }
        if (IsCurrent)
            dc.DrawRoundedRectangle(null, CurrentEdge, Rect.Inflate(area, -1, -1), Corner - 1, Corner - 1);
        else if (_hover)
            dc.DrawRoundedRectangle(null, HoverEdge, Rect.Inflate(area, -0.5, -0.5), Corner, Corner);

        var title = Formatted(Item.Name.ReplaceLineEndings(" "), Item.IsDimmed ? Muted : Text, dpi);
        title.MaxTextWidth = Math.Max(10, size.Width);
        title.MaxLineCount = 2;
        title.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(title, new Point(0, size.Height + 5));
        if (!ShowsAuthor)
            return;
        var (line, left) = (size.Height + 5 + title.Height + 1, size.Width);
        if (Item.PostedText is { Length: > 0 } posted)
        {
            var date = Formatted(posted, Muted, dpi);
            left -= date.Width;
            dc.DrawText(date, new Point(left, line));
            left -= 8;
        }
        if (Item.Author is not { Length: > 0 } author)
            return;
        var by = Formatted(author, Muted, dpi);
        by.MaxTextWidth = Math.Max(10, left);
        by.MaxLineCount = 1;
        by.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(by, new Point(0, line));
    }

    private FormattedText Formatted(string text, Brush brush, double dpi, bool bold = false) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(System.Windows.Documents.TextElement.GetFontFamily(this), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), 13, brush, dpi);

    /// <summary>絵に重ねる札。</summary>
    /// <param name="fromRight">at を右上の角とする（ふだんは左上の角）。</param>
    /// <returns>札の幅。</returns>
    private double DrawPill(DrawingContext dc, string text, Brush brush, Brush ground, Point at, bool fromRight, double dpi)
    {
        var label = Formatted(text, brush, dpi, bold: true);
        var width = PillWidth(text, dpi);
        var left = fromRight ? at.X - width : at.X;
        dc.DrawRoundedRectangle(ground, null, new Rect(left, at.Y, width, 24), 12, 12);
        dc.DrawText(label, new Point(left + 9, at.Y + 12 - label.Height / 2));
        return width;
    }

    private double PillWidth(string text, double dpi) => Math.Ceiling(Formatted(text, Brushes.White, dpi, bold: true).Width) + 18;

    private static void DrawGlyph(DrawingContext dc, string glyph, Brush brush, double size, Point center, double dpi)
    {
        var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Icons, size, brush, dpi);
        dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
    }

    // ───────────── 操作 ─────────────

    protected override void OnMouseEnter(MouseEventArgs e) => SetHover(true, e.GetPosition(this));

    protected override void OnMouseMove(MouseEventArgs e) => SetHover(true, e.GetPosition(this));

    protected override void OnMouseLeave(MouseEventArgs e) => SetHover(false, default);

    internal void SetHover(bool hover, Point at)
    {
        var open = hover && OpenButton.Contains(at);
        if (hover == _hover && open == _hoverOpen)
            return;
        var changed = hover != _hover;
        (_hover, _hoverOpen) = (hover, open);
        Repaint();
        if (changed)
            HoverChanged?.Invoke(this, hover);
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Handled || e.ChangedButton is not (MouseButton.Left or MouseButton.Middle))
            return;
        e.Handled = true;
        Press(e.GetPosition(this), e.ChangedButton == MouseButton.Middle);
    }

    internal void Press(Point at, bool open = false)
    {
        if (open || OpenButton.Contains(at))
            Opened?.Invoke(this);
        else
            Pressed?.Invoke(this);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(SiteItemTile owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

        protected override string GetClassNameCore() => nameof(SiteItemTile);

        protected override string GetNameCore() => owner.Item.Name + (owner.Item.Author is { } author ? "、" + author : "") + (owner.Item.PostedText is { Length: > 0 } posted ? $"、{posted} に投稿" : "")
            + (owner.Item.LengthText is { Length: > 0 } length ? "、" + length : "") + (owner.Item.StatusText is { Length: > 0 } status ? $"（{status}）" : "");

        public override object GetPattern(PatternInterface patternInterface) => patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

        public void Invoke() => owner.Pressed?.Invoke(owner);
    }
}
