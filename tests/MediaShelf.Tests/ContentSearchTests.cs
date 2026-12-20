using System.IO;
using System.IO.Compression;
using System.Text;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Reading;

namespace MediaShelf.Tests;

/// <summary>書類の中身の文字を取り出して探す。中身はすべて架空。</summary>
public sealed class ContentSearchTests : IDisposable
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Rels = "http://schemas.openxmlformats.org/package/2006/relationships";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Package(string name, params (string Path, string Xml)[] parts)
    {
        var path = _temp.Combine(name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (part, xml) in parts)
            using (var writer = new StreamWriter(zip.CreateEntry(part).Open()))
                writer.Write(xml);
        return path;
    }

    private string Word() => Package("架空の下書き.docx", ("word/document.xml", $"""
        <w:document xmlns:w="{W}"><w:body>
          <w:p><w:r><w:t>学生のころに撮った海に沈</w:t></w:r><w:r><w:t>む夕日</w:t></w:r></w:p>
          <w:tbl><w:tr><w:tc><w:p><w:r><w:t>資格</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
          <w:p><w:r><w:ruby><w:rt><w:r><w:t>るび</w:t></w:r></w:rt><w:rubyBase><w:r><w:t>漢字</w:t></w:r></w:rubyBase></w:ruby></w:r><w:del><w:r><w:delText>消した文</w:delText></w:r></w:del></w:p>
        </w:body></w:document>
        """));

    private string Excel() => Package("架空の表.xlsx",
        ("xl/workbook.xml", $"""<workbook xmlns="{S}" xmlns:r="{R}"><sheets><sheet name="名簿" sheetId="1" r:id="rId9"/><sheet name="旅費" sheetId="2" r:id="rId1"/></sheets></workbook>"""),
        ("xl/_rels/workbook.xml.rels", $"""<Relationships xmlns="{Rels}"><Relationship Id="rId1" Target="worksheets/sheet1.xml"/><Relationship Id="rId9" Target="/xl/worksheets/sheet2.xml"/></Relationships>"""),
        ("xl/sharedStrings.xml", $"""<sst xmlns="{S}"><si><t>京都</t><rPh sb="0" eb="2"><t>キョウト</t></rPh></si><si><r><t>宿</t></r><r><t>泊費</t></r></si></sst>"""),
        ("xl/worksheets/sheet1.xml", $"""<worksheet xmlns="{S}"><sheetData><row><c t="s"><v>0</v></c><c t="s"><v>1</v></c><c><v>12800</v></c></row></sheetData></worksheet>"""),
        ("xl/worksheets/sheet2.xml", $"""<worksheet xmlns="{S}"><sheetData><row><c t="inlineStr"><is><t>架空の人</t></is></c></row></sheetData></worksheet>"""));

    private string Slides() => Package("架空の発表.pptx",
        ("ppt/presentation.xml", $"""<p:presentation xmlns:p="{P}" xmlns:r="{R}"><p:sldIdLst><p:sldId id="256" r:id="b"/><p:sldId id="257" r:id="a"/></p:sldIdLst></p:presentation>"""),
        ("ppt/_rels/presentation.xml.rels", $"""<Relationships xmlns="{Rels}"><Relationship Id="a" Target="slides/slide1.xml"/><Relationship Id="b" Target="slides/slide2.xml"/></Relationships>"""),
        ("ppt/slides/slide1.xml", $"""<p:sld xmlns:p="{P}" xmlns:a="{A}"><a:p><a:r><a:t>先に作った後ろのページ</a:t></a:r></a:p></p:sld>"""),
        ("ppt/slides/slide2.xml", $"""<p:sld xmlns:p="{P}" xmlns:a="{A}"><a:p><a:r><a:t>表紙</a:t></a:r></a:p></p:sld>"""));

    /// <summary>1 ページ目に文字、2 ページ目は白紙の PDF。</summary>
    private string Pdf(string text)
    {
        var show = $"BT /F1 12 Tf 50 700 Td <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text))}> Tj ET\n";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 7 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {show.Length} >>\nstream\n{show}endstream",
            "<< /Type /Font /Subtype /Type0 /BaseFont /KozMinPr6N-Regular /Encoding /UniJIS-UCS2-H /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /KozMinPr6N-Regular /CIDSystemInfo << /Registry (Adobe) /Ordering (Japan1) /Supplement 6 >> /DW 1000 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] >>",
        ];
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            pdf.Append($"{offset:0000000000} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        var path = _temp.Combine("架空のしおり.pdf");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(pdf.ToString()));
        return path;
    }

    private IndexStore Index(params string[] paths)
    {
        var index = new IndexStore(_temp.Combine("data", "index.db"));
        foreach (var path in paths)
            index.SaveText(new(path.ToUpperInvariant(), path, 1, "t", TextState.Done), DocumentText.Read(path).Select(p => (p.Place, p.Text)));
        return index;
    }

    private static string[] Found(IndexStore index, string query) =>
        [.. index.SearchText(ContentSearch.Terms(query)).Select(h => $"{Path.GetExtension(h.Path)}:{h.Place}").Order(StringComparer.Ordinal)];

    [Fact]
    public void Documents_AreFoundByWordsOfTwoOrMoreLetters()
    {
        File.WriteAllBytes(_temp.Combine("架空のメモ.txt"), CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes("京都で\r\n夕日を見た 100%"));
        var index = Index(Word(), Excel(), Slides(), Pdf("海に沈む夕日を見てから戻る"), _temp.Combine("架空のメモ.txt"));
        Assert.Equal([".docx:0", ".pdf:1"], Found(index, "海に沈む夕日")); // 3 文字以上（途中で書式が変わっていても）
        Assert.Equal([".docx:0", ".pdf:1", ".txt:0"], Found(index, "夕日")); // 2 文字
        Assert.Equal([".txt:0", ".xlsx:2"], Found(index, "京都"));
        Assert.Equal([".txt:0"], Found(index, "京都 夕日")); // 両方入っている所だけ
        Assert.Equal([".xlsx:2"], Found(index, "宿泊費 12800"));
        Assert.Equal([".xlsx:1"], Found(index, "名簿 架空の人"));
        Assert.Equal([".pptx:2"], Found(index, "後ろのページ"));
        Assert.Equal([".docx:0"], Found(index, "資格"));
        Assert.Equal([".txt:0"], Found(index, "１００％")); // 全角で探しても合う。% は「何でも」にならない
        Assert.Empty(Found(index, "%%"));
        Assert.Empty(Found(index, "キョウト"));
        Assert.Empty(Found(index, "るび"));
        Assert.Empty(Found(index, "消した文"));
        Assert.Empty(Found(index, "海")); // 1 文字では探さない
        Assert.Empty(Found(index, "\"夕日\" OR 京都"));
    }

    [Fact]
    public void PagesWithoutText_AreLeftForOcr()
    {
        var blank = new List<int>();
        Assert.Equal([1], DocumentText.Read(Pdf("架空の文"), blank).Select(p => p.Place));
        Assert.Equal([2], blank);
    }

    [Fact]
    public void ChangedAndRemovedFiles_LeaveNothingBehind()
    {
        var index = Index(Word());
        var key = index.GetIndexedTexts().Single().Key;
        index.SaveText(new(key, "x.docx", 2, "t2", TextState.Done), [(0, "新しい中身")]);
        Assert.Empty(Found(index, "夕日"));
        Assert.Equal([".docx:0"], Found(index, "新しい中身"));
        Assert.Equal(("t2", TextState.Done), (index.GetIndexedTexts()[key].ModifiedAt, index.GetIndexedTexts()[key].State));
        index.ForgetTexts([key]);
        Assert.Empty(Found(index, "新しい中身"));
        Assert.Empty(index.GetIndexedTexts());
    }

    [Theory]
    [InlineData(".docx")]
    [InlineData(".pdf")]
    public void BrokenDocuments_AreReported(string extension)
    {
        var path = _temp.Combine("壊れた" + extension);
        File.WriteAllText(path, "これは書類ではない");
        Assert.Throws<ReadingException>(() => DocumentText.Read(path));
    }

    [Fact]
    public void Clean_JoinsJapaneseAcrossLines_AndKeepsWordsApart()
    {
        Assert.Equal("海に沈む夕日 ABC def", ContentSearch.Clean(" 海 に沈\r\nむ夕日 ＡＢＣ\n\ndef "));
        Assert.Equal("壊れた\uFFFD字", ContentSearch.Clean("壊れた\uD83D字"));
    }

    [Fact]
    public void Excerpt_MarksTheWords()
    {
        var text = new string('前', 30) + "海に沈む夕日を見てから" + new string('後', 30);
        var (cut, marks) = ContentSearch.Excerpt(text, ["夕日", "沈む"], 5);
        Assert.Equal("…前前前海に沈む夕日を見て…", cut);
        Assert.Equal(["沈む", "夕日"], marks.Select(m => cut.Substring(m.Start, m.Length)));
        Assert.Equal(("短い", 0), (ContentSearch.Excerpt("短い", ["ない"]).Text, ContentSearch.Excerpt("短い", ["ない"]).Marks.Count));
    }
}
