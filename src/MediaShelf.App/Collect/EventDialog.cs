using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect.Ui;
using MediaShelf.Collecting;
using Button = MediaShelf.App.Collect.Ui.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = MediaShelf.App.Collect.Ui.TextBox;

namespace MediaShelf.App.Collect;

/// <summary>
/// 催しを足す・直す窓（2026-12-23 ユーザー希望「どんなイベントにも対応したい」）。サークルの一覧は、主催者のページの URL か、写した文字から読む。
/// </summary>
sealed class EventDialog
{
    readonly Window window;
    readonly TextBox name, date, list, text, map;
    readonly TextBlock error;
    readonly Button ok;
    readonly EventFinder finder;
    readonly ComikeEvent? old;
    readonly CancellationTokenSource closing = new();

    /// <summary>保存した催し（キャンセルなら null）。コミケの回の名前を入れたときは、別の催しを作らず、その回。</summary>
    public ComikeEvent? Saved { get; private set; }

    /// <summary>コミケの回の名前を入れたときの、写した文字（「まとめて入れる」の欄へ渡す）。</summary>
    public static string Copied { get; private set; } = "";

    internal EventDialog(Window? owner, EventFinder finder, ComikeEvent? old)
    {
        (this.finder, this.old) = (finder, old);
        name = Box(old?.Title, "例：架空オンリー 3");
        date = Box(old is null ? "" : string.Join("、", old.Days.Select(d => d.ToString("yyyy/M/d", CultureInfo.InvariantCulture))), "例：2027/2/14（2 日なら「、」で区切る）");
        list = Box(old?.ListUrl, "https://…（サークルの一覧が出ているページ）");
        map = Box(old?.MapUrl, "https://…（なくてもよい）");
        text = Box("", "A01a　サークル名　作者名\nA01b　サークル名　作者名");
        (text.AcceptsReturn, text.TextWrapping, text.Height, text.VerticalContentAlignment) = (true, TextWrapping.NoWrap, 120, VerticalAlignment.Top);
        (text.VerticalScrollBarVisibility, text.HorizontalScrollBarVisibility) = (ScrollBarVisibility.Auto, ScrollBarVisibility.Auto);
        error = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };

        var form = new StackPanel { Width = 480 };
        void Add(string label, UIElement field)
        {
            form.Children.Add(new TextBlock { Text = label, FontSize = 13 });
            form.Children.Add(field);
        }
        Add("イベントの名前", name);
        Add("開催日（分からなければ空のまま）", date);
        Add("サークルの一覧のページ", list);
        Add("または、一覧を写した文字（表計算の表もそのまま貼れます）", text);
        Add("公式の配置図のページ", map);
        var note = new TextBlock { Text = "一覧に場所（A01a・あ12b など）があれば、地図を自動で描きます。登録した作者は、X・pixiv・名前から探して結び付けます。", FontSize = 13, TextWrapping = TextWrapping.Wrap };
        note.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        form.Children.Add(note);
        form.Children.Add(error);

        ok = new Button { Content = old is null ? "足す" : "保存", Appearance = ControlAppearance.Primary, IsDefault = true, MinWidth = 96 };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var title = old is null ? "イベントを足す" : "イベントを直す";
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        root.Children.Add(form);
        root.Children.Add(buttons);
        window = new Window
        {
            Owner = owner, Title = title, Content = root, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);
        ok.Click += async (_, _) => { if (await SaveAsync()) window.Close(); };
        window.Loaded += (_, _) => name.Focus();
        window.Closed += (_, _) => closing.Cancel();
    }

    static TextBox Box(string? value, string placeholder) => new() { Text = value ?? "", PlaceholderText = placeholder, Margin = new Thickness(0, 4, 0, 12) };

    public static ComikeEvent? Show(Window? owner, EventFinder finder, ComikeEvent? old)
    {
        var dialog = new EventDialog(owner, finder, old);
        dialog.window.ShowDialog();
        return dialog.Saved;
    }

    /// <summary>スナップショット用: 欄を埋めた窓を作る（表示はしない）。</summary>
    internal static Window CreateSample(string root)
    {
        var dialog = new EventDialog(null, new EventFinder(root), null);
        dialog.Fill("架空オンリー 3", "2027/2/14", "https://example.com/circles", "", "https://example.com/map");
        return dialog.window;
    }

    internal string Error => error.Visibility == Visibility.Visible ? error.Text : "";

    /// <summary>テスト用: 欄に入れる。</summary>
    internal void Fill(string? eventName = null, string? days = null, string? listUrl = null, string? listText = null, string? mapUrl = null)
    {
        foreach (var (box, value) in new[] { (name, eventName), (date, days), (list, listUrl), (text, listText), (map, mapUrl) })
            if (value is not null) box.Text = value;
    }

    /// <summary>一覧を読んで保存する。読めなければ理由を出して、窓は開いたままにする。</summary>
    internal async Task<bool> SaveAsync()
    {
        var title = name.Text.Trim();
        if (title.Length == 0)
            return Fail("イベントの名前を入れてください。");
        if (old is null && Comike.EventIn(title) is { } comiket)
        {
            (Saved, Copied) = (finder.Find(comiket), text.Text);
            return true;
        }
        var days = new List<DateOnly>();
        foreach (var part in date.Text.Split(['、', ',', '，', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!DateOnly.TryParse(part.Replace('年', '/').Replace('月', '/').Replace("日", ""), CultureInfo.GetCultureInfo("ja-JP"), out var day))
                return Fail($"開催日「{part}」が読めません。2027/2/14 のように入れてください。");
            days.Add(day);
        }
        var (page, copied, mapPage) = (list.Text.Trim(), text.Text, map.Text.Trim());
        if (page.Length == 0 && string.IsNullOrWhiteSpace(copied) && old is null)
            return Fail("一覧のページの URL か、写した文字を入れてください。");
        if (mapPage.Length > 0 && !(Uri.TryCreate(mapPage, UriKind.Absolute, out var at) && at.Scheme is "http" or "https"))
            return Fail("配置図のページの URL は、https:// から始まる形で入れてください。");
        var info = (old ?? new ComikeEvent(finder.NewId(title), [])) with
        {
            Name = title, Days = [.. days.Order()], ListUrl = page.Length > 0 ? page : null, MapUrl = mapPage.Length > 0 ? mapPage : null,
        };
        ok.IsEnabled = false;
        Say("一覧を読んでいます…", "SubtleTextBrush");
        try
        {
            Saved = !string.IsNullOrWhiteSpace(copied) ? await Task.Run(() => finder.AddFromText(info, copied))
                : page.Length > 0 && page != old?.ListUrl ? await Task.Run(() => finder.AddFromPageAsync(info, closing.Token))
                : finder.Rename(info);
            return true;
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is FormatException or HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return Fail(ex is OperationCanceledException ? "ページの返事がありませんでした。時間をおいて、もう一度試してください。" : ex.Message);
        }
        finally { ok.IsEnabled = true; }
    }

    bool Fail(string message)
    {
        Say(message, "DangerTextBrush");
        return false;
    }

    void Say(string message, string brush)
    {
        error.Text = message;
        error.SetResourceReference(TextBlock.ForegroundProperty, brush);
        error.Visibility = Visibility.Visible;
    }
}
