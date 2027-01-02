using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>動画にする画像 1 枚。</summary>
public sealed class ClipItem
{
    public string Kind { get; init; } = "file"; // image（生成した画像）・ref（参考画像）・clip（動画の続き）・file（手持ち）
    public long? Id { get; init; }
    public string Path { get; init; } = "";
    public string? Prompt { get; init; }
    public long? ParentClipId { get; init; }
    public string Motion { get; set; } = "";
    public MotionIdea[] Ideas { get; set; } = [];
}

public sealed record ClipSetup(bool ComfyReachable, ClipSet[] Sets, bool GgufInstalled);

public sealed record ClipSet(string Key, string Label, long NeedBytes, string[] MissingNodes, bool Ready);

public sealed record ClipPlan(int SourceWidth, int SourceHeight, ClipSize Size, int Frames, int Fps, long? EstimateMs);

public sealed record ClipSize(int Width, int Height);

/// <summary>生成の画面の真ん中（img2vid・txt2vid）。画像（か文）と動きの指示から、数秒の動画を作る（Kiln のろくろ）。</summary>
internal sealed class ClipForm
{
    private sealed record Tier(string Id, string Label, string Note, int[] Frames, int Default, int Fps, int Long, int Short, int Square);

    private static readonly Tier[] Tiers =
    [
        new("trial", "試し", "小さく短く、動きの指示を試します。", [33, 49], 49, 24, 640, 352, 480),
        new("standard", "標準", "ふだん使う画質です。", [49, 73, 97, 121], 121, 24, 1280, 704, 960),
        new("high", "高画質", "動きと絵が崩れにくくなります。時間がかかり、拡張ノード（ComfyUI-GGUF）も必要です。", [33, 49, 65, 81], 81, 16, 832, 480, 640),
    ];

    private static readonly (string Label, string Text)[] Motions =
    [
        ("カメラが寄る", "The camera slowly pushes in."), ("カメラが引く", "The camera slowly pulls back."), ("カメラが回り込む", "The camera slowly orbits around the subject."),
        ("横に流す", "The camera pans slowly to the right."), ("髪と服が風に揺れる", "A gentle breeze moves the hair and clothes."), ("まばたき・ほほえむ", "The subject blinks and smiles softly."),
        ("振り向く", "The subject turns their head toward the camera."), ("雨・雪が降る", "Rain falls steadily in the background."), ("光がゆらぐ", "Soft light flickers and shifts across the scene."),
        ("ほぼ止める", "Very subtle motion, the scene stays almost still."),
    ];

    private readonly FrameworkElement _owner;
    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly FormParts _parts;
    private readonly StackPanel _images = new(), _motion = new(), _setup = new();
    private readonly WrapPanel _tiles = new();
    private readonly TextBlock _plan, _tierNote;
    private readonly CheckBox _fast;
    private readonly StackPanel _orient;
    private readonly ComboBox _length;
    private ClipItem? _current;
    private ClipSetup? _ready;
    private ClipPlan? _estimate;
    private bool _text;
    private string _prompt = "", _orientation = "landscape", _tier, _japanese = "";
    private int _frames;
    private ulong? _seed;
    private bool _useFast;

