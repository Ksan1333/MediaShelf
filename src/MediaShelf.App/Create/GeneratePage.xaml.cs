using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>
/// 生成（2026-12-16）。左で作るものを決め、右で設定をそろえ、下の帯で枚数を決めて始める。生成している間は、帯が進み具合の欄に広がる。
/// 中身は画像（<see cref="ImageForm"/>）と動画（<see cref="ClipForm"/>）。生成エンジンがまだなければ、準備の画面（<see cref="SetupPanel"/>）を出す。
/// </summary>
public partial class GeneratePage : UserControl, ICreatePage
{
    private static readonly (string Id, string Label)[] ModeList = [("txt2img", "文から画像（txt2img）"), ("img2img", "画像から画像（img2img）"), ("img2vid", "画像から動画（img2vid）"), ("txt2vid", "文から動画（txt2vid）")];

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
    private bool _folded, _showQueue, _modelsStale = true;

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
        (RunHost.Content, QueueHost.Content, HeatHost.Content) = (_run, _queue, _heat);
        foreach (var (id, label) in ModeList)
        {
            var tab = new RadioButton { Style = (Style)FindResource("PageTab"), GroupName = "GenerateModes", Content = label, Tag = null, Name = id };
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
        shell.PresetArrived += TakePreset;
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
            LeftHost.ScrollToTop();
            RightHost.ScrollToTop();
            ShowOptions();
            ShowBar();
        }
    }

    public void OnShown()
    {
        _shell.CreateCountText = "";
        Loading = ShowAsync();
    }

    private async Task ShowAsync()
    {
        if (_hub.HasEngine && !_hub.IsReady && _hub.DbState != Creating.KilnDbState.Newer && await _hub.TryAsync(_hub.PrepareDatabaseAsync) is { } error)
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
    }

    public void Close()
    {
        _hub.Run.PropertyChanged -= OnRun;
        _hub.ModelsChanged -= OnModels;
        _hub.PropertyChanged -= OnHub;
        _hub.SettingsChanged -= OnSettings;
        _shell.PresetArrived -= TakePreset;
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
        if (e.PropertyName == nameof(RunProgress.Phase) && _hub.Run.IsActive)
            _folded = false;
        ShowBar();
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
        _parts.Choices(Options, "生成のしかた", [("normal", "ふつうに生成"), ("explore", "組み合わせ探索")], () => _way, v =>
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
        Word("品質チェック");
        var gate = _parts.Pick(Options, "品質チェック", () => [("strict", "厳しめ"), ("standard", "標準"), ("lenient", "ゆるめ")], () => _gate, v =>
        {
            _gate = v;
            _hub.SaveUi("gate", v);
        });
        (gate.Width, gate.VerticalAlignment, gate.ToolTip) = (110, VerticalAlignment.Center, "崩れた画像と、プロンプトに合わない画像を自動で除きます");

        void Word(string text) => Options.Children.Add(new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0) });
        void Count(string label, int min, int max, Func<int> get, Action<int> set)
        {
            Word(label);
            _parts.Number(Options, label, min, max, () => get(), v => set((int)v!.Value), width: 60).VerticalAlignment = VerticalAlignment.Center;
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
        RunHead.Visibility = run.IsShown ? Visibility.Visible : Visibility.Collapsed;
        RunHost.Visibility = _folded ? Visibility.Collapsed : Visibility.Visible;
        FoldButton.Content = _folded ? $"{run.Title}　開く" : "たたむ";
        (QueueButton.Content, QueueButton.Visibility) = ($"予約 {_queue.Count}件", _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed);
        QueueHost.Visibility = _showQueue && _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        GuideButton.Content = e.NewSize.Width < 820 ? "？" : "生成のコツ"; // 狭い窓では、タブに場所をゆずる
        _heat.IsCompact = e.NewSize.Width < 900;
    }

    private void OnFold(object sender, RoutedEventArgs e)
    {
        _folded = !_folded;
        ShowBar();
    }

    internal void ShowQueue()
    {
        _showQueue = true;
        ShowBar();
    }

    private void OnQueueList(object sender, RoutedEventArgs e)
    {
        _showQueue = !_showQueue;
        ShowBar();
    }

    private void OnGuide(object sender, RoutedEventArgs e) => _shell.OpenCreatePage(ShellViewModel.GuideLabel);

    // ---- 始める・予約・止める ----

    private async void OnStart(object sender, RoutedEventArgs e) => await StartAsync();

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

    private async void OnStop(object sender, RoutedEventArgs e) => await _hub.CancelRunAsync();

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
