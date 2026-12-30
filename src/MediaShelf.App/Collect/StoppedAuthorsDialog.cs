using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Views;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 整理でよく消すので、作品を保存しない作者の一覧（2026-12-30 ユーザー希望「整理でよく削除される作者を紐づけてDLを阻害するとかの仕組みが欲しい」）。
/// 設定の「集める」から開く。作者ごとのスイッチで、止める・止めないを変える（押したらすぐ効く）。
/// </summary>
public static class StoppedAuthorsDialog
{
    /// <param name="choose">作者のスイッチを変えた（true なら保存しない）。</param>
    public static void Show(Window? owner, IReadOnlyList<AuthorVerdict> authors, Action<AuthorVerdict, bool> choose)
    {
        Create(owner, authors, choose).ShowDialog();
    }

    /// <summary>見本の画面。名前はすべて架空。</summary>
    internal static Window Sample() => Create(null,
    [
        new(Sources.Pawchive, "patreon.1", "架空の作者", 24, 0),
        new(Sources.Pawchive, "patreon.2", "とても長い表示名を付けている架空の作者のアカウント（毎週の更新と、月に一度のまとめ）", 11, 2),
        new(Sources.Hitomi, "artist/sample", "sample artist", 8, 1),
        new(Sources.Rule34Video, "models/another", "another artist", 0, 0, Rule: true),
        new(Sources.Pawchive, "patreon.3", "止めない架空の作者", 5, 1, Rule: false),
    ], (_, _) => { });

    static Window Create(Window? owner, IReadOnlyList<AuthorVerdict> authors, Action<AuthorVerdict, bool> choose)
    {
        Window? window = null;
        window = new Window
        {
            Title = "整理でよく消す作者",
            Content = Build(authors, choose, () => window!.Close()),
            Width = 640,
            Height = 560,
            MinWidth = 420,
            MinHeight = 320,
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);
        return window;
    }

    /// <summary>窓の中身（説明・作者ごとのスイッチ・閉じる）。</summary>
    public static FrameworkElement Build(IReadOnlyList<AuthorVerdict> authors, Action<AuthorVerdict, bool> choose, Action close)
    {
        var header = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            LineHeight = 22,
            Margin = new Thickness(4, 0, 4, 12),
            Text = "入れてある作者の作品は、保存を始める前に止めます。切ると、これから止めずに保存します。",
        };

        var rows = new SettingsRows();
        foreach (var author in authors)
        {
            var row = new SettingsSwitch
            {
                Content = author.Name.Replace("_", "__"), // アクセスキーにしない
                Note = Sources.DisplayName(author.Source) + (author.CountText.Length > 0 ? $"　{author.CountText}" : "　自分で決めた作者"),
                IsChecked = author.Stops,
            };
            row.Checked += (_, _) => choose(author, true);
            row.Unchecked += (_, _) => choose(author, false);
            rows.Children.Add(row);
        }
        var scroll = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var ok = new Button { Content = "閉じる", Padding = new Thickness(20, 7, 20, 7), IsDefault = true, IsCancel = true, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        ok.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        ok.Click += (_, _) => close();

        var panel = new DockPanel { Margin = new Thickness(16) };
        panel.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/SettingsParts.xaml", UriKind.Relative) });
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(ok, Dock.Bottom);
        panel.Children.Add(header);
        panel.Children.Add(ok);
        panel.Children.Add(scroll);
        return panel;
    }
}
