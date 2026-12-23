using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.Collecting;
using MediaShelf.App.Collect.Ui;
using Button = MediaShelf.App.Collect.Ui.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = MediaShelf.App.Collect.Ui.TextBox;

namespace MediaShelf.App.Collect;

/// <summary>
/// 作者の登録・編集の窓。サイトの画面（WebView2）の上からも使えるよう、窓の中に重ねるのではなく別の窓にする。
/// </summary>
sealed class CreatorDialog
{
    readonly Window window;
    readonly TextBox name, circles, aliases, tags, memo, accounts;
    readonly System.Windows.Controls.CheckBox favorite, adult, cosplay;
    readonly TextBlock recognized, error;
    readonly Store store;
    readonly long? id;

    /// <summary>保存した作者の ID（キャンセルなら null）。</summary>
    public long? SavedId { get; private set; }

    CreatorDialog(Window? owner, Store store, long? id, CreatorDraft initial, string title)
    {
        this.store = store;
        this.id = id;
        name = new TextBox { Text = initial.Name, PlaceholderText = "表示する名前", Margin = new Thickness(0, 4, 0, 12) };
        circles = new TextBox { Text = string.Join("、", initial.Circles ?? []), PlaceholderText = "例：架空の工房", Margin = new Thickness(0, 4, 0, 12) };
        aliases = new TextBox { Text = string.Join("、", initial.Aliases ?? []), PlaceholderText = "ほかの名前", Margin = new Thickness(0, 4, 0, 12) };
        tags = new TextBox { Text = string.Join(" ", initial.Tags), PlaceholderText = "例：イラスト 3D", Margin = new Thickness(0, 4, 0, 12) };
        accounts = new TextBox
        {
            Text = string.Join("\n", initial.Accounts.Select(a => a.Url)), AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            PlaceholderText = "https://x.com/…\nhttps://www.pixiv.net/users/…", Margin = new Thickness(0, 4, 0, 4),
            VerticalContentAlignment = VerticalAlignment.Top, // 複数行は上から書く（前は 1 行目が欄の真ん中に出ていた）
        };
        recognized = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        recognized.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        accounts.TextChanged += (_, _) => ShowRecognized();
        memo = new TextBox
        {
            Text = initial.Memo ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64, VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 4, 0, 12),
        };
        favorite = new System.Windows.Controls.CheckBox { Content = "お気に入り（一覧の先頭に出す）", IsChecked = initial.Favorite };
        adult = new System.Windows.Controls.CheckBox
        {
            Content = "R-18（成人向け）の作者", IsChecked = initial.Adult, Margin = new Thickness(0, 6, 0, 0),
            ToolTip = "「名前で探す」で、FANZA・hitomi.la などの成人向けのサイトも探します",
        };
        cosplay = new System.Windows.Controls.CheckBox
        {
            Content = $"コスプレイヤー（「{Cosplay.Tag}」のタグを付ける）", IsChecked = initial.Tags.Contains(Cosplay.Tag), Margin = new Thickness(0, 6, 0, 0),
            ToolTip = $"作者別のタグ「{Cosplay.Tag}」で、コスプレイヤーだけを出せます",
        };
        // タグの欄と同じもの。どちらを変えても、もう片方がそろう
        cosplay.Click += (_, _) =>
        {
            var now = Store.SplitTags(tags.Text).Where(t => t != Cosplay.Tag);
            tags.Text = string.Join(" ", cosplay.IsChecked == true ? now.Append(Cosplay.Tag) : now);
        };
        tags.TextChanged += (_, _) => cosplay.IsChecked = Store.SplitTags(tags.Text).Contains(Cosplay.Tag);
        error = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Themes.Palette.Brush("DangerText"), Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };

        var form = new StackPanel { Width = 460 };
        form.Children.Add(Label("作者名"));
        form.Children.Add(name);
        form.Children.Add(Pair("サークル名（あれば）", circles, "別名義（あれば。「、」で区切る）", aliases, 1));
        form.Children.Add(Label("タグ（空白かカンマで区切る）"));
        form.Children.Add(tags);
        form.Children.Add(Label("アカウントの URL（1行に1つ。X・pixiv・FANZA・Pawchive・Rule34Video・hitomi.la のほか、どのサイトでも可）"));
        form.Children.Add(accounts);
        form.Children.Add(recognized);
        form.Children.Add(Label("メモ"));
        form.Children.Add(memo);
        form.Children.Add(favorite);
        form.Children.Add(adult);
        form.Children.Add(cosplay);
        form.Children.Add(error);

        var ok = new Button { Content = "保存", Appearance = ControlAppearance.Primary, IsDefault = true, MinWidth = 96 };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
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
        ok.Click += (_, _) => Save();
        window.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        ShowRecognized();
    }

    /// <summary>2 つの欄を横に並べる。</summary>
    static Grid Pair(string leftLabel, UIElement left, string rightLabel, UIElement right, double rightWidth)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(rightWidth, GridUnitType.Star) });
        foreach (var (label, field, column) in new[] { (leftLabel, left, 0), (rightLabel, right, 2) })
        {
            var panel = new StackPanel();
            panel.Children.Add(Label(label));
            panel.Children.Add(field);
            Grid.SetColumn(panel, column);
            row.Children.Add(panel);
        }
        return row;
    }

    /// <summary>新しく登録する（サイトの作者ページから登録するときは、そのアカウントと名前の候補を入れておく）。</summary>
    public static long? Add(Window? owner, Store store, AccountRef? account = null, string? name = null, bool adult = false, IReadOnlyList<string>? tags = null) =>
        Add(owner, store, account is null ? [] : [account], name, adult, tags);

    public static long? Add(Window? owner, Store store, IReadOnlyList<AccountRef> accounts, string? name, bool adult, IReadOnlyList<string>? tags = null) =>
        Show(owner, store, null, new CreatorDraft(name ?? "", null, false, tags ?? [], accounts,
            Adult: adult || accounts.Any(a => CreatorAccounts.IsAdultSite(a.Source))), "作者を追加");

    public static long? Edit(Window? owner, Store store, CreatorSummary c) =>
        Show(owner, store, c.Id, new CreatorDraft(c.Name, c.Memo, c.Favorite, c.Tags, c.Accounts, c.Adult, c.Circles, c.Aliases), "作者を編集");

    /// <summary>スナップショット用: 架空のアカウントを入れた「作者を追加」の窓を作る（表示はしない）。</summary>
    internal static Window CreateSample(Store store) =>
        new CreatorDialog(null, store, null, new CreatorDraft("架空の作者", null, true, ["イラスト"],
            CreatorAccounts.Parse("https://x.com/example_artist") is { } a ? [a] : [], false, ["架空の工房"], ["架空堂"]), "作者を追加").window;

    static long? Show(Window? owner, Store store, long? id, CreatorDraft initial, string title)
    {
        var d = new CreatorDialog(owner, store, id, initial, title);
        d.window.ShowDialog();
        return d.SavedId;
    }

    static TextBlock Label(string text) => new() { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap };

    /// <summary>入力欄の行ごとに、どのサイトのアカウントとして扱うかを出す（URL でない行はエラー）。</summary>
    (List<AccountRef> Accounts, List<string> Bad) ParseAccounts()
    {
        var list = new List<AccountRef>();
        var bad = new List<string>();
        foreach (var line in accounts.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            if (CreatorAccounts.Parse(line) is { } a) { if (!list.Any(x => x.Source == a.Source && x.AccountId == a.AccountId)) list.Add(a); }
            else bad.Add(line);
        }
        return (list, bad);
    }

    void ShowRecognized()
    {
        var (list, bad) = ParseAccounts();
        var parts = list.Select(a => a.Source == Sources.Web ? $"Web（{new Uri(a.Url).Host}）" : CreatorAccounts.SiteName(a.Source)).ToList();
        recognized.Text = list.Count == 0 && bad.Count == 0 ? "アカウントはあとから足すこともできます。"
            : (parts.Count > 0 ? "認識したサイト：" + string.Join("、", parts) : "")
              + (bad.Count > 0 ? (parts.Count > 0 ? "　" : "") + $"URL ではない行が {bad.Count} 行あります" : "");
    }

    void Save()
    {
        var (list, bad) = ParseAccounts();
        if (string.IsNullOrWhiteSpace(name.Text)) { ShowError("作者名を入れてください。"); name.Focus(); return; }
        if (bad.Count > 0) { ShowError("URL として読めない行があります：" + bad[0]); accounts.Focus(); return; }
        var draft = new CreatorDraft(name.Text.Trim(), memo.Text, favorite.IsChecked == true, Store.SplitTags(tags.Text), list,
            adult.IsChecked == true, Store.SplitNames(circles.Text), Store.SplitNames(aliases.Text));
        try
        {
            SavedId = store.SaveCreator(id, draft);
            window.DialogResult = true;
        }
        catch (Exception ex) when (ex is AccountTakenException or InvalidOperationException or ArgumentException)
        {
            ShowError(ex.Message);
        }
    }

    void ShowError(string text)
    {
        error.Text = text;
        error.Visibility = Visibility.Visible;
    }
}
