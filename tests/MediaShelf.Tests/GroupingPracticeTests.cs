using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using Xunit.Abstractions;

namespace MediaShelf.Tests;

/// <summary>
/// ガイドの「まとめ方とグループ」の練習（v0.75.0）。架空の木に本番の判定を当てて、まとめ方ごと・グループごとに結果が変わること。
/// </summary>
public sealed class GroupingPracticeTests(ITestOutputHelper output)
{
    private static string[] Titles(GroupingPracticeViewModel p) => p.Groups.SelectMany(g => g.Works).Select(w => w.Title).ToArray();

    private static string[] Labels(GroupingPracticeViewModel p) => p.Groups.Select(g => g.Label).ToArray();

    private void Dump(GroupingPracticeViewModel p, string heading)
    {
        output.WriteLine($"== {heading}: {p.Summary}");
        foreach (var line in p.Tree)
            output.WriteLine($"{line.Indent}{(line.IsFolder ? "[" + line.Name + "]" : line.Name)} {line.WorkText}");
        foreach (var group in p.Groups)
            output.WriteLine($"  ■ {group.Label}: " + string.Join(" / ", group.Works.Select(w => $"{w.Number}.{w.Title}({w.Kind},{w.Files})")));
    }

    [Fact]
    public void EachRule_ChangesWhatBecomesOneWork()
    {
        var p = new GroupingPracticeViewModel();
        Dump(p, "おまかせ");
        var auto = p.Groups.SelectMany(g => g.Works).Count();
        Assert.DoesNotContain("架空の画集", Titles(p)); // おまかせでは画像は 1 枚ずつ（2026-10 ユーザー決定）

        p.Numbered = true;
        Dump(p, "番号");
        Assert.True(p.Groups.SelectMany(g => g.Works).Count() < auto);
        Assert.Contains(p.Groups.SelectMany(g => g.Works), w => w.Title.StartsWith("架空の連作", StringComparison.Ordinal) && w.Files == 3);
        Assert.Contains(p.Groups.SelectMany(g => g.Works), w => w.Title == "架空の短編" && w.Files == 1); // チェックを付けると表紙は別

        p.Siblings = true;
        Dump(p, "番号＋拡張子");
        Assert.Contains(p.Groups.SelectMany(g => g.Works), w => w.Title == "架空の短編" && w.Files == 2);
        Assert.True(p.Steps[2].IsDone);
        p.Siblings = false;
        p.Numbered = false;

        p.FanFormat = true;
        Dump(p, "形式");
        Assert.Contains(p.Groups.SelectMany(g => g.Works), w => w.Title.Contains("架空の投稿", StringComparison.Ordinal) && w.Files == 2);
        p.FanFormat = false;

        p.ByFolder = true;
        Dump(p, "フォルダーごと（いちばん下）");
        p.Depth = p.Depths[1];
        Dump(p, "フォルダーごと（1 階層目）");
        Assert.Contains("架空作者A", Titles(p)); // 作家のフォルダーがまるごと 1 作品（ZIP には向かない）
        p.ByFolder = false;

        p.PickPlaceCommand.Execute(p.Places[1]);
        Dump(p, "音楽 おまかせ");
        Assert.Contains("架空のアルバム", Titles(p));
        p.MusicFolderOn = true;
        Dump(p, "音楽フォルダー");
        Assert.DoesNotContain("架空のアルバム", Titles(p));
        Assert.Equal(4, p.Groups.SelectMany(g => g.Works).Count()); // 3 曲＋シングル
    }

    [Fact]
    public void GroupChoices_ChangeTheCards_AndAllStepsCanBeDone()
    {
        var p = new GroupingPracticeViewModel();
        p.PickGroupCommand.Execute(p.GroupChoices.Single(c => c.Value == GroupBy.TopFolder));
        Dump(p, "いちばん上");
        Assert.Equal(["架空作者A", "架空作者B", "@ジャンル^架空"], Labels(p));

        p.PickGroupCommand.Execute(p.GroupChoices.Single(c => c.Value == GroupBy.None));
        Assert.Single(p.Groups);
        p.PickGroupCommand.Execute(p.GroupChoices.Single(c => c.Value == GroupBy.Folder));
        Dump(p, "フォルダー");
        Assert.True(p.Groups.Count > 3);

        p.ByFolder = true;
        p.Numbered = true;
        p.Siblings = true;
        p.FanFormat = true;
        p.PickPlaceCommand.Execute(p.Places[1]);
        p.MusicFolderOn = true;
        Assert.True(p.AllDone);
        Assert.Contains("全部試せました", p.Message);

        p.ResetCommand.Execute(null);
        Assert.False(p.AllDone);
        Assert.True(p.IsManga);
        Assert.Equal(GroupBy.Auto, p.Group.Value);
    }

    [Fact]
    public void Practice_IsOpenedFromTheGuide()
    {
        // v0.76.0: 3・4 章を 1 章にまとめた（練習のボタンも 1 つ）
        var guide = GuideDocument.Load(null);
        Assert.Single(guide.Single(c => c.Title == "作品のまとめ方とグループ").Blocks, b => b.Kind == GuideBlockKind.Practice && b.Target == "まとめ方");
    }

