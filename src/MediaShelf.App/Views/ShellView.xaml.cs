using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class ShellView : UserControl
{
    public ShellView()
    {
        InitializeComponent();
        ViewerListScroll.Attach(ViewerItemList); // サイドバーのメディアの一覧: 見ている作品が変わったら見えるようにする
        var version = typeof(ShellView).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        // ビルドメタデータ（+コミットハッシュ）は表示しない
        VersionText.Text = "v" + version.Split('+')[0];
        // 映像のウィンドウができたら、mpv に渡せるようにする
        VideoPlayer.VideoSurface.HandleCreated += handle =>
        {
            _videoWindow = handle;
            if (DataContext is ShellViewModel shell)
                shell.VideoWindow = handle;
        };
        VideoPlayer.FullScreenRequested += ToggleFullScreen;
        VideoPlayer.WorkMenuRequested += () => OpenViewedWorkMenu(VideoPlayer, overVideo: true); // v0.72.0
        InitHoverPreview();
        PrepareDateRail();
        ScreenTabBox.SelectionChanged += OnScreenTabSelected;
        // 窓のボタン（タブの帯の右上）: 最大化と元に戻すの絵を窓の状態に合わせる
        Loaded += (_, _) =>
        {
            HookDeviceChanges();
            if (Window.GetWindow(this) is not { } window)
                return;
            // 2026-11-24 ユーザー指摘「フォルダー上で Ctrl+X や C、V がきかない」: キーは窓で受ける。前はこの画面（ShellView）で受けていたので、
            // ダブルクリックでフォルダーに入るなどしてフォーカスのあった行が消え、フォーカスが窓に落ちると、カードを押してもキーが届かなかった
            window.PreviewKeyDown -= OnPreviewKeyDown;
            window.PreviewKeyDown += OnPreviewKeyDown;
            window.StateChanged -= OnWindowStateChanged;
            window.StateChanged += OnWindowStateChanged;
            // 2026-11-25: 集めるの画面を入れたまま窓を閉じると、サイトのブラウザ（子の窓）も一緒に壊れるので、閉じる前に外す（ほかの窓で出し直せる）
            window.Closing -= OnWindowClosingReleaseCollect;
            window.Closing += OnWindowClosingReleaseCollect;
            window.Closed -= OnWindowClosedReleaseCreators;
            window.Closed += OnWindowClosedReleaseCreators;
            OnWindowStateChanged(window, EventArgs.Empty);
            // 2026-12-16: お気に入り（エクスプローラーのピン留め）は、窓を出してから裏で読み、窓に戻るたびに読み直す
            window.Activated -= OnWindowActivated;
            window.Activated += OnWindowActivated;
            OnWindowActivated(window, EventArgs.Empty);
        };
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is ShellViewModel shell)
            {
                shell.PropertyChanged += OnShellChanged;
                shell.ClickPreviewRequested += OnClickPreview;
                shell.RevealItemRequested += OnRevealItem;
                shell.RailChanged += QueueDateRail;
                QueueDateRail();
                shell.BackupSectionRequested += ScrollToBackupSection;
                shell.SettingsSectionRequested += ShowSettingsSection;
                shell.ShortcutRequested += RunShortcut;
                shell.SitePageRequested += OpenSitePage;
                UpdateSortHeaders(shell);
                PlaceSidebarTrees(shell); // 2026-11-27: 閉じたまま起動したら、ツリーは画面の左
                PlaceTabs(shell);
                shell.VideoWindow = _videoWindow;
                // 2026-11-24: 新着の整理の「作者を登録…」は、集めるの作者の登録（X を探して入れる）を使う
                shell.AuthorRegistrar = (name, adult) => EnsureCollect(shell) is { } collect
                    ? collect.RegisterAuthorAsync(Window.GetWindow(this), name, adult) : Task.FromResult<string?>(null);
                if (shell.CollectPageName is { } collectPage)
                    ShowCollect(shell, collectPage);
                ShowArtists(shell);
                if (shell.IsCarePage || shell.IsCleanupPage)
                    ShowCare();
                if (shell.IsRemotePage)
                    ShowRemote();
                if (shell.IsComikePage)
                    ShowComike(shell);
                ShowCreate(shell);
                if (shell.IsSettingsPage)
                    ShowCollectSettings(shell);
                ApplySplitLayout(); // 2026-11-22: 画面を作る前にギャラリーと並べてビューアを開いていたとき
            }
        };
    }

    private nint _videoWindow;

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            _ = shell.RefreshPinnedAsync();
    }

    private void OnWindowClosingReleaseCollect(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!e.Cancel)
            ReleaseCollect();
    }

    /// <summary>窓を閉じたら、その窓の作者の一覧は読み直さない。</summary>
    private void OnWindowClosedReleaseCreators(object? sender, EventArgs e)
    {
        CloseCreate();
        (ArtistsHost.Content as MediaShelf.App.Collect.ArtistsPage)?.Close();
        (DataContext as ShellViewModel)?.Creators?.Close();
    }

    private System.Windows.Interop.HwndSource? _deviceSource;

    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevTypVolume = 2;

    /// <summary>
    /// 2026-11-20 フリーズ対策 #3: ドライブの抜き差し（WM_DEVICECHANGE のボリュームの追加・取り外し）を受けたら、ドライブを裏で読み直してもらう
    /// （ドライブの一覧・名前・空きは画面のスレッドで問い合わせず、裏で読んだ値を使うため）。
    /// </summary>
    private void HookDeviceChanges()
    {
        if (PresentationSource.FromVisual(this) is not System.Windows.Interop.HwndSource source || ReferenceEquals(source, _deviceSource))
            return;
        _deviceSource?.RemoveHook(OnDeviceMessage);
        _deviceSource = source;
        source.AddHook(OnDeviceMessage);
    }

    private nint OnDeviceMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // lParam は DEV_BROADCAST_HDR（dbch_size・dbch_devicetype・dbch_reserved）。ボリューム（ドライブ文字）の追加・取り外しだけを見る
        if (msg == WmDeviceChange && (wParam == DbtDeviceArrival || wParam == DbtDeviceRemoveComplete)
            && lParam != 0 && System.Runtime.InteropServices.Marshal.ReadInt32(lParam, 4) == DbtDevTypVolume
            && DataContext is ShellViewModel shell)
            shell.OnDrivesChanged();
        return 0;
    }

    /// <summary>バックアップの左のツリー・帯で選んだ節まで送る（2026-11-14）。今の状態なら一番上へ。</summary>
    private void ScrollToBackupSection(string section)
    {
        FrameworkElement? target = section switch
        {
            ShellViewModel.BackupInterruptedSection => InterruptedSection,
            ShellViewModel.BackupMirrorSection => MirrorSection,
            ShellViewModel.BackupProblemSection => MirrorProblemSection,
            _ => null,
        };
        // 2026-11-14 ユーザー指摘（組を押しても節の頭へ行くだけ）: ツリーで組を押したら、その組の行へ
        if (section.StartsWith(ShellViewModel.MirrorKeyPrefix, StringComparison.Ordinal) && DataContext is ShellViewModel shell
            && shell.MirrorIndexOf(section) is >= 0 and var index)
        {
            MirrorList.UpdateLayout();
            target = MirrorList.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement ?? MirrorSection;
        }
        if (target is null || !target.IsVisible)
        {
            BackupScroll.ScrollToTop();
            Flash(BackupStatusCard);
            return;
        }
        var top = target.TransformToAncestor(BackupColumn).Transform(new Point(0, 0)).Y;
        BackupScroll.ScrollToVerticalOffset(Math.Max(0, top - 8));
        Flash(target);
    }

    /// <summary>
    /// 送った先を一瞬薄くして戻す（2026-11-14 ユーザー指摘: 画面に収まっていると、ツリーを押しても何も起きないように見えた）。
    /// </summary>
    private static void Flash(UIElement element)
    {
        var blink = new System.Windows.Media.Animation.DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(600))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase(),
        };
        element.BeginAnimation(OpacityProperty, blink);
    }

    /// <summary>v0.60.0: 詳細（リスト）の見出しと並べ替えの対応。ここにない列（作者・タグなど）は押しても並べ替えない。</summary>
    private static readonly (string Header, Services.SortBy Sort)[] SortableColumns =
        [("種類", Services.SortBy.Kind), ("名前", Services.SortBy.Name), ("日付", Services.SortBy.Date), ("容量", Services.SortBy.Size)];

    /// <summary>
    /// 右上の「並べ替え」「グループ」「表示」のボタン: ボタンの Tag のメニューをボタンの下に出す
    /// （2026-11-27 ユーザー希望「並び替えとグループ化と表示で分けて」。前は 1 つのボタンで右クリックと同じメニューを出していた）。
    /// </summary>
    /// <summary>
    /// サイドバーの上の段（項目の一覧）は項目の高さで、区切り線はツールの最後の項目のすぐ下（2026-11-27 ユーザー希望
    /// 「区切り線はツールの重複のすぐ下においてほしい」）。窓が低いときだけ、下のツリーに 120 残して一覧をスクロールにする。
    /// </summary>
    private void OnSidebarSplitSizeChanged(object sender, SizeChangedEventArgs e) => FitSideNavList();

    private void FitSideNavList()
    {
        // 閉じている間は下の段がないので、一覧は高さいっぱい
        var collapsed = DataContext is ShellViewModel { IsSidebarCollapsed: true };
        SideNavList.MaxHeight = collapsed ? double.PositiveInfinity : Math.Max(100, SidebarSplit.ActualHeight - 130);
        FitTabs();
    }

    /// <summary>
    /// タブの並び（ScreenTabBox）を、サイドバーの下の段（縦）か、窓のいちばん上の帯（横）に置く（2026-12-16 ユーザー希望「画面の並べ方はこれ参考にして」）。
    /// 並びは 1 つだけで、選び・ドラッグ・右クリックはどちらでも同じ。
    /// </summary>
    private void PlaceTabs(ShellViewModel shell)
    {
        var (from, to) = shell.ShowSideTabs ? (TopTabHost, SideTabHost) : (SideTabHost, TopTabHost);
        if (ReferenceEquals(to.Child, ScreenTabBox))
            return;
        from.Child = null;
        to.Child = ScreenTabBox;
        FitTabs();
    }

    /// <summary>タブの並びの大きさの上限: 縦ならサイドバーの高さの 3 割（3 つ分は必ず出す）、横なら検索欄などを除いた帯の幅。</summary>
    private void FitTabs()
    {
        var side = ReferenceEquals(SideTabHost.Child, ScreenTabBox);
        ScreenTabBox.MaxHeight = side ? Math.Max(3, Math.Floor(Sidebar.ActualHeight * 0.3 / 34)) * 34 : double.PositiveInfinity;
        // 左のボタン（232）・＋ボタン（32）・窓のボタン（46×3）と、検索欄（240 と左右の空き 72）を残す
        ScreenTabBox.MaxWidth = side ? double.PositiveInfinity : Math.Max(0, ScreenTabStrip.ActualWidth - TopNav.Width - 32 - 46 * 3 - 240 - 72);
    }

    /// <summary>
    /// サイドバーの下の段のツリー（SidebarTrees）を、閉じている間は画面の左（InnerTreePane）、開いている間はサイドバーに置く
    /// （2026-11-27 ユーザー希望「フォルダは非表示になるので、内側にフォルダを表示する」）。ツリーは 1 つだけで、ドラッグで移す・スクロールの位置などはそのまま。
    /// </summary>
    private void PlaceSidebarTrees(ShellViewModel shell)
    {
        if (shell.IsSidebarCollapsed)
        {
            if (!ReferenceEquals(InnerTreePane.Child, SidebarTrees))
            {
                SidebarSplit.Children.Remove(SidebarTrees);
                InnerTreePane.Child = SidebarTrees;
            }
        }
        else if (!SidebarSplit.Children.Contains(SidebarTrees))
        {
            InnerTreePane.Child = null;
            SidebarSplit.Children.Add(SidebarTrees);
        }
        FitSideNavList();
    }

    private void OnTopMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } button || TryFindResource(key) is not ContextMenu menu)
            return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.DataContext = DataContext;
        menu.Closed += Reset;
        menu.IsOpen = true;

        // 閉じたら右クリックのときの出し方（マウスの位置）に戻す
        void Reset(object? s, RoutedEventArgs a)
        {
            menu.Closed -= Reset;
            menu.Placement = PlacementMode.MousePoint;
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
        }
    }

    /// <summary>列の見出しを押した: その列で並べ替える（同じ列なら向きを逆に）。</summary>
    private void OnGridHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } || DataContext is not ShellViewModel shell)
            return;
        var name = HeaderName(column);
        foreach (var (header, sort) in SortableColumns)
        {
            if (header == name)
                shell.SortByHeaderCommand.Execute(sort);
        }
    }

    private static string HeaderName(GridViewColumn column) => (column.Header as string ?? "").TrimEnd(' ', '▲', '▼');

    /// <summary>
    /// 2026-11-13: リスト表示の幅に合わせて、タイトルとタグの列を広げ縮めする（前は幅が決まっていて、1280 幅でも右端の「扱い」が切れ、
    /// 広い窓では右が空いていた）。ほかの列の幅はそのまま。残りを タイトル 2：タグ 1 で分ける（最小 160 / 80）。
    /// </summary>
    private void OnWorkListSizeChanged(object sender, SizeChangedEventArgs e) => FitListColumns();

    /// <summary>狭いときに隠す列（隠す順）と、隠す前の幅。</summary>
    private readonly Dictionary<GridViewColumn, double> _shownWidths = [];

    private GridViewColumn[] OptionalColumns => [HandlingColumn, StateColumn, AgeColumn, SizeColumn];

    private void FitListColumns()
    {
        if (WorkListView.ActualWidth <= 0)
            return;
        var optional = OptionalColumns;
        foreach (var column in optional.Where(c => c.Width > 0))
            _shownWidths[column] = WidthOf(column);
        var fixedWidth = WorkGrid.Columns.Where(c => c != TitleColumn && !optional.Contains(c)).Sum(WidthOf);
        var available = WorkListView.ActualWidth - fixedWidth - SystemParameters.VerticalScrollBarWidth - 16; // 行の左右の余白とスクロールバー
        // 2026-11-13: 1024 幅では「年齢区分」「扱い」が切れて横にスクロールした。タイトルが最小の幅をとれないときは、扱い・状態・年齢区分・容量の順に隠す
        var shown = optional.ToList();
        while (shown.Count > 0 && available - shown.Sum(Remembered) < 240)
            shown.RemoveAt(0);
        foreach (var column in optional)
            column.Width = shown.Contains(column) ? Remembered(column) : 0;
        var rest = available - shown.Sum(Remembered);
        TitleColumn.Width = Math.Max(160, Math.Floor(rest)); // 2026-11-27: タグの列をなくしたので、残りはすべて名前

        static double WidthOf(GridViewColumn column) => column.ActualWidth > 0 ? column.ActualWidth : column.Width;
        double Remembered(GridViewColumn column) => _shownWidths.TryGetValue(column, out var width) ? width : WidthOf(column);
    }

    /// <summary>並べ替えている列の見出しに ▲（昇順）／▼（降順）を付ける。</summary>
    private void UpdateSortHeaders(ShellViewModel shell)
    {
        foreach (var column in WorkGrid.Columns)
        {
            var name = HeaderName(column);
            var sorted = SortableColumns.Any(c => c.Header == name && c.Sort == shell.SortBy);
            column.Header = sorted ? $"{name} {(shell.SortDescending ? "▼" : "▲")}" : name;
        }
    }

    /// <summary>
    /// 集めるの画面（MediaPick の統合の段階3）。初めて開いたときに作る（サイトのブラウザを起動するので、使わない人には作らない）。
    /// 一度作ったら、ほかの画面へ移っても残す（ダウンロードを続け、サイトの表示も保つ）。
    /// 2026-11-25 ユーザー指摘「サイト、ダウンロードだとタブを分離できない」: アプリに 1 つだけ持ち（窓ごとには作らない）、サイト・ダウンロードを出す窓の
    /// CollectHost へ画面ごと移す（サイトのブラウザ〈WebView2 の子の窓〉も移る）。前に出していた窓には、移したことと「このウィンドウに出す」を出す。
    /// 作るときは、メインの窓の ShellViewModel を渡す（状態欄・作者別との行き来はメインの窓）。
    /// 窓のまとまり（ShellWindowGroup）に 1 つ持つ。まとまりのない画面（テスト・見本の画面）は画面ごとに持つ。
    /// </summary>
    private MediaShelf.App.Collect.CollectView? _ownCollect;

    private ShellView? _ownCollectHost;

    private ShellWindowGroup? CollectGroup => (DataContext as ShellViewModel)?.Group;

    private MediaShelf.App.Collect.CollectView? SharedCollect
    {
        get => CollectGroup is { } group ? group.CollectView as MediaShelf.App.Collect.CollectView : _ownCollect;
        set
        {
            if (CollectGroup is { } group)
                group.CollectView = value;
            else
                _ownCollect = value;
        }
    }

    /// <summary>集めるの画面を今入れている画面。</summary>
    private ShellView? SharedCollectHost
    {
        get => CollectGroup is { } group ? group.CollectViewHost as ShellView : _ownCollectHost;
        set
        {
            if (CollectGroup is { } group)
                group.CollectViewHost = value;
            else
                _ownCollectHost = value;
        }
    }

    private MediaShelf.App.Collect.CollectView? _collect => SharedCollect;

    private void ShowCollect(ShellViewModel shell, string page)
    {
        if (EnsureCollect(shell) is not { } collect)
            return;
        if (!ReferenceEquals(SharedCollectHost, this))
        {
            SharedCollectHost?.ReleaseCollect();
            CollectHost.Content = collect;
            SharedCollectHost = this;
            collect.PlaceParts(SiteAddressHost, ArrivalSearchHost, ArrivalToolsHost); // 2026-12-16: サイトの URL の欄・届いたものの検索欄は、この窓の最上段に
            shell.SiteBrowser = collect; // 最上段の ← → ⟳ を、サイトの画面で使う
        }
        if (shell.Group is { } group)
            group.CollectHolder = shell;
        collect.Show(page);
    }

    /// <summary>集めるの画面をこの画面から外す（ほかの窓へ移す・この窓を閉じる）。外した場所には、移したことと「このウィンドウに出す」を出す。</summary>
    private void ReleaseCollect()
    {
        if (!ReferenceEquals(SharedCollectHost, this))
            return;
        SharedCollectHost = null;
        if (DataContext is ShellViewModel shell)
        {
            shell.SiteBrowser = null;
            if (shell.Group is { } group && ReferenceEquals(group.CollectHolder, shell))
                group.CollectHolder = null;
        }
        CollectHost.Content = CollectElsewhere();
        _collect?.PlaceParts(null, null, null);
    }

    /// <summary>集めるの画面をほかの窓へ移したあと、この窓のサイト・ダウンロードのタブに出すもの。</summary>
    private FrameworkElement CollectElsewhere()
    {
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = "サイト・ダウンロードは、別のウィンドウに出しています。",
            FontSize = 14,
            Foreground = TryFindResource("MutedBrush") as Brush ?? Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        var button = new Button { Content = "このウィンドウに出す", Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        if (TryFindResource("PrimaryButton") is Style style)
            button.Style = style;
        button.Click += (_, _) =>
        {
            if (DataContext is ShellViewModel { CollectPageName: { } page } shell)
                ShowCollect(shell, page);
        };
        panel.Children.Add(button);
        return panel;
    }

    /// <summary>スマホから「集める」を使うとき（2026-12-17）。画面は切り替えず、まだ作っていなければ作る。</summary>
    internal MediaShelf.App.Collect.CollectView? CollectForPhone(ShellViewModel shell) => EnsureCollect(shell);

    private MediaShelf.App.Collect.CollectView? EnsureCollect(ShellViewModel shell)
    {
        if (SharedCollect is null)
        {
            var owner = shell.Group?.Main ?? shell;
            if (owner.DataDirectory.Length == 0)
                return null; // 見本の画面（データ領域なし）では作らない
            SharedCollect = new MediaShelf.App.Collect.CollectView(owner, owner.DataDirectory);
        }
        return SharedCollect;
    }

    /// <summary>「ツール › スマホから見る」のページ（2026-11-30）。初めて開いたときに作る（見えている間だけサーバーに問い合わせる）。</summary>
    private void ShowCare() => CareHost.Content ??= new CarePage(); // お手入れ（2026-12-16）

    /// <summary>行の「…」: その行の右クリックのメニューを、ボタンの下に出す。</summary>
    private void OnRowMenuClick(object sender, RoutedEventArgs e)
    {
        for (DependencyObject? at = sender as Button; at is not null; at = VisualTreeHelper.GetParent(at))
            if (at is FrameworkElement { ContextMenu: { } menu })
            {
                menu.PlacementTarget = (UIElement)sender;
                menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                menu.DataContext = (sender as FrameworkElement)?.DataContext;
                menu.IsOpen = true;
                return;
            }
    }

    private void ShowRemote()
    {
        if (RemoteHost.Content is not null)
            return;
        var page = new Remote.RemotePage();
        if (Remote.RemotePage.UseSampleForSnapshot)
            page.ShowSample();
        RemoteHost.Content = page;
    }

    /// <summary>
    /// 作者別（作者の棚。段階4）と、作者のページのサイドバーの一覧。集めるの記録を使うので、集めるの画面を作ってから出す。
    /// どちらも窓ごとに作り、初めて出すときに作る。
    /// </summary>
    private void ShowArtists(ShellViewModel shell)
    {
        if (!(shell.IsArtistsPage || shell.ShowAuthorParts) || EnsureCollect(shell)?.CreatorsOf(shell) is not { } creators)
            return;
        creators.Owner = () => Window.GetWindow(this);
        if (shell.IsArtistsPage && ArtistsHost.Content is null)
        {
            var page = new MediaShelf.App.Collect.ArtistsPage(shell, creators);
            page.PlaceParts(ArtistsSearchHost, ArtistsToolsHost); // 検索欄は最上段、3 つのアイコンはパンくずの右（ダウンロードと同じ置き方）
            ArtistsHost.Content = page;
        }
        if (shell.ShowAuthorParts && ArtistsSideHost.Content is null)
            ArtistsSideHost.Content = new MediaShelf.App.Collect.Creators.CreatorList(shell, creators);
        creators.Refresh();
    }

    /// <summary>
    /// 「ツール › コミケモード」（2026-12-15）。作者の登録とサイトのログインを集めると一緒に使うので、集めるの画面を作ってから出す。
    /// 集めるをまだ始めていなければ、その案内だけを出す。
    /// </summary>
    private void ShowComike(ShellViewModel shell)
    {
        if (ComikeHost.Content is not MediaShelf.App.Collect.ComikePage)
            ComikeHost.Content = EnsureCollect(shell)?.Comike as object ?? new TextBlock
            {
                Text = "コミケモードは、「集める › サイト」を始めると使えます。",
                FontSize = 14,
                Foreground = TryFindResource("SubtleTextBrush") as Brush ?? Brushes.Gray,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        (ComikeHost.Content as MediaShelf.App.Collect.ComikePage)?.PlaceParts(ComikeSearchHost, ComikeSideHost);
    }

    /// <summary>設定の「集める」の節。引き継いだあと、初めて設定を開いたときに作る（引き継ぐ前は案内だけ）。</summary>
    private void ShowCollectSettings(ShellViewModel shell)
    {
        if (CollectSettingsHost.Content is not null)
            return;
        if (shell.DataDirectory.Length == 0 || shell.IsDetachedWindow)
        {
            // 2026-11-23: 説明だけの空の節にしない（見本の画面・別のウィンドウでは設定を読み書きしない）
            CollectSettingsEmpty.Text = shell.IsDetachedWindow ? "集めるの設定は、最初のウィンドウの設定で変えられます。" : "この画面では集めるの設定を読み込んでいません。";
            CollectSettingsEmpty.Visibility = Visibility.Visible;
            return;
        }
        var panel = MediaShelf.App.Collect.CollectView.CreateSettings(shell, shell.DataDirectory, () => _collect?.RefreshFolders());
        if (panel is not null)
            // 2026-12-06: YouTube のログイン（ボット判定の対策）。集めるの「URL から保存」で Google のログインのページを開く
            panel.OpenInBrowser = url =>
            {
                shell.ShowNavPage(ShellViewModel.SitesLabel);
                _collect?.OpenInUrlPage(url);
            };
        CollectSettingsHost.Content = panel;
        CollectSettingsEmpty.Visibility = panel is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnShellChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not ShellViewModel shell)
            return;
        if (e.PropertyName is nameof(ShellViewModel.SortBy) or nameof(ShellViewModel.SortDescending))
            UpdateSortHeaders(shell);
        if (e.PropertyName is nameof(ShellViewModel.IsGridView) or nameof(ShellViewModel.IsMasonry) or nameof(ShellViewModel.IsPostView) or nameof(ShellViewModel.IsGalleryPage))
            QueueDateRail();
        if (e.PropertyName == nameof(ShellViewModel.IsSidebarCollapsed))
            PlaceSidebarTrees(shell); // 2026-11-27
        if (e.PropertyName == nameof(ShellViewModel.IsPaletteOpen))
            ShowPalette(shell);
        if (e.PropertyName == nameof(ShellViewModel.ShowSideTabs))
            PlaceTabs(shell);
        if (e.PropertyName == nameof(ShellViewModel.CollectPageName) && shell.CollectPageName is { } collectPage)
            ShowCollect(shell, collectPage);
        if (e.PropertyName is nameof(ShellViewModel.IsArtistsPage) or nameof(ShellViewModel.ShowAuthorParts))
            ShowArtists(shell);
        if (e.PropertyName == nameof(ShellViewModel.IsCarePage) && (shell.IsCarePage || shell.IsCleanupPage))
            ShowCare();
        if (e.PropertyName == nameof(ShellViewModel.IsRemotePage) && shell.IsRemotePage)
            ShowRemote();
        if (e.PropertyName == nameof(ShellViewModel.IsComikePage) && shell.IsComikePage)
            ShowComike(shell);
        if (e.PropertyName is nameof(ShellViewModel.CreatePageName) or nameof(ShellViewModel.Create))
            ShowCreate(shell);
        if (e.PropertyName is nameof(ShellViewModel.SettingsSection) or nameof(ShellViewModel.SettingsSearch))
            UpdateSettings(shell);
        if (e.PropertyName == nameof(ShellViewModel.IsVideoOpen))
            UpdateVideoArea();
        if (e.PropertyName is nameof(ShellViewModel.IsSplitShown) or nameof(ShellViewModel.SplitRatio))
            ApplySplitLayout();
        if (e.PropertyName == nameof(ShellViewModel.DuplicatePageText))
            Built<ScrollViewer>(DuplicatesHost, "DuplicateScroll")?.ScrollToTop(); // v1.12.0: ページを替えたら上から見る
        if (e.PropertyName == nameof(ShellViewModel.HoverPreview))
            OnHoverPreviewChanged(shell);
        if (!IsFullScreen)
            return;
        if (e.PropertyName is nameof(ShellViewModel.IsViewerOpen) or nameof(ShellViewModel.IsVideoOpen) or nameof(ShellViewModel.IsViewedHolding)
            && !shell.IsMediaListVisible)
        {
            // 次の話・次の作品へ移るときは閉じてすぐ開くので、少し待ってもまだ閉じていたら戻す（全画面のまま次へ進む。v0.28.0）
            Dispatcher.BeginInvoke(() =>
            {
                if (IsFullScreen && !shell.IsMediaListVisible)
                    ToggleFullScreen();
            }, System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// エクスプローラーと同じキー操作（文字入力中は除く）。
    /// F2: 名前の変更 / Delete: ごみ箱へ（複数選択中はまとめて） / フォルダー画面では Alt+← 戻る・Alt+→ 進む・Alt+↑ と Backspace 上へ。
    /// カード表示・段組みでは、矢印などで選び、Enter で開く（ShellView.GalleryKeys.cs）。
    /// </summary>
    internal void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not ShellViewModel shell)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var pressed = new KeyChord(Keyboard.Modifiers, key);
        if (shell.TakeRecordedKey(pressed)) // 設定の「キーボード」で、新しいキーを待っている
        {
            e.Handled = true;
            return;
        }
        // 割り当てを変えたので何もしないキーは、ふつうのキーとして先へ流す
        if (shell.KeyMap.Translate(pressed) is { } keys && HandleKey(shell, pressed, keys, e.IsRepeat, Keyboard.FocusedElement is TextBoxBase))
            e.Handled = true;
    }

    /// <summary>
    /// キーの操作を行う（行ったら true）。pressed は押したキー（ビューア・プレイヤーの中のキー）、(modifiers, key) は割り当て（KeyMap）を通して決まったキーに読み替えたもの。
    /// </summary>
    private bool HandleKey(ShellViewModel shell, KeyChord pressed, KeyChord mapped, bool isRepeat, bool typing)
    {
        var (modifiers, key) = mapped;
        if (shell.Player is { } player && OnMediaKey(shell, player, pressed.Key))
            return true;
        if (shell.IsViewedHolding)
            return true; // 名前を変えている間: 後ろの一覧を操作しない
        // 2026-11-22: ギャラリーと並べていて最後に左のギャラリーを押したときは、キーは左のギャラリーに効かせる（ふだんの一覧と同じ）
        var galleryKeys = shell.IsGalleryActive;
        if (shell.IsMediaListVisible && !galleryKeys)
        {
            if (typing)
                return false; // 帯の「入れる先を探す」に入力中
            if (OnViewedOrganizeKey(shell, key, modifiers, isRepeat))
                return true;
        }
        if (shell.IsVideoFull && shell.Player is { } video && !galleryKeys)
        {
            OnPlayerKey(shell, video, pressed.Key);
            return true; // 動画だけのときは一覧を操作しない
        }
        // v0.71.0: 画面のタブ。Ctrl+T 新しいタブ・Ctrl+W 閉じる・Ctrl+Tab 次・Ctrl+Shift+Tab 前（文字を入力中でも、2026-11-12 からビューアを出しているときも効かせる）
        ICommand? tabCommand = (modifiers, key) switch
        {
            (ModifierKeys.Control, Key.T) => shell.OpenPaletteCommand, // 2026-12-16: 開くものを選ぶ窓（前はすぐホーム）
            (ModifierKeys.Control, Key.W) => shell.CloseTabCommand,
            (ModifierKeys.Control, Key.Tab) => shell.NextTabCommand,
            (ModifierKeys.Control | ModifierKeys.Shift, Key.Tab) => shell.PreviousTabCommand,
            (ModifierKeys.Control, Key.B) => shell.ToggleSidebarCommand, // 2026-11-13: サイドバーを閉じる・開く
            (ModifierKeys.None, Key.F1) => shell.ShowShortcutsCommand, // 2026-12-16: 設定の「キーボード」
            _ => null,
        };
        if (tabCommand is not null)
        {
            tabCommand.Execute(null);
            return true;
        }
        // 2026-12-16: 操作を探す（Ctrl+Shift+P）・場所を入力して開く（Ctrl+L。Alt+D でも。サイトの画面では URL の欄）
        if ((modifiers, key) is (ModifierKeys.Control | ModifierKeys.Shift, Key.P))
        {
            shell.ShowPalette(">", inPlace: true);
            return true;
        }
        if ((modifiers, key) is (ModifierKeys.Control, Key.L) or (ModifierKeys.Alt, Key.D))
        {
            if (shell.ShowSiteAddress)
                _collect?.FocusAddress();
            else
                shell.ShowPathPalette();
            return true;
        }
        if (shell.Viewer is { } viewer && !galleryKeys)
        {
            OnViewerKey(shell, viewer, pressed.Key);
            return true; // ビューアを出しているときは一覧を操作しない
        }
        if (galleryKeys && key == Key.Escape && modifiers == ModifierKeys.None && !typing)
        {
            // 並べた左のギャラリーで Esc: 右で押したのと同じく、ビューア・動画を閉じる
            (shell.IsVideoFull ? shell.ClosePlayerCommand : shell.CloseViewerCommand).Execute(null);
            return true;
        }
        if (shell.IsContentsOpen)
        {
            // 中身の画面: Esc で閉じる。ほかのキー（↑↓・Enter）は木の操作に使い、一覧の F2 / Delete などは効かせない
            if (key != Key.Escape)
                return false;
            shell.CloseContentsCommand.Execute(null);
            return true;
        }
        // v0.60.0: Ctrl+F で、その画面の検索欄へ
        if (key == Key.F && modifiers == ModifierKeys.Control && FocusSearch(shell))
            return true;
        var folder = shell.IsFolderMode;
        // 2026-11-24 ユーザー指摘「フォルダー上で Ctrl+X や C、V がきかない」: 左のツリーで選んだフォルダーの切り取り・コピー（貼り付けは、開いているそのフォルダーへ）
        if (folder && !typing && !isRepeat && modifiers == ModifierKeys.Control && key is Key.X or Key.C
            && DiskTreeView.IsKeyboardFocusWithin && DiskTreeView.SelectedItem is SideTreeNode { FolderPath: { } treeFolder })
        {
            shell.CopyFolderToClipboard(treeFolder, key == Key.X);
            return true;
        }
        // 2026-12-16: Space で、選んだ項目を開かずに大きく見る（もう一度 Space か Esc で閉じる）。ボタンなど、Space を自分で使う部品の上では効かせない
        if (!typing && modifiers == ModifierKeys.None && (key == Key.Escape && shell.IsQuickLook
            || key == Key.Space && (shell.IsQuickLook || IsForGallery(Keyboard.FocusedElement, enter: true) || WorkListView.IsKeyboardFocusWithin)))
        {
            if (isRepeat || shell.ToggleQuickLook())
                return true;
        }
        if (key == Key.Enter && shell.IsQuickLook)
            shell.HideHoverPreview(); // このあと、いつものとおり開く
        var inbox = shell.IsInboxPage && !typing && shell.SelectedWork is not null;
        ICommand? command = (modifiers, key) switch
        {
            // 受信箱（§5.10）: T タグ（Del ごみ箱へは下の共通の操作。完全削除は 2026-11-23 になくした）。
            // v0.79.0: K 残す・→ 次へ・1〜9 の移動先はなくした（入れる先はボタンか右クリックで選ぶ。番号は付けない）。R 年齢区分は v0.80.0 で戻した
            (ModifierKeys.None, Key.T) when inbox => shell.EditTagsCommand,
            (ModifierKeys.None, Key.R) when inbox => shell.ChooseAgeRatingCommand,
            // サイトの画面（2026-12-16）: 開いているページの戻る・進む・読み直す
            (ModifierKeys.Alt, Key.Left) when shell.ShowSiteAddress => shell.PageBackCommand,
            (ModifierKeys.Alt, Key.Right) when shell.ShowSiteAddress => shell.PageForwardCommand,
            (ModifierKeys.None, Key.F5) when shell.ShowSiteAddress => shell.PageReloadCommand,
            (ModifierKeys.Alt, Key.Left) when folder => shell.GoBackCommand,
            (ModifierKeys.Alt, Key.Right) when folder => shell.GoForwardCommand,
            (ModifierKeys.Alt, Key.Up) when folder => shell.GoUpCommand,
            (ModifierKeys.None, Key.Back) when folder && !typing => shell.GoUpCommand,
            // v0.58.0: 「フォルダーにまとめる」でグループに入っているときは、グループの一覧へ戻る
            (ModifierKeys.Alt, Key.Left or Key.Up) when shell.IsInGroup || shell.IsAuthorView || shell.IsTagView => shell.CloseGroupCommand,
            (ModifierKeys.None, Key.Back) when (shell.IsInGroup || shell.IsAuthorView || shell.IsTagView) && !typing => shell.CloseGroupCommand,
            (ModifierKeys.Alt, Key.Left or Key.Up) when shell.IsTagsPage => shell.PageUpCommand, // 2026-12-16: タグの一覧から、設定の「タグ」へ
            (ModifierKeys.None, Key.Back) when shell.IsTagsPage && !typing => shell.PageUpCommand,
            // 2026-11-13: フォルダー画面のファイルは、エクスプローラーから開いたファイルと同じ操作
            (ModifierKeys.None, Key.F5) when folder => shell.ReloadFolderCommand,
            // 2026-11-22: 2 つ以上選んでいれば、名前をまとめて変更（置換・連番）
            (ModifierKeys.None, Key.F2) when !typing && shell.IsGalleryPage && shell.IsMultiSelected => shell.BulkRenameCommand,
            (ModifierKeys.None, Key.F2) when folder && !typing && shell.IsDiskSingle => new ParameterCommand(shell.DiskFileActionCommand, "rename"),
            // 2026-11-22 ユーザー希望「フォルダー画面でフォルダーを削除できるようにしてほしい」
            (ModifierKeys.None, Key.Delete) when folder && !typing && shell.HasDiskFolderSelection => shell.DeleteSelectedFoldersCommand,
            (ModifierKeys.None, Key.Delete) when folder && !typing && shell.IsDiskSingle | shell.IsMultiSelected => new ParameterCommand(shell.DiskFileActionCommand, "delete"),
            (ModifierKeys.None, Key.F2) when !folder && !typing && shell.SelectedWork is not null => shell.RenameCommand,
            (ModifierKeys.None, Key.Delete) when !folder && !typing && shell.SelectedWork is not null => shell.DeleteCommand,
            // 2026-11-24 ユーザー指摘「新着を整理で削除できない」: グループのカード（メディア・作者・フォルダー）を選んで Delete を押すと、中の作品をごみ箱へ
            (ModifierKeys.None, Key.Delete) when !folder && !typing && !isRepeat && shell.SelectedItem is GroupCard => shell.DeleteSelectedGroupsCommand,
            (ModifierKeys.Control, Key.A) when !typing && shell.IsGalleryPage => shell.SelectAllCommand,
            // 2026-11-22: 切り取り・コピー・貼り付け・新しいフォルダー（エクスプローラーと同じキー）
            (ModifierKeys.Control, Key.X) when !typing && shell.IsGalleryPage && !isRepeat => new ParameterCommand(shell.CopyToClipboardCommand, "cut"),
            (ModifierKeys.Control, Key.C) when !typing && shell.IsGalleryPage && !isRepeat => new ParameterCommand(shell.CopyToClipboardCommand, "copy"),
            (ModifierKeys.Control | ModifierKeys.Shift, Key.C) when !typing && shell.IsGalleryPage && !isRepeat => shell.CopySelectedPathsCommand,
            (ModifierKeys.Alt, Key.Enter) when !typing && shell.IsGalleryPage && !isRepeat => shell.ShowSelectedPropertiesCommand,
            (ModifierKeys.Control, Key.V) when !typing && shell.IsGalleryPage && !isRepeat => shell.PasteFromClipboardCommand,
            (ModifierKeys.Control | ModifierKeys.Shift, Key.N) when !typing && (folder || shell.CanCreateFolder) && !isRepeat => shell.NewFolderCommand, // 2026-11-23: フォルダーの階層でも
            // 2026-11-22: 詳細ペイン（エクスプローラーと同じ Alt+Shift+P）
            (ModifierKeys.Alt | ModifierKeys.Shift, Key.P) when shell.IsGalleryPage => shell.ToggleDetailsPaneCommand,
            // 2026-11-22 の★評価（Ctrl+0〜5）は、2026-11-27 ユーザー希望「評価と色ラベルの概念はいらないです」でなくした
            // 2026-11-20 ユーザー指摘「削除の取り消しができない」: エクスプローラーと同じ Ctrl+Z で、ごみ箱へ移した・移した操作を戻す（入力中は文字の取り消し）
            (ModifierKeys.Control, Key.Z) when !typing && !isRepeat => shell.UndoCommand,
            _ => null,
        };
        if (command is not null && !command.CanExecute(null) && key == Key.Delete && shell.IsScanning)
        {
            // 2026-11-24 ユーザー指摘「新着を整理で削除できない」: 走査中は削除を止めている。前は何も言わなかった
            shell.StatusText = "走査中は削除できません。走査が終わってからもう一度押してください（右上の「中止」で走査を止められます）";
            return true;
        }
        if (command is null)
            return OnGalleryKey(shell, key, modifiers, isRepeat); // 2026-12-15: 矢印・Enter でカードを選ぶ・開く
        if (!command.CanExecute(null))
            return false;
        command.Execute(null);
        return true;
    }

    /// <summary>「入れる先」のメニューを開いたとき: 中のフォルダーを裏で読む（v0.79.0）。</summary>
    /// <summary>フォルダー・作者・タグのカードのメニュー（CardMenu）を開いた: カードの中の作品を相手に決める（2026-11-13）。</summary>
    private void OnCardMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { DataContext: { } card } menu && DataContext is ShellViewModel shell)
        {
            _openedCards.AddOrUpdate(menu, card);
            shell.PrepareCardMenu(card);
        }
    }

    /// <summary>
    /// カードのメニューを開いたときの相手（閉じたときに忘れる相手）。閉じるまでに一覧が作り直されるとメニューの DataContext が変わるので、
    /// 閉じたときの DataContext ではなく開いたときの相手で忘れる（2026-12-01 ユーザー指摘: 前に右クリックしたカードの作品が残り、
    /// あとで作品の右クリックの「入れる先」を選ぶと、選んだ作品ではなくその作品が移った）。
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ContextMenu, object> _openedCards = new();

    /// <summary>作品の右クリックのメニューを開いた: カードのメニューの相手が残っていても使わない（相手は選んでいる作品）。</summary>
    private void OnWorkMenuOpened(object sender, RoutedEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            shell.ForgetCardMenu();
    }

    /// <summary>左のツリーの作者・タグの行の右クリック: カードと同じメニュー（2026-11-13 ユーザー希望「作者別とタグ別でも出るようにしてよ」）。</summary>
    private void OnSideTreeItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || sender is not TreeViewItem { DataContext: SideTreeNode node } item || DataContext is not ShellViewModel shell
            || shell.CardForTreeNode(node) is not { } card || TryFindResource("CardMenu") is not ContextMenu menu)
            return;
        e.Handled = true; // 入れ子の行（外側の行）では開かない
        item.Tag = shell; // CardMenu は PlacementTarget.Tag（ShellViewModel）の操作を使う
        menu.PlacementTarget = item;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.DataContext = card;
        menu.IsOpen = true;
    }

    /// <summary>閉じた: 項目の実行（閉じたあとに動く）が済んでから、相手を忘れる。</summary>
    private void OnCardMenuClosed(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu && _openedCards.TryGetValue(menu, out var card) && DataContext is ShellViewModel shell)
        {
            _openedCards.Remove(menu);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => shell.EndCardMenu(card));
        }
    }

    private void DestinationSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem item)
            ShellViewModel.OpenDestinationSubmenu(item);
    }

    /// <summary>受信箱の帯の入れる先のボタンの右クリック: 中のフォルダーを選ぶメニューを、その入れる先で開く。</summary>
    /// <summary>受信箱の帯の「動画 ▾」（v0.81.0）: 押すと、そのメディアのフォルダーのメニューを下に出す（右クリックでも出る）。</summary>
    private void DestinationGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>
    /// ビューア・動画の画面のまま整理するキー（2026-11-08）: Delete ごみ箱へ・F2 名前の変更・T タグ・Ctrl+A 左の一覧をすべて選ぶ・Esc 選択を解除・
    /// Ctrl+Z 元に戻す（2026-11-20）。相手は下の帯と同じ（左の一覧で選んだ作品、なければ見ている作品）。押しっぱなしで続けて消さない・戻さない。
    /// </summary>
    private static bool OnViewedOrganizeKey(ShellViewModel shell, Key key, ModifierKeys modifiers, bool isRepeat)
    {
        (ICommand Command, object? Parameter)? action = (modifiers, key) switch
        {
            (ModifierKeys.None, Key.Escape) when shell.HasPicks => (shell.ClearPicksCommand, null),
            (ModifierKeys.Control, Key.A) => (shell.PickAllCommand, null),
            (ModifierKeys.Control, Key.Z) when !isRepeat => (shell.UndoCommand, null),
            (ModifierKeys.None, Key.Delete) when !isRepeat => (shell.WorkActionCommand, "delete"),
            (ModifierKeys.None, Key.F2) when !isRepeat && (shell.IsActionSingle || shell.IsLooseSingle) => (shell.WorkActionCommand, "rename"),
            (ModifierKeys.None, Key.T) when !isRepeat => (shell.WorkActionCommand, "tags"),
            // ライブラリの外のファイル（v1.14.0）: エクスプローラーと同じ Alt+Enter プロパティ・Ctrl+Shift+C パスのコピー
            (ModifierKeys.Alt, Key.Enter) when !isRepeat && shell.IsLooseSingle => (shell.WorkActionCommand, "properties"),
            (ModifierKeys.Control | ModifierKeys.Shift, Key.C) when !isRepeat && shell.IsLooseAction => (shell.WorkActionCommand, "copy-path"),
            _ => null,
        };
        if (action is not { } chosen)
            return false;
        chosen.Command.Execute(chosen.Parameter);
        return true;
    }

    /// <summary>
    /// ビューアのキー操作。←/→ は綴じ方向に合わせて送る（右綴じでは ← が次）、Ctrl+←/→ は前後の巻。
    /// Space・PageDown・↓ で次、PageUp・↑・Backspace で前、Home/End で最初/最後、Ctrl+ホイール・Ctrl+＋/－で拡大縮小、
    /// Ctrl+0 で画面に合わせる、R で回転、S でスライドショー、B でしおり（マンガ）、I で情報の欄、1〜5 で★（0 で外す）、F11 で全画面、Esc で全画面を戻す／閉じる。
    /// </summary>
    private void OnViewerKey(ShellViewModel shell, ViewerViewModel viewer, Key key)
    {
        if (OnRatingKey(shell, key))
            return;
        var command = key switch
        {
            Key.Escape when IsFullScreen => null,
            Key.Escape => shell.CloseViewerCommand,
            Key.I when Keyboard.Modifiers == ModifierKeys.None => shell.ToggleWorkInfoCommand, // v0.67.0: 情報の欄
            _ => ViewerCommand(viewer, key),
        };
        if (key == Key.F11 || (key == Key.Escape && IsFullScreen))
            ToggleFullScreen();
        else
            command?.Execute(null);
    }

    /// <summary>見ている作品に★を付けるキー（1〜6。0 で外す。2026-12-16）。Ctrl+0 は「画面に合わせる」なので、ほかのキーと一緒のときは効かせない。</summary>
    private static bool OnRatingKey(ShellViewModel shell, Key key)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || RatingOf(key) is not { } rating)
            return false;
        _ = shell.RateViewedAsync(rating);
        return true;
    }

    internal static int? RatingOf(Key key) => key switch
    {
        >= Key.D0 and <= Key.D6 => key - Key.D0,
        >= Key.NumPad0 and <= Key.NumPad6 => key - Key.NumPad0,
        _ => null,
    };

    /// <summary>ページ送り・拡大縮小・回転のキー（ビューアだけ・並べて表示で共通）。</summary>
    private static ICommand? ViewerCommand(ViewerViewModel viewer, Key key)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        return key switch
        {
            Key.Left when ctrl => viewer.VolumeLeftCommand,
            Key.Right when ctrl => viewer.VolumeRightCommand,
            Key.Left => viewer.LeftCommand,
            Key.Right => viewer.RightCommand,
            Key.Space or Key.PageDown or Key.Down => viewer.NextCommand,
            Key.PageUp or Key.Up or Key.Back => viewer.PreviousCommand,
            Key.Home => viewer.FirstCommand,
            Key.End => viewer.LastCommand,
            Key.D0 or Key.NumPad0 when ctrl => viewer.ResetZoomCommand,
            Key.OemPlus or Key.Add when ctrl => viewer.ZoomInCommand,
            Key.OemMinus or Key.Subtract when ctrl => viewer.ZoomOutCommand,
            Key.R => viewer.RotateCommand,
            Key.S when !ctrl => viewer.ToggleSlideshowCommand,
            Key.B when !ctrl => viewer.ToggleBookmarkCommand,
            _ => null,
        };
    }

    /// <summary>キーボードのメディアキー（再生/一時停止・次・前・停止）。どの画面でも再生中のものを操作する。</summary>
    private static bool OnMediaKey(ShellViewModel shell, PlayerViewModel player, Key key)
    {
        ICommand? command = key switch
        {
            Key.MediaPlayPause => player.TogglePauseCommand,
            Key.MediaNextTrack => player.NextItemCommand,
            Key.MediaPreviousTrack => player.PreviousItemCommand,
            Key.MediaStop => shell.ClosePlayerCommand,
            _ => null,
        };
        command?.Execute(null);
        return command is not null;
    }

    /// <summary>
    /// 動画のプレイヤーのキー操作。Space・K で再生/一時停止、←/→ で 10 秒戻る/進む、↑/↓ で音量、M で消音、
    /// [ / ] で速度、PageUp/PageDown でチャプター、I で情報の欄、1〜5 で★（0 で外す）、Ctrl+←/→ で前後の作品、F・F11 で全画面、Esc で全画面を戻す／閉じる。
    /// </summary>
    private void OnPlayerKey(ShellViewModel shell, PlayerViewModel player, Key key)
    {
        if (OnRatingKey(shell, key))
            return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        ICommand? command = key switch
        {
            Key.Escape when IsFullScreen => null,
            Key.Escape => shell.ClosePlayerCommand,
            Key.Space or Key.K => player.TogglePauseCommand,
            Key.Left when ctrl => player.PreviousWorkCommand,
            Key.Right when ctrl => player.NextWorkCommand,
            Key.Left => player.SeekBackwardCommand,
            Key.Right => player.SeekForwardCommand,
            Key.Up => player.VolumeUpCommand,
            Key.Down => player.VolumeDownCommand,
            Key.M => player.ToggleMuteCommand,
            Key.I when !ctrl => shell.ToggleWorkInfoCommand, // v0.67.0: 情報の欄
            Key.OemOpenBrackets => player.SlowerCommand,
            Key.OemCloseBrackets => player.FasterCommand,
            Key.PageUp => player.PreviousChapterCommand,
            Key.PageDown => player.NextChapterCommand,
            _ => null,
        };
        if (key is Key.F11 or Key.F || (key == Key.Escape && IsFullScreen))
            ToggleFullScreen();
        else
            command?.Execute(null);
    }

    /// <summary>
    /// 動画のプレイヤーの位置（v0.27.0）。サイドバーを残して重ね、全画面ならすべてを覆う。
    /// 映像のウィンドウ（HwndHost）は親を変えると作り直されるので、プレイヤーは動かさずに位置と大きさだけを変える。
    /// </summary>
    private void UpdateVideoArea()
    {
        VideoPlayer.ClearValue(WidthProperty);
        VideoPlayer.ClearValue(HeightProperty);
        VideoPlayer.ClearValue(HorizontalAlignmentProperty);
        VideoPlayer.ClearValue(VerticalAlignmentProperty);
        VideoPlayer.Margin = default;
        ApplySplitLayout();
    }

    /// <summary>並べたときの左のギャラリー・右のビューアのいちばん狭い幅。</summary>
    private const double MinSplitGalleryWidth = 280;
    private const double MinSplitViewerWidth = 320;

    /// <summary>
    /// ギャラリーと並べる（2026-11-22）: 並べているときは、右の列（ViewerColumn）にビューア・動画・名前の変更の幕を移し、左の列（一覧）との間に区切りを出す。
    /// 幅は割合（SplitRatio）で決め、窓の大きさを変えても割合を保つ。全画面ではビューアがすべてを覆う（並べない）。
    /// 動画の映像のウィンドウ（HwndHost）は親を変えると作り直されるので、同じ Grid の中で列だけを変える。
    /// </summary>
    private void ApplySplitLayout()
    {
        var shell = DataContext as ShellViewModel;
        var split = shell is { IsSplitShown: true } && !_viewerFullScreen;
        var ratio = ShellViewModel.ClampSplitRatio(shell?.SplitRatio ?? ShellViewModel.DefaultSplitRatio);
        MainColumn.Width = new GridLength(split ? 1 - ratio : 1, GridUnitType.Star);
        MainColumn.MinWidth = split ? MinSplitGalleryWidth : 0;
        SplitterColumn.Width = new GridLength(split ? 8 : 0);
        ViewerColumn.Width = split ? new GridLength(ratio, GridUnitType.Star) : new GridLength(0);
        ViewerColumn.MinWidth = split ? MinSplitViewerWidth : 0;
        var (column, span) = _viewerFullScreen ? (0, 4) : split ? (3, 1) : (1, 1);
        foreach (var element in new FrameworkElement[] { Viewer, VideoPlayer, ViewedCurtain })
        {
            Grid.SetColumn(element, column);
            Grid.SetColumnSpan(element, span);
        }
    }

    /// <summary>区切りをドラッグし終えた: 右のビューアの幅の割合を覚える（星の値を割合に戻す）。</summary>
    private void OnSplitDividerDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (DataContext is not ShellViewModel shell)
            return;
        var gallery = MainColumn.ActualWidth;
        var viewer = ViewerColumn.ActualWidth;
        if (gallery + viewer > 0)
            shell.SplitRatio = ShellViewModel.ClampSplitRatio(viewer / (gallery + viewer));
        ApplySplitLayout();
    }

    /// <summary>ギャラリーと並べているとき、押した側（左のギャラリーか、右のビューア・サイドバーか）を覚える（キーをそちらに効かせる）。</summary>
    private void TrackSplitSide(ShellViewModel shell, DependencyObject source)
    {
        if (IsWithin(source, MainContent))
            shell.SetGalleryActive(true);
        else if (IsWithin(source, Viewer) || IsWithin(source, VideoPlayer) || IsWithin(source, Sidebar))
            shell.SetGalleryActive(false);
    }

    private static bool IsWithin(DependencyObject? node, DependencyObject area)
    {
        for (; node is not null; node = ParentOf(node))
            if (ReferenceEquals(node, area))
                return true;
        return false;
    }

    private WindowState _restoreState;
    private WindowStyle _restoreStyle;

    private bool IsFullScreen => Window.GetWindow(this) is { WindowStyle: WindowStyle.None, WindowState: WindowState.Maximized };

    private void ToggleFullScreen()
    {
        if (Window.GetWindow(this) is not { } window)
            return;
        if (IsFullScreen)
        {
            window.WindowStyle = _restoreStyle;
            window.WindowState = _restoreState;
            SetViewerArea(fullScreen: false);
            return;
        }
        SetViewerArea(fullScreen: true);
        (_restoreState, _restoreStyle) = (window.WindowState, window.WindowStyle);
        window.WindowStyle = WindowStyle.None;
        // 最大化したままでは枠なしにしても作業領域のままなので、いったん戻してから最大化する
        window.WindowState = WindowState.Normal;
        window.WindowState = WindowState.Maximized;
    }

    /// <summary>マウスの戻る・進むボタン（フォルダー画面とサイトの画面）。</summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ShellViewModel { IsSplitShown: true } split && e.OriginalSource is DependencyObject pressed)
            TrackSplitSide(split, pressed); // 2026-11-22: ギャラリーと並べているとき、キーは押した側に効かせる
        if (e.ChangedButton == MouseButton.Middle && DataContext is ShellViewModel tabs && OnMiddleClick(tabs, e.OriginalSource as DependencyObject))
        {
            e.Handled = true;
            return;
        }
        if (DataContext is not ShellViewModel shell || !(shell.IsFolderMode || shell.ShowSiteAddress))
            return;
        ICommand? command = (e.ChangedButton, shell.ShowSiteAddress) switch
        {
            (MouseButton.XButton1, true) => shell.PageBackCommand,
            (MouseButton.XButton2, true) => shell.PageForwardCommand,
            (MouseButton.XButton1, _) => shell.GoBackCommand,
            (MouseButton.XButton2, _) => shell.GoForwardCommand,
            _ => null,
        };
        if (command is null)
            return;
        e.Handled = true;
        command.Execute(null);
    }

    /// <summary>
    /// 中クリック（v0.71.0。ブラウザーと同じ）: 画面のタブは閉じる、左の一覧の項目・フォルダー・グループのカードは新しいタブで開く。
    /// クリックした場所から上へたどり、最初に見つかった対象で決める。
    /// </summary>
    private static bool OnMiddleClick(ShellViewModel shell, DependencyObject? source)
    {
        for (var node = source; node is not null; node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is not FrameworkElement { DataContext: { } context })
                continue;
            switch (context)
            {
                case ScreenTab tab:
                    shell.CloseTabCommand.Execute(tab);
                    return true;
                case NavItem nav:
                    shell.OpenNavInNewTabCommand.Execute(nav);
                    return true;
                case FolderItem or GroupCard:
                case WorkRow { OpensInViewer: true }: // 2026-11-12: ビューアで開く作品は新しいタブのビューアで開く
                    shell.OpenItemInNewTabCommand.Execute(context);
                    return true;
                case ShellViewModel:
                    return false;
            }
        }
        return false;
    }

    /// <summary>
    /// ビューア（画像・マンガ）の右クリック（v0.72.0）: 見ている作品の操作のメニューを出す。
    /// ボタン・入力欄・下の操作の帯・情報の欄・スクロールバーの上では出さない（それぞれの操作を優先する）。
    /// </summary>
    private void OnViewerRightClick(object sender, MouseButtonEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, sender); node = ParentOf(node))
        {
            if (node is ButtonBase or TextBoxBase or ScrollBar or Slider or TransportPanel or WorkActionBar or WorkInfoPanel)
                return;
        }
        e.Handled = true;
        OpenViewedWorkMenu(Viewer, overVideo: false);
    }

    private static DependencyObject? ParentOf(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);

    /// <summary>
    /// 見ている作品（ビューア・動画）の操作のメニューを開く（v0.72.0）。動画の映像は mpv のウィンドウなので、
    /// WPF のマウスの位置ではなく、カーソルの画面上の位置から開く場所を決める。
    /// </summary>
    private void OpenViewedWorkMenu(FrameworkElement target, bool overVideo)
    {
        if (DataContext is not ShellViewModel shell || !(shell.HasActionWork || shell.IsLooseAction))
            return;
        // ライブラリの外のファイル（エクスプローラーから開いたもの）は、ファイルの操作だけのメニュー（v1.14.0）
        var menu = (ContextMenu)FindResource(shell.HasActionWork ? "ViewedWorkMenu" : "LooseWorkMenu");
        menu.DataContext = shell;
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.MousePoint;
        if (overVideo && GetCursorPos(out var cursor) && PresentationSource.FromVisual(target) is not null)
        {
            var point = target.PointFromScreen(new Point(cursor.X, cursor.Y));
            menu.Placement = PlacementMode.RelativePoint;
            (menu.HorizontalOffset, menu.VerticalOffset) = (point.X, point.Y);
        }
        menu.IsOpen = true;
    }

    /// <summary>
    /// 画面のタブの帯の幅が変わったら、タブの並びの幅を「帯 − 左右の余白 − ＋ボタン」までにする（v0.72.0）。
    /// その幅に入らないとき、TabStripPanel が全部のタブを同じ幅に縮める。
    /// </summary>
    private void OnTabStripSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitTabs();
        PlaceViewerBelowTabs();
    }

    /// <summary>
    /// タブを選び直した（2026-11-12「タブをアニメーションのように塗るっと動くようにしたい」）: 今のタブの地をふわっと出す。
    /// 最初の表示（窓を開いたとき）はすぐ出す（画面の確かめの絵にも、選んだタブがそのまま描かれるように）。
    /// </summary>
    private void OnScreenTabSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!ScreenTabBox.IsLoaded || ScreenTabBox.SelectedItem is not { } tab
            || ScreenTabBox.ItemContainerGenerator.ContainerFromItem(tab) is not ListBoxItem item)
            return;
        item.BringIntoView(); // 2026-12-16: サイドバーの縦の並びは、多いとスクロールする
        item.ApplyTemplate();
        if (item.Template?.FindName("Sel", item) is UIElement selected)
            selected.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
            });
    }

    /// <summary>画面上の点（物理ピクセル）が、タブの帯の上か（2026-11-18: 分けたタブを、別の窓の帯の上で離して戻す）。</summary>
    internal bool IsOverTabStrip(Point screen)
    {
        // タブがサイドバーにあれば、見出しを含むタブの段（2026-12-16）
        FrameworkElement strip = ReferenceEquals(SideTabHost.Child, ScreenTabBox) ? SideTabs : ScreenTabStrip;
        if (!strip.IsVisible || PresentationSource.FromVisual(strip) is null)
            return false;
        // 帯の内側だけ（2026-11-25: 上下に広げたら、外れた直後に元の窓へ戻るようになった。TabDragReorder.TearDistance）
        var point = strip.PointFromScreen(screen);
        return point.X >= 0 && point.Y >= 0 && point.X < strip.ActualWidth && point.Y < strip.ActualHeight;
    }

    /// <summary>全画面にしている（ビューアはタブの帯も覆う）。</summary>
    private bool _viewerFullScreen;

    /// <summary>
    /// ビューアはタブの帯の下（2026-11-12 ユーザー希望「ビュワーもタブで管理できるようにしたい」）。帯を窓のいちばん上に移したので、
    /// ビューアはタブの中身の上に重ねるだけでよい。全画面では帯を隠し、すべてを覆う。
    /// </summary>
    private void PlaceViewerBelowTabs()
    {
        Viewer.Margin = default;
        ScreenTabStrip.Visibility = _viewerFullScreen ? Visibility.Collapsed : Visibility.Visible;
    }

    // ── 窓のボタン（2026-11-12。タブの帯をタイトルバーの位置に移したので自分で出す） ──

    private void OnMinimizeWindow(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } window)
            SystemCommands.MinimizeWindow(window);
    }

    private void OnMaximizeWindow(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not { } window)
            return;
        if (window.WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(window);
        else
            SystemCommands.MaximizeWindow(window);
    }

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var maximized = sender is Window { WindowState: WindowState.Maximized };
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922"; // 元に戻す・最大化
        MaximizeButton.ToolTip = maximized ? "元に戻す" : "最大化";
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, maximized ? "元に戻す" : "最大化");
    }

    /// <summary>左の一覧の見出し（ライブラリ・集める・ツール）を押した: そのまとまりを閉じる・開く。</summary>
    private void OnNavSectionClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectionViewGroup { Name: string section } } && DataContext is ShellViewModel shell)
            shell.ToggleNavSection(section);
    }

    /// <summary>左の一覧の項目の右クリック（v0.71.0）: 項目を選ばない（今のタブを動かさない）。メニューはそのまま開く。</summary>
    private void OnNavRightButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>
    /// 左の一覧の項目を押した（2026-11-11）: メディアの中にいるとき「メディア別」は選ばれて見えるので、選び直しが起きない。押したらメディア別のカードへ戻す。
    /// </summary>
    private void OnNavItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NavItem item } && DataContext is ShellViewModel shell)
            shell.ReturnToSidebarItem(item);
    }

    /// <summary>押すとメニューを出すボタン（v1.12.0。アイコンの色）。</summary>
    private void OnOpenButtonMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }
    /// <summary>重複の行を押した（チェックボックスはそれ自身で切り替わるので除く）。</summary>
    private void OnDuplicateRowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<CheckBox>(source) is not null)
            return;
        if (sender is FrameworkElement { DataContext: ViewModels.DuplicateFileRow row } && DataContext is ShellViewModel shell)
        {
            // 2026-11-24: 似ている画像のカードの絵を押したら開いて確かめる（選びは変えない）
            if (e.OriginalSource is DependencyObject hit && IsInsideNamed(hit, "SimilarThumb", (DependencyObject)sender))
                shell.OpenDuplicateFileCommand.Execute(row);
            else
                shell.ClickDuplicateRow(row);
            e.Handled = true;
        }
    }

    /// <summary>node から stop までの間に、名前が name の要素があるか。</summary>
    private static bool IsInsideNamed(DependencyObject? node, string name, DependencyObject stop)
    {
        for (; node is not null && node != stop; node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is FrameworkElement { Name: var n } && n == name)
                return true;
        return false;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        for (; node is not null; node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is T found)
                return found;
        return null;
    }

    /// <summary>リスト表示で Ctrl / Shift による選択が変わったら、件数などを更新する。</summary>
    private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        (DataContext as ShellViewModel)?.NotifyListSelectionChanged();

    /// <summary>リスト表示の単クリック（Ctrl / Shift なし）: カードと同じく並べて表示に入る。</summary>
    private void OnListClick(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.None && DataContext is ShellViewModel { SelectedItem: WorkRow row } shell
            && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement((ItemsControl)sender, source) is not null)
            shell.ClickCommand.Execute(row);
    }


    /// <summary>
    /// サイドバーの一覧を押した: 丸を押した・Ctrl は見ている作品を変えずに選ぶ、Shift は範囲で選ぶ。
    /// ふつうに押すと選択を解除してその作品を開く（一覧の選択のふつうの動き）。
    /// </summary>
    private void OnViewerItemPress(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ShellViewModel shell || ViewerRowAt(e.OriginalSource as DependencyObject, out var onMark) is not { } row)
            return;
        var modifiers = Keyboard.Modifiers;
        if (modifiers.HasFlag(ModifierKeys.Shift))
            shell.PickRangeCommand.Execute(row);
        else if (onMark || modifiers.HasFlag(ModifierKeys.Control))
            shell.TogglePickCommand.Execute(row);
        else
        {
            if (shell.HasPicks)
                shell.ClearPicksCommand.Execute(null);
            return;
        }
        e.Handled = true;
    }

    /// <summary>サイドバーの一覧の右クリック: その作品（選択に入っていれば選んだ作品すべて）の操作のメニューを出す。見ている作品は変えない。</summary>
    private void OnViewerItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ShellViewModel shell || IsOnVolumeBranch(e.OriginalSource as DependencyObject)
            || ViewerRowAt(e.OriginalSource as DependencyObject, out _) is not { } row)
            return;
        e.Handled = true;
        shell.PickForMenu(row);
        OpenViewedWorkMenu(ViewerItemList, overVideo: false);
    }

    /// <summary>
    /// source が作品の行の下の巻の枝の上か（2026-12-02 ユーザー指摘「サイドバーのアイテムを右クリックすると、巻ではなく親が選択される。
    /// その巻を消したり名前変更したりしたいだけなのに」: 巻の右クリックは巻のメニュー（VolumeMenu）に任せ、親の作品を選ばない）。
    /// </summary>
    internal static bool IsOnVolumeBranch(DependencyObject? source)
    {
        for (var node = source; node is not null && node is not ListBoxItem; node = ParentOf(node))
            if (node is FrameworkElement { DataContext: BookVolumeItem })
                return true;
        return false;
    }

    /// <summary>サイドバーの一覧で source の行（丸の上なら onMark）。</summary>
    private static WorkRow? ViewerRowAt(DependencyObject? source, out bool onMark)
    {
        onMark = false;
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is FrameworkElement { Name: "PickMark" })
                onMark = true;
            if (node is ListBoxItem { DataContext: WorkRow row })
                return row;
        }
        return null;
    }

    /// <summary>
    /// 全画面ではビューアがサイドバーも覆う（全画面でないときはサイドバーにメディアの一覧を出す）。
    /// ギャラリーと並べていても、全画面の間はビューアだけにする（戻すと並べた形に戻る）。
    /// </summary>
    private void SetViewerArea(bool fullScreen)
    {
        VideoPlayer.IsImmersive = fullScreen;
        _viewerFullScreen = fullScreen;
        PlaceViewerBelowTabs();
        if (fullScreen && DataContext is ShellViewModel shell)
            shell.SetGalleryActive(false); // 全画面のキーはビューアに効かせる
        ApplySplitLayout();
    }

    /// <summary>絞り込みバーのボタン: 左クリックでボタンの下にメニューを開く。</summary>
    private void OnDropDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.DataContext = DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>一覧の行の中のボタン: 行（ボタンの DataContext）を相手にするメニューを、ボタンの下に開く。</summary>
    private void OnRowDropDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.DataContext = button.DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>
    /// カードを押したら検索欄からフォーカスを外し、キー操作を一覧で受けられるようにする。2026-11-24: 左のツリーにフォーカスが残っている・
    /// どこにもないとき（ツリーで選んだフォルダーではなく、押したカードを Ctrl+X・Ctrl+C の相手にする）も。
    /// </summary>
    private void OnGalleryMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase || !Gallery.IsKeyboardFocusWithin)
            Gallery.Focus();
    }

    /// <summary>カード一覧の幅に合わせて列数とカード幅を決める（ScrollViewer の余白とスクロールバー分を除く）。</summary>
    private void OnCardListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            // 左の余白 16 と、右のスクロールバー 16（最後のカードの右端が、上の操作の行の右端とそろう）
            shell.SetCardLayout(e.NewSize.Width - 32);
    }

    /// <summary>
    /// タグ別・作者別の一覧の幅に合わせて、カードの幅を決める。一覧は右に 16 はみ出させてあり（最後のカードの右の余白の分）、
    /// 最後のカードの右端が検索欄などの右端とそろう。
    /// </summary>
    private void OnBlockListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ShellViewModel shell && e.WidthChanged)
            shell.SetBlockCardLayout(e.NewSize.Width - ShellViewModel.CardGap - 0.5);
    }

    private bool _showMorePending;

    /// <summary>
    /// 一覧の少しずつの表示（v0.58.0）: 下の端まであと 1 画面ほどになったら、次のカードを足す。
    /// 足すのはレイアウトが済んでから（スクロールの通知の中で一覧を変えない）。
    /// </summary>
    private void OnGalleryScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_showMorePending || e.OriginalSource is not ScrollViewer viewer || !ReferenceEquals(viewer.TemplatedParent, sender))
            return;
        if (viewer.ScrollableHeight - viewer.VerticalOffset > viewer.ViewportHeight)
            return;
        _showMorePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _showMorePending = false;
            if (DataContext is ShellViewModel shell && shell.ShowMoreCommand.CanExecute(null))
                shell.ShowMoreCommand.Execute(null);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }
}
