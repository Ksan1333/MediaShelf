using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.Collect.Creators;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 公式の「サークルスペース地図」から配置図を作る窓（docs/design/features/event-route.md の段 1。2027-01-01 ユーザー希望）。
/// 会場で違う場所へ行くのがいちばん困るので、読んだ結果を見てもらい、「この配置図を使う」を押すまで保存しない。
/// </summary>
internal sealed class ComikeMapDialog
{
    sealed class Sheet(ComikeMapSource source)
    {
        public ComikeMapSource Source { get; } = source;
        public ComikeMapDraft? Draft { get; set; }
        public string Note { get; set; } = "待っています";
        public Button Tab { get; } = new();
    }

    readonly EventFinder finder;
    readonly ComikeEvent info;
    readonly Func<IReadOnlyList<MapLetter>> readLetters;
    readonly List<Sheet> sheets = [];
    readonly ComikeMapView view = new() { ClipToBounds = true };
    readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal }, side = new();
    readonly TextBlock message = Line(""), warning = Line("", "DangerTextBrush");
    readonly Button use = new() { Content = "この配置図を使う", Padding = new Thickness(20, 7, 20, 7), FontSize = 14, IsEnabled = false };
    readonly CancellationTokenSource closing = new();
    Sheet? shown;
    Window? window;

    /// <param name="open">公式のページを、外のブラウザーで開く。</param>
    /// <param name="letters">ブロックの字の見本（テスト用。ふだんは <see cref="MapLetters"/>）。</param>
    public ComikeMapDialog(EventFinder finder, ComikeEvent info, Action<string> open, Func<IReadOnlyList<MapLetter>>? letters = null)
    {
        (this.finder, this.info, readLetters) = (finder, info, letters ?? MapLetters.Read);
        use.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        use.Click += (_, _) => Close(true);
        var cancel = new Button { Content = "やめる", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(6, 0, 0, 0), IsCancel = true, FontSize = 14 };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "BarButton");
        var official = new Chip("公式の地図を開く") { ToolTip = "公式サイトのページを、既定のブラウザーで開きます。見比べるときに", VerticalAlignment = VerticalAlignment.Center };
        official.Click += (_, _) => open(EventFinder.MapPage(info.Id));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { use, cancel } };
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        DockPanel.SetDock(official, Dock.Left);
        bottom.Children.Add(buttons);
        bottom.Children.Add(official);
        warning.Margin = new Thickness(12, 0, 12, 0);
        warning.VerticalAlignment = VerticalAlignment.Center;
        bottom.Children.Add(warning);

        var right = new ScrollViewer { Content = side, Width = 320, Margin = new Thickness(14, 0, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var root = new DockPanel { Margin = new Thickness(16) };
        var top = new StackPanel { Children = { message, tabs }, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var (part, dock) in new (UIElement, Dock)[] { (top, Dock.Top), (bottom, Dock.Bottom), (right, Dock.Right) })
        {
            DockPanel.SetDock(part, dock);
            root.Children.Add(part);
        }
        root.Children.Add(new Border { Child = view, CornerRadius = new CornerRadius(8), ClipToBounds = true });
        Content = root;
    }

    /// <summary>窓の中身。</summary>
    internal FrameworkElement Content { get; }

    /// <summary>読めた配置図（テスト用）。</summary>
    internal IReadOnlyList<(string Hall, ComikeMapDraft Draft)> Drafts => [.. sheets.Where(s => s.Draft is not null).Select(s => (s.Source.Hall.Key, s.Draft!))];

    internal string Message => message.Text;

    internal string Warning => warning.Text;

    internal bool CanUse => use.IsEnabled;

    /// <summary>窓を出し、使うことにした配置図を返す（やめたら null）。</summary>
    public IReadOnlyList<(string Hall, ComikeMap Map)>? Show(Window? owner)
    {
        window = Create(owner);
        window.Loaded += (_, _) => _ = LoadAsync();
        var ok = window.ShowDialog() == true;
        closing.Cancel();
        return ok ? [.. Drafts.Select(d => (d.Hall, d.Draft.Map))] : null;
    }

    /// <summary>見本の画面：読み終えた窓（表示はしない）。</summary>
    internal static Window CreateSample(ComikeMapDraft draft)
    {
        var dialog = new ComikeMapDialog(new EventFinder(""), Comike.Event("C110"), _ => { }, () => []);
        foreach (var hall in new[] { "east456", "west12", "south12" })
            dialog.AddSheet(new(new(Comike.AllHalls.First(h => h.Key == hall), "")) { Draft = hall == "west12" ? draft : draft with { Doubts = [] } });
        dialog.ShowSheet(dialog.sheets[1]);
        dialog.ShowTabs();
        dialog.Say();
        return dialog.Create(null);
    }

    Window Create(Window? owner)
    {
        var made = new Window
        {
            Title = $"公式の地図から配置図を作る（{info.Title}）", Content = Content, Width = 1180, Height = 780, MinWidth = 820, MinHeight = 480, Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        DialogTheme.Apply(made);
        return made;
    }

    void Close(bool ok)
    {
        if (window is not null)
            window.DialogResult = ok;
    }

    /// <summary>ページを見て、ホールごとの PDF を 1 枚ずつ読む。</summary>
    internal async Task LoadAsync()
    {
        message.Text = "公式サイトのページを調べています…";
        try
        {
            var sources = await finder.FindMapsAsync(info.Id, closing.Token);
            if (sources.Count == 0)
            {
                message.Text = "公式の地図は、まだ公開されていません。C109 では、開催の 2 週間前に出ました。";
                return;
            }
            var letters = await Task.Run(readLetters);
            foreach (var source in sources)
                AddSheet(new(source));
            foreach (var (sheet, i) in sheets.Select((s, i) => (s, i)).ToList())
            {
                message.Text = $"{sheet.Source.Hall.Name}を読んでいます…（{i + 1}/{sheets.Count}）";
                try
                {
                    var bytes = await finder.ReadMapAsync(sheet.Source, closing.Token);
                    sheet.Draft = await Task.Run(() => ComikeMapReader.Read(PdfDrawing.Read(bytes), letters));
                }
                catch (Exception ex) when (ex is FormatException or HttpRequestException or IOException || ex is TaskCanceledException && !closing.IsCancellationRequested)
                {
                    sheet.Note = ex is FormatException ? ex.Message : "つながりませんでした。時間をおいて、もう一度試してください。";
                }
                if (shown is null || shown.Draft is null)
                    ShowSheet(sheet);
                ShowTabs();
            }
            Say();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is TaskCanceledException && !closing.IsCancellationRequested)
        {
            message.Text = "公式サイトにつながりませんでした。時間をおいて、もう一度試してください。";
        }
        catch (OperationCanceledException) { } // 窓を閉じた
    }

    void Say() => message.Text = Drafts.Count == 0 ? "どのホールも読めませんでした。地図の描き方が変わったようです。今までどおり、番号から描いた地図を使えます。"
        : Drafts.Sum(d => d.Draft.Doubts.Count) is > 0 and var left ? $"黄色い枠の所（{left}）を、公式の地図と見比べてください。合っていれば「この配置図を使う」を押します。"
        : "読めました。公式の地図と見比べて、合っていれば「この配置図を使う」を押します。";

    void AddSheet(Sheet sheet)
    {
        sheets.Add(sheet);
        sheet.Tab.SetResourceReference(FrameworkElement.StyleProperty, "SegmentButton");
        sheet.Tab.SetResourceReference(Control.FontFamilyProperty, "UiFont");
        (sheet.Tab.Width, sheet.Tab.MinWidth, sheet.Tab.FontSize) = (double.NaN, 120, 13);
        sheet.Tab.Click += (_, _) =>
        {
            ShowSheet(sheet);
            ShowTabs();
        };
        tabs.Children.Add(sheet.Tab);
        ShowTabs();
    }

    void ShowTabs()
    {
        foreach (var sheet in sheets)
        {
            var text = sheet.Source.Hall.Name.Replace("ホール", "") + (sheet.Draft is { Doubts.Count: > 0 and var left } ? $"（確かめる {left}）" : sheet.Draft is null && sheet.Note != "待っています" ? "（読めない）" : "");
            sheet.Tab.Content = new TextBlock { Text = text, Margin = new Thickness(12, 0, 12, 0) };
            AutomationProperties.SetName(sheet.Tab, text);
            sheet.Tab.Tag = ReferenceEquals(sheet, shown);
        }
        var twice = sheets.Where(s => s.Draft is not null).SelectMany(s => s.Draft!.Twice).ToList();
        var unnamed = Drafts.Any(d => d.Draft.Map.Desks.Any(k => k.Block.Length == 0));
        warning.Text = twice.Count > 0 ? $"同じ番号が 2 つあります：{string.Join("・", twice.Take(6))}{(twice.Count > 6 ? " ほか" : "")}" : unnamed ? "ブロックの字が空の所があります。" : "";
        use.IsEnabled = Drafts.Count > 0 && warning.Text.Length == 0 && sheets.All(s => s.Draft is not null || s.Note != "待っています");
    }

    void ShowSheet(Sheet sheet)
    {
        shown = sheet;
        view.Doubts = [.. sheet.Draft?.Doubts.Select(d => d.Area) ?? []];
        view.Show(sheet.Draft?.Map, 1, new Dictionary<string, ComikeEntry>(), null);
        side.Children.Clear();
        if (sheet.Draft is not { } draft)
        {
            side.Children.Add(Line(sheet.Note));
            return;
        }
        side.Children.Add(Line($"机 {draft.Map.Desks.Count:N0} 台・ブロック {draft.Map.Desks.Select(d => d.Block).Distinct().Count()}"));
        if (draft.Agree < 0.85)
            side.Children.Add(Line($"番号と字の形が合ったのは {draft.Agree:P0} だけです。よく見比べてください。", "DangerTextBrush"));
        if (draft.Doubts.Count > 0)
            side.Children.Add(Head("確かめる所"));
        foreach (var doubt in draft.Doubts)
            side.Children.Add(DoubtRow(doubt));
        side.Children.Add(Head("ブロック"));
        side.Children.Add(Line("字が違えば直せます。「○ブロック2日目はありません」とあれば、その日を外してください。"));
        foreach (var block in draft.Map.Desks.GroupBy(d => d.Block).OrderBy(b => b.Key, StringComparer.Ordinal))
            side.Children.Add(BlockRow(block.Key, [.. block]));
    }

    void Change(ComikeMapDraft draft)
    {
        shown!.Draft = draft;
        ShowSheet(shown);
        ShowTabs();
        Say();
    }

    FrameworkElement DoubtRow(MapDoubt doubt)
    {
        var name = doubt.Block.Length > 0 ? doubt.Block : "？";
        var (text, tip) = doubt.Kind switch
        {
            MapDoubtKind.Block => (doubt.Block.Length == 0 ? $"壁の {doubt.Count} 台のブロックの字が分かりません" : $"「{name}」のブロックの字に自信がありません", "下の「ブロック」で直せます"),
            MapDoubtKind.Number => ($"{name}{doubt.From}{(doubt.Count > 1 ? $"〜{doubt.From + doubt.Count - 1}" : "")} の番号に自信がありません", "前後の番号から決めました"),
            _ => ($"読めなかった机が {doubt.Count} 台あります", "この机は、地図に出ません"),
        };
        var go = new Chip(text) { ToolTip = $"{tip}。押すと、その場所を大きく出します", Margin = new Thickness(0, 0, 0, 6), HorizontalAlignment = HorizontalAlignment.Left };
        go.Click += (_, _) => view.ZoomTo(doubt.Area);
        var row = new StackPanel { Margin = new Thickness(0, 0, 0, 8), Children = { go } };
        if (doubt.Kind != MapDoubtKind.Number)
            return row;
        var box = new Ui.TextBox { Text = doubt.From.ToString(CultureInfo.InvariantCulture), Width = 64, FontSize = 14 };
        AutomationProperties.SetName(box, $"{text}。いちばん小さい番号");
        void Fix()
        {
            if (int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var from) && from is > 0 and < 200)
                Change(shown!.Draft!.Renumber(doubt, from));
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            Fix();
        };
        var keep = new Chip("この番号から") { ToolTip = "いちばん小さい番号を決めます。合っていれば、そのまま押してください", Margin = new Thickness(6, 0, 0, 0) };
        keep.Click += (_, _) => Fix();
        var remove = new Chip("机ではない") { ToolTip = "この机を地図から消します", Margin = new Thickness(6, 0, 0, 0) };
        remove.Click += (_, _) => Change(shown!.Draft!.Renumber(doubt, null));
        row.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { box, keep, remove } });
        return row;
    }

    FrameworkElement BlockRow(string block, IReadOnlyList<ComikeDesk> desks)
    {
        var box = new Ui.TextBox { Text = block, Width = 72, MaxLength = 2, FontSize = 14, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(box, $"「{block}」のブロックの字");
        void Rename()
        {
            if (box.Text.Trim() is { Length: > 0 } name && name != block)
                Change(shown!.Draft!.Rename(block, name));
        }
        box.LostFocus += (_, _) => Rename();
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            Rename();
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6), Children = { box } };
        var count = Line($"{desks.Count} 台");
        (count.Width, count.VerticalAlignment, count.Margin) = (64, VerticalAlignment.Center, default);
        row.Children.Add(count);
        var off = desks[0].OffDays;
        for (var day = 1; info.DayCount > 1 && day <= info.DayCount; day++)
        {
            var (digit, on) = (day.ToString(CultureInfo.InvariantCulture), !off.Contains((char)('0' + day)));
            var chip = new Chip($"{day}日目") { IsOn = on, ToolTip = on ? "この日はある。押すと「ない」にします" : "この日はない。押すと「ある」に戻します", Margin = new Thickness(0, 0, 6, 0) };
            chip.Click += (_, _) => Change(shown!.Draft!.SetOffDays(block, on ? string.Concat((off + digit).Order()) : off.Replace(digit, "")));
            row.Children.Add(chip);
        }
        return row;
    }

    static TextBlock Head(string text) => new() { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 6) };

    static TextBlock Line(string text, string brush = "SubtleTextBrush")
    {
        var line = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        line.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return line;
    }
}