    public ClipForm(FrameworkElement owner, ShellViewModel shell, CreateHub hub)
    {
        (_owner, _shell, _hub) = (owner, shell, hub);
        _parts = new FormParts(owner, () =>
        {
            Show();
            _ = PlanAsync();
        });
        _tier = hub.Setting("rokuro.tier", "standard");
        _frames = Now.Default;

        _images.Children.Add(_tiles);
        var add = _parts.Row(_images, 4);
        add.Children.Add(_parts.Button("画像を選ぶ", () => Add(CreatePages.PickImages(many: true).Select(p => new ClipItem { Path = p }))));
        add.Children.Add(_parts.Button("生成結果から選ぶ", () => _shell.OpenCreatePage(ShellViewModel.ResultsLabel)));
        _parts.Text(_images, "Sub", "「生成結果」で画像を右クリックして「動画にする」を選んでも、ここに入ります。");
        Quality.Children.Add(_setup);
        _parts.Label(Quality, "画質", 0);
        _parts.Choices(Quality, "画質", [.. Tiers.Select(t => (t.Id, t.Label))], () => _tier, v => (_tier, _frames) = (v, Tiers.First(t => t.Id == v).Default));
        _tierNote = _parts.Text(Quality, "Sub", top: 6);
        _orient = new StackPanel();
        Length.Children.Add(_orient);
        _parts.Label(_orient, "構図");
        _parts.Choices(_orient, "構図", [("landscape", "横長"), ("square", "正方形"), ("portrait", "縦長")], () => _orientation, v => _orientation = v);
        _parts.Label(Length, "長さ");
        _length = _parts.Pick(Length, "長さ", () => [.. Now.Frames.Select(f => (f.ToString(CultureInfo.InvariantCulture), $"{(double)f / Now.Fps:0.0} 秒（{f} コマ）"))], () => _frames.ToString(CultureInfo.InvariantCulture), v => _frames = int.Parse(v, CultureInfo.InvariantCulture));
        _fast = _parts.Switch(Quality, "速く作る（4ステップ。少し粗くなります）", () => _useFast, v => _useFast = v);
        _parts.Label(Length, "シード（空なら毎回新しく）");
        _parts.Box(Length, "シード", "毎回新しく", () => _seed?.ToString(CultureInfo.InvariantCulture) ?? "", t => _seed = ulong.TryParse(t.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : null);
        _plan = _parts.Text(Length, "Sub", top: 14);
        ShowMotion();
        Show();
    }

    private Tier Now => Tiers.First(t => t.Id == _tier);

    // 点ごとの欄（2027-01-02 ノードの形）
    public StackPanel Images => _images;
    public StackPanel Motion => _motion;
    public StackPanel Quality { get; } = new();
    public StackPanel Length { get; } = new();

    // 点の下に出す、今の値
    internal string ImagesText => Items.Count == 0 ? "選んでください" : $"{Items.Count:N0} 枚";

    internal string MotionText => (IsText ? _prompt : _current?.Motion ?? "").Trim() is { Length: > 0 } text ? Collecting.TextCut.Cut(text.ReplaceLineEndings(" "), 44) : IsText ? "まだ書いていません" : "画像を見て考えます";

    internal string QualityText => Now.Label + (_useFast && _tier == "high" ? "・速く作る" : "");

    internal string LengthText => $"{(double)_frames / Now.Fps:0.0} 秒" + (IsText ? _orientation switch { "portrait" => "・縦長", "square" => "・正方形", _ => "・横長" } : "");

    internal bool NeedsImages => !IsText && Items.Count == 0;

    internal bool NeedsWords => IsText && _prompt.Trim().Length == 0;

    internal bool NeedsSetup => Needed is not null;

    public List<ClipItem> Items { get; } = [];

    public event Action? Changed;

    public string Busy { get; private set; } = "";

    /// <summary>文だけから作る（txt2vid）。</summary>
    public bool IsText
    {
        get => _text;
        set
        {
            _text = value;
            if (value && _tier == "high") // 高画質のモデルは、もとの画像が要る
                (_tier, _frames) = ("standard", Tiers[1].Default);
            ShowMotion();
            Show();
        }
    }

    private ClipSet? Set(string key) => _ready?.Sets.FirstOrDefault(s => s.Key == key);

    private ClipSet? Needed => Set(_tier == "high" ? "high" : "standard") is { Ready: false } need ? need : _useFast && _tier == "high" && Set("fast") is { Ready: false } fast ? fast : null;

    public string? Blocked => Busy.Length > 0 ? Busy
        : IsText && _prompt.Trim().Length == 0 ? "どんな動画にするかを書くと作れます"
        : !IsText && Items.Count == 0 ? "動かす画像を選ぶと作れます"
        : Needed is { } need ? $"「画質」で「{need.Label}」のモデルを入れると作れます"
        : null;

    public void Add(IEnumerable<ClipItem> items)
    {
        foreach (var item in items.Where(i => Items.All(x => x.Path != i.Path)))
        {
            Items.Add(item);
            _current = item;
        }
        _ = ShowTilesAsync();
        ShowMotion();
        Show();
        _ = PlanAsync();
    }

    public void Load(GeneratePreset p)
    {
        if (p.InitImage is not { } path)
            return;
        Items.RemoveAll(i => i.Path == path);
        Add([new ClipItem { Kind = p.SourceClipId is not null ? "clip" : p.SourceImageId is not null ? "image" : "file", Id = p.SourceImageId, ParentClipId = p.SourceClipId, Path = path, Prompt = p.Body, Motion = p.Motion ?? "" }]);
        _shell.StatusText = "動かす画像に入れました。動きを決めて「動画を作る」を押してください";
    }

    private void Show()
    {
        _parts.RaiseRefresh();
        _images.Visibility = IsText ? Visibility.Collapsed : Visibility.Visible;
        _orient.Visibility = IsText ? Visibility.Visible : Visibility.Collapsed;
        _tierNote.Text = Now.Note;
        _fast.Visibility = _tier == "high" ? Visibility.Visible : Visibility.Collapsed;
        var size = IsText ? _orientation switch { "portrait" => $"{Now.Short} × {Now.Long}", "square" => $"{Now.Square} × {Now.Square}", _ => $"{Now.Long} × {Now.Short}" }
            : _estimate is { } e ? $"{e.Size.Width} × {e.Size.Height}" : "";
        var minutes = _estimate?.EstimateMs is { } ms ? ms < 60000 ? "1分未満" : $"約{Math.Round(ms / 60000.0):0}分" : "";
        _plan.Text = string.Join("・", new[] { size, minutes.Length > 0 ? $"1本{minutes}（これまでの記録から）" : "" }.Where(t => t.Length > 0));
        Changed?.Invoke();
    }

    // ---- 画像 ----

    private int _tilesTurn;

    private async Task ShowTilesAsync()
    {
        var turn = ++_tilesTurn;
        _tiles.Children.Clear();
        foreach (var item in Items.ToList())
        {
            var tile = new Button { Width = 92, Height = 112, Margin = new Thickness(0, 0, 8, 8), Padding = default, Style = _parts.Style("Tile"), ToolTip = Path.GetFileName(item.Path), Tag = ReferenceEquals(item, _current) ? "on" : null };
            System.Windows.Automation.AutomationProperties.SetName(tile, "動かす画像 " + Path.GetFileName(item.Path));
            tile.Click += (_, _) =>
            {
                _current = item;
                foreach (Button other in _tiles.Children)
                    other.Tag = ReferenceEquals(other, tile) ? "on" : null;
                ShowMotion();
                _ = PlanAsync();
            };
            tile.ContextMenuOpening += (_, _) => tile.ContextMenu = null;
            tile.MouseRightButtonUp += (_, _) =>
            {
                var menu = CreatePages.Menu(tile, atMouse: true);
                CreatePages.Add(menu, "この動きを、ほかの画像にも使う", () =>
                {
                    foreach (var other in Items)
                        other.Motion = item.Motion;
                });
                CreatePages.Add(menu, "外す", () => Remove(item));
                menu.IsOpen = true;
            };
            _tiles.Children.Add(tile);
            var picture = await Task.Run(() => CreatePages.Picture(_shell, item.Path));
            if (turn != _tilesTurn)
                return; // 待っている間に並べ直した（続けると、同じ画像が二重に並ぶ）
            if (picture is not null)
                (tile.Background, tile.Effect) = (new ImageBrush(picture) { Stretch = Stretch.UniformToFill }, CreatePages.Blur(_shell));
            else
                tile.Content = new TextBlock { Text = "読めません", FontSize = 13 };
        }
    }

    private void Remove(ClipItem item)
    {
        Items.Remove(item);
        if (ReferenceEquals(_current, item))
            _current = Items.LastOrDefault();
        _ = ShowTilesAsync();
        ShowMotion();
        Show();
        _ = PlanAsync(); // 外した画像の大きさと時間の目安を残さない
    }

    // ---- 動き ----

    private void ShowMotion()
    {
        _motion.Children.Clear();
        if (!IsText && _current is null)
            return;
        var parts = new FormParts(_owner, () => Changed?.Invoke());
        parts.Label(_motion, IsText ? "場面と動き（英語）" : "動き（英語。選んでいる画像に使います）", 0);
        var box = parts.Box(_motion, "動き", IsText ? "A quiet beach at sunset, gentle waves, the camera slowly pushes in." : "空なら、画像を見てローカルLLMが考えます", () => IsText ? _prompt : _current!.Motion, t =>
        {
            if (IsText)
                _prompt = t;
            else
                _current!.Motion = t;
        }, 90);
        if (!IsText)
        {
            var item = _current!;
            var row = parts.Row(_motion, 8);
            row.Children.Add(parts.Button("動きの案を出す", () => _ = SuggestAsync(item)));
            row.Children.Add(parts.Button("この画像を外す", () => Remove(item)));
            foreach (var idea in item.Ideas)
            {
                var pick = parts.Button(idea.SummaryJa, () => box.Text = idea.Motion);
                pick.ToolTip = idea.Motion;
                row.Children.Add(pick);
            }
        }
        parts.Label(_motion, "よく使う動き（押すと足します）", 6);
        var chips = parts.Row(_motion);
        foreach (var (label, text) in Motions)
            chips.Children.Add(parts.Button(label, () => box.Text = box.Text.Trim().Length > 0 ? box.Text.Trim() + " " + text : text));
        parts.Label(_motion, "日本語で書いて英語にする（ローカルLLM）", 6);
        var line = new DockPanel();
        var go = parts.Button("英語にする", () => _ = TranslateAsync());
        go.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(go, Dock.Right);
        line.Children.Add(go);
        parts.Box(line, "日本語の動き", "ゆっくり振り向いて、ほほえむ", () => _japanese, t => _japanese = t);
        _motion.Children.Add(line);
    }

    private async Task SuggestAsync(ClipItem item) => await BusyAsync("画像を見て、動きを考えています", async () =>
    {
        item.Ideas = await _hub.CallAsync<MotionIdea[]>("rokuro_suggest", new { path = item.Path, prompt = item.Prompt });
        if (item.Motion.Length == 0 && item.Ideas is [var first, ..])
            item.Motion = first.Motion;
        ShowMotion();
    });

    private async Task TranslateAsync()
    {
        var (asked, item) = (_japanese, IsText ? null : _current); // 待つ間にほかの画像を選んでも、頼んだ画像に入れる
        if (asked.Trim().Length > 0)
            await BusyAsync("英語にしています", async () =>
            {
                var motion = (await _hub.CallAsync<MotionIdea>("rokuro_translate", new { text = asked.Trim() })).Motion;
                if (item is null)
                    _prompt = motion;
                else
                    item.Motion = motion;
                if (_japanese == asked)
                    _japanese = "";
                ShowMotion();
            });
    }

    private async Task BusyAsync(string text, Func<Task> work)
    {
        if (Busy.Length > 0)
            return;
        Busy = text;
        Show();
        var error = await _hub.TryAsync(work);
        Busy = "";
        Show();
        if (error is not null)
            _shell.StatusText = error;
    }

    // ---- 準備・見積もり ----

    /// <summary>要るモデルがそろっているかを調べる（生成エンジンだけを起こす）。</summary>
    public async Task CheckSetupAsync()
    {
        if (!_hub.HasEngine || !_hub.IsReady)
            return;
        try { _ready = await _hub.CallAsync<ClipSetup>("rokuro_setup_status"); }
        catch (EngineException e) { _shell.StatusText = "動画の準備を調べられませんでした: " + e.Message; }
        ShowSetup();
        Show();
    }

    private void ShowSetup()
    {
        _setup.Children.Clear();
        if (_ready is null || _ready.Sets.All(s => s.Ready))
            return;
        var body = new StackPanel();
        _parts.Text(body, "Section", "動画の準備", bottom: 4);
        _parts.Text(body, "Sub", "動画を作るモデルを入れます（Hugging Face から取り、SHA-256で確かめます）。", bottom: 10);
        foreach (var set in _ready.Sets)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            if (!set.Ready && set.NeedBytes > 0)
            {
                var get = _parts.Button($"入れる（{Sizes.Text(set.NeedBytes)}）", () => _ = InstallAsync(set));
                get.Margin = default;
                DockPanel.SetDock(get, Dock.Right);
                row.Children.Add(get);
            }
            row.Children.Add(new TextBlock { FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Text = set.Label + (set.Ready ? "：入っています" : ""), TextWrapping = TextWrapping.Wrap });
            body.Children.Add(row);
        }
        if (!_ready.GgufInstalled)
            body.Children.Add(_parts.Button("高画質に要る拡張ノード（ComfyUI-GGUF）を入れる", () => _ = InstallNodeAsync()));
        _setup.Children.Add(new Border { Style = _parts.Style("Card"), Margin = new Thickness(0, 0, 0, 14), Child = body });
    }

