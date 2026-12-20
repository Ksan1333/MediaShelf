using System.IO.Compression;
using System.Text;
using System.Xml;
using MediaShelf.Core.Model;

namespace MediaShelf.Reading;

/// <summary>書類の 1 か所の文字。Place はページ・スライド・シートの番号（1 から。分かれていない書類は 0）。</summary>
public sealed record DocumentPage(int Place, string Text);

/// <summary>書類の中の文字を読む（PDF・Word・Excel・PowerPoint・文字のファイル）。</summary>
public static class DocumentText
{
    private const int MaxTextBytes = 16 << 20;
    private const long MaxPartBytes = 256L << 20;

    /// <summary>1 つの書類から読む文字の数の上限（けた違いに大きな表で、索引がふくらまないように）。</summary>
    public const int MaxChars = 5_000_000;

    public static bool IsSupported(string path) => Path.GetExtension(path).ToLowerInvariant() is ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".txt" or ".md" or ".csv";

    /// <summary>文字のある所だけを返す。PDF で文字のないページ（読み取った紙など）は withoutText に入れる。読めなければ ReadingException。</summary>
    public static IReadOnlyList<DocumentPage> Read(string path, ICollection<int>? withoutText = null, CancellationToken cancel = default)
    {
        try
        {
            var pages = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".pdf" => ReadPdf(path, withoutText),
                ".docx" => ReadPackage(path, ReadWord),
                ".xlsx" => ReadPackage(path, ReadExcel),
                ".pptx" => ReadPackage(path, ReadPowerPoint),
                _ => [new DocumentPage(0, ReadText(path))],
            };
            var found = new List<DocumentPage>();
            var left = MaxChars;
            foreach (var page in pages)
            {
                cancel.ThrowIfCancellationRequested();
                Core.Jobs.JobPause.Checkpoint();
                if (string.IsNullOrWhiteSpace(page.Text))
                    continue;
                found.Add(page.Text.Length <= left ? page : page with { Text = page.Text[..left] });
                if ((left -= page.Text.Length) <= 0)
                    break;
            }
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
        {
            throw new ReadingException($"「{Path.GetFileName(path)}」の文字を読めませんでした", ex);
        }
    }

    private static string ReadText(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[Math.Min(file.Length, MaxTextBytes)];
        var read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        // 途中で切れた最後の字のために Shift_JIS と見まちがえないよう、最後の改行までにする
        if (file.Length > MaxTextBytes && Array.LastIndexOf(bytes, (byte)'\n', read - 1) is > 0 and var line)
            read = line;
        return TextDecoding.Decode(bytes[..read]);
    }

    private static IEnumerable<DocumentPage> ReadPdf(string path, ICollection<int>? withoutText)
    {
        using var pdf = PdfPageSource.Open(path);
        for (var i = 0; i < pdf.Pages.Count; i++)
        {
            var text = pdf.TextOf(i);
            if (string.IsNullOrWhiteSpace(text))
                withoutText?.Add(i + 1);
            yield return new(i + 1, text);
        }
    }

    // ---- Office（Open XML。ZIP の中の XML から、文字の要素だけを読む） ----

