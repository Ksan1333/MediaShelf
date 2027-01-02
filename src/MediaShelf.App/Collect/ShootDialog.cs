using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect.Ui;
using Button = MediaShelf.App.Collect.Ui.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = MediaShelf.App.Collect.Ui.TextBox;

namespace MediaShelf.App.Collect;

/// <summary>撮影会の主催者を登録する窓。日程が読めて、出演者が 18 歳以上だと書いてあるときだけ登録する。</summary>
sealed class ShootDialog
{
    readonly Window window;
    readonly TextBox url, name, rules;
    readonly TextBlock message;
    readonly StackPanel rulesPart = new() { Visibility = Visibility.Collapsed };
    readonly Button ok;
    readonly ShootWatcher watcher;
    readonly CancellationTokenSource closing = new();

    /// <summary>登録した主催者の名前（キャンセルなら null）。</summary>
    public string? Saved { get; private set; }

    internal ShootDialog(Window? owner, ShootWatcher watcher)
    {
        this.watcher = watcher;
        url = Box("https://…（日付と名前が並んでいるページ）");
        name = Box("空のままなら、ページの題名");
        rules = Box("https://…（モデルの募集・規約など）");
        message = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        var form = new StackPanel { Width = 480 };
        foreach (var (label, field) in new[] { ("スケジュールのページ", url), ("主催者の名前", name) })
        {
            form.Children.Add(new TextBlock { Text = label, FontSize = 13 });
            form.Children.Add(field);
        }
        // 2027-01-02: 自動で見つからなかったときだけ出す（ふだんは入れなくてよい）
        rulesPart.Children.Add(new TextBlock { Text = "18 歳以上と書いてあるページ", FontSize = 13 });
        rulesPart.Children.Add(rules);
        form.Children.Add(rulesPart);
        var note = new TextBlock { Text = "出演者が 18 歳以上だと書いてある主催者だけを登録できます。ページと、そこからリンクしているモデルの募集・規約のページで確かめます。", FontSize = 13, TextWrapping = TextWrapping.Wrap };
        note.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        form.Children.Add(note);
        form.Children.Add(message);
        ok = new Button { Content = "登録", Appearance = ControlAppearance.Primary, IsDefault = true, MinWidth = 96 };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(new TextBlock { Text = "主催者を足す", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        root.Children.Add(form);
        root.Children.Add(buttons);
        window = new Window
        {
            Owner = owner, Title = "主催者を足す", Content = root, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);
        ok.Click += async (_, _) => { if (await SaveAsync()) window.Close(); };
        window.Loaded += (_, _) => url.Focus();
        window.Closed += (_, _) => closing.Cancel();
    }

    static TextBox Box(string placeholder) => new() { PlaceholderText = placeholder, Margin = new Thickness(0, 4, 0, 12) };

    public static string? Show(Window? owner, ShootWatcher watcher)
    {
        var dialog = new ShootDialog(owner, watcher);
        dialog.window.ShowDialog();
        return dialog.Saved;
    }

    /// <summary>スナップショット用（表示はしない）。</summary>
    internal static Window CreateSample(string dataDirectory)
    {
        var dialog = new ShootDialog(null, new ShootWatcher(dataDirectory));
        dialog.url.Text = "https://example.com/schedule";
        return dialog.window;
    }

    /// <summary>「18 歳以上」と書いてあるページの欄を出しているか。</summary>
    internal bool AsksForRules => rulesPart.Visibility == Visibility.Visible;

    internal string Message => message.Visibility == Visibility.Visible ? message.Text : "";

    internal async Task<bool> SaveAsync(string? page = null)
    {
        if (page is not null)
            url.Text = page;
        ok.IsEnabled = false;
        Say("ページを読んでいます…", "SubtleTextBrush");
        try
        {
            var (at, called, age) = (url.Text, name.Text, rules.Text);
            Saved = await Task.Run(() => watcher.AddAsync(at, called, age, closing.Token));
            return true;
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is FormatException or HttpRequestException or IOException or OperationCanceledException or System.Data.Common.DbException)
        {
            if (ex is MediaShelf.Collecting.ShootStatementException)
                rulesPart.Visibility = Visibility.Visible;
            Say(ex is OperationCanceledException ? "ページの返事がありませんでした。時間をおいて、もう一度試してください。" : ex.Message, "DangerTextBrush");
            return false;
        }
        finally { ok.IsEnabled = true; }
    }

    void Say(string text, string brush)
    {
        message.Text = text;
        message.SetResourceReference(TextBlock.ForegroundProperty, brush);
        message.Visibility = Visibility.Visible;
    }
}
