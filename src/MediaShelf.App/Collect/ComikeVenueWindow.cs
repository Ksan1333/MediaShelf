using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using Microsoft.Win32;

namespace MediaShelf.App.Collect;

/// <summary>
/// 会場の地図の絵（ホールの間の通り方・入場の列など）を見て、足して、消す窓（2027-01-01 ユーザー希望。docs/design/features/event-route.md の段 4）。
/// 配置図と並べて見られるように、開いたまま元の画面も使える。
/// </summary>
internal sealed class ComikeVenueWindow
{
    readonly ComikeFiles files;
    readonly Func<IReadOnlyList<string>, Task> addFiles;
    readonly Func<Task> paste;
    readonly Func<ComikeVenuePicture, Task> remove;
    readonly Action<string> open;

    readonly StackPanel rows = new();
    readonly ScrollViewer list;
    readonly Image large = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    readonly TextBlock about = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock empty = new()
    {
        Text = "ホールの間の通り方や、入場の列の絵を入れておく所です。\n入れた絵は、スマホ（MediaShelf Go）の配置図からも開けます。\n\n公式や案内の投稿を X で開いて「会場の地図に入れる」を押すか、画像か PDF を選んでください。",
        FontSize = 14, LineHeight = 24, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    readonly Button source = Bar("元の投稿を開く", "この絵を入れた投稿を、アプリの中で開きます"), delete = Bar("消す", "この絵をごみ箱へ移します（Ctrl+Z で戻せる。Delete キーでも）");
    readonly PictureZoom zoom;
    readonly bool atOnce;
    IReadOnlyList<ComikeVenuePicture> pictures = [];
    int shown = -1;
    Window? window;

    /// <param name="open">投稿を開く。</param>
    /// <param name="atOnce">絵を裏で読まない（見本の画面）。</param>
    public ComikeVenueWindow(ComikeFiles files, Func<IReadOnlyList<string>, Task> addFiles, Func<Task> paste, Func<ComikeVenuePicture, Task> remove, Action<string> open, bool atOnce = false)
    {
        (this.files, this.addFiles, this.paste, this.remove, this.open, this.atOnce) = (files, addFiles, paste, remove, open, atOnce);
        foreach (var text in new[] { about, empty })
            text.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        var pick = new Button { Content = "画像か PDF を選ぶ…", Padding = new Thickness(16, 7, 16, 7), FontSize = 14 };
        pick.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        pick.Click += (_, _) => Pick();
        var copied = Bar("コピーした画像を入れる", "クリップボードの画像を入れます（Ctrl+V でも）");
        copied.Click += (_, _) => _ = paste();
        source.Click += (_, _) => { if (Current?.Url is { } url) open(url); };
        delete.Click += (_, _) => Remove();

        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (part, dock) in new (UIElement, Dock)[] { (pick, Dock.Left), (copied, Dock.Left), (delete, Dock.Right), (source, Dock.Right) })
        {
            DockPanel.SetDock(part, dock);
            bottom.Children.Add(part);
        }
        bottom.Children.Add(about);

        list = new ScrollViewer { Content = rows, Width = 176, Margin = new Thickness(0, 0, 12, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        AutomationProperties.SetName(list, "会場の地図の絵");
        var area = new Grid { Background = Brushes.Transparent, ClipToBounds = true, Children = { large, empty } };
        zoom = new PictureZoom(area, large, _ => zoom!.Reset());
        var frame = new Border { Child = area, CornerRadius = new CornerRadius(8), ClipToBounds = true };
        frame.SetResourceReference(Border.BackgroundProperty, "Surface2Brush");

        var root = new DockPanel { Margin = new Thickness(16), AllowDrop = true, Background = Brushes.Transparent };
        root.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        root.Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths) _ = addFiles(paths); };
        DockPanel.SetDock(bottom, Dock.Bottom);
        DockPanel.SetDock(list, Dock.Left);
        root.Children.Add(bottom);
        root.Children.Add(list);
        root.Children.Add(frame);
        Content = root;
        Refresh();
    }

    /// <summary>見本の窓（表示はしない）。</summary>
    internal static Window CreateSample(ComikeFiles files) => new ComikeVenueWindow(files, _ => Task.CompletedTask, () => Task.CompletedTask, _ => Task.CompletedTask, _ => { }, atOnce: true).Create(null);

    static Button Bar(string text, string tip)
    {
        var button = new Button { Content = text, ToolTip = tip, Padding = new Thickness(13, 6, 13, 6), Margin = new Thickness(6, 0, 0, 0), FontSize = 13 };
        button.SetResourceReference(FrameworkElement.StyleProperty, "BarButton");
        return button;
    }

    /// <summary>窓の中身。</summary>
    internal FrameworkElement Content { get; }

