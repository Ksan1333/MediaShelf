using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;

namespace MediaShelf.App.Create;

/// <summary>作るの画面の入力欄を組み立てる部品（形は CreateParts.xaml）。欄を変えると changed を呼ぶ。</summary>
internal sealed class FormParts(FrameworkElement owner, Action changed)
{
    /// <summary>画面の側から値を入れている間は、変わったことを知らせない。</summary>
    public bool Filling { get; set; }

    private void Changed()
    {
        if (!Filling)
            changed();
    }

    public Style Style(string key) => (Style)owner.FindResource(key);

    public Brush Brush(string key) => (Brush)owner.FindResource(key);

    public TextBlock Text(Panel to, string style, string text = "", double top = 0, double bottom = 0)
    {
        var block = new TextBlock { Style = Style(style), Text = text, Margin = new Thickness(0, top, 0, bottom) };
        to.Children.Add(block);
        return block;
    }

    /// <summary>欄の下に小さく出す説明（文は <see cref="CreateHelp"/>）。</summary>
    public TextBlock Help(Panel to, string key, double top = 4, double left = 0)
    {
        var text = Text(to, "Sub", CreateHelp.Of(key));
        text.Margin = new Thickness(left, top, 0, 0);
        return text;
    }

    /// <summary>選んだものによって変わる説明（空なら出さない）。</summary>
    public TextBlock Help(Panel to, Func<string> get, double top = 4)
    {
        var text = Text(to, "Sub", get(), top);
        Refresh += () => text.Text = get();
        return text;
    }

    /// <summary>数の欄と、その右の説明。</summary>
    public TextBox NumberLine(Panel to, string label, string key, double min, double max, Func<double?> get, Action<double?> set, string? name = null)
    {
        Label(to, label, 12);
        var line = new DockPanel();
        to.Children.Add(line);
        var box = Number(line, name ?? label, min, max, get, set);
        DockPanel.SetDock(box, Dock.Left);
        box.VerticalAlignment = VerticalAlignment.Center; // 説明が長くても、欄は伸ばさない
        var help = Help(line, key, 0, 12);
        help.VerticalAlignment = VerticalAlignment.Center;
        return box;
    }

