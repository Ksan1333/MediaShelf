using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Features;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Creators;

/// <summary>
/// 作者のページの見出し（2026-12-16）。作品の数などは <see cref="AuthorPage"/> から、登録の内容（サイト・タグ・メモ）は窓の作者の一覧（<see cref="CreatorDesk"/>）から名前で引く。
/// 集めるを引き継ぐ前は、名前と作品の数だけを出す。
/// </summary>
internal sealed partial class AuthorHeader : UserControl
{
    public static readonly DependencyProperty PageProperty = DependencyProperty.Register(nameof(Page), typeof(AuthorPage), typeof(AuthorHeader),
        new FrameworkPropertyMetadata(null, (d, _) => ((AuthorHeader)d).Listen(true)));

    public static readonly DependencyProperty ShellProperty = DependencyProperty.Register(nameof(Shell), typeof(ShellViewModel), typeof(AuthorHeader),
        new FrameworkPropertyMetadata(null, (d, _) => ((AuthorHeader)d).Listen(true)));

    /// <summary>これより狭ければ、右のまとまりを下の段へ移す。</summary>
    private const double Narrow = 860;

    /// <summary>大きい顔に使うアイコンの幅（高い表示倍率でも、ぼやけないように）。</summary>
    private const int LargeFace = 256;

