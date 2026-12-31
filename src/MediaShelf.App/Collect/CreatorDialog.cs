using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.Collecting;
using MediaShelf.App.Collect.Ui;
using Button = MediaShelf.App.Collect.Ui.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = MediaShelf.App.Collect.Ui.TextBox;

namespace MediaShelf.App.Collect;

/// <summary>登録・編集の窓で保存した作者。</summary>
/// <param name="Joined">新しくは登録せずに、前からの作者に足した。</param>
sealed record SavedCreator(long Id, bool Joined = false);

/// <summary>
/// 作者の登録・編集の窓。サイトの画面（WebView2）の上からも使えるよう、窓の中に重ねるのではなく別の窓にする。
/// アカウントがほかの作者に登録してあれば、その人に足す・こちらへ移す・その人を開く、から選べる（2026-12-31 ユーザー指摘「既に登録されていますの時、何もアクションができない」）。
/// </summary>
sealed class CreatorDialog
{
    readonly Window window;
    readonly TextBox name, circles, aliases, tags, memo, accounts;
    readonly System.Windows.Controls.CheckBox favorite, adult, cosplay;
    readonly TextBlock recognized, error;
    readonly WrapPanel choices = new() { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    readonly Store store;
    readonly long? id;
    readonly Action<string>? open;

    /// <summary>保存した作者（キャンセルなら null）。</summary>
    internal SavedCreator? Saved { get; private set; }

    /// <summary>「すでに登録されています」のときに出すボタン（テスト用）。</summary>
    internal IReadOnlyList<Button> Choices => [.. choices.Children.OfType<Button>()];

    internal CreatorDialog(Window? owner, Store store, long? id, CreatorDraft initial, string title, Action<string>? open = null)
    {
        this.store = store;
        this.id = id;
        this.open = open;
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
        accounts.TextChanged += (_, _) =>
        {
            ShowRecognized();
            HideError();
        };
        memo = new TextBox
        {
            Text = initial.Memo ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64, VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 4, 0, 12),
        };
        favorite = new System.Windows.Controls.CheckBox { Content = "お気に入り（一覧の先頭に出す）", IsChecked = initial.Favorite };
        adult = new System.Windows.Controls.CheckBox
        {
            Content = "R-18（成人向け）の作者", IsChecked = initial.Adult, Margin = new Thickness(0, 6, 0, 0),
            ToolTip = "「名前で探す」で、FANZA・hitomi.la・nhentai などの成人向けのサイトも探します",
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
        form.Children.Add(Label("アカウントの URL（1行に1つ。X・pixiv・FANZA・Pawchive・Rule34Video・hitomi.la・nhentai のほか、どのサイトでも可）"));
        form.Children.Add(accounts);
        form.Children.Add(recognized);
        form.Children.Add(Label("メモ"));
        form.Children.Add(memo);
        form.Children.Add(favorite);
        form.Children.Add(adult);
        form.Children.Add(cosplay);
        form.Children.Add(error);
        form.Children.Add(choices);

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
    /// <param name="open">アカウントがほかの作者のものだったとき、その作者（名前）のページを開く。</param>
    public static SavedCreator? Add(Window? owner, Store store, AccountRef? account = null, string? name = null, bool adult = false, IReadOnlyList<string>? tags = null, Action<string>? open = null) =>
        Add(owner, store, account is null ? [] : [account], name, adult, tags, open);

    public static SavedCreator? Add(Window? owner, Store store, IReadOnlyList<AccountRef> accounts, string? name, bool adult, IReadOnlyList<string>? tags = null, Action<string>? open = null) =>
        Show(owner, store, null, new CreatorDraft(name ?? "", null, false, tags ?? [], accounts,
            Adult: adult || accounts.Any(a => CreatorAccounts.IsAdultSite(a.Source))), "作者を追加", open);

    public static SavedCreator? Edit(Window? owner, Store store, CreatorSummary c, Action<string>? open = null) =>
        Show(owner, store, c.Id, new CreatorDraft(c.Name, c.Memo, c.Favorite, c.Tags, c.Accounts, c.Adult, c.Circles, c.Aliases), "作者を編集", open);

    /// <summary>スナップショット用: 架空のアカウントを入れた「作者を追加」の窓を作る（表示はしない）。</summary>
    /// <param name="taken">アカウントがほかの作者に登録してあったところ。</param>
    internal static Window CreateSample(Store store, bool taken = false)
    {
        var account = CreatorAccounts.Parse("https://x.com/example_artist")!;
        var sample = new CreatorDialog(null, store, null, new CreatorDraft("架空の作者", null, true, ["イラスト"], [account], false, ["架空の工房"], ["架空堂"]), "作者を追加", _ => { });
        if (taken) sample.ShowTaken(new AccountTakenException([new(account, 1, "架空の絵師")]));
        return sample.window;
    }

    static SavedCreator? Show(Window? owner, Store store, long? id, CreatorDraft initial, string title, Action<string>? open)
    {
        var d = new CreatorDialog(owner, store, id, initial, title, open);
        d.window.ShowDialog();
        d.leaving?.Invoke(); // 窓を閉じてから、相手の作者のページを開く
        return d.Saved;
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

    /// <summary>欄に書いたもの（足りない・読めないときは、その欄を知らせて null）。</summary>
    CreatorDraft? Read()
    {
        var (list, bad) = ParseAccounts();
        if (string.IsNullOrWhiteSpace(name.Text)) { ShowError("作者名を入れてください。"); name.Focus(); return null; }
        if (bad.Count > 0) { ShowError("URL として読めない行があります：" + bad[0]); accounts.Focus(); return null; }
        return new CreatorDraft(name.Text.Trim(), memo.Text, favorite.IsChecked == true, Store.SplitTags(tags.Text), list,
            adult.IsChecked == true, Store.SplitNames(circles.Text), Store.SplitNames(aliases.Text));
    }

    /// <param name="take">ほかの作者に登録してあるアカウントを、こちらへ移す。</param>
    internal void Save(bool take = false)
    {
        HideError();
        if (Read() is { } draft)
            Finish(() => new(store.SaveCreator(id, draft, take)));
    }

    /// <summary>新しくは登録せずに、書いたものを前からの作者に足す。</summary>
    void Join(long owner)
    {
        if (Read() is not { } draft)
            return;
        Finish(() =>
        {
            store.JoinCreator(owner, draft);
            return new(owner, Joined: true);
        });
    }

    void Finish(Func<SavedCreator> save)
    {
        try
        {
            Saved = save();
            Close(true);
        }
        catch (AccountTakenException ex) { ShowTaken(ex); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException) { ShowError("保存できませんでした：" + ex.Message); }
    }

    void Close(bool saved)
    {
        if (window.IsVisible) // テストでは、窓を出さない
            window.DialogResult = saved;
    }

    /// <summary>窓を閉じたあとにすること（「〇〇を開く」）。</summary>
    Action? leaving;

    /// <summary>アカウントがほかの作者のものだった：どうするかを、その場で選んでもらう。</summary>
    void ShowTaken(AccountTakenException ex)
    {
        ShowError(ex.Message + (id is null ? "\n同じ人なら「足す」、違う人なら「移して登録」を選んでください。" : "\nこの作者のものなら「移して保存」を選んでください。"));
        var owners = ex.Taken.DistinctBy(t => t.OwnerId).ToList();
        if (id is null && owners is [var one])
            Choice($"「{one.Owner}」に足す", "新しくは登録せず、ここに書いたアカウント・タグ・メモを「" + one.Owner + "」に足します", () => Join(one.OwnerId));
        Choice(id is null ? "移して登録" : "移して保存", $"アカウントを「{string.Join("」「", owners.Select(o => o.Owner))}」から外して、この作者に付けます", () => Save(take: true));
        if (open is not null)
            foreach (var owner in owners.Take(3))
                Choice($"「{owner.Owner}」を開く", "この窓を閉じて、その作者のページを開きます", () =>
                {
                    leaving = () => open(owner.Owner);
                    Close(false);
                });
        choices.Visibility = Visibility.Visible;

        void Choice(string text, string tip, Action act)
        {
            var button = new Button { Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 400 }, ToolTip = tip, Margin = new Thickness(0, 0, 8, 8) };
            System.Windows.Automation.AutomationProperties.SetName(button, text);
            button.Click += (_, _) => act();
            choices.Children.Add(button);
        }
    }

    void ShowError(string text)
    {
        error.Text = text;
        error.Visibility = Visibility.Visible;
    }

    void HideError()
    {
        error.Visibility = choices.Visibility = Visibility.Collapsed;
        choices.Children.Clear();
    }
}
