using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 届いた絵 1 枚（2026-12-16 ユーザー承認の絵）。待っている間は色のない暗い絵に時計、保存している間は下から色がつき、届いたら絵のまま。
/// 左上にサイトの印、右下に動画の長さ・ページ数、下に題名。たくさん並ぶので、部品を組まずに自分で描く。
/// </summary>
internal sealed class ArrivalTile : FrameworkElement
{
    /// <summary>絵の下の題名の高さ（絵との間を含む）。</summary>
    public const double CaptionHeight = 24;

    private const double Corner = 10;

    /// <summary>待っている・保存している間の、色のない絵の明るさ。</summary>
    private const double WaitingLight = 0.42, WorkingLight = 0.5;

    private static readonly Brush Ground = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2D)));
    private static readonly Brush Pill = SiteMark.Frozen(new SolidColorBrush(Color.FromArgb(0xB8, 0, 0, 0)));
    private static readonly Brush ButtonGround = SiteMark.Frozen(new SolidColorBrush(Color.FromArgb(0xD8, 0x1C, 0x1C, 0x1E)));
    private static readonly Brush ButtonHover = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x5C)));
    private static readonly Brush Text = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xF0)));
    private static readonly Brush Muted = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xAE, 0xAE, 0xB2)));
    private static readonly Brush Warning = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A)));
    private static readonly Pen HoverEdge = SiteMark.FrozenPen(new SolidColorBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF)), 1);
    private static readonly Pen CurrentEdge = SiteMark.FrozenPen(new SolidColorBrush(Color.FromRgb(0x64, 0xB5, 0xFF)), 2);
    private static readonly Typeface Icons = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly ContainerVisual _frame = new();
    private readonly DrawingVisual _picture = new();
    private readonly DrawingVisual _edge = new();
    private readonly DrawingVisual _over = new();
    private ArrivalItem? _item;
    private bool _hover, _hoverButton, _isCurrent;
    private DownloadState _drawnState;

    /// <summary>色がついているところ（0〜1。下から）。</summary>
    private static readonly DependencyProperty FilledProperty = DependencyProperty.Register(nameof(Filled), typeof(double), typeof(ArrivalTile),
        new PropertyMetadata(0.0, (d, _) => ((ArrivalTile)d).DrawPicture()));

    private double Filled { get => (double)GetValue(FilledProperty); set => SetValue(FilledProperty, value); }

    public ArrivalTile()
    {
        _frame.Children.Add(_picture);
        _frame.Children.Add(_edge); // 色のつく境の線（絵をぼかしても、線はぼかさない）
        AddVisualChild(_frame);
        AddVisualChild(_over);
        RenderOptions.SetBitmapScalingMode(_picture, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(_over, BitmapScalingMode.HighQuality);
    }

    public ArrivalItem? Item => _item;

    /// <summary>R-18 のサイトの絵のぼかし（0 なら出したまま）と、マウスを乗せたら見せるか（設定の「ぼかし」）。</summary>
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

    /// <summary>押した（届いたものは開く・取れなかったものはもう一度）。</summary>
    public event Action<ArrivalTile>? Pressed;

    /// <summary>右上の ✕ を押した（待っている・保存しているものを取りやめる）。</summary>
    public event Action<ArrivalTile>? Dropped;

    /// <summary>キーボードで選んでいるもの（枠を出す）。</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value)
                return;
            _isCurrent = value;
            DrawOver();
        }
    }

    public void Show(ArrivalItem? item)
    {
        if (ReferenceEquals(_item, item))
            return;
        if (_item is { } old)
        {
            old.Changed -= Redraw;
            if (old.Job is { } job)
                job.PropertyChanged -= OnJobChanged;
        }
        _item = item;
        (_hover, _hoverButton, _isCurrent) = (false, false, false);
        BeginAnimation(FilledProperty, null);
        if (item is null)
        {
            // 次に使うまで、前の絵を持ち続けない
            foreach (var visual in (DrawingVisual[])[_picture, _edge, _over])
                visual.RenderOpen().Close();
            _picture.Effect = null;
            ToolTip = null;
            return;
        }
        item.Changed += Redraw;
        if (item.Job is { } now)
            now.PropertyChanged += OnJobChanged;
        Filled = FillOf(item);
        Redraw();
    }

    private static double FillOf(ArrivalItem item) => item.IsDone ? 1 : item.Job is { State: DownloadState.Downloading, Progress: > 0 } job ? Math.Min(1, job.Progress / 100) : 0;

    private void OnJobChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(DownloadJob.State) or nameof(DownloadJob.Progress) or nameof(DownloadJob.Title) or nameof(DownloadJob.SitePaused)))
            return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnJobChanged(sender, e));
            return;
        }
        if (_item is not { } item || !ReferenceEquals(sender, item.Job))
            return;
        var fill = FillOf(item);
        if (IsVisible && fill > Filled)
            BeginAnimation(FilledProperty, new DoubleAnimation(fill, TimeSpan.FromMilliseconds(500)) { EasingFunction = new QuadraticEase() });
        else if (fill != Filled)
        {
            BeginAnimation(FilledProperty, null);
            Filled = fill;
        }
        if (item.State != _drawnState)
            DrawPicture();
        DrawOver();
        UpdateToolTip();
    }

    protected override int VisualChildrenCount => 2;

    protected override Visual GetVisualChild(int index) => index == 0 ? _frame : _over;

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Redraw();
    }

    private Size PictureSize => new(ActualWidth, Math.Max(0, ActualHeight - CaptionHeight));

    private void Redraw()
    {
        DrawPicture();
        DrawOver();
        UpdateToolTip();
    }

    // ───────────── 絵 ─────────────

    private void DrawPicture()
    {
        if (_item is not { } item || PictureSize is not { Width: > 0, Height: > 0 } size)
            return;
        _drawnState = item.State;
        var area = new Rect(size);
        _frame.Clip = new RectangleGeometry(area, Corner, Corner);
        var blur = Blur.Radius > 0 && !(Blur.RevealOnHover && _hover) && item.Picture is not null && IsAdult(item.Source) ? Blur.Radius : 0;
        _picture.Effect = blur > 0 ? new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance } : null;
        using var line = _edge.RenderOpen();
        using var dc = _picture.RenderOpen();
        dc.DrawRectangle(Ground, null, area);
        if (item.Picture is not { } picture)
            return;
        // ぼかすと縁が透けるので、枠の外に大きめの絵を敷いておく（枠の中は、ぼかさないときと同じ置き場所）
        var paper = Rect.Inflate(area, blur * 2, blur * 2);
        var filled = item.IsDone && Filled >= 1 ? 1 : Filled;
        if (filled < 1)
        {
            // 色のない暗い絵。下から filled の分だけ色がつく
            dc.DrawRectangle(Brushes.Black, null, paper);
            dc.PushOpacity(item.State is DownloadState.Downloading or DownloadState.Preparing or DownloadState.Completed ? WorkingLight : WaitingLight);
            Paint(item.Gray ?? picture);
            dc.Pop();
        }
        if (filled > 0)
        {
            var top = filled < 1 ? Math.Round(size.Height * (1 - filled)) : paper.Top;
            dc.PushClip(new RectangleGeometry(new Rect(paper.Left, top, paper.Width, paper.Bottom - top)));
            Paint(picture);
            dc.Pop();
            if (filled < 1)
                line.DrawRectangle(Brushes.White, null, new Rect(0, Math.Max(0, top - 1), size.Width, 2));
        }

        void Paint(ImageSource image)
        {
            if (blur > 0)
            {
                dc.DrawImage(image, Cover(image, paper));
                dc.PushClip(new RectangleGeometry(area));
            }
            dc.DrawImage(image, Cover(image, area));
            if (blur > 0)
                dc.Pop();
        }
    }

    /// <summary>形を変えずに、枠いっぱいに見せる置き場所（はみ出す分は切れる。縦長の絵は顔のある上寄りを残す）。</summary>
    private static Rect Cover(ImageSource picture, Rect area)
    {
        var scale = Math.Max(area.Width / picture.Width, area.Height / picture.Height);
        if (!double.IsFinite(scale))
            return area;
        var (width, height) = (picture.Width * scale, picture.Height * scale);
        return new Rect((area.Width - width) / 2, (area.Height - height) * 0.35, width, height);
    }

    private static bool IsAdult(string source) => source is Sources.Rule34Video or Sources.Hitomi or Sources.Pawchive or Sources.Dlsite or Sources.AsmrOne;

    // ───────────── 絵に重ねるもの・題名 ─────────────

    private void DrawOver()
    {
        if (_item is not { } item || PictureSize is not { Width: > 0, Height: > 0 } size)
            return;
        using var dc = _over.RenderOpen();
        var area = new Rect(size);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var isTitleCard = item is { IsDone: true, Picture: null, HasNoPicture: true };
        if (isTitleCard)
        {
            // 絵がない: 題名の札（下には題名を出さない。前は同じ題名が 2 つ並んだ）。届くまでは真ん中に様子の印を出すので、題名は下だけ
            var name = Formatted(item.Title.ReplaceLineEndings(" "), 14, Text, dpi);
            name.MaxLineCount = Math.Max(1, (int)((size.Height - 70) / name.Height)); // 幅を決める前に 1 行の高さで割る（決めたあとの Height は、折り返した全部の高さ）
            name.TextAlignment = TextAlignment.Center;
            name.MaxTextWidth = Math.Max(20, size.Width - 24);
            name.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(name, new Point(12, (size.Height - name.Height) / 2));
        }
        SiteMark.Draw(dc, item.Source, new Point(8, 8), 22, dpi);
        switch (item.State)
        {
            case DownloadState.Downloading when item.Job is { Progress: >= 0 } job && size.Width >= 60:
                DrawCenter(dc, $"{Math.Floor(job.Progress):0}%", 16, size, dpi);
                break;
            case DownloadState.Downloading or DownloadState.Preparing:
                DrawCenter(dc, item.State == DownloadState.Preparing ? "準備中" : "保存中", 13, size, dpi);
                break;
            case DownloadState.Waiting:
                DrawGlyph(dc, item.Job is { SitePaused: true } ? "" : "", Brushes.White, 24, new Point(size.Width / 2, size.Height / 2), dpi); // 一時停止・時計
                break;
            case DownloadState.Failed or DownloadState.Canceled or DownloadState.Unavailable:
                if (_hover)
                    DrawCenter(dc, item.State == DownloadState.Unavailable ? "理由を見る" : "もう一度", 13, size, dpi);
                else
                    DrawGlyph(dc, "", Warning, 26, new Point(size.Width / 2, size.Height / 2), dpi); // 注意
                break;
            case DownloadState.Completed when item.LengthText is { Length: > 0 } length:
                var label = Formatted(length, 13, Brushes.White, dpi);
                var width = Math.Ceiling(label.Width) + 16;
                if (width <= size.Width - 12)
                {
                    dc.DrawRoundedRectangle(Pill, null, new Rect(size.Width - 8 - width, size.Height - 28, width, 20), 10, 10);
                    dc.DrawText(label, new Point(size.Width - width, size.Height - 18 - label.Height / 2));
                }
                break;
        }
        if (_hover && CanDrop(item))
        {
            var button = DropButton(size);
            dc.DrawEllipse(_hoverButton ? ButtonHover : ButtonGround, null, new Point(button.X + button.Width / 2, button.Y + button.Height / 2), button.Width / 2, button.Height / 2);
            DrawGlyph(dc, "", Brushes.White, 11, new Point(button.X + button.Width / 2, button.Y + button.Height / 2), dpi); // ✕
        }
        if (_isCurrent)
            dc.DrawRoundedRectangle(null, CurrentEdge, Rect.Inflate(area, -1, -1), Corner - 1, Corner - 1);
        else if (_hover)
            dc.DrawRoundedRectangle(null, HoverEdge, Rect.Inflate(area, -0.5, -0.5), Corner, Corner);

        if (isTitleCard)
            return;
        var title = Formatted(item.Title.ReplaceLineEndings(" "), 13, item.State is DownloadState.Completed or DownloadState.Downloading or DownloadState.Preparing ? Text : Muted, dpi);
        title.MaxTextWidth = Math.Max(10, size.Width);
        title.MaxLineCount = 1;
        title.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(title, new Point(0, size.Height + 5));
    }

    private FormattedText Formatted(string text, double size, Brush brush, double dpi, bool bold = false) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(System.Windows.Documents.TextElement.GetFontFamily(this), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), size, brush, dpi);

    /// <summary>真ん中の黒い札の文字（「64%」など）。</summary>
    private void DrawCenter(DrawingContext dc, string text, double fontSize, Size size, double dpi)
    {
        var label = Formatted(text, fontSize, Brushes.White, dpi, bold: true);
        var (width, height) = (Math.Ceiling(label.Width) + 24, Math.Ceiling(label.Height) + 8);
        var left = Math.Round((size.Width - width) / 2);
        var top = Math.Round((size.Height - height) / 2);
        dc.DrawRoundedRectangle(Pill, null, new Rect(left, top, width, height), height / 2, height / 2);
        dc.DrawText(label, new Point(left + (width - label.Width) / 2, top + (height - label.Height) / 2));
    }

    private static void DrawGlyph(DrawingContext dc, string glyph, Brush brush, double size, Point center, double dpi)
    {
        var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Icons, size, brush, dpi);
        dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
    }

    // ───────────── 操作 ─────────────

    /// <summary>取りやめられるか（待っている・保存しているもの）。</summary>
    public static bool CanDrop(ArrivalItem item) => item.Job is { IsActive: true, Withdrawn: false };

    private static Rect DropButton(Size size) => new(Math.Max(0, size.Width - 36), 8, 28, 28);

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        SetHover(true, e.GetPosition(this));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SetHover(true, e.GetPosition(this));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        SetHover(false, default);
    }

    /// <summary>マウスが乗った・離れた（見本の画面・テストからも呼ぶ）。</summary>
    internal void SetHover(bool hover, Point at)
    {
        if (_item is not { } item)
            return;
        var button = hover && CanDrop(item) && DropButton(PictureSize).Contains(at);
        Cursor = button || item.State is not (DownloadState.Waiting or DownloadState.Preparing or DownloadState.Downloading) ? Cursors.Hand : null;
        if (hover == _hover && button == _hoverButton)
            return;
        var reveal = hover != _hover && Blur.Radius > 0 && Blur.RevealOnHover;
        (_hover, _hoverButton) = (hover, button);
        if (reveal)
            DrawPicture();
        DrawOver();
        UpdateToolTip();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (e.Handled || _item is null)
            return;
        e.Handled = true;
        Press(e.GetPosition(this));
    }

    internal void Press(Point at)
    {
        if (_item is not { } item)
            return;
        if (CanDrop(item) && DropButton(PictureSize).Contains(at))
            Dropped?.Invoke(this);
        else
            Pressed?.Invoke(this);
    }

    private void UpdateToolTip()
    {
        if (_item is not { } item)
            return;
        var text = _hoverButton ? "取りやめる" : TipOf(item);
        if (ToolTip as string != text)
            ToolTip = text;
    }

    /// <summary>乗せたときの説明: 題名と、今の様子（届いた時刻・待っている理由・取れなかった理由）。</summary>
    internal static string TipOf(ArrivalItem item) => item.Title + "\n" + (item.Job?.SourceName ?? Sources.DisplayName(item.Source)) + "　" + StatusOf(item);

    internal static string StatusOf(ArrivalItem item) => item.Job is { } job && item.State != DownloadState.Completed
        ? item.State switch
        {
            DownloadState.Canceled => "キャンセルしました。押すと、もう一度保存します",
            DownloadState.Failed => $"取れませんでした：{job.Error}\n押すと、もう一度保存します",
            DownloadState.Unavailable => $"サイトから取れませんでした：{job.Error}",
            _ => job.StateText,
        }
        : $"{(item.Job?.CompletedAt ?? item.At).ToLocalTime():M月d日 H:mm} に届きました" + (item.LengthText.Length > 0 ? $"（{item.LengthText}）" : "");

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ArrivalTile owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

        protected override string GetClassNameCore() => nameof(ArrivalTile);

        protected override string GetNameCore() => owner.Item is { } item ? TipOf(item).ReplaceLineEndings("、") : "";

        public override object GetPattern(PatternInterface patternInterface) => patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

        public void Invoke() => owner.Pressed?.Invoke(owner);
    }
}