    private static readonly Brush StarOn = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A)));
    private static readonly Brush AdultBrush = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)));
    private static readonly Brush QuietBrush = SiteMark.Frozen(new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF)));

    // 見ている相手（出している間だけ、変わったことを受け取る）
    private ShellViewModel? shell;
    private AuthorPage? page;
    private CreatorDesk? desk;
    private WorkRow? cover;
    private ArtistRow? row;
    private SidePlace place;

    public AuthorHeader()
    {
        InitializeComponent();
        Loaded += (_, _) => Listen(true);
        Unloaded += (_, _) => Listen(false);
    }

    public AuthorPage? Page { get => (AuthorPage?)GetValue(PageProperty); set => SetValue(PageProperty, value); }

    public ShellViewModel? Shell { get => (ShellViewModel?)GetValue(ShellProperty); set => SetValue(ShellProperty, value); }

    private void Listen(bool on)
    {
        if (on && ReferenceEquals(shell, Shell) && ReferenceEquals(page, Page) && ReferenceEquals(desk, Shell?.Creators))
            return; // もう受け取っている
        if (shell is not null)
            shell.PropertyChanged -= OnShellChanged;
        if (page is not null)
            page.PropertyChanged -= OnPageChanged;
        if (desk is not null)
            desk.Arranged -= OnArranged;
        Watch(null);
        (shell, page, desk) = on && Page is not null ? (Shell, Page, Shell?.Creators) : (null, null, null);
        if (shell is null || page is null)
            return;
        shell.PropertyChanged += OnShellChanged;
        page.PropertyChanged += OnPageChanged;
        if (desk is not null)
            desk.Arranged += OnArranged;
        FillPerson();
        FillWorks();
        FillMedia();
        FillSort();
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.SortShortLabel))
            FillSort();
        else if (e.PropertyName == nameof(ShellViewModel.EventState))
            FillEvents();
        else if (e.PropertyName == nameof(ShellViewModel.Creators))
            Listen(true); // 作者の一覧ができた
    }

    private void OnPageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AuthorPage.Media) or nameof(AuthorPage.OpenMedia))
            FillMedia();
        else
            FillWorks();
    }

    private void OnArranged(bool toTop) => FillPerson();

    // ───────────── 人 ─────────────

    private void FillPerson()
    {
        if (page is null)
            return;
        row = desk is { IsLoaded: true } ? desk.Book.FindByName(page.Name) : null;
        var c = row?.Data;
        NameText.Text = page.Name;
        NameText.ToolTip = page.Name;
        Face.Face = row ?? new ArtistRow(new Artist("", page.Name, null, null), null);
        ShowLargeFace();

        Show(StarButton, c is not null);
        StarButton.Content = c?.Favorite == true ? "\uE735" : "\uE734";
        StarButton.Foreground = c?.Favorite == true ? StarOn : Brushes.White;
        StarButton.ToolTip = c?.Favorite == true ? "作者のお気に入りから外す" : "作者をお気に入りにする";

        var isUnregistered = row is { IsRegistered: false };
        Show(Badge, isUnregistered || c?.Adult == true);
        BadgeText.Text = isUnregistered ? "未登録" : "R-18";
        Badge.Background = isUnregistered ? QuietBrush : AdultBrush;

        FillEvents();
        Tags.Children.Clear();
        foreach (var tag in c?.Tags ?? [])
        {
            var pill = new Button { Style = (Style)Resources["TagPill"], Content = new TextBlock { Text = "#" + tag }, ToolTip = $"「{tag}」のタグの作者を、作者別で見る" };
            pill.Click += (_, _) => desk?.ShowTag(tag);
            Tags.Children.Add(pill);
        }
        Show(Tags, Tags.Children.Count > 0);

        var memo = string.Join("　", new[] { c?.OtherNamesText, c?.Memo }.Where(t => !string.IsNullOrWhiteSpace(t)));
        MemoText.Text = memo;
        MemoText.ToolTip = memo;
        Show(MemoText, memo.Length > 0);

        FillAccounts();
        FillSame(c);
        IReadOnlyList<AccountRef> places = row is null ? [] : CreatorDesk.Collectable(row);
        Show(CollectButton, places.Count > 0);
        CollectButton.ToolTip = places.Count == 1 ? $"{CreatorDesk.SiteOf(places[0])} のこの作者の作品を、まとめて保存する" : "サイトを選んで、この作者の作品をまとめて保存する";
        Show(RegisterButton, isUnregistered);
        Show(MoreButton, row is not null);
        FillBackdrop();
        InvalidateMeasure(); // 印とボタンの数で、並べ方が変わる（MeasureOverride）
    }

    /// <summary>
    /// 「この人のプロフィールの fantia.jp は、「〇〇」に登録してあります」。前は黙って足さなかったので、登録しても何も入らない理由が分からなかった（2026-12-31 ユーザー指摘）。
    /// </summary>
    private void FillSame(CreatorSummary? c)
    {
        Show(SameNote, c is { Elsewhere.Count: > 0 });
        if (c?.Elsewhere is not [var first, ..])
            return;
        var more = c.Elsewhere.Select(t => t.OwnerId).Distinct().Count() - 1;
        SameText.Text = $"プロフィールの {CreatorLookup.Names(c.Elsewhere.Where(t => t.OwnerId == first.OwnerId).Select(t => t.Account))} は「{first.Owner}」{(more > 0 ? $"など {more + 1:N0} 人" : "")}に登録してあります。同じ人ですか？";
        SameOpen.ToolTip = $"「{first.Owner}」のページを開く";
    }

    private void OnSameOpen(object sender, RoutedEventArgs e)
    {
        if (row?.Data?.Elsewhere is [var first, ..])
            shell?.OpenAuthorByName(first.Owner);
    }

    private void OnSameNo(object sender, RoutedEventArgs e)
    {
        if (row is { } person)
            desk?.NotSame(person);
    }

    private void OnSameMerge(object sender, RoutedEventArgs e)
    {
        if (row is { Data.Elsewhere: [var first, ..] } person)
            _ = desk?.MergeAsync(person, first.OwnerId);
    }

    /// <summary>札に出す催しの数（これから開かれるもの → 新しいもの）。</summary>
    private const int EventChips = 4;

    /// <summary>「C109 2日目 東ア65ab」の札。押すと地図のその机、右クリックで「この人ではない」。</summary>
    private void FillEvents()
    {
        Events.Children.Clear();
        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var (item, link) in (row?.Data is { } c && shell?.IsFeatureOn(Feature.Comike) == true ? shell.EventsOf(c.Id) : []).Take(EventChips))
        {
            var over = item.IsOver(today);
            var where = string.Join(" ", new[] { item.Title, item.DayCount > 1 ? ComikeEvent.DayName(link.Circle.Day) : "", link.Circle.Place }.Where(t => t.Length > 0));
            var text = new StackPanel { Orientation = Orientation.Horizontal };
            text.Children.Add(new TextBlock { Text = "\uE819", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            text.Children.Add(new TextBlock { Text = where, VerticalAlignment = VerticalAlignment.Center });
            var pill = new Button
            {
                Style = (Style)Resources["TagPill"], Content = text, Opacity = over ? 0.7 : 1,
                ToolTip = $"{item.Title}　{item.DayText(link.Circle.Day)}\n{link.Circle.Name}{(over ? "（終わった催し）" : "")}\n押すと、地図でこの場所を見ます",
            };
            pill.Click += (_, _) => shell?.OpenEvent(link.Event, link.Circle.Id);
            var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu") };
            var wrong = new MenuItem { Header = "この人ではない（結び付けを外す）" };
            wrong.Click += (_, _) => _ = shell?.RejectEventAsync(link);
            menu.Items.Add(wrong);
            pill.ContextMenu = menu;
            Events.Children.Add(pill);
        }
        Show(Events, Events.Children.Count > 0);
    }

    private static void Show(UIElement element, bool isShown) => element.Visibility = isShown ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>大きい顔には、細かく読んだアイコンを使う（読むまでは、一覧と同じアイコン）。</summary>
    private async void ShowLargeFace()
    {
        Face.Picture = null;
        if (row is not { Data: not null } person || desk is null)
            return;
        var isOnScreen = SynchronizationContext.Current is DispatcherSynchronizationContext; // テスト（画面のスレッドでない）では、その場で読む
        var picture = isOnScreen ? await desk.LargeAvatarAsync(person, LargeFace) : desk.LargeAvatarAsync(person, LargeFace).GetAwaiter().GetResult();
        if (!ReferenceEquals(person, row))
            return;
        Face.Picture = picture;
        if (cover is null)
            FillBackdrop();
    }

    private void FillAccounts()
    {
        Accounts.Children.Clear();
        if (row is not { Data: { } c } person)
        {
            Show(Accounts, false);
            return;
        }
        Show(Accounts, true);
        foreach (var account in c.Accounts)
        {
            var name = CreatorDesk.NameOf(account);
            var button = new Button
            {
                Style = (Style)Resources["AccountButton"], Content = new AccountDot(account, desk!), ToolTip = $"{name}\nクリックで開く・右クリックでほかの操作",
            };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => desk?.OpenAccount(account);
            button.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (desk is not null)
                    desk.AccountMenuFor(person, account, button).IsOpen = true;
            };
            Accounts.Children.Add(button);
        }
        var add = new Button
        {
            Style = (Style)Resources["AccountButton"],
            ToolTip = c.Accounts.Count == 0 ? "作者のページの URL を足す（pixiv・X など）" : "アカウントを足す・直す",
            Content = AddMark((FontFamily)FindResource("IconFont")),
        };
        AutomationProperties.SetName(add, "アカウントを足す");
        add.Click += (_, _) => desk?.Edit(person);
        Accounts.Children.Add(add);
        FitAccounts();
    }

    /// <summary>「＋」の丸い印（即売会の詳しい欄でも使う）。</summary>
    internal static Grid AddMark(FontFamily icons) => new()
    {
        Children =
        {
            new Ellipse { Fill = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)) },
            new TextBlock { Text = "\uE710", FontFamily = icons, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        },
    };

    /// <summary>
    /// 右に置くときの、サイトの印の幅。8 個までは 1 段、多ければ同じくらいの数の段に分ける（「＋」だけが次の段に残らないように）。下に置くときは、幅いっぱい。
    /// </summary>
    private void FitAccounts()
    {
        var count = Math.Max(1, Accounts.Children.Count);
        var rows = (count + 7) / 8;
        Accounts.MaxWidth = place == SidePlace.Right ? (count + rows - 1) / rows * 46 : double.PositiveInfinity;
    }

    // ───────────── 作品の数と、地の絵 ─────────────

    private void FillWorks()
    {
        if (page is null)
            return;
        StatsText.Text = page.Count == 0 ? "手元の作品はまだありません"
            : $"{page.Count:N0}作品・{WorkRow.FormatSize(page.Bytes)}{(page.LastArrived is { } at ? $"・最後に届いたのは {ArtistRow.DayText(at.ToLocalTime())}" : "")}";
        if (!ReferenceEquals(cover, page.Backdrop))
            Watch(page.Backdrop);
        FillBackdrop();
    }

    private void Watch(WorkRow? next)
    {
        if (cover is not null)
            cover.PropertyChanged -= OnCoverChanged;
        cover = next;
        if (cover is not null)
            cover.PropertyChanged += OnCoverChanged;
    }

    private void OnCoverChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkRow.Thumbnail))
            FillBackdrop();
    }

    /// <summary>最後にぼかした絵（見出しを作り直しても、同じ絵ならぼかし直さない）。</summary>
    private static (ImageSource? Picture, ImageSource? Soft) softened;

    private void FillBackdrop()
    {
        var picture = cover is null ? Face.Picture ?? row?.Avatar // 作品がなければ、アイコンの色
            : cover.IsIconThumbnail ? null : cover.Thumbnail;
        if (picture is null)
        {
            if (cover is not null && Backdrop.Background is not null)
                return; // 読んだ絵を手放しただけ: 前の地のまま
            Backdrop.Background = null;
            Show(Shade, false);
            return;
        }
        if (!ReferenceEquals(softened.Picture, picture))
            softened = (picture, Soften(picture));
        Backdrop.Background = new ImageBrush(softened.Soft) { Stretch = Stretch.UniformToFill };
        Show(Shade, true);
    }

    /// <summary>小さくして一度だけぼかした絵（広げて見せるので、動かしながらぼかさなくてよい）。</summary>
    internal static RenderTargetBitmap Soften(ImageSource picture)
    {
        const int width = 240, height = 48, spread = 24;
        var visual = new DrawingVisual { Effect = new BlurEffect { Radius = 18, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality } };
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
            dc.DrawImage(picture, FaceMark.Cover(picture, new Rect(-spread, -spread, width + spread * 2, height + spread * 2))); // 縁が透けないように、ひとまわり大きく
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // ───────────── メディアの札と並べ方 ─────────────

    private void FillMedia()
    {
        MediaChips.Children.Clear();
        Bottom.Visibility = page is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed; // 作品がなければ、選ぶものも並べるものもない
        if (page is null)
            return;
        if (page.Media is [var only])
        {
            // 1 つだけなら選ぶものがない: 札にせず、文字だけ
            MediaChips.Children.Add(new TextBlock
            {
                Text = $"{only.Label} {only.Count:N0}", Height = 32, Margin = new Thickness(2, 0, 0, 8), Padding = new Thickness(0, 7, 0, 0), Foreground = (Brush)FindResource("SubtleTextBrush"),
            });
            return;
        }
        if (page.Media.Count > 0)
            Add("すべて", page.Count, null);
        foreach (var media in page.Media)
            Add(media.Label, media.Count, media.Label);

        void Add(string text, int count, string? label)
        {
            var chip = new Chip(text, $"{count:N0}") { IsOn = page.OpenMedia == label, Margin = new Thickness(0, 0, 8, 8) };
            chip.Click += (_, _) => shell?.ShowAuthorMedia(label);
            if (label is not null)
                chip.MouseRightButtonUp += (_, e) => OnMediaMenu(label, e);
            MediaChips.Children.Add(chip);
        }
    }

    /// <summary>メディアの札の右クリック: そのメディアの作品にまとめて行う操作（メディア別のカードと同じメニュー）。</summary>
    private void OnMediaMenu(string label, MouseButtonEventArgs e)
    {
        if (page is null || TryFindResource("CardMenu") is not ContextMenu menu)
            return;
        e.Handled = true;
        MediaChips.Tag = shell; // CardMenu は PlacementTarget.Tag（ShellViewModel）の操作を使う
        menu.PlacementTarget = MediaChips;
        menu.DataContext = new AuthorMediaCard(page.Name, label);
        menu.IsOpen = true;
    }

    private void FillSort() => SortText.Text = shell?.SortShortLabel;

    private void OnSort(object sender, RoutedEventArgs e)
    {
        if (TryFindResource("SortMenu") is not ContextMenu menu)
            return;
        menu.DataContext = shell;
        OpenBelow(menu, SortButton);
    }

    private static void OpenBelow(ContextMenu menu, FrameworkElement at)
    {
        menu.PlacementTarget = at;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ───────────── 操作 ─────────────

    private void OnBannerMenu(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // 一覧の背景のメニューを出さない
        if (row is not null && desk is not null)
            desk.MenuFor(row, Banner).IsOpen = true;
    }

    private void OnFavorite(object sender, RoutedEventArgs e)
    {
        if (row is not null)
            desk?.ToggleFavorite(row);
    }

    private void OnRegister(object sender, RoutedEventArgs e)
    {
        if (row is not null)
            desk?.Register(row);
    }

    private void OnCollect(object sender, RoutedEventArgs e)
    {
        if (row is null || desk is null)
            return;
        if (CreatorDesk.Collectable(row) is [var only])
            desk.Collect(row, only);
        else
            OpenBelow(desk.CollectMenuFor(row, CollectButton), CollectButton);
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (row is not null && desk is not null)
            OpenBelow(desk.PageMenuFor(row, MoreButton), MoreButton);
    }

    // ───────────── 幅 ─────────────

    /// <summary>右のまとまりの置き場所: 右／下に 1 段（印の右にボタン）／下に 2 段。</summary>
    private enum SidePlace { Right, Below, BelowInTwoLines }

    protected override Size MeasureOverride(Size constraint)
    {
        var next = SidePlace.Right;
        if (constraint.Width < Narrow)
        {
            Actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var oneLine = Accounts.Children.Count * 46 + 24 + Actions.DesiredSize.Width;
            next = oneLine <= constraint.Width - Body.Margin.Left - Body.Margin.Right ? SidePlace.Below : SidePlace.BelowInTwoLines;
        }
        if (next != place)
            Arrange(place = next);
        return base.MeasureOverride(constraint);
    }

    private void Arrange(SidePlace to)
    {
        var below = to != SidePlace.Right;
        var end = below ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Grid.SetRow(Side, below ? 1 : 0);
        Grid.SetColumn(Side, below ? 0 : 2);
        Grid.SetColumnSpan(Side, below ? 3 : 1);
        Side.Margin = new Thickness(0, below ? 14 : 0, 0, 0);
        (StatsText.HorizontalAlignment, Accounts.HorizontalAlignment) = (end, end);
        // 左に寄せるときは、丸の左のあきの分だけ戻す
        Accounts.Margin = below ? new Thickness(-8, 0, 0, 0) : new Thickness(0, 0, 0, 4);
        FitAccounts();
        var beside = to == SidePlace.Below;
        Grid.SetColumnSpan(Accounts, beside ? 1 : 2);
        Grid.SetRow(Actions, beside ? 1 : 2);
        Grid.SetColumn(Actions, beside ? 1 : 0);
        Grid.SetColumnSpan(Actions, beside ? 1 : 2);
        Actions.HorizontalAlignment = beside ? HorizontalAlignment.Right : end;
        Actions.Margin = new Thickness(0, beside ? 2 : 0, 0, 0);
        Face.Width = Face.Height = below ? 88 : 126;
    }
}

/// <summary>作者のアカウントの丸い印。サイトのアイコンがまだなければ、裏で取ってから差し替える（<see cref="SiteIconLoader"/>）。</summary>
internal sealed class AccountDot : FrameworkElement
{
    private static readonly Brush Ground = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x43, 0x43, 0x49)));
    private static readonly Pen Edge = SiteMark.FrozenPen(new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)), 1);

    private readonly string source;
    private ImageSource? icon;

    public AccountDot(AccountRef account, CreatorDesk? desk)
    {
        source = account.Source;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        desk?.LoadIcon(account, image =>
        {
            icon = image;
            InvalidateVisual();
        });
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (icon is null)
        {
            SiteMark.Draw(dc, source, default, size, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            return;
        }
        dc.DrawEllipse(Ground, Edge, new Point(size / 2, size / 2), size / 2 - 0.5, size / 2 - 0.5);
        var side = Math.Round(size * 0.54);
        dc.DrawImage(icon, new Rect(Math.Round((size - side) / 2), Math.Round((size - side) / 2), side, side));
    }
}
