using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>
/// 生成（2026-12-16）。左で作るものと設定を決めて、その下の「生成する」で始める。右には進み具合と、できた絵が並ぶ（広い窓では、左を「何を作りますか」と「設定」の 2 列にする。狭い窓では、右を出さずに、進み具合を左の上に出す）。
/// 中身は画像（<see cref="ImageForm"/>）と動画（<see cref="ClipForm"/>）。生成エンジンがまだなければ、準備の画面（<see cref="SetupPanel"/>）を出す。
/// </summary>
public partial class GeneratePage : UserControl, ICreatePage
{
    private static readonly (string Id, string Label)[] ModeList = [("txt2img", "文から画像"), ("img2img", "画像から画像"), ("img2vid", "画像から動画"), ("txt2vid", "文から動画")];

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly FormParts _parts;
    private readonly ImageForm _image;
    private readonly ClipForm _clip;
    private readonly RunPanel _run;
    private readonly QueuePanel _queue;
    private readonly HeatCard _heat;
    private SetupPanel? _setup;
    private string _mode;
    private string _way = "normal";
    private string _gate;
    private int _clips;
    private int _count;
    private readonly ShotWall _recent;
    private List<ResultItem> _made = [];
    private bool _showQueue, _modelsStale = true, _shown, _recentStale = true;
    private int _recentAsk;

    public GeneratePage(ShellViewModel shell, CreateHub hub)
    {
        InitializeComponent();
        (_shell, _hub) = (shell, hub);
        _parts = new FormParts(this, ShowBar);
        _gate = hub.Ui<string>("gate") ?? "standard";
        _count = hub.Ui<int?>("count") ?? hub.Setting("default_target", 4);
        _clips = hub.Setting("rokuro.count", 1);
        _image = new ImageForm(this, shell, hub);
        _clip = new ClipForm(this, shell, hub);
        _run = new RunPanel(shell, hub, FixAsync);
        _queue = new QueuePanel(this, shell, hub);
        _heat = new HeatCard(shell, hub);
        _recent = new ShotWall(this, shell, 230);
        (RunHost.Content, QueueHost.Child, HeatHost.Content, RecentHost.Content) = (_run, _queue, _heat, _recent);
        foreach (var (id, label) in ModeList)
        {
            var tab = new RadioButton { Style = (Style)FindResource("PageTab"), GroupName = "GenerateModes", Content = label, Tag = null, Name = id, ToolTip = id };
            tab.Checked += (_, _) => Mode = id;
            Modes.Children.Add(tab);
        }
        _mode = "";
        _image.Changed += ShowBar;
        _clip.Changed += ShowBar;
        _queue.Changed += ShowBar;
        hub.Run.PropertyChanged += OnRun;
        hub.ModelsChanged += OnModels;
        hub.PropertyChanged += OnHub;
        hub.SettingsChanged += OnSettings;
        hub.ResultsChanged += OnResultsChanged;
        shell.PresetArrived += TakePreset;
        FormScroll.SizeChanged += (_, _) => FitPrompt();
        Mode = hub.Ui<string>("mode") is { } last && ModeList.Any(m => m.Id == last) ? last : "txt2img";
    }

    internal Task Loading { get; private set; } = Task.CompletedTask;

    internal ImageForm Image => _image;

    internal ClipForm Video => _clip;

    private bool IsVideo => _mode is "img2vid" or "txt2vid";

    /// <summary>txt2img・img2img・img2vid・txt2vid。</summary>
    internal string Mode
    {
        get => _mode;
        set
        {
            if (_mode == value)
                return;
            _mode = value;
            foreach (RadioButton tab in Modes.Children)
                tab.IsChecked = tab.Name == value;
            _hub.SaveUi("mode", value);
            if (IsVideo)
            {
                _clip.IsText = value == "txt2vid";
                (LeftHost.Content, RightHost.Content) = (_clip.Left, _clip.Right);
                if (!SetupPanel.IsNeeded(_hub))
                    _ = _clip.CheckSetupAsync();
            }
            else
            {
                _image.IsImg2Img = value == "img2img";
                (LeftHost.Content, RightHost.Content) = (_image.Left, _image.Right);
            }
            FormScroll.ScrollToTop();
            ShowOptions();
            ShowBar();
            OnResultsChanged();
        }
    }

