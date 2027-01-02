using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>
/// 生成の画面の入力（txt2img・img2img）。「何を作るか」（Left）と「生成の設定」（Right）。
/// 設定は <see cref="GenerateState"/> に持ち、生成エンジンに渡す形（<see cref="RunRequest"/>）を作る（ImageForm.Request.cs）。
/// </summary>
internal sealed partial class ImageForm
{

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly FrameworkElement _owner;
    private readonly FormParts _parts;
    private readonly DispatcherTimer _later;
    private List<LocalModel> _models = [];
    private (string Text, GenerateState Before)? _aligned;
    private int _align;

    private readonly Border _initCard, _exploreCard;
    private readonly Border _initPicture = new() { Height = 170, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBlock _initText, _draftNote, _bodyNote, _warnings, _alignText, _loraNote, _negative, _negativeNote;
    private readonly Button _undo;
    private readonly TextBox _prompt;
    private readonly Button _translate, _untranslate;
    private readonly TextBlock _translateNote;
    private readonly StackPanel _variables = new(), _loras = new(), _hires = new(), _partsPanel = new(), _partsReady = new(), _negativeFields = new();

    public ImageForm(FrameworkElement owner, ShellViewModel shell, CreateHub hub)
    {
        (_owner, _shell, _hub) = (owner, shell, hub);
        State = hub.Ui<GenerateState>("generate") ?? new GenerateState();
        // 2026-12-22 ユーザー希望「生成画面の作りたい絵を消そう（日本語部分）」: 欄をなくしたので、前に書いた文から見えないまま考え直さないように空にする
        (State.Request, State.DraftedFrom, State.DraftedBody) = ("", "", "");
        _parts = new FormParts(owner, OnChanged);
        _later = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _later.Tick += (_, _) =>
        {
            SaveNow();
            _ = CheckAsync();
        };

        // 点ごとの欄（2027-01-02 ノードの形。GeneratePage が、点を押したときに小さな窓で開く）
        var init = new StackPanel();
        _initCard = new Border { Margin = new Thickness(0, 0, 0, 14), Child = init };
        Init.Children.Add(_initCard);
        _parts.Label(init, "もとの画像", 0);
        init.Children.Add(_initPicture);
        _initText = _parts.Text(init, "Sub", bottom: 8);
        var initRow = _parts.Row(init);
        initRow.Children.Add(_parts.Button("画像を選ぶ", () =>
        {
            if (CreatePages.PickImages(many: false) is [var path])
                SetInitImage(path, null);
        }));
        initRow.Children.Add(_parts.Button("生成結果から選ぶ", () => _shell.OpenCreatePage(ShellViewModel.ResultsLabel)));
        _parts.Number(_parts.Cell(_parts.Row(init), "描き直す強さ（0.05〜1。小さいほどもとの画像に近い）"), "描き直す強さ", 0.05, 1, () => State.InitDenoise, v => State.InitDenoise = v!.Value);

        // モデルとLoRA（ユーザー「モデルとLoRAって一緒に出来るのではないか」。LoRA は合うモデルでだけ効くので、並べて選ぶ）
        _parts.Label(Model, $"モデル（{CreateHelp.Of("model")}）", 0);
        _parts.Pick(Model, "モデル", () => [.. _models.Where(m => m is { Kind: "Checkpoint", Archived: false }).Select(m => (m.Name, m.Title))], () => State.Checkpoint, PickCheckpoint, "モデルを選んでください");
        _alignText = _parts.Text(Model, "Sub", top: 6);
        _undo = _parts.Button("元に戻す", Undo);
        (_undo.HorizontalAlignment, _undo.Margin) = (HorizontalAlignment.Left, new Thickness(0, 6, 0, 0));
        Model.Children.Add(_undo);
        Model.Children.Add(_partsPanel);
        // 足すボタンは見出しの右に置いて、1 行にまとめる（2026-12-22 ユーザー「何を作るかのセクションがスクロール必要になっちゃってる」）
        var loraHead = new DockPanel { Margin = new Thickness(0, 12, 0, 8) };
        var loraRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(loraRow, Dock.Right);
        loraHead.Children.Add(loraRow);
        loraRow.Children.Add(_parts.MenuButton("LoRAを足す", FillLoraMenu));
        loraRow.Children.Add(_parts.MenuButton("組から足す", FillGroups));
        var loraLabel = _parts.Label(loraHead, "LoRA（絵柄などを足すもの）", 0);
        (loraLabel.Margin, loraLabel.VerticalAlignment) = (new Thickness(0), VerticalAlignment.Center);
        Lora.Children.Add(loraHead);
        Lora.Children.Add(_loras);
        _parts.Help(Lora, () => State.Loras.Count > 0 ? CreateHelp.Of("lora") : "", 0).Margin = new Thickness(0, 0, 0, 8);
        _loraNote = _parts.Text(Lora, "Sub");

        Explore = new ExploreForm(owner, hub, hub.Ui<ExploreState>("explore") ?? new ExploreState(), UsableLoras, Fits, () =>
        {
            _hub.SaveUi("explore", Explore!.State);
            Changed?.Invoke();
        });
        _exploreCard = new Border { Margin = new Thickness(0, 14, 0, 0), Child = Explore, Visibility = Visibility.Collapsed };
        Way.Children.Add(_exploreCard);

        Assist = new AssistPanel(owner, shell, hub, () => State.Body, Setting, idea =>
        {
            State.Body = idea.Body;
            foreach (var l in ActiveLoras)
                State.Body = PromptText.Add(State.Body, HeadsOf(l.Name));
            if (idea.Orientation.Length > 0 && !State.OrientationPicked && State.Size is null && !IsImg2Img)
                State.Orientation = idea.Orientation;
            OnChanged();
        });
        Prompt.Children.Add(Assist);
        // プロンプト。見出しの右に、入れるもとを置く
        var head = new DockPanel { Margin = new Thickness(0, 14, 0, 6) };
        var from = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(from, Dock.Right);
        head.Children.Add(from);
        from.Children.Add(_parts.MenuButton("保存したプロンプトから", FillRecipes));
        var keep = _parts.Button("保存", SaveRecipe);
        keep.ToolTip = "このプロンプトに名前を付けて保存します";
        from.Children.Add(keep);
        from.Children.Add(_parts.Button("参考画像から", () => _shell.OpenCreatePage(ShellViewModel.ResultsLabel)));
        var promptLabel = _parts.Label(head, "プロンプト", 0);
        (promptLabel.Margin, promptLabel.VerticalAlignment) = (new Thickness(0), VerticalAlignment.Center);
        Prompt.Children.Add(head);
        _draftNote = _parts.Text(Prompt, "Sub");
        _prompt = _parts.Box(Prompt, "プロンプト", "英語で書きます。日本語で書いて、下の「日本語を英語にする」で直すこともできます", () => State.Body, t => State.Body = t, 150);
        _prompt.MaxHeight = 320;
        var words = _parts.Row(Prompt, 8);
        words.Children.Add(_translate = _parts.Button("日本語を英語にする", () => _ = TranslateAsync()));
        words.Children.Add(_untranslate = _parts.Button("元に戻す", Untranslate));
        _untranslate.ToolTip = "英語にする前の文に戻します";
        words.Children.Add(_translateNote = new TextBlock { Style = _parts.Style("Sub"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        _bodyNote = _parts.Text(Prompt, "Sub", top: 6);
        Prompt.Children.Add(_variables);
        _warnings = _parts.Text(Prompt, "Warn", top: 8);

        var sizeRow = _parts.Row(Shape, 6);
        _parts.Choices(_parts.Cell(sizeRow, "構図"), "構図", [("portrait", "縦長"), ("square", "正方形"), ("landscape", "横長")], () => State.Orientation, v => (State.Orientation, State.OrientationPicked, State.Size) = (v, true, null));
        var size = new StackPanel { Orientation = Orientation.Horizontal }; // 幅と高さは、折り返しても並べておく
        sizeRow.Children.Add(size);
        _parts.Number(_parts.Cell(size, "幅"), "幅", 64, 4096, () => State.SizeFor(IsImg2Img).Width, v => State.Size = [Round8(v!.Value), State.SizeFor(IsImg2Img).Height], width: 62);
        _parts.Number(_parts.Cell(size, "高さ"), "高さ", 64, 4096, () => State.SizeFor(IsImg2Img).Height, v => State.Size = [State.SizeFor(IsImg2Img).Width, Round8(v!.Value)], width: 62);
        _parts.Help(Shape, "size");

        // プロンプトの道具は、プロンプトの下に置く
        var (finish, tools, negative, running) = (Finish, new StackPanel(), Negative, Values);
        Prompt.Children.Add(tools);
        _parts.Switch(finish, "高解像度化（拡大して、もう一度描き込む）", () => State.Hires is not null, on => State.Hires = on ? new HiresSpec(1.5, 0, 0.4, null, Upscalers()[0].Value is "lanczos" ? "lanczos" : Upscalers()[0].Value) : null, top: 6);
        _parts.Help(finish, "hires", 0, SwitchText);
        finish.Children.Add(_hires);
        _parts.NumberLine(_hires, "倍率", "hiresScale", 1, 4, () => State.Hires?.Scale, v => SetHires(h => h with { Scale = v!.Value }), "高解像度化の倍率");
        _parts.NumberLine(_hires, "2回目の強さ", "hiresDenoise", 0, 1, () => State.Hires?.Denoise, v => SetHires(h => h with { Denoise = v!.Value }));
        _parts.NumberLine(_hires, "2回目のステップ", "hiresSteps", 0, 150, () => State.Hires?.Steps, v => SetHires(h => h with { Steps = (int)v!.Value }), "2回目のステップ（0なら同じ）");
        _parts.Label(_hires, "拡大のしかた", 12);
        _parts.Pick(_hires, "拡大のしかた", Upscalers, () => State.Hires?.Upscaler ?? "", v => SetHires(h => h with { Upscaler = v }));
        _parts.Help(_hires, "upscaler");
        _parts.Switch(finish, $"採用したらアップスケールもする（×{hub.Setting("upscale_factor", 2.0):0.#}）", () => State.Upscale, v => State.Upscale = v);
        _parts.Help(finish, "upscale", 0, SwitchText);
        _parts.Switch(finish, "採用した画像を動画にもする（img2vid）", () => State.ThenClip, v => State.ThenClip = v);
        _parts.Help(finish, "clip", 0, SwitchText);
        var motion = new StackPanel();
        finish.Children.Add(motion);
        _parts.Label(motion, "動画にするときの動き（空なら、画像を見てLLMが考えます）", 8);
        _parts.Box(motion, "動画にするときの動き", "The camera slowly pushes in.", () => State.ClipMotion, t => State.ClipMotion = t);
        _parts.Refresh += () => motion.Visibility = State.ThenClip ? Visibility.Visible : Visibility.Collapsed;

        var toolRow = _parts.Row(tools, 10);
        toolRow.Children.Add(_parts.MenuButton("キャラクターを足す", FillCharacters));
        toolRow.Children.Add(_parts.MenuButton("ワイルドカードを足す", menu =>
        {
            foreach (var w in _hub.Store.Wildcards())
                CreatePages.Add(menu, $"{w.Name}（{w.Items.Length:N0} 語から毎回1つ）", () => SetBody(State.Body.TrimEnd().TrimEnd(',') is { Length: > 0 } b ? $"{b}, __{w.Name}__" : $"__{w.Name}__"));
        }));
        toolRow.Children.Add(_parts.Button("プロンプトを空にする", () => SetBody("")));
        _parts.Label(tools, "必ず写っていてほしいもの（品質チェックで確かめます。英語のタグをカンマで区切る）", 10);
        _parts.Box(tools, "必ず写っていてほしいもの", "umbrella, cat", () => State.KeyTags, t => State.KeyTags = t);

        _parts.Label(negative, "ネガティブに足す（入れたくないもの）", 10);
        _negativeNote = _parts.Text(negative, "Sub", bottom: 6);
        negative.Children.Add(_negativeFields);
        var chips = _parts.Row(_negativeFields);
        foreach (var (name, tags) in NegativePresets)
            _parts.Chip(chips, name, () => State.NegativePresets.Contains(name), on =>
            {
                State.NegativePresets.Remove(name);
                if (on)
                    State.NegativePresets.Add(name);
            }).ToolTip = tags;
        _parts.Box(_negativeFields, "ネガティブに足す語", "カンマで区切って書きます", () => State.ExtraNegative, t => State.ExtraNegative = t);
        _parts.Label(_negativeFields, "ネガティブを自分で全部書く（書くと、上のものは使いません）");
        _parts.Box(_negativeFields, "自分で書くネガティブ", "空なら、ベースモデルに合わせて自動で入れます", () => State.OwnNegative, t => State.OwnNegative = t, 60);
        var composed = _parts.Button("できあがったプロンプトを見る", () => _ = ShowComposedAsync());
        (composed.HorizontalAlignment, composed.Margin) = (HorizontalAlignment.Left, new Thickness(0, 12, 0, 6));
        negative.Children.Add(composed);
        _negative = _parts.Text(negative, "Sub");

        _parts.Label(running, "ベースモデル（モデルを選ぶと合わせます）", 10);
        _parts.Pick(running, "ベースモデル", () => CreatePages.BaseModels, () => State.BaseModel, v => (State.BaseModel, State.Size) = (v, null));
        _parts.Help(running, "base");
        var auto = _parts.Button("おすすめの設定にする", () => _ = AlignAsync(State.Checkpoint));
        (auto.HorizontalAlignment, auto.Margin) = (HorizontalAlignment.Left, new Thickness(0, 10, 0, 0));
        running.Children.Add(auto);
        _parts.NumberLine(running, "ステップ数", "steps", 1, 150, () => State.Steps, v => State.Steps = (int)v!.Value);
        _parts.NumberLine(running, "CFG", "cfg", 1, 30, () => State.Cfg, v => State.Cfg = v!.Value);
        _parts.NumberLine(running, "Clip skip", "clipSkip", 1, 12, () => State.ClipSkip, v => State.ClipSkip = (int)v!.Value);
        _parts.Label(running, "サンプラー");
        _parts.Pick(running, "サンプラー", () => [.. CreateHelp.Samplers.Select(s => s.Value).Append(State.Sampler).Distinct().Select(s => (s, s))], () => State.Sampler, v => State.Sampler = v);
        _parts.Help(running, () => CreateHelp.Picked("sampler", CreateHelp.Samplers, State.Sampler));
        _parts.Label(running, "スケジューラー");
        _parts.Pick(running, "スケジューラー", () => [.. CreateHelp.Schedulers.Select(s => s.Value).Append(State.Scheduler).Distinct().Select(s => (s, s))], () => State.Scheduler, v => State.Scheduler = v);
        _parts.Help(running, () => CreateHelp.Picked("scheduler", CreateHelp.Schedulers, State.Scheduler));
        _parts.Label(running, "シード（空なら毎回新しく。同じ番号なら同じ絵になります）");
        _parts.Box(running, "シード", "毎回新しく", () => State.Seed?.ToString(CultureInfo.InvariantCulture) ?? "", t => State.Seed = ulong.TryParse(t.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : null);
        _parts.Help(running, "seed");
        var flowLabel = _parts.Label(running, "ワークフロー（設定の「作る」で取り込んだもの）");
        var flow = _parts.Pick(running, "ワークフロー", () => [("", "標準（MediaShelfが組む）"), .. Workflows()], () => State.WorkflowId?.ToString(CultureInfo.InvariantCulture) ?? "",
            v => State.WorkflowId = v.Length > 0 ? long.Parse(v, CultureInfo.InvariantCulture) : null);
        // 取り込んだワークフローがなければ、選ぶものがないので出さない（2026-12-19）
        _parts.Refresh += () => flow.Visibility = flowLabel.Visibility = flow.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        running.Children.Add(_partsReady);
        ShowAll();
    }

    /// <summary>スイッチの下の説明を、スイッチの文にそろえる幅。</summary>
    private const double SwitchText = 46;


    private IEnumerable<(string, string)> Workflows()
    {
        try { return _hub.IsReady ? _hub.Store.Workflows().Select(w => (w.Id.ToString(CultureInfo.InvariantCulture), w.Name)) : []; }
        catch (Microsoft.Data.Sqlite.SqliteException) { return []; } // 読めない間は、標準だけ
    }

    internal static int Round8(double v) => Math.Max(64, (int)Math.Round(v / 8) * 8);

    private void SetHires(Func<HiresSpec, HiresSpec> change)
    {
        if (State.Hires is { } h)
            State.Hires = change(h);
    }

    // 点ごとの欄
    public StackPanel Init { get; } = new();
    public StackPanel Model { get; } = new();
    public StackPanel Lora { get; } = new();
    public StackPanel Prompt { get; } = new();
    public StackPanel Negative { get; } = new();
    public StackPanel Shape { get; } = new();
    public StackPanel Finish { get; } = new();
    public StackPanel Values { get; } = new();
    /// <summary>組み合わせ探索の欄（「枚数と品質」の中。探索のときだけ）。</summary>
    public StackPanel Way { get; } = new();

    /// <summary>「Veniceに考えてもらう」の欄。</summary>
    public AssistPanel Assist { get; }

    /// <summary>Venice に、プロンプトといっしょに送るもの（モデルと LoRA の名前・トリガー語・生成の値）。</summary>
    private PromptSetting Setting() => new(State.BaseModel, State.Checkpoint.Length > 0 ? ModelText : "",
        [.. ActiveLoras.Select(l => NameOfLora(l.Name) + (HeadsOf(l.Name) is { Count: > 0 } words ? $"（使うときの語: {string.Join(", ", words)}）" : ""))],
        $"{State.Steps} ステップ・CFG {State.Cfg:0.##}・{State.Sampler}");

    // 点の下に出す、今の値
    internal string InitText => State.InitImage.Length == 0 ? "選んでください" : $"{State.InitWidth} × {State.InitHeight}・強さ {State.InitDenoise:0.##}";

    internal string ModelText => State.Checkpoint.Length == 0 ? "選んでください" : Find("Checkpoint", State.Checkpoint)?.Title ?? CreatePages.Short(State.Checkpoint);

    internal string LoraText => ActiveLoras.ToList() switch
    {
        [] => "なし",
        [var one] => $"{NameOfLora(one.Name)} {one.Strength:0.##}",
        var all => $"{NameOfLora(all[0].Name)} ほか {all.Count - 1}",
    };

    private string NameOfLora(string name) => Find("LORA", name)?.Title ?? CreatePages.Short(name);

    internal string PromptValue => State.Body.Trim() is { Length: > 0 } body ? Collecting.TextCut.Cut(body.ReplaceLineEndings(" "), 44) : "まだ書いていません";

    internal string NegativeText => State.OwnNegative.Trim().Length > 0 ? "自分で書いたもの" : State.NegativePresets.Count + (State.ExtraNegative.Trim().Length > 0 ? 1 : 0) is > 0 and var n ? $"自動＋{n}" : "自動";

    internal string ShapeText => State.SizeFor(IsImg2Img) is var (w, h) ? $"{(w == h ? "正方形" : w > h ? "横長" : "縦長")} {w} × {h}" : "";

    internal string FinishText => string.Join("・", new[] { State.Hires is { } hires ? $"高解像度化 ×{hires.Scale:0.##}" : "", State.Upscale ? "アップスケール" : "", State.ThenClip ? "動画にも" : "" }.Where(t => t.Length > 0)) is { Length: > 0 } text ? text : "なし";

    internal string ValuesText => $"{State.Steps} ステップ・CFG {State.Cfg:0.##}" + (State.Seed is null ? "" : "・シード固定");

    internal bool HasMissingLora => MissingLoras().Count > 0;

    internal bool NeedsModel => State.Checkpoint.Length == 0 || IsCheckpointMissing;

    public GenerateState State { get; }

    public ExploreForm Explore { get; }

    /// <summary>欄が変わった（下の帯の説明・押せるかを見直す）。</summary>
    public event Action? Changed;

    /// <summary>LLM・生成エンジンに頼んでいる間の説明（なければ空）。</summary>
    public string Busy { get; private set; } = "";

    private bool _img2img, _explore;

    public bool IsImg2Img
    {
        get => _img2img;
        set
        {
            _img2img = value;
            ShowAll();
        }
    }

    public bool IsExplore
    {
        get => _explore;
        set
        {
            _explore = value;
            _exploreCard.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Changed?.Invoke();
        }
    }

    /// <summary>今は生成できない理由（できるなら null）。</summary>
    public string? Blocked => Busy.Length > 0 ? Busy
        : State.Checkpoint.Length == 0 ? "モデルを選ぶと生成できます"
        : IsCheckpointMissing ? "選んでいるモデルがありません（OFFにしたか、消したもの）。モデルを選び直すと生成できます"
        : State.Body.Trim().Length == 0 ? "プロンプトを書くと生成できます"
        : IsImg2Img && State.InitImage.Length == 0 ? "もとの画像を選ぶと生成できます"
        : MissingLoras().Count > 0 ? "ComfyUIにないLoRAがあります。ONにするか、外すと生成できます"
        : IsExplore && Explore.State.LoraGroups.Any(g => g.Loras.Length > 0) && Explore.State.Combos(Fits) <= 1 ? "選んでいるモデルに合うLoRAが組にありません。モデルを替えるか、合うLoRAを足すと生成できます"
        : IsExplore && Explore.State.UseUntil && ExploreState.NextTime(Explore.State.Until, DateTimeOffset.Now) is null ? "止める時刻を「07:00」のように書いてください"
        : null;

    private IEnumerable<(string Name, string Tags)> NegativePresets => NegativePresetsOf(_hub);

    internal static IEnumerable<(string Name, string Tags)> NegativePresetsOf(CreateHub hub) =>
        hub.Setting<NegativePreset[]?>("negative_presets", null) is { } own ? own.Select(p => (p.Name, p.Tags)) : EngineDefaults.NegativePresets;

    private sealed record NegativePreset(string Name, string Tags);

    private IReadOnlyList<(string Value, string Label)> Upscalers() => UpscalersOf(_models);

    internal static IReadOnlyList<(string Value, string Label)> UpscalersOf(IEnumerable<LocalModel> models) =>
        [.. models.Where(m => m is { Kind: "Upscaler", Archived: false }).Select(m => (m.Name.Replace('/', '\\'), m.Title)), ("lanczos", "ふつうに拡大（lanczos）"), ("latent", "潜在空間で拡大（latent。強さは0.5以上）")];

    private void OnChanged()
    {
        ShowAll();
        _later.Stop();
        _later.Start();
    }

    /// <summary>手持ちのモデルを読み直す。</summary>
    public async Task LoadModelsAsync()
    {
        var turn = ++_modelsTurn;
        ModelsFailed = false;
        var on = await ReadModelsAsync(false);
        if (turn != _modelsTurn)
            return;
        ShowModels(CreateHub.WithArchived(on, _models));
        var off = await ReadModelsAsync(true); // 退避先は遅い外付けのことがあるので、あとから足す
        if (turn == _modelsTurn)
            ShowModels([.. on, .. off]);
    }

    private int _modelsTurn;

    /// <summary>モデルの一覧を読めなかった（空なのは、モデルがないからではない）。</summary>
    internal bool ModelsFailed { get; private set; }

    private Task<List<LocalModel>> ReadModelsAsync(bool archived) => Task.Run(() =>
    {
        try { return _hub.IsReady ? _hub.Models.List(archived) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or KilnSettingsBrokenException)
        {
            ModelsFailed = true;
            return [];
        }
    });

    private void ShowModels(List<LocalModel> models)
    {
        var genres = _hub.Setting<Dictionary<string, string>>("lora_genres", []);
        _models = [.. models.Select(m => genres.TryGetValue(CreateHub.LoraKey(m.Name), out var g) ? m with { Genre = g } : m)];
        if (State.Checkpoint.Length == 0 && _models.FirstOrDefault(m => m is { Kind: "Checkpoint", Archived: false }) is { } first)
        {
            State.Checkpoint = first.Name;
            State.BaseModel = CreatePages.BaseFor(first, State.BaseModel);
        }
        _shownLoras = "\0"; // 名前が分かったので描き直す
        _shownFamily = null;
        ShowAll();
    }

    /// <summary>今の値を全部の欄に出す。</summary>
    private void ShowAll()
    {
        _parts.RaiseRefresh();
        _initCard.Visibility = IsImg2Img ? Visibility.Visible : Visibility.Collapsed;
        _hires.Visibility = State.Hires is null ? Visibility.Collapsed : Visibility.Visible;
        _alignText.Text = _aligned?.Text ?? "";
        _undo.Visibility = _aligned is null ? Visibility.Collapsed : Visibility.Visible;
        _negativeNote.Text = NegativeNote(State);
        _negativeNote.Visibility = _negativeNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _negativeFields.IsEnabled = _negativeNote.Text.Length == 0;
        ShowInit();
        ShowFamily();
        ShowLoras();
        ShowBody();
        Changed?.Invoke();
    }

    /// <summary>ネガティブが効かない理由（効くなら空）。CFG が 1 のとき、ComfyUI はネガティブを使わない。</summary>
    internal static string NegativeNote(GenerateState state) => state.BaseModel == "z_image" ? CreateHelp.Of("negativeUnused") : state.Cfg <= 1 ? CreateHelp.Of("negativeCfg1") : "";

    /// <summary>画面の見本: ネガティブの効かないモデルを選んだところ・ComfyUI の更新が要るモデルを選んだところ。</summary>
    internal void PoseNewModel(bool old)
    {
        (State.BaseModel, State.Steps, State.Cfg) = old ? ("qwen_image", 25, 1) : ("z_image", 8, 1);
        ShowParts(old ? new PartsInfo(true, false, false, "qwen_image", "qwen_image", [], [], null, null, [], "qwen_image", "0.37.0", "0.34.0", "update") : null);
        ShowAll();
    }

    /// <summary>画面の見本: 仕上げ（高解像度化と動画を入れたところ）・生成の値（別に読み込むものと LoRA のあるモデル）。</summary>
    internal void PoseValues(bool run)
    {
        if (run)
        {
            State.Loras = [.. _models.Where(m => m.Kind == "LORA" && Fits(m.Name)).Take(2).Select(m => new LoraSpec(m.Name, 0.8))];
            ShowParts(new PartsInfo(true, true, true, "qwen_image", "qwen_image", ["架空の読み取り.safetensors"], ["架空のVAE.safetensors"], "架空の読み取り.safetensors", "架空のVAE.safetensors", []));
        }
        State.ThenClip = !run;
        State.Hires = run ? null : new HiresSpec(1.5, 0, 0.35, null, "lanczos");
        ShowAll();
    }

    /// <summary>まだ覚えていない欄の値を、今書く（画面を離れる・閉じるとき）。</summary>
    internal void SaveNow()
    {
        if (!_later.IsEnabled)
            return;
        _later.Stop();
        _hub.SaveUi("generate", State);
    }

    /// <param name="rewrites">終わると、プロンプトの欄を書き直す。書き足したものが消えないように、その間は書けなくする。</param>
    private void SetBusy(string text, bool rewrites = false)
    {
        Busy = text;
        _prompt.IsReadOnly = rewrites;
        ShowAll();
    }

    public void SetBody(string body)
    {
        State.Body = body;
        OnChanged();
    }

    // ---- もとの画像 ----

    private string? _shownInit;

    private async void ShowInit()
    {
        if (!IsImg2Img || _shownInit == State.InitImage)
            return;
        var path = _shownInit = State.InitImage;
        _initText.Text = path.Length == 0 ? "まだ選んでいません。PNG・JPEG・WebPを使えます。" : $"{Path.GetFileName(path)}（{State.InitWidth} × {State.InitHeight}）";
        _initPicture.Visibility = path.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (path.Length == 0)
            return;
        var picture = await Task.Run(() => CreatePages.Picture(_shell, path));
        if (path != State.InitImage)
            return;
        _initPicture.Background = picture is null ? (Brush)_owner.FindResource("Surface2Brush") : new ImageBrush(picture) { Stretch = Stretch.Uniform };
        _initPicture.Effect = CreatePages.Blur(_shell);
        if (picture is null)
            _initText.Text = "もとの画像を読めません。選び直してください。";
    }

    public void SetInitImage(string path, double? denoise)
    {
        if (CreatePages.SizeOf(path) is not var (width, height))
        {
            _shell.StatusText = "画像として読めませんでした: " + Path.GetFileName(path);
            return;
        }
        (State.InitImage, State.InitWidth, State.InitHeight, State.Size) = (path, width, height, null);
        if (denoise is { } d)
            State.InitDenoise = Math.Clamp(d, 0.05, 1);
        OnChanged();
    }

    // ---- プロンプト ----

    private string _shownVariables = "";

    private void ShowBody()
    {
        Assist.ShowButtons();
        ShowTranslate();
        var wild = PromptTags.Wildcards(State.Body);
        _bodyNote.Text = wild.Count > 0 ? string.Join("・", wild.Select(w => $"__{w}__")) + " は、生成するたびに1つの語に変わります。"
            : State.NeedsDraft && State.Body.Length > 0 ? "上の文が変わったので、生成するときにプロンプトを考え直します。" : "";
        var names = PromptTags.Variables(State.Body);
        if (string.Join('\n', names) is var key && key == _shownVariables)
            return;
        _shownVariables = key;
        _variables.Children.Clear();
        foreach (var name in names)
        {
            var parts = new FormParts(_owner, OnChanged); // 変数が変わるたびに作り直すので、ほかの欄とは分ける
            parts.Label(_variables, $"{{{name}}} に入れる言葉", 8);
            parts.Box(_variables, name, "", () => State.Variables.GetValueOrDefault(name, ""), t => State.Variables[name] = t);
        }
    }

    private void FillRecipes(ContextMenu menu)
    {
        foreach (var r in _hub.Store.Recipes().Take(40))
            CreatePages.Add(menu, r.Name, () =>
            {
                _hub.Store.UseRecipe(r.Id);
                // ベースモデルは、今選んでいるモデルに合うほうを使う（保存したときと系統が違うと、合わない品質の言葉や大きさになる）
                Load(new GeneratePreset { Label = r.Name, Body = r.Body, BaseModel = CreatePages.BaseFor(Find("Checkpoint", State.Checkpoint), r.BaseModel) });
            });
    }

    private void FillCharacters(ContextMenu menu)
    {
        foreach (var c in _hub.Store.Characters())
            CreatePages.Add(menu, c.Name, () => Load(new GeneratePreset { Label = c.Name, Prepend = c.Tags, BaseModel = c.BaseModel, Checkpoint = c.Checkpoint, AddLoras = [.. c.Loras.Select(l => new LoraSpec(l.Name, l.Strength))] }));
        CreatePages.Add(menu, "キャラクターを作る・直す…", _shell.OpenCharacters);
    }

    private void SaveRecipe() => PromptSaving.Ask(_shell, _hub, new KilnRecipe(0, "", State.Body, State.BaseModel, [], State.Request.Trim(), 0, 0, 0));

    // ---- モデル ----

    private LocalModel? Find(string kind, string name) => _models.FirstOrDefault(m => m.Kind == kind && FormParts.SameName(m.Name, name));

    private void PickCheckpoint(string name)
    {
        State.Checkpoint = name;
        ShowParts(null);
        _ = AlignAsync(name);
    }

    /// <summary>モデルに合わせて、ベースモデル・ステップ数・CFG・サンプラーをそろえる。生成エンジンがなければベースモデルだけ。</summary>
    private async Task AlignAsync(string checkpoint)
    {
        var turn = ++_align;
        var before = Copy(State);
        var model = Find("Checkpoint", checkpoint);
        Recommendation? r = null;
        if (_hub.HasEngine)
            try { r = await RecommendAsync(_hub, State, checkpoint, model); }
            catch (EngineException e) { _shell.StatusText = "おすすめの設定を調べられませんでした: " + e.Message; }
        if (turn != _align)
            return; // 続けて別のモデルを選んだ
        _ = ShowComfyNeedAsync(turn, checkpoint);
        var own = Copy(State); // 待っている間に自分で直した値は、おすすめで上書きしない
        if (r is null)
            State.BaseModel = Mine(s => s.BaseModel, CreatePages.BaseFor(model, own.BaseModel));
        else
            (State.BaseModel, State.Steps, State.Cfg, State.Sampler, State.Scheduler) = (Mine(s => s.BaseModel, r.BaseModel), Mine(s => s.Steps, r.Steps), Mine(s => s.Cfg, r.Cfg), Mine(s => s.Sampler, r.Sampler), Mine(s => s.Scheduler, r.Scheduler));
        if (State.BaseModel != own.BaseModel)
            State.Size = null;
        List<string> changes = [];
        if (State.BaseModel != own.BaseModel)
            changes.Add($"ベースモデルを{CreatePages.BaseLabel(State.BaseModel)}");
        if (State.Steps != own.Steps)
            changes.Add($"ステップ数を{State.Steps}");
        if (State.Cfg != own.Cfg)
            changes.Add($"CFGを{State.Cfg:0.##}");
        if (State.Sampler != own.Sampler || State.Scheduler != own.Scheduler)
            changes.Add($"サンプラーを{State.Sampler}（{State.Scheduler}）");
        _aligned = changes.Count == 0 ? null : ($"モデルに合わせて、{string.Join("、", changes)}にしました。", own);
        OnChanged();

        T Mine<T>(Func<GenerateState, T> get, T recommended) => EqualityComparer<T>.Default.Equals(get(own), get(before)) ? recommended : get(own);
    }

    /// <summary>選んだモデルに ComfyUI の更新が要るなら、生成を始める前に知らせる。</summary>
    private async Task ShowComfyNeedAsync(int turn, string checkpoint)
    {
        if (!_hub.HasEngine)
            return;
        try
        {
            var info = await _hub.CallAsync<PartsInfo>("model_parts", new { baseUrl = _hub.ComfyUrl, checkpoint = ComfyName(checkpoint) });
            if (turn == _align && info.NeedsComfy is not null)
                ShowParts(info);
        }
        catch (EngineException) { } // 調べられなくても、始めるときにもう一度確かめる
    }

    internal static Task<Recommendation> RecommendAsync(CreateHub hub, GenerateState state, string checkpoint, LocalModel? model) =>
        hub.CallAsync<Recommendation>("auto_settings", new { input = new { baseModel = CreatePages.BaseFor(model, state.BaseModel), orientation = state.Orientation, checkpoint, checkpointBase = model?.BaseModel is { Length: > 0 } b ? b : null } });

    internal static GenerateState Copy(GenerateState s) => System.Text.Json.JsonSerializer.Deserialize<GenerateState>(System.Text.Json.JsonSerializer.Serialize(s))!;

    private void Undo()
    {
        if (_aligned is not { Before: var b })
            return;
        (State.BaseModel, State.Steps, State.Cfg, State.Sampler, State.Scheduler, State.Size) = (b.BaseModel, b.Steps, b.Cfg, b.Sampler, b.Scheduler, b.Size);
        _aligned = null;
        OnChanged();
        _shell.StatusText = "モデルを選ぶ前の設定に戻しました（モデルはそのままです）";
    }

    // ---- LoRA ----

    private string _shownLoras = "";
    private string? _shownFamily;

    /// <summary>選んでいるモデルで使える LoRA か。Anima と SDXL 系のように系統が違うと、エラーにはならずに効かないだけなので、初めから使わない。</summary>
    private bool Fits(string lora) => ModelFamilies.Fits(Find("Checkpoint", State.Checkpoint)?.Family, Find("LORA", lora)?.Family);

    private void FillLoraMenu(ContextMenu menu) =>
        CreatePages.FillLoras(menu, _models, m => AddLora(m.Name, null), m => ModelFamilies.Fits(Find("Checkpoint", State.Checkpoint)?.Family, m.Family), Find("Checkpoint", State.Checkpoint)?.Family);

    internal IReadOnlyList<LocalModel> UsableLoras() => [.. _models.Where(m => m.Kind == "LORA" && ModelFamilies.Fits(Find("Checkpoint", State.Checkpoint)?.Family, m.Family))];

    /// <summary>生成に使う LoRA（モデルに合わないものを除く）。</summary>
    internal IEnumerable<LoraSpec> ActiveLoras => State.Loras.Where(l => Fits(l.Name));

    /// <summary>モデルの系統が替わったら、使えない LoRA の見せ方を直す。</summary>
    private void ShowFamily()
    {
        var family = Find("Checkpoint", State.Checkpoint)?.Family?.ToString() ?? "";
        if (family == _shownFamily)
            return;
        _shownFamily = family;
        _shownLoras = "\0";
        Explore.ModelChanged();
    }

    private string LoraListKey => string.Join('\n', State.Loras.Select(l => $"{l.Name}:{l.Strength}"));

    private void ShowLoras()
    {
        var missing = MissingLoras();
        var off = State.Loras.Where(l => !Fits(l.Name)).Select(l => CreatePages.Short(l.Name)).ToList();
        _loraNote.Text = off.Count > 0 ? $"モデル（{ModelFamilies.Label(Find("Checkpoint", State.Checkpoint)!.Family!.Value)}）に合わないので使わないLoRA：{string.Join("、", off)}" + (missing.Count > 0 ? "\n" : "") : "";
        _loraNote.Text += missing.Count > 0 ? $"ComfyUIにないLoRA：{string.Join("、", missing.Select(CreatePages.Short))}。ONにするか、外すと生成できます。"
            : ActiveLoras.Count() > 3 ? "重ねるほどぶつかりやすくなります。2〜3個までがおすすめです。" : "";
        if (LoraListKey == _shownLoras)
            return;
        _shownLoras = LoraListKey;
        _loras.Children.Clear();
        foreach (var lora in State.Loras.ToList())
            _loras.Children.Add(LoraRow(lora));
    }

    private DockPanel LoraRow(LoraSpec lora)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8), Opacity = Fits(lora.Name) ? 1 : 0.45 };
        var remove = _parts.Button("外す", () => RemoveLora(lora.Name));
        remove.Margin = new Thickness(8, 0, 0, 0);
        static string Text(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        var number = new TextBlock { Width = 38, FontSize = 13, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Text = Text(lora.Strength) };
        var slider = new Slider
        {
            Minimum = -1, Maximum = 2, Value = lora.Strength, Width = 130, VerticalAlignment = VerticalAlignment.Center, SmallChange = 0.05, LargeChange = 0.1, TickFrequency = 0.05, IsSnapToTickEnabled = true,
            Style = _parts.Style("PlayerSlider"),
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, CreatePages.Short(lora.Name) + "の強さ");
        slider.ValueChanged += (_, e) =>
        {
            var at = State.Loras.FindIndex(l => l.Name == lora.Name);
            if (at < 0)
                return;
            State.Loras[at] = lora with { Strength = Math.Round(e.NewValue, 2) };
            number.Text = Text(e.NewValue);
            _shownLoras = LoraListKey; // 動かしているつまみを作り直さない
            _later.Stop();
            _later.Start();
        };
        foreach (var part in new FrameworkElement[] { remove, number, slider })
        {
            DockPanel.SetDock(part, Dock.Right);
            row.Children.Add(part);
        }
        row.Children.Add(new TextBlock
        {
            Text = Find("LORA", lora.Name)?.Title ?? CreatePages.Short(lora.Name), ToolTip = lora.Name, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0),
        });
        return row;
    }

    /// <summary>選んでいるモデルが手元にない（一覧を読めていない間は、分からないので止めない。取り込んだワークフローは、自分のモデルを使うことがある）。</summary>
    private bool IsCheckpointMissing => State.WorkflowId is null && _models.Any(m => m.Kind == "Checkpoint") && Find("Checkpoint", State.Checkpoint) is null or { Archived: true };

    private List<string> MissingLoras() => _models.Count == 0 ? [] : [.. ActiveLoras.Select(l => l.Name).Where(n => Find("LORA", n) is null or { Archived: true })];

    /// <summary>LoRA を使うと入れる語。</summary>
    private List<string> HeadsOf(string name, IReadOnlyList<string>? triggers = null)
    {
        return HeadsOf(_hub, Find("LORA", name), name, triggers);
    }

    internal static List<string> HeadsOf(CreateHub hub, LocalModel? model, string name, IReadOnlyList<string>? triggers = null)
    {
        var words = hub.Setting<Dictionary<string, string>>("lora_words", []).GetValueOrDefault(CreateHub.LoraKey(name), "");
        if (triggers is null && model is not null)
            triggers = model.Sidecar?.TrainedWords is { Length: > 0 } t ? t : LoraInfo.FileTriggers(model.Path);
        return PromptText.Heads(triggers ?? [], words);
    }

    private void AddLora(string name, IReadOnlyList<string>? triggers, double strength = 0.8)
    {
        if (State.Loras.Any(l => FormParts.SameName(l.Name, name)))
            return;
        State.Loras.Add(new LoraSpec(Find("LORA", name)?.Name ?? name, strength));
        State.Body = PromptText.Add(State.Body, HeadsOf(name, triggers));
        OnChanged();
    }

    private void RemoveLora(string name)
    {
        State.Loras.RemoveAll(l => l.Name == name);
        var keep = State.Loras.SelectMany(l => HeadsOf(l.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        State.Body = PromptText.Remove(State.Body, [.. HeadsOf(name).Where(t => !keep.Contains(t))]);
        OnChanged();
    }

    private void FillGroups(ContextMenu menu)
    {
        foreach (var group in _hub.Setting<LoraGroup[]>("lora_groups", []).Select(g => g with { Loras = [.. g.Loras.Where(Fits)] }).Where(g => g.Loras.Length > 0))
        {
            var sub = new MenuItem { Header = group.Name };
            CreatePages.Add(sub, "全部足す", () =>
            {
                foreach (var l in group.Loras)
                    AddLora(l, null);
            });
            sub.Items.Add(new Separator());
            foreach (var l in group.Loras)
                CreatePages.Add(sub, Find("LORA", l)?.Title ?? CreatePages.Short(l), () => AddLora(l, null));
            menu.Items.Add(sub);
        }
    }

    // ---- ほかの画面から読み込む ----

    public void Load(GeneratePreset p)
    {
        _aligned = null;
        _align++; // 前に選んだモデルのおすすめが遅れて届いても、読み込んだ設定を上書きしない
        if (p.Body is { } body)
            (State.Body, State.DraftedBody, State.DraftedFrom) = (body, "", State.Request.Trim());
        if (p.Prepend is { Length: > 0 } prepend)
            State.Body = PromptText.Add(State.Body, PromptText.Tags(prepend));
        if (p.Negative is { } negative)
            (State.ExtraNegative, State.OwnNegative) = (negative.Trim(), "");
        if (p.Checkpoint is { } checkpoint)
        {
            State.Checkpoint = Find("Checkpoint", checkpoint)?.Name ?? checkpoint.Replace('\\', '/');
            ShowParts(null);
            if (p.BaseModel is null)
                State.BaseModel = CreatePages.BaseFor(Find("Checkpoint", checkpoint), State.BaseModel);
        }
        State.BaseModel = p.BaseModel ?? State.BaseModel;
        State.Steps = p.Steps ?? State.Steps;
        State.Cfg = p.Cfg ?? State.Cfg;
        State.Sampler = p.Sampler is { Length: > 0 } sampler ? sampler : State.Sampler;
        State.Scheduler = p.Scheduler is { Length: > 0 } scheduler ? scheduler : State.Scheduler;
        if (p.Loras is { } loras)
            State.Loras = [.. loras.DistinctBy(l => CreateHub.LoraKey(l.Name)).Select(l => l with { Name = Find("LORA", l.Name)?.Name ?? l.Name })];
        foreach (var l in p.AddLoras ?? [])
            AddLora(l.Name, null, l.Strength);
        if (p.AddLora is var (name, triggers))
            AddLora(name, triggers);
        int[]? size = p.Size is var (w, h) ? [w, h] : null;
        if (p.Body is not null || p.InitImage is not null) // 設定をまとめて読み込んだときだけ、シードと大きさも入れ替える
            (State.Seed, State.Size) = (p.Seed, size);
        if (p.InitImage is { } init)
        {
            SetInitImage(init, p.InitDenoise);
            State.Size = size;
        }
        OnChanged();
        if (p is { Checkpoint: not null, Body: null, Loras: null, Steps: null, Prepend: null })
            _ = AlignAsync(State.Checkpoint);
        var missing = MissingLoras().Count;
        _shell.StatusText = $"{(p.Label.Length > 0 ? $"「{p.Label}」" : "設定")}を入れました" + (p.Seed is not null ? "。同じシードです" : "") + (missing > 0 ? $"。手元にないLoRAが{missing}個あります" : "");
    }
}
