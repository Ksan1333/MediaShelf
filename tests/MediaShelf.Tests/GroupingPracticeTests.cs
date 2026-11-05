using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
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
        var guide = GuideDocument.Load(null);
        Assert.Contains(guide.Single(c => c.Title == "作品のまとめ方").Blocks, b => b.Kind == GuideBlockKind.Practice && b.Target == "まとめ方");
        Assert.Contains(guide.Single(c => c.Title == "一覧のグループ").Blocks, b => b.Kind == GuideBlockKind.Practice && b.Target == "まとめ方");
    }
}
