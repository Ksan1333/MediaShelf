using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MediaShelf.App.Collect;

/// <summary>
/// アーティストの統合の確認（2026-11-13 ユーザー希望「確認画面でどのアーティストからどのアーティストに統合するかを矢印ボタンおして選べるようにしたい」）。
/// 左右に 2 人の作者を並べ、真ん中の矢印のボタンを押すと向き（どちらからどちらへまとめるか）が入れ替わる。
/// 相手は上の欄で選ぶ。下に、統合で行うこと（登録・フォルダー・保存済みの作品）を出す。
/// </summary>
static class ArtistMergeDialog
{
    /// <summary>統合するなら（まとめる側, まとめる先）、やめたら null。</summary>
    public static (ArtistsPage.ArtistRow From, ArtistsPage.ArtistRow Into)? Show(Window? owner, ArtistsPage.ArtistRow first,
        IReadOnlyList<ArtistsPage.ArtistRow> others, ArtistsPage.ArtistRow? partner,
        Func<ArtistsPage.ArtistRow, ArtistsPage.ArtistRow, IReadOnlyList<string>> describe)
    {
        var window = Create(owner, first, others, partner, describe, out var result, out _);
        return window.ShowDialog() == true ? result() : null;
    }

    /// <summary>画面を作る（出さない）。result は押した結果、flip は矢印のボタンを押すのと同じ（画面画像で向きを確かめる）。</summary>
    internal static Window Create(Window? owner, ArtistsPage.ArtistRow first,
        IReadOnlyList<ArtistsPage.ArtistRow> others, ArtistsPage.ArtistRow? partner,
        Func<ArtistsPage.ArtistRow, ArtistsPage.ArtistRow, IReadOnlyList<string>> describe,
        out Func<(ArtistsPage.ArtistRow From, ArtistsPage.ArtistRow Into)?> getResult, out Action flip)
    {
        var window = new Window
        {
            Title = "アーティストの統合",
            Owner = owner,
            Width = 720,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 760,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);

        var leftIsFirst = true; // true: first → partner（first を partner にまとめる）
        ArtistsPage.ArtistRow? other = partner;

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "2 人の作者を 1 人にまとめます。矢印のボタンを押すと、どちらにまとめるかが入れ替わります。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 12),
        });

        // 相手を選ぶ欄（名前を打つと絞り込める）
        var pickRow = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var pickLabel = new TextBlock { Text = "統合する相手", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), FontSize = 13 };
        DockPanel.SetDock(pickLabel, Dock.Left);
        pickRow.Children.Add(pickLabel);
        var picker = new ComboBox
        {
            ItemsSource = others,
            DisplayMemberPath = nameof(ArtistsPage.ArtistRow.Name),
            IsEditable = true,
            IsTextSearchEnabled = true,
            SelectedItem = partner,
            MinWidth = 300,
        };
        System.Windows.Automation.AutomationProperties.SetName(picker, "統合する相手");
        pickRow.Children.Add(picker);
        root.Children.Add(pickRow);

        // 左の作者 [→] 右の作者
        var cards = new Grid();
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var leftCard = new ContentControl { Focusable = false };
        var rightCard = new ContentControl { Focusable = false };
        Grid.SetColumn(rightCard, 2);
        var arrow = new Button
        {
            Width = 64,
            Height = 48,
            Margin = new Thickness(12, 0, 12, 0),
            FontSize = 26,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "押すと、まとめる向きが入れ替わります",
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        System.Windows.Automation.AutomationProperties.SetName(arrow, "まとめる向きを入れ替える");
        Grid.SetColumn(arrow, 1);
        cards.Children.Add(leftCard);
        cards.Children.Add(arrow);
        cards.Children.Add(rightCard);
        root.Children.Add(cards);

        var heading = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 6), TextWrapping = TextWrapping.Wrap };
        root.Children.Add(heading);
        var lines = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = lines, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var ok = new Button { Content = "統合する", Padding = new Thickness(16, 6, 16, 6), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "キャンセル", Padding = new Thickness(16, 6, 16, 6), IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        window.Content = root;

        Border Card(ArtistsPage.ArtistRow? row, bool isInto)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = isInto ? "まとめる先（残る）" : "まとめる側（なくなる）",
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 4),
            }.WithBrush(isInto ? "Accent2Brush" : "MutedBrush"));
            panel.Children.Add(new TextBlock
            {
                Text = row?.Name ?? "（相手を選んでください）",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (row is not null)
            {
                var sub = row.Data is { } c ? $"登録あり · アカウント {c.Accounts.Count:N0} 件" : "未登録（フォルダーだけ）";
                if (row.LocalCount > 0)
                    sub += $" · 手元の作品 {row.LocalCount:N0} 件";
                panel.Children.Add(new TextBlock { Text = sub, FontSize = 13, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap }.WithBrush("SubtleTextBrush"));
            }
            var border = new Border { Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(isInto ? 2 : 1), Child = panel };
            border.SetResourceReference(Border.BackgroundProperty, "Surface2Brush");
            border.SetResourceReference(Border.BorderBrushProperty, isInto ? "AccentBrush" : "BorderBrush");
            return border;
        }

        void Update()
        {
            var from = leftIsFirst ? first : other;
            var into = leftIsFirst ? other : first;
            leftCard.Content = Card(first, isInto: !leftIsFirst);
            rightCard.Content = Card(other, isInto: leftIsFirst);
            arrow.Content = leftIsFirst ? "→" : "←";
            ok.IsEnabled = from is not null && into is not null;
            lines.Children.Clear();
            if (from is null || into is null)
            {
                heading.Text = "統合する相手を選んでください";
                return;
            }
            heading.Text = $"「{from.Name}」を「{into.Name}」にまとめます。行うこと：";
            foreach (var line in describe(from, into))
                lines.Children.Add(new TextBlock { Text = "・" + line, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
        }

        flip = () => { leftIsFirst = !leftIsFirst; Update(); };
        var flipNow = flip;
        arrow.Click += (_, _) => flipNow();
        picker.SelectionChanged += (_, _) => { other = picker.SelectedItem as ArtistsPage.ArtistRow; Update(); };
        (ArtistsPage.ArtistRow, ArtistsPage.ArtistRow)? result = null;
        ok.Click += (_, _) =>
        {
            if (other is null)
                return;
            result = leftIsFirst ? (first, other) : (other, first);
            window.DialogResult = true;
        };
        Update();
        if (other is null)
            window.Loaded += (_, _) => picker.Focus();
        getResult = () => result;
        return window;
    }

    static T WithBrush<T>(this T text, string key) where T : TextBlock
    {
        text.SetResourceReference(TextBlock.ForegroundProperty, key);
        return text;
    }
}
