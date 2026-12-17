using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

public sealed class ExploreState
{
    public List<LoraGroup> LoraGroups { get; set; } = [];
    public string Strengths { get; set; } = "0.6, 0.8, 1.0";
    public List<ExploreWordsState> Words { get; set; } = [new() { Name = "表情", Text = "smile, serious, surprised" }];
    public bool Learn { get; set; } = true;
    public bool UseUntil { get; set; } = true;
    public string Until { get; set; } = "07:00";
    public int Cap { get; set; } = 300;

    public static List<double> ParseStrengths(string text) =>
        [.. text.Split([',', '、', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v is >= -2 and <= 2 ? Math.Round(v, 2) : (double?)null)
            .OfType<double>().Distinct()];

    public static List<string> ParseOptions(string text) => [.. text.Split([',', '、', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct()];

    /// <summary>次に来るその時刻（過ぎていれば翌日）。「時:分」でなければ null。</summary>
    public static DateTimeOffset? NextTime(string text, DateTimeOffset now)
    {
        if (!TimeOnly.TryParseExact(text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return null;
        var at = new DateTimeOffset(now.Date + time.ToTimeSpan(), now.Offset);
        return at <= now ? at.AddDays(1) : at;
    }

    /// <summary>モデルに合う LoRA だけを残した組（1 つも残らない組は外す）。書いてある組はそのまま。</summary>
    public IEnumerable<LoraGroup> GroupsFor(Func<string, bool> fits) => LoraGroups.Select(g => g with { Loras = [.. g.Loras.Where(fits)] }).Where(g => g.Loras.Length > 0);

    /// <param name="heads">LoRA を使うと入れる語（トリガー語とセットで入れる語）。</param>
    /// <param name="fits">選んだモデルで使える LoRA か（使えないものは試さない）。</param>
    public ExploreRequest ToRequest(Func<string, string> heads, Func<string, bool> fits, DateTimeOffset now) => new()
    {
        LoraGroups = [.. GroupsFor(fits).Select(g => new ExploreLoraGroup(g.Name, [.. g.Loras.Select(l => new ExploreLora(l, heads(l) is { Length: > 0 } t ? t : null))]))],
        Strengths = ParseStrengths(Strengths),
        Words = [.. Words.Select(w => new ExploreWords(w.Name.Trim(), ParseOptions(w.Text))).Where(w => w.Name.Length > 0 && w.Options.Count > 0)],
        Learn = Learn, Until = UseUntil ? NextTime(Until, now)?.ToUnixTimeSeconds() : null, Cap = Math.Max(1, Cap),
    };

    /// <summary>組み合わせの数。</summary>
    public double Combos(Func<string, bool> fits)
    {
        var strengths = Math.Max(1, ParseStrengths(Strengths).Count);
        return GroupsFor(fits).Aggregate(1.0, (a, g) => a * g.Loras.Length * strengths)
            * Words.Select(w => ParseOptions(w.Text).Count).Where(n => n > 0).Aggregate(1.0, (a, n) => a * n);
    }
}

public sealed class ExploreWordsState
{
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>LoRA の組（設定 lora_groups と同じ形）。</summary>
public sealed record LoraGroup(string Name, string[] Loras);

/// <summary>
/// 組み合わせ探索の欄（Kiln の夜なべ）。LoRA・強さ・言葉の組み合わせを 1 枚ごとに変えて、決めた時刻か枚数まで生成する。
/// 生成結果の「組み合わせ探索」で★を付けると、次は良いものを多めに試せる。
/// </summary>
internal sealed class ExploreForm : StackPanel
{
    private static readonly (string Name, string Text)[] Presets =
    [
        ("表情", "smile, serious, surprised, blush, closed eyes, open mouth, smug, crying"),
        ("ポーズ", "standing, sitting, lying, kneeling, arms up, hand on hip, looking back, leaning forward"),
        ("構図", "upper body, cowboy shot, full body, close-up, from above, from below, from side, dutch angle"),
        ("視線", "looking at viewer, looking away, looking up, looking down, eyes closed"),
        ("場所", "classroom, bedroom, street, cafe, beach, forest, rooftop, train station"),
        ("時間と光", "daytime, sunset, night, golden hour, backlighting, rim light, soft lighting, neon lights"),
        ("天気", "sunny, cloudy, rain, snow, fog, cherry blossoms"),
        ("服装", "school uniform, casual clothes, dress, hoodie, swimsuit, kimono, suit, sportswear"),
        ("髪型", "long hair, short hair, ponytail, twintails, braid, bob cut, messy hair"),
        ("画風", "anime coloring, watercolor, flat color, thick outlines, painterly, cel shading"),
    ];

    private readonly CreateHub _hub;
    private readonly FrameworkElement _owner;
    private readonly FormParts _parts;
    private readonly Action _changed;
    private readonly Func<IReadOnlyList<LocalModel>> _loras;
    private readonly Func<string, bool> _fits;
    private readonly StackPanel _groups = new(), _words = new();
    private readonly TextBlock _count;

    public ExploreForm(FrameworkElement owner, CreateHub hub, ExploreState state, Func<IReadOnlyList<LocalModel>> loras, Func<string, bool> fits, Action changed)
    {
        (_hub, State, _loras, _fits, _changed) = (hub, state, loras, fits, changed);
        _owner = owner;
        _parts = new FormParts(owner, Changed);
        _parts.Text(this, "Section", "試す組み合わせ");
        _parts.Text(this, "Sub", "1枚ごとに、組から1つずつ選んで組み合わせます。あとで「生成結果」の「組み合わせ探索」で★を付けると、良い組み合わせが分かります。", 4);
        _parts.Label(this, "LoRAの組（組ごとに1つを使います）");
        Children.Add(_groups);
        Children.Add(_parts.MenuButton("LoRAの組を足す", FillGroupMenu));
        ((Button)Children[^1]).HorizontalAlignment = HorizontalAlignment.Left;
        _parts.Label(this, "LoRAの強さの候補（カンマで区切る）", 6);
        _parts.Box(this, "LoRAの強さの候補", "0.6, 0.8, 1.0", () => State.Strengths, t => State.Strengths = t);
        _parts.Label(this, "言葉の組");
        Children.Add(_words);
        Children.Add(_parts.MenuButton("言葉の組を足す", FillWordMenu));
        ((Button)Children[^1]).HorizontalAlignment = HorizontalAlignment.Left;
        var row = _parts.Row(this);
        _parts.Number(_parts.Cell(row, "枚数の上限"), "枚数の上限", 1, 5000, () => State.Cap, v => State.Cap = (int)v!.Value, width: 90);
        var until = _parts.Cell(row, "止める時刻");
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        until.Children.Add(line);
        _parts.Switch(line, "", () => State.UseUntil, v => State.UseUntil = v, 0).VerticalAlignment = VerticalAlignment.Center;
        var time = _parts.Box(line, "止める時刻", "07:00", () => State.Until, t => State.Until = t);
        (time.Width, time.Margin) = (80, new Thickness(10, 0, 0, 0));
        _parts.Switch(this, "前に★を付けた組み合わせを多めに試す", () => State.Learn, v => State.Learn = v, 8);
        _count = _parts.Text(this, "Sub", "", 10);
        ShowGroups();
        ShowWords();
        ShowCount();
    }

    public ExploreState State { get; }

    /// <summary>モデルを替えた・手持ちのモデルを読んだ：使えない LoRA の見せ方と、組み合わせの数を直す。</summary>
    public void ModelChanged()
    {
        ShowGroups();
        ShowCount();
    }

    private void Changed()
    {
        ShowCount();
        _changed();
    }

    private void ShowCount()
    {
        var bad = State.UseUntil && ExploreState.NextTime(State.Until, DateTimeOffset.Now) is null;
        _count.Text = bad ? "止める時刻は「07:00」のように書いてください。"
            : $"組み合わせは {State.Combos(_fits):N0} 通りです。" + (State.Combos(_fits) > 10000 ? "多すぎて、どれが良いのか分かりにくくなります。候補を減らすのがおすすめです。" : "");
    }

    private static readonly Thickness RowGap = new(0, 0, 0, 8);

    private void ShowGroups()
    {
        _groups.Children.Clear();
        for (var i = 0; i < State.LoraGroups.Count; i++)
        {
            var at = i;
            var group = State.LoraGroups[i];
            var row = new WrapPanel { Margin = RowGap };
            row.Children.Add(new TextBlock { Text = group.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 5, 12, 0) });
            foreach (var lora in group.Loras)
            {
                var chip = _parts.Button(CreatePages.Short(lora) + "　×", () => SetGroup(at, group with { Loras = [.. group.Loras.Where(l => l != lora)] }));
                chip.ToolTip = "押すと、この組から外します";
                if (!_fits(lora))
                    (chip.Opacity, chip.ToolTip) = (0.45, "選んでいるモデルとは種類が違うので、使いません（合うモデルに替えると使います）。\n押すと、この組から外します");
                row.Children.Add(chip);
            }
            if (group.Loras.Count(l => !_fits(l)) is > 0 and var off)
                row.Children.Add(new TextBlock
                {
                    Text = off == group.Loras.Length ? "モデルに合うものがないので、この組は使いません" : $"薄い{off}個は、モデルに合わないので使いません", FontSize = 13,
                    Foreground = (System.Windows.Media.Brush)FindResourceOf("SubtleTextBrush"), Margin = new Thickness(0, 6, 12, 0),
                });
            row.Children.Add(_parts.MenuButton("足す", menu => CreatePages.FillLoras(menu, _loras(), m =>
            {
                if (!group.Loras.Any(l => FormParts.SameName(l, m.Name)))
                    SetGroup(at, group with { Loras = [.. group.Loras, m.Name] });
            })));
            row.Children.Add(_parts.Button("組を外す", () => SetGroup(at, null)));
            _groups.Children.Add(row);
        }
    }

    private object FindResourceOf(string key) => _owner.FindResource(key);

    private void SetGroup(int at, LoraGroup? group)
    {
        if (group is null)
            State.LoraGroups.RemoveAt(at);
        else
            State.LoraGroups[at] = group;
        ShowGroups();
        Changed();
    }

    private void FillGroupMenu(ContextMenu menu)
    {
        void Add(LoraGroup group)
        {
            State.LoraGroups.Add(group);
            ShowGroups();
            Changed();
        }
        foreach (var saved in _hub.Setting<LoraGroup[]>("lora_groups", []))
            CreatePages.Add(menu, $"{saved.Name}（{saved.Loras.Count(_fits):N0} 個）", () => Add(saved));
        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        CreatePages.Add(menu, "空の組を足す", () => Add(new LoraGroup($"{(char)('A' + State.LoraGroups.Count % 26)} 組", [])));
    }

    private void ShowWords()
    {
        _words.Children.Clear();
        foreach (var words in State.Words.ToList())
        {
            var row = new DockPanel { Margin = RowGap };
            var remove = _parts.Button("外す", () =>
            {
                State.Words.Remove(words);
                ShowWords();
                Changed();
            });
            remove.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var name = _parts.Box(row, "言葉の組の名前", "名前", () => words.Name, t => words.Name = t);
            (name.Width, name.Margin) = (110, new Thickness(0, 0, 8, 0));
            DockPanel.SetDock(name, Dock.Left);
            _parts.Box(row, words.Name + "の候補", "カンマで区切って書きます", () => words.Text, t => words.Text = t);
            _words.Children.Add(row);
        }
    }

    private void FillWordMenu(ContextMenu menu)
    {
        void Add(string name, string text)
        {
            State.Words.Add(new ExploreWordsState { Name = name, Text = text });
            ShowWords();
            Changed();
        }
        foreach (var (name, text) in Presets)
            CreatePages.Add(menu, name, () => Add(name, text));
        var saved = _hub.IsReady ? _hub.Store.Wildcards() : [];
        if (saved.Count > 0)
        {
            var sub = new MenuItem { Header = "ワイルドカードから" };
            foreach (var w in saved)
                CreatePages.Add(sub, w.Name, () => Add(w.Name, string.Join(", ", w.Items)));
            menu.Items.Add(sub);
        }
        menu.Items.Add(new Separator());
        CreatePages.Add(menu, "空の組を足す", () => Add("", ""));
    }
}