    public void OnShown()
    {
        _shown = true;
        _shell.CreateCountText = "";
        Loading = ShowAsync();
    }

    public void OnHidden()
    {
        _shown = false;
        _image.SaveNow();
    }

    private async Task ShowAsync()
    {
        if (_hub.HasEngine && !_hub.IsReady && _hub.DbState != KilnDbState.Newer && await _hub.TryAsync(_hub.PrepareDatabaseAsync) is { } error)
            _shell.StatusText = error;
        if (SetupPanel.IsNeeded(_hub))
        {
            if (_setup is null)
            {
                _setup = new SetupPanel(this, _shell, _hub);
                _setup.Done += () => Loading = ShowAsync();
            }
            SetupHost.Content = _setup;
            (SetupHost.Visibility, Work.Visibility) = (Visibility.Visible, Visibility.Collapsed);
            await _setup.ShowAsync();
            return;
        }
        (SetupHost.Visibility, Work.Visibility) = (Visibility.Collapsed, Visibility.Visible);
        if (_modelsStale)
        {
            _modelsStale = false;
            await _image.LoadModelsAsync();
        }
        TakePreset();
        if (_recentStale)
            await LoadRecentAsync();
        else
            ShowRecent();
    }

    public void Close()
    {
        _hub.Run.PropertyChanged -= OnRun;
        _hub.ModelsChanged -= OnModels;
        _hub.PropertyChanged -= OnHub;
        _hub.SettingsChanged -= OnSettings;
        _hub.ResultsChanged -= OnResultsChanged;
        _shell.PresetArrived -= TakePreset;
        _image.SaveNow();
        _run.Close();
        _queue.Close();
        _heat.Close();
        _setup?.Close();
    }

    private void TakePreset()
    {
        if (_shell.PendingPreset is not { } preset || Work.Visibility != Visibility.Visible)
            return;
        _shell.PendingPreset = null;
        Mode = preset.Mode ?? (preset.InitImage is not null && !IsVideo ? "img2img" : IsVideo && preset.InitImage is null ? "txt2img" : _mode);
        if (IsVideo)
            _clip.Load(preset);
        else
            _image.Load(preset);
    }

    private void OnModels()
    {
        _modelsStale = true;
        if (IsVisible && Work.Visibility == Visibility.Visible)
            Loading = ReloadModelsAsync();
    }

    private async Task ReloadModelsAsync()
    {
        _modelsStale = false;
        await _image.LoadModelsAsync();
        if (IsVideo)
            await _clip.CheckSetupAsync();
    }

    private void OnRun(object? sender, PropertyChangedEventArgs e)
    {
        ShowBar();
        if (e.PropertyName != nameof(RunProgress.Phase))
            return;
        ShowRecent();
        if (_hub.Run.IsActive)
            (_stageWide ? StageScroll : FormScroll).ScrollToTop(); // 進み具合が見えるように
    }

