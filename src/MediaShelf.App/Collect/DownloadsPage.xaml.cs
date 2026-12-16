using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Create;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect;

/// <summary>ダウンロードの画面（2026-12-16 作り直し）。届いた日ごとの絵の壁と、進み具合の帯、取れなかったものの一覧。</summary>
internal sealed partial class DownloadsPage : UserControl
{
    /// <summary>絵の大きさ（名前・設定の値・段の高さの目安）。</summary>
    private static readonly (string Name, string Key, double Height)[] Sizes = [("大", "large", 260), ("中", "medium", 190), ("小", "small", 130)];

    /// <summary>これより狭いと、日付の列をやめてふつうのスクロールバーにし、帯のボタンは印だけにする。</summary>
    private const double RailFrom = 640;

    /// <summary>絵の形を調べる数: 並べる前（最初の 1 画面分と少し）と、そのあと 1 度に。</summary>
    private const int FirstShapes = 120, ShapesAtOnce = 300;

    /// <summary>開いたときに左の一覧に並べる数（何百件も届いた日は、押したものの前後だけ）。</summary>
    private const int ListedAtOnce = 200;

    private readonly ShellViewModel shell;
    private readonly Store store;
    private readonly DownloadService downloads;
    private readonly ThumbnailCache thumbs;
    private readonly Action<string> status;
    private readonly ArrivalBook book = new();
    private readonly ArrivalPictures pictures;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };

    private List<ArrivalItem> all = [];
    private List<ArrivalDay> days = [];
    private List<DownloadJob> problems = [];
    private string? site;
    private string shownKey = "", chipsKey = "";
    private bool isLoaded, showsProblems, filtersOpen, isScheduled, isNarrow;

    /// <summary>画面に出ているか。</summary>
    private bool isShown;

    /// <summary>出している間に、進んでいるものがあった（終わったら「全部届きました」を出す）。</summary>
    private bool sawProgress;

    private int turn;

    public DownloadsPage(ShellViewModel shell, Store store, DownloadService downloads, ThumbnailCache thumbs, Action<string> status)
    {
        (this.shell, this.store, this.downloads, this.thumbs, this.status) = (shell, store, downloads, thumbs, status);
        InitializeComponent();
        pictures = new ArrivalPictures(thumbs.PathFor, Dispatcher)
        {
            OfFile = shell.FilePicture,
            Measured = Remember,
            // 頼んだあとからサイトの絵が届いたら、その形で並べ直す（前の日のものは、見ている最中に動かさない）
            Shaped = item => { if (item.Job is not null) Wall.Relayout(); },
        };
        SetSize(store.GetSetting(SettingKeys.ArrivalSize), save: false);
        CollectingList.ItemsSource = downloads.Collecting;
        if (shell.Create is { } create)
        {
            ClearCreate.Click += (_, _) => create.ClearFinishedDownloads();
            create.DownloadsChanged += Schedule;
        }

        Wall.ItemPressed += Press;
        Wall.ItemDropped += item => { if (item.Job is { } job) downloads.Withdraw(job); };
        Wall.MenuRequested += ShowItemMenu;
        Wall.MoreRequested += day => _ = UnfoldAsync(day);
        Wall.Realized += OnRealized;
        Wall.Released += OnReleased;
        Wall.DayChanged += () => Rail.Current = Wall.VisibleDay is { } day ? RailMark.KeyOf(day) : null;
        Rail.Picked += mark => Wall.ScrollToDay(((ArrivalDay)mark.Target).Date);
        Rail.PlainRequested += () => shell.DateRail = false;
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.DateRail))
                UpdateRail();
        };
        SizeChanged += (_, _) =>
        {
            UpdateRail();
            if (ActualWidth < RailFrom == isNarrow)
                return;
            isNarrow = !isNarrow;
            UpdateStrip();
        };

        // まとめて予約したときなどに何百回も並べ直さないよう、変化は 1 回にまとめる（見えていない間の分は、次に見えたとき）
        downloads.Jobs.CollectionChanged += (_, _) => Schedule();
        downloads.Collecting.CollectionChanged += (_, _) => Schedule();
        downloads.Changed += (_, _) => Dispatcher.BeginInvoke(Schedule);
        clock.Tick += (_, _) => _ = RefreshAsync(); // 残り時間・日付の変わり目
        searchDelay.Tick += (_, _) => _ = SearchAsync();
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.BlurEnabled) or nameof(ShellViewModel.BlurFrom) or nameof(ShellViewModel.BlurStrength) or nameof(ShellViewModel.RevealOnHover))
                UpdateBlur();
        };
        UpdateBlur();
        IsVisibleChanged += (_, _) =>
        {
            isShown = IsVisible;
            if (!IsVisible)
            {
                clock.Stop();
                return;
            }
            sawProgress = false; // 前に見たときの「全部届きました」は、もう出さない
            clock.Start();
            _ = LoadAsync();
            _ = RefreshAsync();
        };
        UpdateStrip();
    }

    /// <summary>見本の画面・テスト（窓に出さない）で、出しているのと同じに動かす。</summary>
    internal void Watch()
    {
        isShown = true;
        UpdateStrip();
    }

    /// <summary>絵を読み終えているか（見本の画面・テスト）。</summary>
    internal bool HasPictures => pictures.IsIdle;

    /// <summary>作品のページを開く（サイトの画面で）。</summary>
    public Action<string>? OpenPage { get; init; }

    /// <summary>届いたものを開く（場所・左の一覧に並べるもの・一覧の名前）。</summary>
    public Action<string, IReadOnlyList<string>, string>? OpenArrivals { get; init; }

    /// <summary>サイトの画面へ（何も届いていないときのボタン）。</summary>
    public Action? OpenSites { get; init; }

    /// <summary>日の見出しにサイトごとの件数を並べる順（巡回の順）。</summary>
    public Func<IReadOnlyList<string>> SiteOrder { get; init; } = () => [];

    /// <summary>検索欄と 3 つのアイコンを、窓の最上段とパンくずの右へ移す（null なら外すだけ）。</summary>
    public void PlaceParts(ContentControl? searchHost, ContentControl? toolsHost)
    {
        Move(SearchBox, searchHost);
        Move(Tools, toolsHost);

        void Move(FrameworkElement element, ContentControl? host)
        {
            if (host is not null && ReferenceEquals(host.Content, element))
                return;
            if (element.Parent is ContentControl old)
                old.Content = null;
            else if (element.Parent is Panel panel)
                panel.Children.Remove(element);
            if (host is not null)
                host.Content = element;
        }
    }

    public TextBox Search => SearchBox;

    // ───────────── 読み込みと並べ直し ─────────────

    private Task? loading;

    /// <summary>履歴を読んで並べる（初めて見せるとき。見本の画面・テストは、終わるのを待つ）。</summary>
    public Task LoadAsync() => loading ??= ReadAsync();

    private async Task ReadAsync()
    {
        Loading.IsActive = true;
        try
        {
            var (arrivals, names) = await Task.Run(() => (store.GetArrivals(), thumbs.Names()));
            book.SetLog(arrivals, item => names.Contains(Path.GetFileName(thumbs.PathFor(item.Source, item.Id))));
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            loading = null; // 次に見せたときに、また読む
            status("届いたものの記録を読めませんでした：" + ex.Message);
            return;
        }
        finally
        {
            Loading.IsActive = false;
        }
        isLoaded = true;
        await RefreshAsync(toTop: true);
        await LearnRestAsync();
    }

    private void Schedule()
    {
        if (isScheduled || !isShown)
            return;
        isScheduled = true;
        Dispatcher.BeginInvoke(() => { isScheduled = false; _ = RefreshAsync(); }, DispatcherPriority.Background);
    }

    /// <summary>今の様子に合わせる。並べるものが変わっていなければ、帯の文だけ。</summary>
    internal async Task RefreshAsync(bool toTop = false)
    {
        UiActivity.Mark("DownloadsPage.Refresh"); // 2026-11-20 フリーズ対策の見張り
        UpdateStrip();
        if (!isLoaded)
            return;
        var today = DownloadDay.Today;
        var key = $"{today}/{DownloadDay.Now().ToLocalTime().Hour is >= 17 or < 6}/" + string.Join(',', downloads.Jobs.Select(j => $"{j.Source}-{j.Id}:{(int)j.State}{(j.Withdrawn ? "x" : "")}"));
        if (key == shownKey && !toTop)
            return;
        shownKey = key;
        var now = ++turn;
        var items = book.Items(downloads.Jobs, today);
        all = items;
        problems = [.. downloads.Jobs.Where(j => !j.Withdrawn && (IsProblem(j) || j.State == DownloadState.Unavailable)).OrderByDescending(j => j.CompletedAt ?? j.AddedAt)];
        days = Split();
        // 絵の形が分かっていれば、その形で並べる（分からなければ、サイトごとによくある形）
        await LearnAsync(ShownItems, toTop ? FirstShapes : FirstShapes / 3);
        if (now == turn)
            Arrange(toTop);
    }

    private List<ArrivalDay> Split() => ArrivalDay.Split(ArrivalDay.Filter(all, SearchBox.Text, site), DownloadDay.Now(), SitesInOrder);

    /// <summary>サイトを並べる順: 巡回の順、そのあとにほかのサイト。</summary>
    private List<string> SitesInOrder => [.. SiteOrder().Concat(Sources.Downloadable).Distinct()];

    /// <summary>今並べるもの（上から順）。</summary>
    private IEnumerable<ArrivalItem> ShownItems => days.SelectMany(d => Wall.Shown(d, IsFolding));

    /// <summary>件数の多い前の日を、数段だけにするか（探しているときは全部出す）。</summary>
    private bool IsFolding => string.IsNullOrWhiteSpace(SearchBox.Text);

    private void Arrange(bool toTop)
    {
        Wall.Show(days, IsFolding, toTop);
        Rail.Show(RailMark.Of(days), scaled: false);
        Rail.Current = (Wall.VisibleDay ?? days.FirstOrDefault()?.Date) is { } day ? RailMark.KeyOf(day) : null;
        if (!problems.SequenceEqual(ProblemList.ItemsSource as IEnumerable<DownloadJob> ?? []))
            ProblemList.ItemsSource = problems;
        UpdateFilters();
        UpdateAreas();
    }

    internal async Task SearchAsync()
    {
        searchDelay.Stop();
        if (!isLoaded)
            return;
        var now = ++turn;
        days = Split();
        await LearnAsync(ShownItems, FirstShapes);
        if (now == turn)
            Arrange(toTop: true);
    }

    /// <summary>「あと N件を見る」: その日の絵の形を調べてから、全部を並べる。</summary>
    private async Task UnfoldAsync(ArrivalDay day)
    {
        await LearnAsync(day.Items, ShapesAtOnce);
        Wall.Unfold(day.Date);
        await LearnRestAsync();
    }

    /// <summary>形を調べても分からなかったもの（控えがまだ届いていない・読めない。何度も調べない）。</summary>
    private readonly HashSet<ArrivalItem> shapeless = [];

    /// <summary>控えの絵の形（横 ÷ 縦）を、まだ知らないものから most 件まで、裏で調べて覚える。調べた数を返す。</summary>
    private async Task<int> LearnAsync(IEnumerable<ArrivalItem> items, int most)
    {
        var unknown = items.Where(i => i is { HasShape: false, HasSitePicture: true } && !shapeless.Contains(i)).Take(most).ToList();
        if (unknown.Count == 0)
            return 0;
        var shapes = await Task.Run(() => pictures.ShapesOf(unknown));
        foreach (var (item, ratio) in shapes)
            item.SetShape(ratio);
        shapeless.UnionWith(unknown.Where(i => !i.HasShape));
        return unknown.Count;
    }

    /// <summary>まだ見えていない所の絵の形を、新しい日から順に調べて並べ直す（見ている所は動かない）。</summary>
    private async Task LearnRestAsync()
    {
        while (await LearnAsync(ShownItems, ShapesAtOnce) > 0)
            Wall.Relayout();
    }

    // ───────────── 絵 ─────────────

    private void OnRealized(ArrivalItem item)
    {
        pictures.Want(item);
        if (item.Job is { } job)
            job.PropertyChanged += OnJobChanged;
    }

    private void OnReleased(ArrivalItem item)
    {
        pictures.Leave(item);
        if (item.Job is { } job)
            job.PropertyChanged -= OnJobChanged;
    }

    /// <summary>サイトの絵は、保存を頼んだあとから届く。届いたものの長さは、届いてから測る。</summary>
    private void OnJobChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(DownloadJob.Thumbnail) or nameof(DownloadJob.State)))
            return;
        Dispatcher.BeginInvoke(() =>
        {
            if (Wall.Tiles.FirstOrDefault(t => ReferenceEquals(t.Item?.Job, sender))?.Item is { } item && (e.PropertyName == nameof(DownloadJob.Thumbnail) || item.IsDone))
                pictures.Again(item);
        });
    }

    /// <summary>測った長さを覚える（次からはファイルを開かずに出せる）。</summary>
    private void Remember(ArrivalItem item)
    {
        if (item.Id.Length == 0)
            return;
        var (source, id, seconds, pages) = (item.Source, item.Id, item.DurationSeconds, item.Pages);
        _ = Task.Run(() =>
        {
            try { store.SetItemLength(source, id, seconds, pages); }
            catch (Microsoft.Data.Sqlite.SqliteException) { } // 書けなければ、次にまた測る
        });
    }

    private void UpdateBlur()
    {
        var radius = shell.BlurEnabled && shell.BlurFrom <= AgeRating.R18 ? shell.BlurRadius : 0;
        Wall.Blur = (radius, shell.RevealOnHover);
        // 取れなかったものの一覧の小さい絵
        if (radius > 0)
            Resources["ProblemBlur"] = new System.Windows.Media.Effects.BlurEffect { Radius = radius, KernelType = System.Windows.Media.Effects.KernelType.Gaussian };
        else
            Resources.Remove("ProblemBlur");
    }

    // ───────────── 進み具合の帯 ─────────────

    /// <summary>取れなかったもの（一時停止で止めている最中のものは、すぐ待っているものに戻るので数えない）。</summary>
    private static bool IsProblem(DownloadJob job) => job.State == DownloadState.Failed || job is { State: DownloadState.Canceled, PauseRequested: false };

    /// <summary>
    /// 進んでいるもの（今日届いた・これから届く・取れなかった）の数と、残り時間。進んでいるものも取れなかったものもなければ、帯ごと出さない。
    /// 見ている間に全部届いたら、画面を離れるまで「全部届きました」を出す（急に消えて、壁がずれないように）。
    /// </summary>
    /// <summary>「作る」のモデルのダウンロードと、参考画像の保存（届いたものの壁には入らない）。出すものがあれば true。</summary>
    private bool UpdateCreate(bool hasAbove)
    {
        var items = shell.Create?.Downloads.ToList() ?? [];
        CreateArea.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CreateArea.Margin = new Thickness(0, hasAbove ? 10 : 0, 0, 0);
        ClearCreate.Visibility = items.Any(d => !d.IsActive) ? Visibility.Visible : Visibility.Collapsed;
        // 進み具合は行が自分で変える。並べ直すのは、増えた・減ったときだけ
        if (!CreateList.Children.OfType<CreateDownloadRow>().Select(r => r.DataContext).SequenceEqual(items))
        {
            CreateList.Children.Clear();
            foreach (var item in items)
                CreateList.Children.Add(new CreateDownloadRow(CreateArea, shell.Create!, item, status));
        }
        return items.Count > 0;
    }

    private void UpdateStrip()
    {
        var today = DownloadDay.Today;
        var jobs = downloads.Jobs;
        var active = jobs.Where(j => j.IsActive && !j.Withdrawn).ToList();
        var failed = jobs.Where(IsProblem).ToList();
        var arrived = jobs.Count(j => j is { State: DownloadState.Completed, Path: not null, CompletedAt: { } at } && DownloadDay.Of(at) == today);
        var lost = failed.Concat(jobs.Where(j => j.State == DownloadState.Unavailable)).Count(j => DownloadDay.Of(j.CompletedAt ?? j.AddedAt) == today);
        var total = arrived + active.Count + lost;
        var problemCount = failed.Count + jobs.Count(j => j is { State: DownloadState.Unavailable } && DownloadDay.Of(j.CompletedAt ?? j.AddedAt) == today);
        sawProgress |= active.Count > 0 && isShown;

        var showsProgress = active.Count > 0 || problemCount > 0 || sawProgress && arrived > 0;
        var made = UpdateCreate(showsProgress || downloads.Collecting.Count > 0);
        Strip.Visibility = showsProgress || made || downloads.Collecting.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ProgressRow.Visibility = showsProgress ? Visibility.Visible : Visibility.Collapsed;
        CollectingList.Margin = new Thickness(0, showsProgress && downloads.Collecting.Count > 0 ? 6 : 0, 0, 0);
        if (!showsProgress)
            return;

        var onlyOld = active.Count == 0 && lost == 0 && problemCount > 0 && !(sawProgress && arrived > 0); // 前の日に取れなかったものだけが残っている
        StripTitle.Text = onlyOld ? $"取れなかったものが {problemCount}件あります"
            : active.Count == 0 && lost == 0 ? $"{arrived}件が全部届きました"
            : arrived == 0 ? $"{total}件を順に保存しています"
            : $"{total}件のうち {arrived}件が届きました";
        var (detail, isWarning) = DetailOf(active);
        StripDetail.Text = detail;
        StripDetail.ToolTip = detail.Length > 0 ? detail : null;
        StripDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StripDetail.SetResourceReference(ForegroundProperty, isWarning ? "WarningBrush" : "SubtleTextBrush");
        var moving = active.Where(j => j is { State: DownloadState.Downloading, Progress: > 0 }).Sum(j => Math.Min(1, j.Progress / 100));
        Ring.Show(total == 0 ? 0 : (arrived + moving) / total, onlyOld ? RingMark.Warning : active.Count == 0 && lost == 0 ? RingMark.Done : RingMark.None);

        ProblemButton.Visibility = problemCount > 0 && !showsProblems ? Visibility.Visible : Visibility.Collapsed;
        ProblemText.Text = isNarrow ? $"{problemCount}件" : onlyOld ? "理由を見る" : lost == 0 ? $"前に取れなかったもの {problemCount}件"
            : problemCount == 1 ? "1件だけ取れませんでした" : $"{problemCount}件が取れませんでした";
        ProblemButton.ToolTip = $"取れなかったもの {problemCount}件の理由を見る";
        RetryButton.Visibility = failed.Count > 0 && !showsProblems ? Visibility.Visible : Visibility.Collapsed; // 一覧を出している間は、一覧のボタンで
        RetryText.Visibility = PauseText.Visibility = isNarrow ? Visibility.Collapsed : Visibility.Visible;
        PauseButton.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // サイトごとに止めるのは、いくつかのサイトが混ざっているときだけ
        PauseMenuButton.Visibility = active.Select(j => j.Source).Distinct().Skip(1).Any() ? Visibility.Visible : Visibility.Collapsed;
        var paused = active.Any(j => j.SitePaused);
        PauseText.Text = paused ? "再開" : "一時停止";
        PauseIcon.Text = paused ? "" : "";
        PauseButton.ToolTip = paused ? "止めているものを、順に保存します" : "保存を止めます。途中のものは、再開すると最初から保存し直します";
    }

    /// <summary>帯の 2 行目: 止まっている理由 → 一時停止 → 自動でやり直す時刻 → 残り時間 → 保存中と待っている数。</summary>
    private (string Text, bool IsWarning) DetailOf(List<DownloadJob> active)
    {
        if (active.Count == 0)
            return ("", false);
        var stopped = active.Where(j => j.SitePaused).Select(j => j.Source).Distinct().ToList();
        if (stopped.Select(s => (Source: s, Reason: downloads.PauseReason(s))).FirstOrDefault(s => s.Reason is not null) is { Reason: { } reason } why)
            return ($"{Sources.DisplayName(why.Source)}：{reason}", true);
        var running = active.Where(j => !j.SitePaused).ToList();
        if (running.Count == 0)
            return ("一時停止しています", false);
        var pausedNote = stopped.Count > 0 ? $"　（{string.Join("・", stopped.Select(Sources.DisplayName))} は一時停止中）" : "";
        if (running.All(j => j is { State: DownloadState.Waiting, RetryAt: not null }))
            return ($"{running.Min(j => j.RetryAt)!.Value.ToLocalTime():H:mm} に、自動でもう一度試します{pausedNote}", false);
        if (RemainingTime.Estimate(downloads.Jobs, DownloadService.LimitFor) is { } left)
            return (RemainingTime.Text(left) + pausedNote, false);
        var saving = running.Count(j => j.State is DownloadState.Preparing or DownloadState.Downloading);
        return (saving == 0 ? $"まもなく始めます{pausedNote}" : $"保存中 {saving}件" + (running.Count > saving ? $"・待っているもの {running.Count - saving}件" : "") + pausedNote, false);
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        var waiting = downloads.Jobs.Where(j => j.IsActive).Select(j => j.Source).Distinct().ToList();
        var paused = waiting.Any(downloads.IsPaused);
        foreach (var source in paused ? Sources.Downloadable.Where(downloads.IsPaused) : Sources.Downloadable)
            downloads.SetPaused(source, !paused);
        status(paused ? "保存を再開しました。" : "保存を一時停止しました。途中のものは、再開すると最初から保存し直します。");
        _ = RefreshAsync();
    }

    private void OnPauseMenu(object sender, RoutedEventArgs e)
    {
        var menu = MenuAt(PauseMenuButton);
        foreach (var source in downloads.Jobs.Where(j => j.IsActive).Select(j => j.Source).Concat(Sources.Downloadable.Where(downloads.IsPaused)).Distinct())
        {
            var paused = downloads.IsPaused(source);
            Add(menu, $"{Sources.DisplayName(source)} を{(paused ? "再開" : "一時停止")}", () =>
            {
                downloads.SetPaused(source, !paused);
                _ = RefreshAsync();
            });
        }
        menu.IsOpen = true;
    }

    private void OnCancelCollect(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectTask task })
            task.Cancel();
    }

    private void OnRetryAll(object sender, RoutedEventArgs e)
    {
        var count = downloads.RetryErrors(null);
        status($"{count}件を、もう一度保存します。");
        ShowProblems(false);
    }

    private void OnShowProblems(object sender, RoutedEventArgs e) => ShowProblems(true);

    // ───────────── 取れなかったもの ─────────────

    /// <summary>壁の代わりに、取れなかったものの一覧を出す・やめる。</summary>
    internal void ShowProblems(bool show)
    {
        showsProblems = show;
        filtersOpen |= show; // 壁へ戻る札が見えるように
        UpdateStrip();
        UpdateFilters();
        UpdateAreas();
    }

    private static DownloadJob? JobOf(object sender) => (sender as FrameworkElement)?.DataContext as DownloadJob;

    private void OnRetryOne(object sender, RoutedEventArgs e)
    {
        if (JobOf(sender) is { } job)
            downloads.Retry(job);
    }

    private void OnOpenPage(object sender, RoutedEventArgs e) => Open(JobOf(sender)?.Url);

    private void OnForget(object sender, RoutedEventArgs e)
    {
        if (JobOf(sender) is { } job)
            downloads.Forget(job);
    }

    private void OnProblemMenu(object sender, MouseButtonEventArgs e)
    {
        if (JobOf(sender) is not { } job)
            return;
        e.Handled = true;
        ShowItemMenu(new ArrivalItem(job), (FrameworkElement)sender);
    }

    private void OnClearProblems(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"取れなかったもの {problems.Count}件を、この一覧から消しますか？\n消したものは「まだ保存していない」に戻ります。保存したいときは、サイトで選び直してください。",
            "MediaShelf", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        downloads.ClearFinished();
        downloads.ClearUnavailable();
        ShowProblems(false);
        _ = RefreshAsync();
    }

    // ───────────── 絞り込み・検索 ─────────────

    private void OnToggleFilters(object sender, RoutedEventArgs e)
    {
        filtersOpen = !filtersOpen;
        UpdateFilters();
    }

    internal void OpenFilters()
    {
        filtersOpen = true;
        UpdateFilters();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        searchDelay.Stop();
        searchDelay.Start();
        if (showsProblems)
            ShowProblems(false); // 探すのは、届いたものの壁
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Escape or Key.Enter or Key.Down))
            return;
        e.Handled = true;
        if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
            SearchBox.Clear();
        else
            Wall.Focus();
    }

    private void SetSite(string? source)
    {
        site = source;
        showsProblems = false;
        UpdateStrip();
        UpdateFilters();
        _ = SearchAsync();
    }

    /// <summary>絞り込みの段: すべて・サイトごと・取れなかったもの。</summary>
    private void UpdateFilters()
    {
        FilterButton.Tag = filtersOpen || site is not null || showsProblems;
        FilterRow.Visibility = filtersOpen ? Visibility.Visible : Visibility.Collapsed;
        ClearHistoryButton.Visibility = !showsProblems && all.Any(i => i.IsDone) ? Visibility.Visible : Visibility.Collapsed;
        var order = SitesInOrder;
        var sites = all.Select(i => i.Source).Distinct().OrderBy(s => order.IndexOf(s) is >= 0 and var at ? at : int.MaxValue).ToList();
        var key = $"{string.Join(',', sites)}/{site}/{showsProblems}/{problems.Count}";
        if (key == chipsKey)
            return;
        chipsKey = key;
        Chips.Children.Clear();
        Chip("すべて", null, site is null && !showsProblems, () => SetSite(null));
        foreach (var source in sites)
            Chip(Sources.DisplayName(source), source, site == source && !showsProblems, () => SetSite(source));
        if (problems.Count > 0 || showsProblems)
        {
            Chips.Children.Add(new Border { Width = 1, Height = 20, Margin = new Thickness(4, 0, 12, 8), VerticalAlignment = VerticalAlignment.Center, Background = (System.Windows.Media.Brush)FindResource("BorderBrush") });
            Chip($"取れなかったもの {problems.Count}", null, showsProblems, () => ShowProblems(true));
        }

        void Chip(string text, string? source, bool isOn, Action act)
        {
            var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            object content = label;
            if (source is not null)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(new SiteDot { Source = source, Width = 18, Height = 18, Margin = new Thickness(-4, 0, 7, 0) });
                row.Children.Add(label);
                content = row;
            }
            var chip = new Button { Content = content, Tag = isOn, Style = (Style)FindResource("FilterButton"), Margin = new Thickness(0, 0, 8, 8), Height = 32, Padding = new Thickness(14, 0, 14, 0) };
            chip.Click += (_, _) => act();
            Chips.Children.Add(chip);
        }
    }

    /// <summary>壁・取れなかったもの・何もないときの案内の、どれを出すか。</summary>
    private void UpdateAreas()
    {
        var showsList = showsProblems && problems.Count > 0;
        ProblemArea.Visibility = showsList ? Visibility.Visible : Visibility.Collapsed;
        RetryProblemsButton.Visibility = problems.Exists(IsProblem) ? Visibility.Visible : Visibility.Collapsed;
        WallArea.Visibility = !showsProblems && (days.Count > 0 || !isLoaded) ? Visibility.Visible : Visibility.Collapsed;
        var isEmpty = isLoaded && !showsList && (showsProblems || days.Count == 0);
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (isEmpty)
            (EmptyTitle.Text, EmptyHint.Text, EmptyButton.Content) = showsProblems ? ("取れなかったものはありません", "", "届いたものに戻る")
                : all.Count > 0 ? ("合うものはありません", "言葉を短くするか、サイトを変えてみてください。", "絞り込みをやめる")
                : ("届いたものは、まだありません", "サイトの絵の右上にある保存のボタンを押すと、ここに並びます。", "サイトを見る");
        EmptyHint.Visibility = EmptyHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateRail();
    }

    private void OnEmptyButton(object sender, RoutedEventArgs e)
    {
        if (showsProblems)
            ShowProblems(false);
        else if (all.Count > 0)
        {
            SearchBox.Clear();
            SetSite(null);
        }
        else
            OpenSites?.Invoke();
    }

    /// <summary>日付の列は、2 日以上あって幅に余裕があるときだけ（設定で、いつもスクロールバーにもできる）。出している間は、スクロールバーの代わりになる。</summary>
    private void UpdateRail()
    {
        var shows = shell.DateRail && days.Count >= 2 && ActualWidth >= RailFrom;
        Rail.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;
        Scroller.VerticalScrollBarVisibility = shows ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
    }

    private void OnClearHistory(object sender, RoutedEventArgs e)
    {
        var count = all.Count(i => i.IsDone);
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"届いたものの記録 {count:N0}件を、この画面から全部消しますか？\n保存したファイルと「保存済み」の印（同じものを 2 度保存しないため）は残ります。",
            "MediaShelf", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        downloads.ClearHistory();
        book.Clear();
        shownKey = "";
        _ = RefreshAsync(toTop: true);
    }

    // ───────────── 絵の大きさ・保存先 ─────────────

    private void SetSize(string? key, bool save)
    {
        var size = Sizes.FirstOrDefault(s => s.Key == key);
        if (size.Key is null)
            size = Sizes[1];
        Wall.RowHeight = size.Height;
        pictures.Height = size.Height > 200 ? 400 : 260;
        if (save)
            store.SetSetting(SettingKeys.ArrivalSize, size.Key);
    }

    private void OnSizeMenu(object sender, RoutedEventArgs e)
    {
        var menu = MenuAt(SizeButton);
        foreach (var size in Sizes)
            Add(menu, size.Name, () => SetSize(size.Key, save: true), Wall.RowHeight == size.Height);
        menu.Items.Add(new Separator());
        Add(menu, "日付の列", () => shell.DateRail = !shell.DateRail, shell.DateRail);
        menu.IsOpen = true;
    }

    /// <summary>保存先を開く。サイトごとに違うときは、どれを開くか選ぶ。</summary>
    private void OnFolder(object sender, RoutedEventArgs e)
    {
        var folders = SitesInOrder.Select(s => (Source: s, Folder: FileNames.ResolveFolder(store, s)))
            .Where(f => !string.IsNullOrEmpty(f.Folder)).DistinctBy(f => f.Folder!.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase).ToList();
        if (folders.Count <= 1)
        {
            OpenFolder(folders.FirstOrDefault().Folder);
            return;
        }
        var menu = MenuAt(FolderButton);
        foreach (var (source, folder) in folders)
            Add(menu, $"{Sources.DisplayName(source)}　{CollectView.Shorten(folder!)}", () => OpenFolder(folder));
        menu.IsOpen = true;
    }

    private void OpenFolder(string? folder)
    {
        if (folder is null || !Directory.Exists(folder))
        {
            status(folder is null ? "保存先がまだ決まっていません。サイトの画面の「…」から選べます。" : $"保存先のフォルダーが見つかりません：{folder}");
            return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    // ───────────── 1 件ずつの操作 ─────────────

    /// <summary>絵を押した: 届いたものは開く。取れなかったものは、もう一度（サイトから取れないものは、理由を見せる）。</summary>
    private void Press(ArrivalItem item)
    {
        switch (item.State)
        {
            case DownloadState.Completed:
                OpenItem(item);
                break;
            case DownloadState.Failed or DownloadState.Canceled:
                downloads.Retry(item.Job!);
                break;
            case DownloadState.Unavailable:
                ShowProblems(true);
                break;
        }
    }

    private void OpenItem(ArrivalItem item)
    {
        if (item.Path is not { Length: > 0 } path)
            return;
        var (day, items) = Wall.DayOf(item);
        var paths = items.Where(i => i.IsDone && i.Path is { Length: > 0 }).Select(i => i.Path!).ToList();
        var at = paths.IndexOf(path);
        if (paths.Count > ListedAtOnce)
            paths = paths.GetRange(Math.Clamp(at - ListedAtOnce / 2, 0, paths.Count - ListedAtOnce), ListedAtOnce);
        OpenArrivals?.Invoke(path, paths, day is null ? "届いたもの" : day.Title is "今夜" or "今日" or "昨日" ? $"{day.Title}届いたもの" : $"{day.Title}に届いたもの");
    }

    private void Open(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var page) || page.Scheme is not ("https" or "http"))
            return;
        if (OpenPage is not null)
            OpenPage(url!);
        else
            Process.Start(new ProcessStartInfo(page.ToString()) { UseShellExecute = true });
    }

    private void Reveal(ArrivalItem item)
    {
        if (item.Path is { } path && (File.Exists(path) || Directory.Exists(path)))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else
            status("保存した場所に、このファイルはありません（保存したあとに、移したか消したもの）。");
    }

    /// <summary>絵の右クリック。</summary>
    internal void ShowItemMenu(ArrivalItem item, FrameworkElement target)
    {
        var menu = MenuAt(target);
        menu.Placement = PlacementMode.MousePoint;
        FillItemMenu(menu, item);
        menu.IsOpen = true;
    }

    internal void FillItemMenu(ContextMenu menu, ArrivalItem item)
    {
        var job = item.Job;
        if (item.IsDone)
        {
            Add(menu, "開く", () => OpenItem(item));
            Add(menu, "エクスプローラーで表示", () => Reveal(item));
        }
        else if (job is not null && ArrivalTile.CanDrop(item))
            Add(menu, "取りやめる", () => downloads.Withdraw(job));
        else if (job is not null)
            Add(menu, "もう一度保存する", () => downloads.Retry(job));
        if (item.Url.Length > 0)
            Add(menu, "作品のページを開く", () => Open(item.Url));
        if (item.IsDone && item.LogId is { } id)
        {
            menu.Items.Add(new Separator());
            Add(menu, "この記録を消す（ファイルは残ります）", () =>
            {
                downloads.ForgetArrival(id);
                book.Remove(id);
                shownKey = "";
                _ = RefreshAsync();
            });
        }
        else if (job is { IsActive: false } && !item.IsDone)
        {
            menu.Items.Add(new Separator());
            Add(menu, "この一覧から消す", () => downloads.Forget(job));
        }
    }

    private ContextMenu MenuAt(FrameworkElement target) => new() { PlacementTarget = target, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu") };

    private static void Add(ContextMenu menu, string text, Action act, bool isChecked = false)
    {
        var item = new MenuItem { Header = text.Replace("_", "__"), IsChecked = isChecked };
        item.Click += (_, _) => act();
        menu.Items.Add(item);
    }
}
