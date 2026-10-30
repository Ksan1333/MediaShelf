using System.IO;
using System.Text;

namespace MediaShelf.App.Services;

/// <summary>ガイドの本文の 1 かたまり。</summary>
public enum GuideBlockKind
{
    Paragraph,
    Heading,
    Bullet,
    Good,
    Bad,
    Note,
    /// <summary>「画面で試す」のボタン（v0.43.0）。Text はボタンの文字。</summary>
    Practice,
}

public sealed record GuideBlock(GuideBlockKind Kind, string Text);

public sealed record GuideChapter(string Title, string Summary, IReadOnlyList<GuideBlock> Blocks);

/// <summary>
/// ガイドの文面（§5.14。v0.42.0）。文面はコードと分けた guide.ja.md に書く（書き方はそのファイルの頭）。
/// exe に埋め込んだものを既定とし、データ領域に同じ名前のファイルがあればそちらを読む（作り直さずに書き換えられる）。
/// </summary>
public static class GuideDocument
{
    public const string FileName = "guide.ja.md";

    private const string ResourceName = "MediaShelf.Guide.ja.md";

    /// <summary>データ領域の guide.ja.md、なければ埋め込みの文面。どちらも読めなければ空。</summary>
    public static IReadOnlyList<GuideChapter> Load(string? dataDirectory)
    {
        if (dataDirectory is not null && Path.Combine(dataDirectory, FileName) is var custom && File.Exists(custom))
        {
            try
            {
                if (Parse(File.ReadAllText(custom, Encoding.UTF8)) is { Count: > 0 } chapters)
                    return chapters;
            }
            catch (IOException)
            {
                // 読めなければ埋め込みの文面にする
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        using var stream = typeof(GuideDocument).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
            return [];
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>文面を章に分ける。最初の章より前の行と、&lt;!-- --&gt; の注釈は読まない。</summary>
    public static IReadOnlyList<GuideChapter> Parse(string text)
    {
        var chapters = new List<GuideChapter>();
        string? title = null, summary = null;
        var blocks = new List<GuideBlock>();
        var paragraph = new StringBuilder();
        var inComment = false;

        void FlushParagraph()
        {
            if (paragraph.Length > 0)
                blocks.Add(new GuideBlock(GuideBlockKind.Paragraph, paragraph.ToString()));
            paragraph.Clear();
        }

        void FlushChapter()
        {
            FlushParagraph();
            if (title is not null)
                chapters.Add(new GuideChapter(title, summary ?? "", blocks.ToList()));
            blocks.Clear();
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (inComment)
            {
                inComment = !line.Contains("-->", StringComparison.Ordinal);
                continue;
            }
            if (line.StartsWith("<!--", StringComparison.Ordinal))
            {
                inComment = !line.Contains("-->", StringComparison.Ordinal);
                continue;
            }
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                FlushChapter();
                var head = line[2..];
                var bar = head.IndexOf('|');
                title = (bar < 0 ? head : head[..bar]).Trim();
                summary = bar < 0 ? "" : head[(bar + 1)..].Trim();
                continue;
            }
            if (title is null)
                continue;
            if (line.Length == 0)
            {
                FlushParagraph();
                continue;
            }
            GuideBlock? block = line switch
            {
                _ when line.StartsWith("## ", StringComparison.Ordinal) => new(GuideBlockKind.Heading, line[3..].Trim()),
                _ when line.StartsWith("- ", StringComparison.Ordinal) => new(GuideBlockKind.Bullet, line[2..].Trim()),
                _ when line.StartsWith("○ ", StringComparison.Ordinal) => new(GuideBlockKind.Good, line[2..].Trim()),
                _ when line.StartsWith("× ", StringComparison.Ordinal) => new(GuideBlockKind.Bad, line[2..].Trim()),
                _ when line.StartsWith("> ", StringComparison.Ordinal) => new(GuideBlockKind.Note, line[2..].Trim()),
                _ when line.StartsWith("[試す]", StringComparison.Ordinal) => new(GuideBlockKind.Practice, line[4..].Trim() is { Length: > 0 } label ? label : "画面で試す"),
                _ => null,
            };
            if (block is null)
            {
                paragraph.Append(line);
                continue;
            }
            FlushParagraph();
            blocks.Add(block);
        }
        FlushChapter();
        return chapters;
    }
}