    private void OnHub(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CreateHub.EngineState) or nameof(CreateHub.QueueCount))
            ShowBar();
    }

    private void OnSettings(string name) => ShowBar();

    // ---- 下の帯 ----

    private void ShowOptions()
    {
        Options.Children.Clear();
        if (IsVideo)
        {
            Count("本数", 1, 8, () => _clips, v => _clips = v);
            return;
        }
        _parts.Choices(Options, "生成のしかた", [("normal", "ふつう"), ("explore", "組み合わせ探索")], () => _way, v =>
        {
            _way = v;
            _image.IsExplore = v == "explore";
            ShowOptions();
        });
        if (_way == "explore")
            return;
        Count("枚数", 1, 200, () => _count, v =>
        {
            _count = v;
            _hub.SaveUi("count", v);
        });
        Word("品質");
        var gate = _parts.Pick(Options, "品質チェック", () => [("strict", "厳しめ"), ("standard", "標準"), ("lenient", "ゆるめ")], () => _gate, v =>
        {
            _gate = v;
            _hub.SaveUi("gate", v);
        });
        (gate.Width, gate.VerticalAlignment, gate.ToolTip) = (92, VerticalAlignment.Center, "品質チェック：崩れた画像と、プロンプトに合わない画像を自動で除きます");

        void Word(string text) => Options.Children.Add(new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0) });
        void Count(string label, int min, int max, Func<int> get, Action<int> set)
        {
            Word(label);
            _parts.Number(Options, label, min, max, () => get(), v => set((int)v!.Value), width: 54).VerticalAlignment = VerticalAlignment.Center;
        }
    }

    /// <summary>作る枚数（動画なら本数）。</summary>
    internal int Count
    {
        get => IsVideo ? _clips : _count;
        set
        {
            if (IsVideo)
                _clips = value;
            else
                _count = value;
            ShowOptions();
            ShowBar();
        }
    }

    internal void ShowExplore()
    {
        (_way, _image.IsExplore) = ("explore", true);
        ShowOptions();
        ShowBar();
    }

    private int MaxAttempts => _count * Math.Max(1, _hub.Setting("attempts_factor", 5));

    private string? Blocked => IsVideo ? _clip.Blocked : _image.Blocked;

    private void ShowBar()
    {
        var run = _hub.Run;
        RunHost.Visibility = run.IsShown ? Visibility.Visible : Visibility.Collapsed;
        (QueueButton.Content, QueueButton.Visibility) = ($"予約 {_queue.Count}件", _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed);
        QueueHost.Visibility = _showQueue && _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (run.IsActive != (StopButton.Visibility == Visibility.Visible))
            _swappedAt = Environment.TickCount64;
        StopButton.Visibility = run.IsActive ? Visibility.Visible : Visibility.Collapsed;
        StartButton.Visibility = run.IsActive ? Visibility.Collapsed : Visibility.Visible;
        var explore = !IsVideo && _way == "explore";
        StartButton.Content = IsVideo ? "動画を作る" : explore ? "組み合わせを試す" : $"生成する（{_count}枚）";
        var blocked = Blocked;
        StartButton.IsEnabled = EnqueueButton.IsEnabled = blocked is null;
        StartButton.ToolTip = blocked ?? "Ctrl+Enter";
        Note.Text = blocked ?? (run.IsActive ? $"{run.Fraction:0}%" : IsVideo ? "できた動画は「生成結果」の「動画」に入ります。"
            : explore ? $"{_image.Explore.State.Cap:N0}枚" + (_image.Explore.State.UseUntil ? $"か{_image.Explore.State.Until}" : "") + "まで、組み合わせを変えながら生成します。"
            : $"採用が{_count}枚そろうまで生成します（試すのは{MaxAttempts}回まで）。");
    }

    private void OnSize(object sender, SizeChangedEventArgs e)
    {
        GuideButton.Content = e.NewSize.Width < 620 ? "？" : "生成のコツ"; // 狭い窓では、タブに場所をゆずる
        ArrangeFor(e.NewSize.Width);
    }

    private bool _stageWide = true;

    /// <summary>幅に合わせて並べる。1300px からは入力を 2 列に、820px 未満では右の欄を出さない。</summary>
    private void ArrangeFor(double width)
    {
        var (two, stage) = (width >= 1300, width >= 820);
        var form = two ? Math.Min(width * 0.57, 1000) : Math.Clamp(width * 0.44, 430, 500);
        FormColumn.Width = stage ? new GridLength(form) : new GridLength(1, GridUnitType.Star);
        StageColumn.Width = stage ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Stage.Visibility = stage ? Visibility.Visible : Visibility.Collapsed;

        (LeftColumn.Width, RightColumn.Width) = two ? (new GridLength(11, GridUnitType.Star), new GridLength(9, GridUnitType.Star)) : (new GridLength(1, GridUnitType.Star), new GridLength(0));
        Grid.SetColumn(RightCard, two ? 1 : 0);
        Grid.SetRow(RightCard, two ? 0 : 1);
        RightCard.Margin = two ? new Thickness(12, 0, 0, 0) : new Thickness(0, 12, 0, 0);

        var inline = form >= 900 && two; // 枚数などの右にボタンも入る幅か
        Grid.SetRow(Buttons, inline ? 0 : 1);
        Grid.SetColumn(Buttons, inline ? 1 : 0);
        Grid.SetColumnSpan(Buttons, inline ? 1 : 2);
        Buttons.Margin = inline ? new Thickness(16, 0, 0, 0) : new Thickness(0, 10, 0, 0);

        _twoColumns = two;
        FitPrompt();
        _heat.IsCompact = (stage ? width - form : width) < 600;
        if (stage == _stageWide)
            return;
        _stageWide = stage;
        Move(StagePanel, stage ? StageSlot : NarrowSlot);
        Move(HeatHost, stage ? StageHeat : BarHeat);
        BarHeat.Margin = new Thickness(0, stage ? 0 : 10, 0, 0);
        ShowRecent();

        static void Move(FrameworkElement part, Grid to)
        {
            ((Panel)part.Parent).Children.Remove(part);
            to.Children.Add(part);
        }
    }

    private bool _twoColumns;

    /// <summary>2 列のときは、余った高さをプロンプトの欄に使う。</summary>
    private void FitPrompt() => _image.PromptHeight = _twoColumns ? Math.Clamp(FormScroll.ActualHeight - 490, 130, 360) : 130;

    // ---- できた絵 ----

    private void OnResultsChanged()
    {
        _recentStale = true;
        if (_shown && Work.Visibility == Visibility.Visible)
            _ = LoadRecentAsync();
    }

    /// <summary>最近できた絵（動画の画面では動画）を読む。</summary>
    internal async Task LoadRecentAsync()
    {
        _recentStale = false;
        var (ask, video) = (++_recentAsk, IsVideo);
        var made = await Task.Run<List<ResultItem>>(() =>
        {
            try
            {
                return !_hub.IsReady ? [] : video ? [.. _hub.Store.Clips().Take(RecentCount).Select(c => new ResultItem(c))]
                    : [.. _hub.Store.Out(new OutFilter(OutTab.Adopted), RecentCount).Where(o => o.Image is not null).Select(o => new ResultItem(o.Image!))];
            }
            catch (SqliteException) { return []; } // 読めない間は出さない（生成結果の画面で理由を出す）
        });
        if (ask != _recentAsk)
            return;
        _made = made;
        ShowRecent();
    }

    private const int RecentCount = 30;

    /// <summary>右に並べる絵の読み込み（見本の画面）。</summary>
    internal Task Pictures => Task.WhenAll(_recent.Loading, _run.Loading);

    internal IReadOnlyList<Shot> RecentShots => _recent.Shots;

    private void ShowRecent()
    {
        var now = _hub.Run.IsShown ? _hub.Run.Shots.Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase) : []; // 進み具合の欄に出ているもの
        _recent.Show(_made.Where(i => !now.Contains(i.Path)).Select(Shot.Of));
        StageHint.Text = IsVideo ? "左で動画の中身を決めて「動画を作る」を押してください。" : "左で作りたいものを書いて「生成する」を押してください。";
        RecentTitle.Text = IsVideo ? "最近できた動画" : "最近できた絵";
        Recent.Visibility = _stageWide && _recent.Shots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        StageEmpty.Visibility = _recent.Shots.Count == 0 && !_hub.Run.IsShown && !(_showQueue && _queue.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnResults(object sender, RoutedEventArgs e) => _shell.OpenCreatePage(ShellViewModel.ResultsLabel);

    internal void ShowQueue()
    {
        _showQueue = true;
        ShowBar();
        ShowRecent();
    }

    private void OnQueueList(object sender, RoutedEventArgs e)
    {
        _showQueue = !_showQueue;
        ShowBar();
        ShowRecent();
        if (_showQueue)
            (_stageWide ? StageScroll : FormScroll).ScrollToTop();
    }

    private void OnGuide(object sender, RoutedEventArgs e) => _shell.OpenCreatePage(ShellViewModel.GuideLabel);

    // ---- 始める・予約・止める ----

    private long _swappedAt = long.MinValue / 2;

    /// <summary>「生成する」と「止める」は同じ場所で入れ替わるので、入れ替わってすぐの押しは、続けて押したものとして受けない。</summary>
    private bool JustSwapped => Environment.TickCount64 - _swappedAt < 700;

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (!JustSwapped)
            await StartAsync();
    }

    internal async Task StartAsync()
    {
        if (Blocked is not null || _hub.Run.IsActive)
            return;
        if (await RunAsync() is { Length: > 0 } error)
            _shell.StatusText = "生成を始められませんでした: " + error;
    }

    private async Task<string?> RunAsync()
    {
        if (IsVideo)
            return await _hub.StartClipsAsync(_clip.MakeRequest(_clips), null);
        var (request, error) = await _image.MakeRequestAsync(_count, MaxAttempts, _gate);
        return request is null ? error : await _hub.StartRunAsync(request, _image.FillPartsAsync);
    }

    private async Task<string?> FixAsync(string instruction) => await _image.FixAsync(instruction) ?? await RunAsync();

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        if (!JustSwapped)
            await _hub.CancelRunAsync();
    }

    private void OnEnqueue(object sender, RoutedEventArgs e)
    {
        var menu = CreatePages.Menu(EnqueueButton);
        CreatePages.Add(menu, "順番が来たら生成する", () => _ = EnqueueAsync(null));
        CreatePages.Add(menu, "時刻を決めて生成する…", () =>
        {
            if (_shell.PromptCreate("何時に生成しますか？", "「23:30」のように書いてください。過ぎた時刻なら、翌日に生成します。MediaShelfを開いたままにしておいてください。", "23:30", "予約する",
                t => ExploreState.NextTime(t, DateTimeOffset.Now) is null ? "「23:30」のように書いてください" : null) is { } text)
                _ = EnqueueAsync(ExploreState.NextTime(text, DateTimeOffset.Now));
        });
        menu.IsOpen = true;
    }

    private async Task EnqueueAsync(DateTimeOffset? at)
    {
        string? error;
        if (IsVideo)
            error = await _hub.TryAsync(() => _hub.CallAsync("rokuro_enqueue", new { req = _clip.MakeRequest(_clips), label = (string?)null, scheduledAt = at?.ToUnixTimeSeconds() }));
        else
        {
            var (request, why) = await _image.MakeRequestAsync(_count, MaxAttempts, _gate);
            if (request is null && why.Length == 0)
                return;
            var label = _image.State.Request.Trim() is { Length: > 0 } words ? words : _image.State.Body.Trim();
            error = request is null ? why : await _hub.EnqueueAsync(request, label.Length > 60 ? label[..60] : label, at);
        }
        _hub.RefreshQueue();
        _shell.StatusText = error is not null ? "予約に入れられませんでした: " + error : at is { } when ? $"{when:M/d H:mm} に生成する予約を入れました" : "予約に入れました。順番が来たら生成します";
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control || Work.Visibility != Visibility.Visible)
            return;
        e.Handled = true;
        if (e.IsRepeat)
            return; // 押しっぱなしで、終わったあとに続けて始めない
        (Keyboard.FocusedElement as UIElement)?.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)); // 数の欄を確かめてから始める
        await StartAsync();
    }

    // ---- 画像を落とす ----

    private static string[] Dropped(DragEventArgs e) => e.Data.GetData(DataFormats.FileDrop) is string[] files
        ? [.. files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp")] : [];

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = Work.Visibility == Visibility.Visible && Dropped(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDropFiles(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (Work.Visibility != Visibility.Visible || Dropped(e) is not [var first, ..] files)
            return;
        if (!IsVideo)
        {
            Mode = "img2img";
            _image.SetInitImage(first, null);
            return;
        }
        Mode = "img2vid";
        _clip.Add(files.Select(f => new ClipItem { Path = f }));
    }
}
