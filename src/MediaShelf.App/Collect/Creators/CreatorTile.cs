using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect.Creators;

/// <summary>棚のカードの形。</summary>
internal enum CardShape
{
    /// <summary>作品の絵の入ったカード。</summary>
    Picture,

    /// <summary>手元に作品がない人の、低いカード（顔・名前・サイトの印）。</summary>
    Slim,

    /// <summary>まだ登録していない人。絵の入ったカードに「登録」が付く。</summary>
    Found,
}

/// <summary>
/// 作者の棚のカード 1 枚（2026-12-16 ユーザー承認の絵）。新しい作品の絵を大きく 1 枚と小さく 2 枚、その下に顔・名前・メディアごとの件数。
/// 何百枚も並ぶので、部品を組まずに自分で描く。
/// </summary>
internal sealed class CreatorTile : FrameworkElement
{
    private const double Corner = 14, SlimHeight = 52, SlimFace = 32, TextHeight = 64, Edge = 12;

    /// <summary>絵の並びの形: 高さ ÷ 幅、左の大きい絵の幅の割合、絵の間。</summary>
    private const double PictureShape = 0.713, LeadShare = 0.627, PictureGap = 2;

    private const int PictureCount = 3;

    private static readonly Brush Ground = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2D)));
    private static readonly Brush GroundHover = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x34, 0x34, 0x38)));
    private static readonly Brush NoPicture = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3F)));
    private static readonly Brush Pill = SiteMark.Frozen(new SolidColorBrush(Color.FromArgb(0xB8, 0, 0, 0)));
    private static readonly Brush Text = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xF0)));
    private static readonly Brush Subtle = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xAE, 0xAE, 0xB2)));
    private static readonly Brush Star = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A)));
    private static readonly Brush Button = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x00, 0x71, 0xE3))); // Theme.xaml の BarPrimary と同じ青
    private static readonly Brush ButtonHover = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)));
    private static readonly Pen HoverEdge = SiteMark.FrozenPen(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), 1);
    private static readonly Pen CurrentEdge = SiteMark.FrozenPen(new SolidColorBrush(Color.FromRgb(0x64, 0xB5, 0xFF)), 2);
    private static readonly Typeface Icons = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    /// <summary>絵 1 枚の置き場所（切り抜く枠と、ぼかせる絵）。</summary>
    private sealed class Slot
    {
        public ContainerVisual Frame { get; } = new();
        public DrawingVisual Paint { get; } = new();
        public ImageSource? Image { get; set; }

        /// <summary>読んだが、絵がなかった（種類の印を出す）。</summary>
        public bool IsMissing { get; set; }

        public Slot() => Frame.Children.Add(Paint);
    }

    private readonly DrawingVisual _ground = new();
    private readonly ContainerVisual _pictures = new();
    private readonly Slot[] _slots = [new(), new(), new()];
    private readonly DrawingVisual _over = new();
    private ArtistRow? _row;
    private CardShape _shape;
    private bool _hover, _hoverButton, _isCurrent, _pressing;

    public CreatorTile()
    {
        foreach (var slot in _slots)
            _pictures.Children.Add(slot.Frame);
        AddVisualChild(_ground);
        AddVisualChild(_pictures);
        AddVisualChild(_over);
        foreach (var slot in _slots)
            RenderOptions.SetBitmapScalingMode(slot.Paint, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(_over, BitmapScalingMode.HighQuality);
        Cursor = Cursors.Hand;
    }

    public ArtistRow? Row => _row;

    /// <summary>その幅での高さ。</summary>
    public static double HeightOf(CardShape shape, double width) => shape == CardShape.Slim ? SlimHeight : Math.Round(width * PictureShape) + TextHeight;

    /// <summary>ぼかした絵（<see cref="WorkRow.IsBlurred"/>）を、マウスを乗せたら見せるか（設定の「ぼかし」）。</summary>
    public bool RevealOnHover { get; set; }

    /// <summary>押した（true なら新しいタブで。真ん中のボタンか Ctrl）。</summary>
    public event Action<CreatorTile, bool>? Pressed;

    /// <summary>「登録」を押した。</summary>
    public event Action<CreatorTile>? RegisterPressed;

    /// <summary>キーボードで選んでいる（枠を出す）。</summary>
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

    public void Show(ArtistRow? row, CardShape shape)
    {
        if (ReferenceEquals(_row, row) && _shape == shape)
            return;
        if (_row is { } old)
        {
            old.PropertyChanged -= OnRowChanged;
            foreach (var cover in old.Covers)
                cover.PropertyChanged -= OnCoverChanged;
        }
        (_row, _shape) = (row, shape);
        (_hover, _hoverButton, _isCurrent, _pressing) = (false, false, false, false);
        foreach (var slot in _slots)
            (slot.Image, slot.IsMissing) = (null, false);
        if (row is null)
        {
            // 次に使うまで、前の絵を持ち続けない
            foreach (var slot in _slots)
            {
                slot.Paint.RenderOpen().Close();
                slot.Paint.Effect = null;
            }
            _ground.RenderOpen().Close();
            _over.RenderOpen().Close();
            ToolTip = null;
            return;
        }
        row.PropertyChanged += OnRowChanged;
        foreach (var cover in row.Covers)
            cover.PropertyChanged += OnCoverChanged;
        Redraw();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CreatorFace.Avatar))
            DrawOver();
    }

    private void OnCoverChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_row is not { } row || e.PropertyName is not (nameof(WorkRow.Thumbnail) or nameof(WorkRow.IsBlurred) or nameof(WorkRow.BlurRadius)))
            return;
        for (var i = 0; i < Math.Min(PictureCount, row.Covers.Count); i++)
        {
            if (!ReferenceEquals(row.Covers[i], sender))
                continue;
            if (e.PropertyName == nameof(WorkRow.Thumbnail))
                _slots[i].IsMissing = !row.Covers[i].HasThumbnail;
            DrawPicture(i);
        }
    }

    protected override int VisualChildrenCount => 3;

    protected override Visual GetVisualChild(int index) => index switch { 0 => _ground, 1 => _pictures, _ => _over };

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Redraw();
    }

    private double PictureHeight => _shape == CardShape.Slim ? 0 : Math.Max(0, ActualHeight - TextHeight);

    private void Redraw()
    {
        DrawGround();
        DrawPictures();
        DrawOver();
        UpdateToolTip();
    }

    private void DrawGround()
    {
        using var dc = _ground.RenderOpen();
        if (_row is not null)
            dc.DrawRoundedRectangle(_hover ? GroundHover : Ground, null, new Rect(RenderSize), Corner, Corner);
    }

    // ───────────── 絵 ─────────────

    private void DrawPictures()
    {
        _pictures.Clip = new RectangleGeometry(new Rect(RenderSize), Corner, Corner);
        for (var i = 0; i < PictureCount; i++)
            DrawPicture(i);
    }

    /// <summary>1 枚なら幅いっぱい、2 枚なら左右、3 枚なら左に大きく 1 枚と右に縦に 2 枚。</summary>
    private static Rect AreaOf(int index, int count, Size size)
    {
        if (count <= 1)
            return new Rect(size);
        var lead = Math.Round(size.Width * LeadShare);
        if (index == 0)
            return new Rect(0, 0, lead, size.Height);
        var left = lead + PictureGap;
        if (count == 2)
            return new Rect(left, 0, Math.Max(0, size.Width - left), size.Height);
        var half = Math.Round((size.Height - PictureGap) / 2);
        return index == 1 ? new Rect(left, 0, Math.Max(0, size.Width - left), half)
            : new Rect(left, half + PictureGap, Math.Max(0, size.Width - left), Math.Max(0, size.Height - half - PictureGap));
    }

    private void DrawPicture(int index)
    {
        var slot = _slots[index];
        using var dc = slot.Paint.RenderOpen();
        slot.Paint.Effect = null;
        if (_row is not { } row || ActualWidth <= 0 || PictureHeight <= 0)
            return;
        var size = new Size(ActualWidth, PictureHeight);
        var count = Math.Min(PictureCount, row.Covers.Count);
        if (index >= Math.Max(1, count))
            return;
        var area = AreaOf(index, count, size);
        slot.Frame.Clip = new RectangleGeometry(area);
        dc.DrawRectangle(NoPicture, null, area);
        if (count == 0)
        {
            DrawGlyph(dc, "\uE77B", Subtle, 34, new Point(size.Width / 2, size.Height / 2 - 6)); // 人（手元に作品がない人）
            return;
        }
        var work = row.Covers[index];
        if (!work.IsIconThumbnail && work.Thumbnail is { } read)
            (slot.Image, slot.IsMissing) = (read, false);
        if (slot.Image is not { } image)
        {
            if (slot.IsMissing || work.IsIconThumbnail)
            {
                dc.DrawRectangle((Brush)KindVisuals.Placeholder.Convert(work.Kind, typeof(Brush), null!, null!), null, area);
                DrawGlyph(dc, KindVisuals.GlyphOf(work.Kind), (Brush)KindVisuals.Brush.Convert(work.Kind, typeof(Brush), null!, null!), index == 0 ? 30 : 18,
                    new Point(area.X + area.Width / 2, area.Y + area.Height / 2));
            }
            return;
        }
        var blur = work.IsBlurred && !(RevealOnHover && _hover) ? work.BlurRadius : 0;
        if (blur > 0)
        {
            // ぼかすと縁が透けるので、枠より大きく敷いておく（枠の中は、ぼかさないときと同じ置き場所）
            dc.DrawImage(image, FaceMark.Cover(image, Rect.Inflate(area, blur * 2, blur * 2)));
            slot.Paint.Effect = new BlurEffect { Radius = blur, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
        }
        dc.DrawImage(image, FaceMark.Cover(image, area));
    }

    // ───────────── 顔・名前・印 ─────────────

    private void DrawOver()
    {
        using var dc = _over.RenderOpen();
        if (_row is not { } row || ActualWidth <= 0)
            return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_shape == CardShape.Slim)
            DrawSlim(dc, row, dpi);
        else
            DrawCard(dc, row, dpi);
        var edge = new Rect(RenderSize);
        if (_isCurrent)
            dc.DrawRoundedRectangle(null, CurrentEdge, Rect.Inflate(edge, -1, -1), Corner - 1, Corner - 1);
        else if (_hover)
            dc.DrawRoundedRectangle(null, HoverEdge, Rect.Inflate(edge, -0.5, -0.5), Corner, Corner);
    }

    private void DrawCard(DrawingContext dc, ArtistRow row, double dpi)
    {
        var (width, bottom) = (ActualWidth, PictureHeight);
        var face = FaceSize(width);
        DrawFace(dc, row, new Rect(Edge, bottom - Math.Round(face * 0.55), face, face), ring: 3, dpi);
        if (row.IsFavorite)
        {
            dc.DrawEllipse(Pill, null, new Point(width - 8 - 13, 8 + 13), 13, 13);
            DrawGlyph(dc, "\uE735", Star, 13, new Point(width - 8 - 13, 8 + 13));
        }
        if (_shape == CardShape.Found)
        {
            if (row.Sites.Count > 0)
                SiteMark.Draw(dc, row.Sites[0], new Point(8, 8), 22, dpi);
            var button = RegisterButton;
            dc.DrawRoundedRectangle(_hoverButton ? ButtonHover : Button, null, button, button.Height / 2, button.Height / 2);
            var label = Formatted("登録", 13, Brushes.White, dpi, FontWeights.Bold);
            dc.DrawText(label, new Point(button.X + (button.Width - label.Width) / 2, button.Y + (button.Height - label.Height) / 2));
        }
        else if (_hover)
            DrawSites(dc, row, new Point(width - 8, bottom - 8), Math.Max(1, (int)((width - Edge - face - 16) / 24)), dpi);

        var left = Edge + face + 9;
        var room = Math.Max(20, width - left - 10);
        var name = NameText(row.Name, 15, FontWeights.Bold, room, dpi);
        var subs = SubLines(row, name.Height > 24 ? 1 : 2, text => Formatted(text, 13, Subtle, dpi, FontWeights.Normal).Width <= room)
            .Select(text => Line(text, 13, Subtle, room, dpi)).ToList();
        var top = bottom + Math.Max(4, Math.Round((TextHeight - name.Height - subs.Sum(s => s.Height) - 1) / 2) - 1);
        dc.DrawText(name, new Point(left, top));
        top += name.Height + 1;
        foreach (var sub in subs)
        {
            dc.DrawText(sub, new Point(left, top));
            top += sub.Height;
        }
    }

    /// <summary>
    /// 名前の下の文。1 行に入らなければ「・」のところで 2 行に分ける（前は途中で切れて、2 つ目のメディアの件数が見えなかった）。
    /// 2 行目にも入らない分は「ほか N」にまとめ、名前が 2 行で場所がないときは、作品の数だけを出す。
    /// </summary>
    internal static IReadOnlyList<string> SubLines(ArtistRow row, int lines, Func<string, bool> fits)
    {
        if (fits(row.SubText))
            return [row.SubText];
        var media = row.IsOftenSaved ? null : row.Local?.Media;
        var parts = media is null ? row.SubText.Split('・') : [.. media.Select(m => $"{m.Label} {m.Count:N0}")];
        if (parts.Length == 1)
            return [row.SubText];
        if (lines < 2)
            return [media is null ? row.SubText : $"{row.LocalCount:N0}作品"];
        var first = 1;
        while (first < parts.Length - 1 && fits(string.Join('・', parts.Take(first + 1))))
            first++;
        var rest = string.Join('・', parts.Skip(first));
        if (media is not null && !fits(rest))
            rest = $"ほか {media.Skip(first).Sum(m => m.Count):N0}";
        return [string.Join('・', parts.Take(first)), rest];
    }

    private void DrawSlim(DrawingContext dc, ArtistRow row, double dpi)
    {
        var (width, middle) = (ActualWidth, ActualHeight / 2);
        DrawFace(dc, row, new Rect(10, middle - SlimFace / 2, SlimFace, SlimFace), ring: 0, dpi);
        var left = 10 + SlimFace + 10;
        var shown = Math.Clamp((int)((width - left - 92) / 23), 0, Math.Min(4, row.Sites.Count));
        for (var i = 0; i < shown; i++)
            SiteMark.Draw(dc, row.Sites[i], new Point(width - 10 - 20 - (shown - 1 - i) * 23, middle - 10), 20, dpi);
        if (row.IsFavorite)
        {
            DrawGlyph(dc, "\uE735", Star, 12, new Point(left + 6, middle));
            left += 18;
        }
        var name = NameText(row.Name, 14, FontWeights.SemiBold, Math.Max(20, width - left - 10 - shown * 23 - (shown > 0 ? 5 : 0)), dpi);
        dc.DrawText(name, new Point(left, middle - name.Height / 2));
    }

    private static double FaceSize(double width) => Math.Round(Math.Clamp(width * 0.24, 36, 64));

    /// <summary>丸い顔（アイコンが取れていなければ、名前から決まる色の丸に頭文字）。</summary>
    private void DrawFace(DrawingContext dc, ArtistRow row, Rect place, double ring, double dpi)
    {
        var center = new Point(place.X + place.Width / 2, place.Y + place.Height / 2);
        var radius = place.Width / 2;
        if (ring > 0)
            dc.DrawEllipse(_hover ? GroundHover : Ground, null, center, radius + ring, radius + ring);
        FaceMark.Draw(dc, row, row.Avatar, center, radius, FaceMark.TextElementFont(this), dpi);
    }

    /// <summary>登録してあるサイトの印を、右下から並べる（入らなければ上の段へ）。</summary>
    private static void DrawSites(DrawingContext dc, ArtistRow row, Point corner, int inRow, double dpi)
    {
        var sites = row.Sites;
        for (var i = 0; i < sites.Count; i++)
        {
            var (line, column) = (i / inRow, i % inRow);
            var inLine = Math.Min(inRow, sites.Count - line * inRow);
            SiteMark.Draw(dc, sites[i], new Point(corner.X - 22 - (inLine - 1 - column) * 24, corner.Y - 22 - line * 24), 22, dpi);
        }
    }

    /// <summary>名前: 1 行に入らなければ、字を少し小さくして 2 行まで（切れると、誰か分からない）。</summary>
    internal FormattedText NameText(string name, double size, FontWeight weight, double width, double dpi)
    {
        var line = Formatted(name, size, Text, dpi, weight);
        if (line.Width <= width)
            return line;
        var lines = Formatted(name, 13, Text, dpi, FontWeights.SemiBold);
        lines.MaxLineCount = lines.Width <= width ? 1 : 2; // 幅を決める前に測る（決めたあとの Width は、いつも幅より小さい）
        lines.MaxTextWidth = width;
        lines.Trimming = TextTrimming.CharacterEllipsis;
        return lines;
    }

    private FormattedText Line(string text, double size, Brush brush, double width, double dpi)
    {
        var line = Formatted(text, size, brush, dpi, FontWeights.Normal);
        line.MaxTextWidth = width;
        line.MaxLineCount = 1;
        line.Trimming = TextTrimming.CharacterEllipsis;
        return line;
    }

    private FormattedText Formatted(string text, double size, Brush brush, double dpi, FontWeight weight) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(FaceMark.TextElementFont(this), FontStyles.Normal, weight, FontStretches.Normal), size, brush, dpi);

    private void DrawGlyph(DrawingContext dc, string glyph, Brush brush, double size, Point center)
    {
        var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Icons, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
    }

    // ───────────── 操作 ─────────────

    private Rect RegisterButton => new(Math.Max(0, ActualWidth - 8 - 58), PictureHeight - 8 - 30, 58, 30);

    /// <summary>「登録」のある場所か（見本の画面・テストからも使う）。</summary>
    internal bool IsOnRegister(Point at) => _row is not null && _shape == CardShape.Found && RegisterButton.Contains(at);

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
        _pressing = false;
        SetHover(false, default);
    }

    /// <summary>マウスが乗った・離れた（見本の画面・テストからも呼ぶ）。</summary>
    internal void SetHover(bool hover, Point at)
    {
        if (_row is null)
            return;
        var button = hover && IsOnRegister(at);
        if (hover == _hover && button == _hoverButton)
            return;
        var reveals = hover != _hover && RevealOnHover && _row.Covers.Any(c => c.IsBlurred);
        (_hover, _hoverButton) = (hover, button);
        DrawGround();
        if (reveals)
            DrawPictures();
        DrawOver();
        UpdateToolTip();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        _pressing = e.ChangedButton is MouseButton.Left or MouseButton.Middle;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Handled || !_pressing || _row is null || e.ChangedButton is not (MouseButton.Left or MouseButton.Middle))
            return;
        _pressing = false;
        e.Handled = true;
        Press(e.GetPosition(this), e.ChangedButton == MouseButton.Middle || Keyboard.Modifiers == ModifierKeys.Control);
    }

    internal void Press(Point at, bool newTab = false)
    {
        if (_row is null)
            return;
        if (IsOnRegister(at))
            RegisterPressed?.Invoke(this);
        else
            Pressed?.Invoke(this, newTab);
    }

    private void UpdateToolTip()
    {
        if (_row is not { } row)
            return;
        var text = _hoverButton ? "この人を作者に登録する（名前とアカウントを確かめてから）" : TipOf(row);
        if (ToolTip as string != text)
            ToolTip = text;
    }

    /// <summary>乗せたときの説明: 名前・手元の作品・最後に届いた日・タグ・サイト・メモ。</summary>
    internal static string TipOf(ArtistRow row)
    {
        var lines = new List<string> { row.Name + (row.Data?.Kind is { Length: > 0 } kind ? $"（{kind}）" : "") };
        if (row.Found is { } found)
            lines.Add($"{Sources.DisplayName(found.Source)}：{found.SavedCount:N0}回保存しています");
        if (row.Local is { } local)
            lines.Add($"{local.MediaText}　{WorkRow.FormatSize(local.Bytes)}");
        if (row.LastArrived is { } arrived)
            lines.Add($"最後に届いたのは {ArtistRow.DayText(arrived.ToLocalTime())}");
        if (row.Data is { } c)
        {
            if (c.Tags.Count > 0)
                lines.Add(string.Join(" ", c.Tags.Select(t => "#" + t)));
            if (c.Accounts.Count > 0)
                lines.Add(string.Join("・", c.Accounts.Select(a => CreatorAccounts.SiteName(a.Source)).Distinct()));
            if (c.Memo?.ReplaceLineEndings(" ").Trim() is { Length: > 0 } memo)
                lines.Add(memo.Length > 120 ? memo[..120] + "…" : memo);
        }
        return string.Join("\n", lines);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(CreatorTile owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

        protected override string GetClassNameCore() => nameof(CreatorTile);

        protected override string GetNameCore() => owner.Row is { } row ? (row.IsFavorite ? "お気に入り、" : "") + TipOf(row).ReplaceLineEndings("、") : "";

        public override object GetPattern(PatternInterface patternInterface) => patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

        public void Invoke() => owner.Pressed?.Invoke(owner, false);
    }
}
