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
    /// <summary>「画面で試す」のボタン（v0.43.0）。Text はボタンの文字、Target は練習の題（v0.45.0。構成 / 受信箱 / 整理 / 開く / 保管）。</summary>
    Practice,
    /// <summary>図: フォルダーの木（v0.45.0）。Rows の Depth が深さ。</summary>
    Tree,
    /// <summary>図: 流れ（矢印でつないだ箱）。</summary>
    Flow,
    /// <summary>図: 表（1 行目が見出し。○ と × に色を付ける）。</summary>
    Table,
    /// <summary>図: 名前の組み立て（値と、その下に部分の名前）。</summary>
    NameParts,
}

/// <summary>本文の 1 かたまり。図のときは Rows に中身を持つ。</summary>
public sealed record GuideBlock(GuideBlockKind Kind, string Text, string? Target = null)
{
    public IReadOnlyList<GuideRow> Rows { get; init; } = [];
}

/// <summary>図の 1 行（木の 1 項目・流れの 1 段・表の 1 行・名前の 1 部分）。</summary>
public sealed record GuideRow(string Text, string Note = "", int Depth = 0, bool IsFile = false)
{
    public IReadOnlyList<GuideCell> Cells { get; init; } = [];

    public bool IsHeader { get; init; }

    public bool HasNote => Note.Length > 0;

    /// <summary>木の字下げの幅。</summary>
    public double IndentWidth => Depth * 22;

    /// <summary>流れの最後の段（矢印を出さない）。</summary>
    public bool IsLast { get; init; }
}

public sealed record GuideCell(string Text)
{
    public bool IsGood => Text.StartsWith('○');

    public bool IsBad => Text.StartsWith('×');
}

public sealed record GuideChapter(string Title, string Summary, IReadOnlyList<GuideBlock> Blocks)
{
    /// <summary>章をまとめる部の名前（v0.57.1。文面の「[部] 名前」。なければ空）。</summary>
    public string Section { get; init; } = "";
}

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
        string section = "", chapterSection = "";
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
                chapters.Add(new GuideChapter(title, summary ?? "", blocks.ToList()) { Section = chapterSection });
            blocks.Clear();
        }

        // 複数行の図（[図:木] / [図:表] から [/図] まで）
        GuideBlockKind? figure = null;
        var figureLines = new List<string>();

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (figure is { } kind && !inComment)
            {
                if (line == "[/図]")
                {
                    blocks.Add(Figure(kind, figureLines));
                    figure = null;
                    figureLines.Clear();
                }
                else if (line.Length > 0)
                {
                    figureLines.Add(raw.TrimEnd());
                }
                continue;
            }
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
                chapterSection = section;
                summary = bar < 0 ? "" : head[(bar + 1)..].Trim();
                continue;
            }
            // 部（v0.57.1）: 次の部までの章をまとめる
            if (line.StartsWith("[部]", StringComparison.Ordinal))
            {
                FlushChapter();
                title = null;
                section = line["[部]".Length..].Trim();
                continue;
            }
            if (title is null)
                continue;
            if (line.Length == 0)
            {
                FlushParagraph();
                continue;
            }
            if (line is "[図:木]" or "[図:表]")
            {
                FlushParagraph();
                figure = line == "[図:木]" ? GuideBlockKind.Tree : GuideBlockKind.Table;
                continue;
            }
            GuideBlock? block = line switch
            {
                _ when line.StartsWith("[図:流れ]", StringComparison.Ordinal) => Flow(line["[図:流れ]".Length..]),
                _ when line.StartsWith("[図:名前]", StringComparison.Ordinal) => NameParts(line["[図:名前]".Length..]),
                _ when line.StartsWith("[試す:", StringComparison.Ordinal) && line.IndexOf(']') is > 4 and var close =>
                    new(GuideBlockKind.Practice, line[(close + 1)..].Trim() is { Length: > 0 } text2 ? text2 : "画面で試す", line[4..close].Trim()),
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
        if (figure is { } open)
            blocks.Add(Figure(open, figureLines)); // [/図] を書き忘れても、最後まで図にする
        FlushChapter();
        return chapters;
    }

    /// <summary>
    /// 木: 1 行 1 項目。行頭の空白 2 つで 1 段深くする。「名前 — 説明」で説明を添える。名前に拡張子（.zip など）があればファイル。
    /// 表: 「|」で区切る。1 行目が見出し。
    /// </summary>
    private static GuideBlock Figure(GuideBlockKind kind, IReadOnlyList<string> lines)
    {
        if (kind == GuideBlockKind.Table)
        {
            var rows = lines
                .Select(l => l.Trim().Trim('|').Split('|').Select(c => new GuideCell(c.Trim())).ToList())
                .Select((cells, i) => new GuideRow(cells.FirstOrDefault()?.Text ?? "") { Cells = cells, IsHeader = i == 0 })
                .ToList();
            return new GuideBlock(kind, "") { Rows = rows };
        }
        var indent = lines.Count == 0 ? 0 : lines.Min(l => l.Length - l.TrimStart().Length);
        var tree = lines.Select(l =>
        {
            var depth = (l.Length - l.TrimStart().Length - indent) / 2;
            var body = l.Trim();
            var dash = body.IndexOf(" — ", StringComparison.Ordinal);
            var name = dash < 0 ? body : body[..dash].Trim();
            var note = dash < 0 ? "" : body[(dash + 3)..].Trim();
            return new GuideRow(name, note, Math.Max(0, depth), Path.HasExtension(name) && !name.EndsWith(')'));
        }).ToList();
        return new GuideBlock(kind, "") { Rows = tree };
    }

    /// <summary>流れ: 「→」で区切った段。「題|説明」で説明を添える。</summary>
    private static GuideBlock Flow(string text)
    {
        var steps = text.Split('→', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new GuideBlock(GuideBlockKind.Flow, text.Trim())
        {
            Rows = steps.Select((step, i) =>
            {
                var parts = step.Split('|', 2);
                return new GuideRow(parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : "") { IsLast = i == steps.Length - 1 };
            }).ToList(),
        };
    }

    /// <summary>
    /// 名前の組み立て: 「[値|部分の名前]」を並べ、括弧の外の文字はそのまま（区切りの空白など）。
    /// 値に角括弧を 1 組まで含められる（「[[abcDEF12345]|動画の ID]」→ 値は「[abcDEF12345]」）。
    /// </summary>
    private static GuideBlock NameParts(string text)
    {
        var rows = new List<GuideRow>();
        var position = 0;
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text, @"\[((?:\[[^\]]*\]|[^\]|\[])+)(?:\|([^\]]*))?\]"))
        {
            var between = text[position..match.Index].Trim();
            if (between.Length > 0)
                rows.Add(new GuideRow(between));
            rows.Add(new GuideRow(match.Groups[1].Value, match.Groups[2].Value.Trim()));
            position = match.Index + match.Length;
        }
        if (text[position..].Trim() is { Length: > 0 } rest)
            rows.Add(new GuideRow(rest));
        return new GuideBlock(GuideBlockKind.NameParts, string.Concat(rows.Select(r => r.Text))) { Rows = rows };
    }
}