    private static IEnumerable<DocumentPage> ReadPackage(string path, Func<ZipArchive, IEnumerable<DocumentPage>> read)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // Word などで開いていても読む
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        foreach (var page in read(zip))
            yield return page;
    }

    private static XmlReader? Open(ZipArchive zip, string name)
    {
        if (zip.GetEntry(name) is not { } entry)
            return null;
        if (entry.Length > MaxPartBytes)
            throw new InvalidDataException("大きすぎます");
        return XmlReader.Create(entry.Open(), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, CloseInput = true, IgnoreWhitespace = false });
    }

    private static IEnumerable<DocumentPage> ReadWord(ZipArchive zip)
    {
        var text = new StringBuilder();
        foreach (var part in new[] { "word/document.xml", "word/footnotes.xml", "word/endnotes.xml" })
        {
            using var xml = Open(zip, part);
            if (xml is not null)
                AppendText(xml, text, skip: "rt"); // rt はふりがな
            text.Append('\n');
        }
        yield return new(0, text.ToString());
    }

    private static IEnumerable<DocumentPage> ReadPowerPoint(ZipArchive zip)
    {
        // スライドのファイルの番号は作った順なので、並びは presentation.xml から読む
        var place = 0;
        foreach (var slide in Parts(zip, "ppt/presentation.xml", "sldId"))
        {
            place++;
            var text = new StringBuilder();
            using (var xml = Open(zip, slide.Path))
                if (xml is not null)
                    AppendText(xml, text, skip: null);
            yield return new(place, text.ToString());
        }
    }

    private static IEnumerable<DocumentPage> ReadExcel(ZipArchive zip)
    {
        var shared = new List<string>();
        using (var xml = Open(zip, "xl/sharedStrings.xml"))
            while (xml is not null && xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "si")
                    continue;
                using (var item = xml.ReadSubtree())
                {
                    var one = new StringBuilder();
                    AppendText(item, one, skip: "rPh"); // rPh はふりがな
                    shared.Add(one.ToString());
                }
            }
        var place = 0;
        foreach (var sheet in Parts(zip, "xl/workbook.xml", "sheet"))
        {
            place++;
            var text = new StringBuilder(sheet.Name).Append('\n');
            using (var xml = Open(zip, sheet.Path))
                if (xml is not null)
                    AppendCells(xml, shared, text);
            yield return new(place, text.ToString());
        }
    }

    private static void AppendCells(XmlReader xml, List<string> shared, StringBuilder text)
    {
        string? type = null;
        while (xml.Read() && text.Length < MaxChars)
        {
            if (xml.NodeType == XmlNodeType.EndElement && xml.LocalName == "row")
                text.Append('\n');
            if (xml.NodeType != XmlNodeType.Element)
                continue;
            if (xml.LocalName == "c")
                type = xml.GetAttribute("t");
            else if (xml.LocalName is "v" or "t" && !xml.IsEmptyElement)
            {
                var part = xml.LocalName;
                xml.Read();
                if (xml.NodeType is not (XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace))
                    continue;
                text.Append(part == "v" && type == "s" ? int.TryParse(xml.Value, out var i) && i >= 0 && i < shared.Count ? shared[i] : "" : xml.Value).Append(' ');
            }
        }
    }

    /// <summary>t の中の文字をつなぐ。段落・表のセルの終わりは改行にする。</summary>
    private static void AppendText(XmlReader xml, StringBuilder text, string? skip)
    {
        var inText = false;
        var skipDepth = -1;
        while (xml.Read() && text.Length < MaxChars)
        {
            if (skipDepth >= 0)
            {
                if (xml.NodeType == XmlNodeType.EndElement && xml.Depth == skipDepth)
                    skipDepth = -1;
                continue;
            }
            switch (xml.NodeType)
            {
                case XmlNodeType.Element when xml.LocalName == skip:
                    if (!xml.IsEmptyElement)
                        skipDepth = xml.Depth;
                    break;
                case XmlNodeType.Element when xml.LocalName == "t":
                    inText = !xml.IsEmptyElement;
                    break;
                case XmlNodeType.Element when xml.LocalName is "tab" or "br" or "cr":
                    text.Append('\n');
                    break;
                case XmlNodeType.EndElement when xml.LocalName == "t":
                    inText = false;
                    break;
                case XmlNodeType.EndElement when xml.LocalName is "p":
                    text.Append('\n');
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when inText:
                    text.Append(xml.Value);
                    break;
            }
        }
    }

    /// <summary>一覧（presentation.xml・workbook.xml）の element の順に、その中身のファイルの場所と名前を返す。</summary>
    private static List<(string Path, string Name)> Parts(ZipArchive zip, string list, string element)
    {
        var slash = list.LastIndexOf('/');
        var (folder, name) = (list[..slash], list[(slash + 1)..]);
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var xml = Open(zip, $"{folder}/_rels/{name}.rels"))
            while (xml is not null && xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "Relationship" && xml.GetAttribute("Id") is { } id && xml.GetAttribute("Target") is { } target)
                    targets[id] = target.StartsWith('/') ? target[1..] : $"{folder}/{target}";
        var parts = new List<(string, string)>();
        using (var xml = Open(zip, list) ?? throw new InvalidDataException("中の一覧がありません"))
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == element && RelationOf(xml) is { } id && targets.TryGetValue(id, out var path))
                    parts.Add((path, xml.GetAttribute("name") ?? ""));
        return parts;
    }

    /// <summary>r:id の値（名前空間は、書き出したアプリで 2 通りある）。</summary>
    private static string? RelationOf(XmlReader xml)
    {
        string? id = null;
        while (xml.MoveToNextAttribute())
            if (xml.LocalName == "id" && xml.NamespaceURI.EndsWith("/relationships", StringComparison.Ordinal))
                id = xml.Value;
        xml.MoveToElement();
        return id;
    }
}
