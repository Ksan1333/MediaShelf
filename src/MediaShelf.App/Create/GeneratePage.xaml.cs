using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>
/// 生成（2026-12-16）。プロンプト・モデルなどの点が線で「生成結果」につながり、点を押すと、その値を変える小さな窓が開く（<see cref="FlowBoard"/>。2027-01-02）。
/// 中身は画像（<see cref="ImageForm"/>）と動画（<see cref="ClipForm"/>）。生成エンジンがまだなければ、準備の画面（<see cref="SetupPanel"/>）を出す。
/// </summary>
public partial class GeneratePage : UserControl, ICreatePage
{
    private static readonly (string Id, string Label)[] ModeList = [("txt2img", "文から画像"), ("img2img", "画像から画像"), ("img2vid", "画像から動画"), ("txt2vid", "文から動画")];

    private static readonly (string Value, string Label)[] GateNames = [("strict", "厳しめ"), ("standard", "標準"), ("lenient", "ゆるめ")];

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
    private bool _modelsStale = true;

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
        _run = new RunPanel(shell, hub);
        _queue = new QueuePanel(this, shell, hub);
        _heat = new HeatCard(shell, hub);
        HeatHost.Content = _heat;
        _ways.Children.Add(Options);
        _wayNote = _parts.Text(_ways, "Sub", top: 10);
        _ways.Children.Add(_image.Way);
        MakeStage();
        Board.Opened += node => OpenNode(node.Id);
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
        shell.PresetArrived += TakePreset;
        hub.Run.Shots.CollectionChanged += OnShots;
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
                if (!SetupPanel.IsNeeded(_hub))
                    _ = _clip.CheckSetupAsync();
            }
            else
            {
                _image.IsImg2Img = value == "img2img";
            }
            CloseNode();
            Board.Show(IsVideo ? ClipNodes() : ImageNodes());
            _goalPath = null;
            BoardScroll.ScrollToTop();
            ShowOptions();
            ShowBar();
        }
    }

    public void OnShown()
    {
        _shell.CreateCountText = "";
        _image.Assist.Show(); // 設定で Venice を入れた・切ったあと
        Loading = ShowAsync();
    }

    public void OnHidden()
    {
        CloseNode();
        _image.Assist.Stop();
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
            _modelsStale |= _image.ModelsFailed; // 読めなかったら、次に開いたときに読み直す
        }
        TakePreset();
        ShowBar();
    }

    public void Close()
    {
        _hub.Run.PropertyChanged -= OnRun;
        _hub.ModelsChanged -= OnModels;
        _hub.Run.Shots.CollectionChanged -= OnShots;
        _hub.PropertyChanged -= OnHub;
        _hub.SettingsChanged -= OnSettings;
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
        _image.ShowTranslate();
        if (_hub.Run.IsActive)
            CloseNode(); // 盤の「生成結果」で進み具合を見せる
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
        var gate = _parts.Pick(Options, "品質チェック", () => GateNames, () => _gate, v =>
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
        _run.Visibility = run.IsShown ? Visibility.Visible : Visibility.Collapsed;
        (QueueButton.Content, QueueButton.Visibility) = ($"予約 {_queue.Count}件", _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed);
        _queueCard.Visibility = _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _stageEmpty.Visibility = run.IsShown || _queue.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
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
        if (Board.Buttons.Count == 0) // まだ並べていない
            return;
        Board.Refresh();
        ShowGoal();
    }

    private void OnSize(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        GuideButton.Content = width < 620 ? "？" : "生成のコツ"; // 狭い窓では、タブに場所をゆずる
        var below = width < 860; // ボタンを、温度の下の段に置くか
        Grid.SetRow(Buttons, below ? 1 : 0);
        Grid.SetColumn(Buttons, below ? 0 : 1);
        Grid.SetColumnSpan(Buttons, below ? 2 : 1);
        Buttons.Margin = below ? new Thickness(0, 10, 0, 0) : new Thickness(16, 0, 0, 0);
        _heat.IsCompact = (below ? width : width - 440) < 600;
    }

    /// <summary>盤は、見えている所いっぱいに広げる（入りきらなければ、下へ送る）。</summary>
    private void OnBoardRoom(object sender, SizeChangedEventArgs e)
    {
        Board.Room = BoardScroll.ActualHeight;
        Board.InvalidateMeasure();
    }

    // ---- 点 ----

    private const string Goal = "goal";

    private FlowNode GoalNode() => new(Goal, "生成結果", "\uE91B", 2, () => "", _stage);

    private FlowNode WayNode() => new("way", IsVideo ? "本数" : "枚数と品質", "\uE8EF", 1,
        () => IsVideo ? $"{_clips} 本" : _way == "explore" ? "組み合わせ探索" : $"{_count} 枚・{GateNames.First(g => g.Value == _gate).Label}", _ways) { To = [Goal] };

    private IReadOnlyList<FlowNode> ImageNodes() =>
    [
        new("init", "もとの画像", "\uE8B9", 0, () => _image.InitText, _image.Init) { To = ["shape"], IsShown = () => _image.IsImg2Img, NeedsCare = () => _image.State.InitImage.Length == 0 },
        new("prompt", "プロンプト", "\uE70F", 0, () => _image.PromptValue, _image.Prompt) { To = ["shape", "finish"], NeedsCare = () => _image.State.Body.Trim().Length == 0 },
        new("model", "モデル", "\uE7B8", 0, () => _image.ModelText, _image.Model) { To = ["finish", "values"], NeedsCare = () => _image.NeedsModel },
        new("lora", "LoRA", "\uE790", 0, () => _image.LoraText, _image.Lora) { To = ["values"], IsOn = () => _image.ActiveLoras.Any(), NeedsCare = () => _image.HasMissingLora },
        new("negative", "ネガティブ", "\uE733", 0, () => _image.NegativeText, _image.Negative) { To = ["values", "way"] },
        new("shape", "構図と大きさ", "\uE799", 1, () => _image.ShapeText, _image.Shape) { To = [Goal] },
        new("finish", "仕上げ", "\uE771", 1, () => _image.FinishText, _image.Finish) { To = [Goal], IsOn = () => _image.State.Hires is not null || _image.State.Upscale || _image.State.ThenClip },
        new("values", "生成の値", "\uE9E9", 1, () => _image.ValuesText, _image.Values) { To = [Goal] },
        WayNode(), GoalNode(),
    ];

    private IReadOnlyList<FlowNode> ClipNodes() =>
    [
        new("images", "動かす画像", "\uE8B9", 0, () => _clip.ImagesText, _clip.Images) { To = ["quality", "length"], IsShown = () => !_clip.IsText, NeedsCare = () => _clip.NeedsImages },
        new("motion", _clip.IsText ? "どんな動画か" : "動き", "\uE70F", 0, () => _clip.MotionText, _clip.Motion) { To = ["length", "way"], IsShown = () => _clip.IsText || _clip.Items.Count > 0, NeedsCare = () => _clip.NeedsWords },
        new("quality", "画質", "\uE7F4", 1, () => _clip.QualityText, _clip.Quality) { To = [Goal], NeedsCare = () => _clip.NeedsSetup },
        new("length", _clip.IsText ? "長さと構図" : "長さ", "\uE916", 1, () => _clip.LengthText, _clip.Length) { To = [Goal] },
        WayNode(), GoalNode(),
    ];

    /// <summary>開いている点（なければ null）。</summary>
    internal string? OpenedNode { get; private set; }

    /// <summary>点の値を変える窓を開く。</summary>
    internal void OpenNode(string id)
    {
        var tile = Board.TileOf(id);
        OpenedNode = id;
        (SheetGlyph.Text, SheetTitle.Text, SheetHost.Content) = (tile.Glyph, tile.Title, tile.Node.Editor);
        SheetScroll.ScrollToTop();
        Sheet.Visibility = Visibility.Visible;
        Board.IsPaused = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (OpenedNode == id && !SheetHost.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)))
                SheetClose.Focus();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    internal void CloseNode()
    {
        if (OpenedNode is not { } id)
            return;
        OpenedNode = null;
        var inside = Sheet.IsKeyboardFocusWithin;
        SheetClose.Focus(); // 書きかけの数の欄を確かめてから閉じる
        SheetHost.Content = null;
        Sheet.Visibility = Visibility.Collapsed;
        Board.IsPaused = false;
        Board.Refresh();
        if (inside)
            Board.ButtonOf(id).Focus();
    }

    private void OnSheetClose(object sender, RoutedEventArgs e) => CloseNode();

    private void OnShade(object sender, MouseButtonEventArgs e)
    {
        CloseNode();
        e.Handled = true;
    }

    // ---- 生成結果 ----

    private readonly StackPanel _stage = new(), _ways = new();
    private readonly WrapPanel Options = new();
    private readonly Border _queueCard = new() { Margin = new Thickness(0, 18, 0, 0) };
    private TextBlock _stageEmpty = null!, _wayNote = null!;

    /// <summary>「生成結果」の点の窓: 進み具合・できた絵・予約。</summary>
    private void MakeStage()
    {
        _queueCard.Child = _queue;
        _stageEmpty = _parts.Text(_stage, "Sub", "生成すると、進み具合とできたものがここに並びます。");
        _stage.Children.Add(_run);
        _stage.Children.Add(_queueCard);
        var all = _parts.Button("「生成結果」の画面で全部見る", () => _shell.OpenCreatePage(ShellViewModel.ResultsLabel));
        (all.HorizontalAlignment, all.Margin) = (HorizontalAlignment.Left, new Thickness(0, 16, 0, 0));
        _stage.Children.Add(all);
    }

    /// <summary>絵の読み込み（見本の画面）。</summary>
    internal Task Pictures => Task.WhenAll(_run.Loading, _goalPicture);

    private Task _goalPicture = Task.CompletedTask;

    private void OnShots(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => ShowBar();

    /// <summary>「生成結果」の点: 今の生成の進み具合と、いちばん新しい絵（前の生成の絵は出さない）。</summary>
    private void ShowGoal()
    {
        var (run, tile) = (_hub.Run, Board.TileOf(Goal));
        tile.Title = run.IsShown ? run.Title : "生成結果";
        tile.Value = run.IsActive ? run.CountText.Length > 0 && run.Phase != RunPhase.Preparing ? run.CountText : run.StepText
            : run.IsShown ? run.Message.Length > 0 ? run.Message : run.CountText : _queue.Count > 0 ? $"予約 {_queue.Count} 件" : "できたものがここに出ます";
        Board.Progress = run.IsActive ? run.Fraction / 100.0 : null;
        var path = run.IsShown && run.Shots.Count > 0 ? run.Shots[0].Path : null;
        if (path == _goalPath)
            return;
        _goalPath = path;
        _goalPicture = LoadAsync();

        async Task LoadAsync()
        {
            var picture = path is null ? null : await Task.Run(() => Collect.SitePicture.Load(path, 400));
            if (_goalPath == path)
                Board.TileOf(Goal).Picture = picture;
        }
    }

    private string? _goalPath;

    internal void ShowQueue() => OpenNode(Goal);

    private void OnQueueList(object sender, RoutedEventArgs e) => OpenNode(Goal);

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
            if (request is { } ready)
                (request, why) = await _image.FillForQueueAsync(ready);
            var label = _image.State.Request.Trim() is { Length: > 0 } words ? words : _image.State.Body.Trim();
            error = request is null ? why : await _hub.EnqueueAsync(request, Collecting.TextCut.Cut(label, 60), at);
        }
        _hub.RefreshQueue();
        _shell.StatusText = error is not null ? "予約に入れられませんでした: " + error : at is { } when ? $"{when:M/d H:mm} に生成する予約を入れました" : "予約に入れました。順番が来たら生成します";
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && OpenedNode is not null)
        {
            CloseNode();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control || Work.Visibility != Visibility.Visible)
            return;
        e.Handled = true;
        if (e.IsRepeat)
            return; // 押しっぱなしで、終わったあとに続けて始めない
        (Keyboard.FocusedElement as UIElement)?.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)); // 数の欄を確かめてから始める
        CloseNode();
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
