using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using MediaShelf.Collecting;
using Microsoft.Win32;

namespace MediaShelf.App.Collect;

// 設定の「Chrome の拡張機能」（ADR 0025）。
public partial class SettingsPanel
{
    ExtensionHost? extensions;

    ExtensionHost Extensions => extensions ??= new ExtensionHost(store, dataFolder);

    /// <summary>動いているブラウザーに、変えた拡張機能を入れる（サイトの画面が行う）。</summary>
    public Func<Task<ExtensionStart>>? ApplyExtensions { get; set; }

    /// <summary>拡張機能の設定のページを開く（サイトの画面が行う）。</summary>
    public Func<UsedExtension, Task>? OpenExtensionPage { get; set; }

    /// <summary>この PC の Chrome のデータの場所（テスト・見本の画面では、架空のものに替える）。</summary>
    internal static string ChromeData { get; set; } = ChromeExtensions.UserData;

    /// <summary>使っている拡張機能の行を並べ直す（「足す」の行はいつも最後）。</summary>
    void LoadExtensions()
    {
        while (ExtensionRows.Children.Count > 1) ExtensionRows.Children.RemoveAt(0);
        foreach (var extension in Extensions.List.Reverse())
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            if (extension.Page is not null)
                buttons.Children.Add(MakeButton("設定", Ui.SymbolRegular.Settings24, $"{extension.Name} の設定のページを開く", () => _ = OpenExtensionPage?.Invoke(extension)));
            buttons.Children.Add(MakeButton("外す", Ui.SymbolRegular.Dismiss24, $"{extension.Name} を使うのをやめる", () => _ = RemoveExtensionAsync(extension)));
            ExtensionRows.Children.Insert(0, new Views.SettingsRow
            {
                Header = extension.Name, Note = $"版 {extension.Version}{(extension.ReadsAllSites ? "・開いたサイトの中身を読めます" : "")}", Content = buttons,
            });
        }
    }

    static Ui.Button MakeButton(string text, Ui.SymbolRegular icon, string name, Action act)
    {
        var button = new Ui.Button { Content = text, Icon = new Ui.SymbolIcon(icon), Margin = new Thickness(6, 0, 0, 0), ToolTip = name };
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => act();
        return button;
    }

    /// <summary>「選ぶ…」: Chrome に入っているもののうち、まだ使っていないものを並べる。</summary>
    async void OnAddExtension(object sender, RoutedEventArgs e)
    {
        var button = (FrameworkElement)sender;
        button.IsEnabled = false;
        IReadOnlyList<ChromeExtension> found;
        try { found = await Task.Run(() => ChromeExtensions.Find(ChromeData)); }
        finally { button.IsEnabled = true; }
        var used = Extensions.List;
        var rest = found.Where(f => !used.Any(u => u.Id == f.Id)).ToList();
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (rest.Count == 0)
            menu.Items.Add(new MenuItem { Header = found.Count == 0 ? "この PC の Chrome に、拡張機能が見つかりません" : "Chrome に入っているものは、全部使っています", IsEnabled = false });
        foreach (var extension in rest)
        {
            var item = new MenuItem { Header = extension.Name.Replace("_", "__", StringComparison.Ordinal), Icon = IconOf(extension) };
            item.Click += (_, _) => _ = AddExtensionAsync(extension);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var pick = new MenuItem { Header = "フォルダーから足す…", ToolTip = "Chrome に入れていないもの（manifest.json のあるフォルダー）" };
        pick.Click += (_, _) => PickExtensionFolder();
        menu.Items.Add(pick);
        menu.IsOpen = true;
    }

    static Image? IconOf(ChromeExtension extension)
    {
        if (extension.Icon is null || Path.GetExtension(extension.Icon).Equals(".svg", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 32;
            image.UriSource = new Uri(Path.Combine(extension.Folder, extension.Icon));
            image.EndInit();
            image.Freeze();
            return new Image { Source = image, Width = 16, Height = 16 };
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or InvalidOperationException or UriFormatException) { return null; }
    }

    void PickExtensionFolder()
    {
        var dialog = new OpenFolderDialog { Title = "拡張機能のフォルダー（manifest.json のある所）を選ぶ" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        if (ChromeExtensions.Read(dialog.FolderName) is { } extension) _ = AddExtensionAsync(extension);
        else status("拡張機能のフォルダーではありません（manifest.json がないか、テーマです）。");
    }

    internal async Task AddExtensionAsync(ChromeExtension extension)
    {
        status($"「{extension.Name}」を写しています…");
        try { await Task.Run(() => Extensions.Add(extension)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status($"「{extension.Name}」を写せませんでした：{ex.Message}");
            return;
        }
        LoadExtensions();
        await ApplyAsync($"「{extension.Name}」を足しました");
    }

    async Task RemoveExtensionAsync(UsedExtension extension)
    {
        Extensions.Remove(extension);
        LoadExtensions();
        await ApplyAsync($"「{extension.Name}」を外しました");
    }

    async Task ApplyAsync(string done)
    {
        status(await (ApplyExtensions?.Invoke() ?? Task.FromResult(ExtensionStart.WhenOpened)) switch
        {
            ExtensionStart.Now => $"{done}。開いているページは、読み直すと変わります。",
            ExtensionStart.AfterRestart => $"{done}。MediaShelf を開き直すと変わります。",
            _ => $"{done}。次にサイトを開いたときから変わります。",
        });
    }
}
