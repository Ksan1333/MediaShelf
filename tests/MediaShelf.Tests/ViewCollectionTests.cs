using System.IO;
using System.Text.RegularExpressions;

namespace MediaShelf.Tests;

public sealed class ViewCollectionTests
{
    /// <summary>画面の部品（XAML）を作るテストは <see cref="ViewCollection"/> に入れる。入れ忘れると、ときどきだけ落ちるテストになる。</summary>
    [Fact]
    public void TestsThatMakeViews_AreInTheCollection()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..");
        var names = Directory.GetFiles(Path.Combine(root, "src", "MediaShelf.App"), "*.xaml", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension).Distinct().Append("RemotePage").Append("BlockingWorkWindow");
        var makes = new Regex($@"new ([\w.]+\.)?({string.Join('|', names)})\b *[({{]|BlockingWorkWindow\.RunAsync|Snapshot(Renderer|Scenario)\.\w|component/[\w/]+\.xaml");
        var member = new Regex(@"^    (\[(Fact|Theory)|(public|private|internal) )", RegexOptions.Multiline);
        const string mark = "[Collection(ViewCollection.Name)]";

        var missing = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(root, "tests", "MediaShelf.Tests"), "*.cs"))
        {
            var text = File.ReadAllText(file).ReplaceLineEndings("\n");
            if (Path.GetFileName(file) == "ViewCollectionTests.cs" || !makes.IsMatch(text) || text.Contains("\n" + mark)) // クラスごと入っている
                continue;
            if (!text.Contains("    " + mark))
            {
                missing.Add(Path.GetFileName(file));
                continue;
            }
            // 一部だけを入れ子のクラス（OnScreen）で入れている: [Fact] の付いたメソッドの中で作っていないか
            var starts = member.Matches(text).Select(m => m.Index).Append(text.Length).ToArray();
            for (var i = 0; i + 2 < starts.Length; i++)
                if (text.AsSpan(starts[i]).StartsWith("    [") && makes.IsMatch(text[starts[i]..starts[i + 2]]))
                    missing.Add($"{Path.GetFileName(file)}: {text[starts[i + 1]..].Split('\n')[0].Trim()}");
        }
        Assert.True(missing.Count == 0, "画面の部品を作るテストを ViewCollection に入れてください:\n" + string.Join("\n", missing));
    }
}