    /// <summary>この窓の Ctrl+Z。</summary>
    public Action Undo { get; init; } = () => { };

    internal bool IsOpen => window is not null;

    internal ComikeVenuePicture? Current => shown >= 0 && shown < pictures.Count ? pictures[shown] : null;

    /// <summary>出している絵の数と、下に書いてあること（テスト用）。</summary>
    internal (int Count, string About) Shown => (pictures.Count, about.Text);

    public Window Create(Window? owner)
    {
        window = new Window
        {
            Title = $"会場の地図（{files.Info.Title}）", Content = Content, Width = 1080, Height = 760, MinWidth = 640, MinHeight = 400, Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);
        window.Closed += (_, _) => window = null;
        window.PreviewKeyDown += OnKey;
        return window;
    }

    public void Activate() => window?.Activate();

    public void Close() => window?.Close();

    void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Delete: Remove(); break;
            case Key.V when Keyboard.Modifiers == ModifierKeys.Control: _ = paste(); break;
            case Key.Z when Keyboard.Modifiers == ModifierKeys.Control: Undo(); break;
            case Key.Left or Key.Up: Step(-1); break;
            case Key.Right or Key.Down: Step(1); break;
            default: return;
        }
        e.Handled = true;
    }

    void Step(int by)
    {
        if (shown + by is >= 0 and var next && next < pictures.Count)
            Select(next);
    }

    void Select(int index)
    {
        shown = index;
        foreach (var (row, i) in rows.Children.OfType<Button>().Select((r, i) => (r, i)))
            row.Tag = i == index;
        if (index >= 0 && index < rows.Children.Count)
            ((FrameworkElement)rows.Children[index]).BringIntoView();
        ShowLarge();
    }

    void Pick()
    {
        var dialog = new OpenFileDialog { Title = "会場の地図に入れる画像か PDF（複数選べます）", Filter = "画像・PDF|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.pdf|すべてのファイル|*.*", Multiselect = true };
        if (dialog.ShowDialog(window) == true)
            _ = addFiles(dialog.FileNames);
    }

    void Remove()
    {
        if (Current is { } picture)
            _ = remove(picture);
    }

    /// <summary>入れた・消した・元に戻したあとに、並べ直す（選んでいた絵はそのまま。なくなっていたら、その隣）。</summary>
    /// <param name="newest">足した絵を選ぶ。</param>
    public void Refresh(bool newest = false)
    {
        var (before, at) = (Current?.Number, shown);
        pictures = files.VenuePictures();
        rows.Children.Clear();
        foreach (var (picture, i) in pictures.Select((p, i) => (p, i)))
            rows.Children.Add(RowOf(picture, i));
        list.Visibility = pictures.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        empty.Visibility = pictures.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var same = pictures.ToList().FindIndex(p => p.Number == before);
        Select(newest ? pictures.Count - 1 : same >= 0 ? same : Math.Min(Math.Max(at, 0), pictures.Count - 1));
    }

    static string TextOf(ComikeVenuePicture picture) => $"{picture.At.LocalDateTime:M/d H:mm} {(picture.Url is null ? "に入れた画像" : "の投稿")}";

    Button RowOf(ComikeVenuePicture picture, int index)
    {
        var image = new Image { Height = 96, Stretch = Stretch.Uniform };
        var text = new TextBlock { Text = TextOf(picture), FontSize = 12, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 5, 0, 0) };
        var row = new Button { Content = new StackPanel { Margin = new Thickness(8), Children = { image, text } }, ToolTip = TextOf(picture) };
        row.SetResourceReference(FrameworkElement.StyleProperty, "SegmentButton");
        row.SetResourceReference(Control.FontFamilyProperty, "UiFont");
        (row.Width, row.Height, row.Margin) = (double.NaN, double.NaN, new Thickness(0, 0, 4, 4));
        row.Click += (_, _) => Select(index);
        ReadInto(image, picture.Path, 280, () => true);
        return row;
    }

    void ShowLarge()
    {
        var now = Current;
        about.Text = now is null ? "" : TextOf(now) + "　ホイールで大きく、ドラッグで動かす";
        source.Visibility = now?.Url is null ? Visibility.Collapsed : Visibility.Visible;
        delete.Visibility = now is null ? Visibility.Collapsed : Visibility.Visible;
        zoom.Reset();
        large.Source = null;
        if (now is not null)
            ReadInto(large, now.Path, 0, () => Current == now);
    }

    /// <summary>絵は裏で読む。</summary>
    async void ReadInto(Image into, string path, int width, Func<bool> wanted)
    {
        var image = atOnce ? ComikeCuts.Load(path, width) : await Task.Run(() => ComikeCuts.Load(path, width));
        if (wanted())
            into.Source = image as BitmapSource;
    }
}