    /// <summary>順番の番号を付けた、カードの見出し（生成の画面の 1 何を作るか・2 仕上げ・3 生成結果）。</summary>
    public void Step(Panel to, int number, string text, double bottom = 12)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, bottom) };
        var mark = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock { Text = number.ToString(CultureInfo.InvariantCulture), FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        mark.SetResourceReference(Border.BackgroundProperty, "AccentBrush"); // 画面のさし色（置いたあとに決まる）
        line.Children.Add(mark);
        Text(line, "Section", text);
        to.Children.Add(line);
    }

    public TextBlock Label(Panel to, string text, double top = 14)
    {
        var label = Text(to, "FieldLabel", "", top, 6);
        Fill(label, text, Brush("SubtleTextBrush"));
        return label;
    }

    /// <summary>欄の見出し。名前ははっきり、（）の中の説明は薄く出す。</summary>
    public static void Fill(TextBlock label, string text, Brush subtle)
    {
        var at = text.IndexOf('（');
        label.Inlines.Clear();
        label.Inlines.Add(new Run(at > 0 ? text[..at] : text));
        if (at > 0)
            label.Inlines.Add(new Run("　" + text[at..].TrimStart('（').TrimEnd('）')) { Foreground = subtle });
    }

    public Button Button(string text, Action act, string style = "SmallButton")
    {
        var button = new Button { Style = Style(style), Content = text };
        button.Click += (_, _) => act();
        return button;
    }

    /// <summary>押すと真下にメニューを出すボタン。</summary>
    public Button MenuButton(string text, Action<ContextMenu> fill)
    {
        var button = new Button { Style = Style("SmallButton"), Content = text + "　▾" };
        button.Click += (_, _) =>
        {
            var menu = CreatePages.Menu(button);
            fill(menu);
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuItem { Header = "まだありません", IsEnabled = false });
            menu.IsOpen = true;
        };
        return button;
    }

    public TextBox Box(Panel to, string name, string hint, Func<string> get, Action<string> set, double height = 0)
    {
        var box = new TextBox { Style = Style(height > 0 ? "Area" : "Field"), Tag = hint, Text = get() };
        if (height > 0)
            (box.MinHeight, box.MaxHeight) = (height, height * 2.2);
        AutomationProperties.SetName(box, name);
        box.TextChanged += (_, _) =>
        {
            if (Filling)
                return;
            set(box.Text);
            Changed();
        };
        Refresh += () =>
        {
            if (box.Text != get())
                box.Text = get();
        };
        to.Children.Add(box);
        return box;
    }

    /// <summary>数の欄。範囲の外・読めない文字は、欄を離れたときに元の値へ戻す。空を許すなら null になる。</summary>
    public TextBox Number(Panel to, string name, double min, double max, Func<double?> get, Action<double?> set, bool canBeEmpty = false, double width = 76)
    {
        var box = new TextBox { Style = Style("NumberField"), Width = width, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(box, name);
        void Show() => box.Text = get()?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
        void Commit()
        {
            var text = box.Text.Trim();
            var before = get();
            if (text.Length == 0 && canBeEmpty)
                set(null);
            else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                set(Math.Clamp(value, min, max));
            Show();
            if (before != get())
                Changed();
        }
        Show();
        box.LostKeyboardFocus += (_, _) => Commit();
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter)
                Commit();
        };
        box.Loaded += (_, _) => Show();
        to.Children.Add(box);
        Refresh += () =>
        {
            if (!box.IsKeyboardFocused)
                Show();
        };
        return box;
    }

    /// <summary>画面の値を入れ直すとき（設定を読み込んだときなど）に呼ぶもの。</summary>
    public event Action? Refresh;

    public void RaiseRefresh()
    {
        Filling = true;
        Refresh?.Invoke();
        Filling = false;
    }

    /// <summary>1 つを選ぶ札の並び。</summary>
    public StackPanel Choices(Panel to, string name, IReadOnlyList<(string Value, string Label)> options, Func<string> get, Action<string> set, string style = "Choice")
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        AutomationProperties.SetName(row, name);
        var group = Guid.NewGuid().ToString("N");
        foreach (var (value, label) in options)
        {
            var choice = new RadioButton { Style = Style(style), Content = label, GroupName = group, DataContext = value, IsChecked = get() == value };
            choice.Checked += (_, _) =>
            {
                if (Filling || get() == value)
                    return;
                set(value);
                Changed();
            };
            row.Children.Add(choice);
        }
        Refresh += () =>
        {
            foreach (RadioButton choice in row.Children)
                choice.IsChecked = (string)choice.DataContext == get();
        };
        to.Children.Add(row);
        return row;
    }

    /// <summary>カードの中のタブ（見た目は画面の上のタブと同じ）。選んだものの中身だけを出す。</summary>
    public void Tabs(Panel to, string name, IReadOnlyList<(string Value, string Label, StackPanel Body)> tabs, Func<string> get, Action<string> set)
    {
        Choices(to, name, [.. tabs.Select(t => (t.Value, t.Label))], get, set, "PageTab").Margin = new Thickness(0, 0, 0, 8);
        foreach (var (value, _, body) in tabs)
        {
            to.Children.Add(body);
            void Show() => body.Visibility = get() == value ? Visibility.Visible : Visibility.Collapsed;
            Show();
            Refresh += Show;
        }
    }

    public ComboBox Pick(Panel to, string name, Func<IReadOnlyList<(string Value, string Label)>> options, Func<string> get, Action<string> set, string hint = "選んでください")
    {
        var box = new ComboBox { Style = Style("Pick"), Tag = hint };
        AutomationProperties.SetName(box, name);
        List<(string Value, string Label)> shown = [];
        void Fill()
        {
            var now = get();
            var list = options();
            if (now.Length > 0 && list.All(o => !SameName(o.Value, now)))
                list = [(now, CreatePages.Short(now) + "（見つかりません）"), .. list];
            if (!list.SequenceEqual(shown) || box.Items.Count == 0)
            {
                box.Items.Clear();
                foreach (var (value, label) in shown = [.. list])
                    box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            }
            box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => SameName((string)i.Tag, now));
        }
        Filling = true;
        Fill();
        Filling = false;
        box.SelectionChanged += (_, _) =>
        {
            if (Filling || box.SelectedItem is not ComboBoxItem { Tag: string value } || value == get())
                return;
            set(value);
            Changed();
        };
        Refresh += () =>
        {
            if (!box.IsDropDownOpen)
                Fill();
        };
        // 開くたびに読み直す（ほかの画面で、選べるものが増えていることがある）
        box.DropDownOpened += (_, _) =>
        {
            Filling = true;
            Fill();
            Filling = false;
        };
        to.Children.Add(box);
        return box;
    }

    /// <summary>モデルの名前が同じか（区切りと大文字・小文字の違いは同じとみなす）。</summary>
    public static bool SameName(string a, string b) => CreateHub.LoraKey(a) == CreateHub.LoraKey(b);

    public CheckBox Switch(Panel to, string text, Func<bool> get, Action<bool> set, double top = 14)
    {
        var box = new CheckBox { Style = Style("Switch"), Content = text, IsChecked = get(), Margin = new Thickness(0, top, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        box.Click += (_, _) =>
        {
            set(box.IsChecked == true);
            Changed();
        };
        Refresh += () => box.IsChecked = get();
        to.Children.Add(box);
        return box;
    }

    public Expander Fold(Panel to, string title, out StackPanel body, string side = "")
    {
        body = new StackPanel();
        var fold = new Expander { Style = Style("Fold"), Header = title, Tag = side, Content = body };
        to.Children.Add(fold);
        return fold;
    }

    /// <summary>見出しの付いた小さな欄を横に並べる。</summary>
    public WrapPanel Row(Panel to, double top = 0)
    {
        var row = new WrapPanel { Margin = new Thickness(0, top, 0, 0) };
        to.Children.Add(row);
        return row;
    }

    public StackPanel Cell(Panel row, string label, double width = double.NaN)
    {
        var cell = new StackPanel { Margin = new Thickness(0, 0, 14, 4), Width = width };
        Label(cell, label, 8);
        row.Children.Add(cell);
        return cell;
    }

    public ToggleButton Chip(Panel to, string text, Func<bool> get, Action<bool> set)
    {
        var chip = new ToggleButton { Style = Style("Toggle"), Content = text, IsChecked = get() };
        chip.Click += (_, _) =>
        {
            set(chip.IsChecked == true);
            Changed();
        };
        Refresh += () => chip.IsChecked = get();
        to.Children.Add(chip);
        return chip;
    }
}