    /// <summary>v0.76.0（2026-11-06 ユーザー指摘「押せない札がある」）: 操作は右クリック。木はまとめ方、一覧はグループ。いま付いているものに印。</summary>
    [Fact]
    public void Menus_ChangeTheRules_AndMarkWhatIsOn()
    {
        var p = new GroupingPracticeViewModel();
        string[] Checked(IEnumerable<GroupingPracticeMenuItem> menu) => menu.Where(i => i.IsChecked).Select(i => i.Label).ToArray();
        void Click(IEnumerable<GroupingPracticeMenuItem> menu, string label) => menu.Single(i => i.Label == label).Run!();

        Assert.Equal(["おまかせ（何も付けない）", "ドキュメント（30_manga）を見る"], Checked(p.TreeMenu()));
        Assert.Contains(p.TreeMenu(), i => i.Label == "fan をファンサイト（投稿ごと）にする");

        // いちばん下のフォルダー・おまかせ（前の版で押せなかったもの）も押せる
        Click(p.TreeMenu(), "フォルダーごと（いちばん下のフォルダー）");
        Assert.True(p.ByFolder);
        Assert.Equal(FolderGrouping.Leaf, p.Depth.Value);
        Assert.True(p.Steps[0].IsDone);
        Assert.Contains("架空の画集", Titles(p));
        Click(p.TreeMenu(), "フォルダーごと（1 階層目）");
        Assert.Equal(1, p.Depth.Value);
        Assert.Contains("架空作者A", Titles(p));
        Assert.Equal(["フォルダーごと（1 階層目）", "ドキュメント（30_manga）を見る"], Checked(p.TreeMenu()));
        Click(p.TreeMenu(), "フォルダーごと（1 階層目）"); // 同じものをもう一度で外す
        Assert.False(p.ByFolder);

        Click(p.TreeMenu(), "番号だけ違う → 1 作品");
        Click(p.TreeMenu(), "拡張子だけ違う → 1 作品");
        Assert.True(p.Numbered && p.Siblings);
        Click(p.TreeMenu(), "おまかせ（何も付けない）");
        Assert.False(p.Numbered || p.Siblings || p.ByFolder);
        Assert.StartsWith("おまかせ", p.Message);

        Click(p.CardMenu(), "おまかせ");
        Assert.Equal(GroupBy.Auto, p.Group.Value);
        Click(p.CardMenu(), "いちばん上のフォルダー");
        Assert.Equal(["架空作者A", "架空作者B", "@ジャンル^架空"], Labels(p));
        Assert.Equal(["いちばん上のフォルダー", "ドキュメント（30_manga）を見る"], Checked(p.CardMenu()));
        Assert.Equal("グループで表示: いちばん上のフォルダー", p.GroupText);

        Click(p.CardMenu(), "音声（40_music）を見る");
        Assert.True(p.IsMusic);
        Click(p.TreeMenu(), "アルバムを音楽フォルダーにする");
        Assert.True(p.MusicFolderOn);
        Assert.StartsWith("次: ", p.NextStep);
        Assert.Contains("/ 7", p.StepProgress);

        Click(p.TreeMenu(), "最初からやり直す");
        Assert.True(p.IsManga);
        Assert.Equal("やってみよう 0 / 7", p.StepProgress);
    }

    /// <summary>練習の画面の右クリック: 実際の MenuItem を押すと変わる（ListBoxItem の札は Focusable=False で押せなかった）。</summary>
    [Fact]
    public void Window_RightClickMenus_AreClickable()
    {
        var result = StaRunner.Run(() =>
        {
            var p = new GroupingPracticeViewModel();
            var window = new MediaShelf.App.Views.GroupingPracticeWindow(p);
            var tree = (System.Windows.Controls.Border)window.FindName("TreePane");
            var cards = (System.Windows.Controls.Border)window.FindName("CardPane");
            Assert.NotNull(tree.ContextMenu);
            Assert.NotNull(cards.ContextMenu);

            void Press(System.Windows.Controls.ContextMenu menu, IReadOnlyList<GroupingPracticeMenuItem> items, string label)
            {
                MediaShelf.App.Views.GroupingPracticeWindow.Fill(menu, items);
                var entry = menu.Items.OfType<System.Windows.Controls.MenuItem>().Single(m => ((string)m.Header).Replace("__", "_", StringComparison.Ordinal) == label);
                entry.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            }

            Press(tree.ContextMenu, p.TreeMenu(), "フォルダーごと（いちばん下のフォルダー）");
            Press(cards.ContextMenu, p.CardMenu(), "フォルダー");
            Press(cards.ContextMenu, p.CardMenu(), "おまかせ");
            MediaShelf.App.Views.GroupingPracticeWindow.Fill(tree.ContextMenu, p.TreeMenu());
            var checkedLabels = tree.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().Where(m => m.IsChecked).Select(m => (string)m.Header).ToArray();
            window.Close();
            return (p.ByFolder, p.Group.Value, p.Steps[6].IsDone, checkedLabels);
        });
        Assert.True(result.ByFolder);
        Assert.Equal(GroupBy.Auto, result.Value);
        Assert.True(result.IsDone);
        Assert.Equal(["フォルダーごと（いちばん下のフォルダー）", "ドキュメント（30__manga）を見る"], result.checkedLabels); // 「_」は二重にして見えるようにする
    }
}