    private async Task InstallAsync(ClipSet set)
    {
        await BusyAsync("ダウンロードを始めています", async () =>
        {
            var started = await _hub.CallAsync<string[]>("rokuro_setup_install", new { set = set.Key });
            _shell.StatusText = started.Length > 0 ? $"{started.Length}個のファイルのダウンロードを始めました（左の一覧の下で進み具合を見られます）" : "必要なファイルはそろっています";
        });
        await CheckSetupAsync();
    }

    private async Task InstallNodeAsync()
    {
        if (!_shell.ConfirmCreate("拡張ノード「ComfyUI-GGUF」を入れますか？", "GitHub から決めた版を取り、SHA-256で確かめてから ComfyUI に入れます。拡張ノードは ComfyUI の中で動くプログラムです。", [], "入れる"))
            return;
        await BusyAsync("拡張ノードを入れています", async () => _shell.StatusText = await _hub.CallAsync<string>("rokuro_install_gguf"));
        await CheckSetupAsync();
    }

    private int _planTurn;

    /// <summary>切り抜く大きさと時間の目安（生成エンジンが動いているときだけ）。</summary>
    private async Task PlanAsync()
    {
        var turn = ++_planTurn;
        if (IsText || _current is not { } item || _hub.Engine.Running is null)
        {
            _estimate = null;
            Show(); // 前の画像の目安を残さない
            return;
        }
        ClipPlan? plan = null;
        try { plan = await _hub.CallAsync<ClipPlan>("rokuro_plan", new { path = item.Path, tier = _tier, frames = _frames, fast = _useFast && _tier == "high" }); }
        catch (EngineException e) { _shell.StatusText = e.Message; }
        if (turn != _planTurn)
            return;
        _estimate = plan;
        Show();
    }

    public ClipRequest MakeRequest(int count) => new()
    {
        Items = IsText ? [new ClipSource("text", null, "", null, null, _prompt.Trim())] : [.. Items.Select(i => new ClipSource(i.Kind, i.Id, i.Path, i.Prompt, i.ParentClipId, i.Motion.Trim()))],
        Tier = _tier, Frames = _frames, Count = count, Seed = _seed, Fast = _useFast && _tier == "high", Orientation = IsText ? _orientation : null,
    };
}
