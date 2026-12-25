using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.AiTagging;
using MediaShelf.App.SemanticSearch;
using MediaShelf.App.Services;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Reading;
using MediaShelf.Scanning;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>種類をさらに分けるために、作品を読んで覚える部分（docs/spec/library-setup.md）。AI は、色で答えを決める偽物。絵も名前も架空。</summary>
public sealed class TraitReaderTests : IDisposable
{
    // 偽の AI は、赤を R18、橙を食べ物の写真、青を「架空の物語」のキャラクターとみなす
    private static readonly SKColor Adult = new(230, 20, 20), Plain = new(20, 160, 40), Food = new(240, 150, 20), Hero = new(20, 40, 220), Paper = new(250, 250, 250);

    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly ColorTagger _tagger = new();
    private readonly ColorSense _sense = new();
    private string _written = "";

    public TraitReaderTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        Directory.CreateDirectory(_temp.Combine("E", "棚"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(_temp.Combine("E", "棚"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static byte[] Picture(SKColor color, int width = 40, int height = 60)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private string At(string name)
    {
        var path = _temp.Combine("E", "棚", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static byte[] Book(params SKColor[] pages)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            for (var i = 0; i < pages.Length; i++)
                using (var entry = zip.CreateEntry($"{i:000}.png").Open())
                    entry.Write(Picture(pages[i]));
        return stream.ToArray();
    }

    private Dictionary<string, WorkSummary> Scan()
    {
        _library.ScanRoot(_library.GetRoots().Single());
        return _library.ListWorks().ToDictionary(w => w.Title, StringComparer.Ordinal);
    }

    private TraitReader Reader(WorkTraits? known = null) => new(_library, _library.GetRoots(), known ?? new WorkTraits(),
        new TraitTools(() => _tagger, () => _sense, () => new Text(_written), name => name == "hero" ? "青い人 (架空の物語)" : name, null));

    private WorkTraits Known(params WorkSummary[] works)
    {
        var traits = new WorkTraits();
        _library.LoadTraits(traits, works);
        return traits;
    }

    private string Read(WorkSummary work, params Trait[] traits)
    {
        using var reader = Reader();
        return string.Join(" ", reader.Read(work, traits, default).Where(t => traits.Contains(t.Key)).OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}"));
    }

    /// <summary>表紙で R18 と分かればそこで終わり、違えば中のページを 3 枚まで見る（2026-12-25 ユーザー決定「迷ったら中も見る」）。</summary>
    [Fact]
    public void Age_LooksInside_OnlyWhenTheCoverDoesNotTell()
    {
        File.WriteAllBytes(At("表紙で分かる本.zip"), Book(Adult, Plain, Plain, Plain, Plain, Plain, Plain, Plain));
        File.WriteAllBytes(At("中で分かる本.zip"), Book(Plain, Plain, Plain, Plain, Adult, Plain, Plain, Plain));
        File.WriteAllBytes(At("ふつうの本.zip"), Book(Plain, Plain, Plain, Plain, Plain, Plain, Plain, Plain));
        var works = Scan();
        Assert.Equal(("Age=R18", 1), (Read(works["表紙で分かる本"], Trait.Age), _tagger.TakeCount()));
        Assert.Equal(("Age=R18", 3), (Read(works["中で分かる本"], Trait.Age), _tagger.TakeCount())); // 表紙・4 分の 1・真ん中
        Assert.Equal(("Age=General", 4), (Read(works["ふつうの本"], Trait.Age), _tagger.TakeCount()));

        // 前に AI のタグを付けたときに見た表紙は、もう見ない
        Assert.Equal(("Age=R18", 2), (Read(works["中で分かる本"] with { AiAgeRating = AgeRating.General }, Trait.Age), _tagger.TakeCount()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Path.GetTempPath(), "MediaShelf", "traits"))); // 取り出したページは残さない
    }

    /// <summary>食べ物や風景と分かる写真は、年齢区分の AI に見せない。人の写真と絵は見せる。</summary>
    [Fact]
    public void Age_SkipsHarmlessPhotos()
    {
        foreach (var (name, color) in new[] { ("昼ごはん", Food), ("人の写真", Adult), ("青い絵", Hero) })
            File.WriteAllBytes(At(name + ".png"), Picture(color));
        var works = Scan();
        Assert.Equal(("Age=General Photo=photo Subject=food", 0), (Read(works["昼ごはん"], Trait.Age, Trait.Photo, Trait.Subject), _tagger.TakeCount()));
        Assert.Equal(("Age=R18 Photo=photo Subject=person", 1), (Read(works["人の写真"], Trait.Age, Trait.Photo, Trait.Subject), _tagger.TakeCount()));
        Assert.Equal(("Age=General Photo=drawing", 1), (Read(works["青い絵"], Trait.Age, Trait.Photo), _tagger.TakeCount()));
    }

    [Fact]
    public void Book_IsReadForPagesColorOriginAndLanguage()
    {
        File.WriteAllBytes(At("青い本.zip"), Book(Hero, Paper, Paper, Paper, Paper, Paper));
        File.WriteAllBytes(At("カラーの本.zip"), Book(Plain, Food, Hero, Food, Hero));
        using (var zip = ZipFile.Open(At("巻をまとめた本.zip"), ZipArchiveMode.Create))
            foreach (var volume in new[] { "2 巻.zip", "1 巻.zip" })
                using (var entry = zip.CreateEntry(volume).Open())
                    entry.Write(Book([.. Enumerable.Repeat(Paper, volume[0] == '1' ? 7 : 3)]));
        Directory.CreateDirectory(At("空"));
        var works = Scan();
        _written = "これはすべてかなでかいたかくうのぶんしょうですよ";
        Assert.Equal("Pages=6 Color=mono Origin=架空の物語 Language=ja", Read(works["青い本"], Trait.Pages, Trait.Color, Trait.Origin, Trait.Language)); // 表紙はカラーでも、中が白黒なら白黒
        _written = "This whole page is an imaginary sentence.";
        Assert.Equal("Pages=5 Color=color Origin= Language=foreign", Read(works["カラーの本"], Trait.Pages, Trait.Color, Trait.Origin, Trait.Language));
        _written = "短い";
        Assert.Equal("Language=?", Read(works["カラーの本"], Trait.Language));
        Assert.Equal("Pages=7", Read(works["巻をまとめた本"], Trait.Pages)); // はじめの巻の厚さ
        Assert.Equal("Pages=7 Color=mono", Read(works["巻をまとめた本"], Trait.Pages, Trait.Color));
    }

    [Fact]
    public void Picture_IsReadForSizeAndMotion()
    {
        File.WriteAllBytes(At("横長.png"), Picture(Plain, 90, 40));
        foreach (var (name, frames) in new[] { ("動く", 3), ("止まる", 1) })
        {
            var gif = new GifBitmapEncoder();
            for (var i = 0; i < frames; i++)
                gif.Frames.Add(BitmapFrame.Create(BitmapSource.Create(8, 8, 96, 96, PixelFormats.Gray8, null, Enumerable.Repeat((byte)(i * 60), 64).ToArray(), 8)));
            using var stream = File.Create(At(name + ".gif"));
            gif.Save(stream);
        }
        var works = Scan();
        Assert.Equal("Size=90x40 Color=color Motion=no", Read(works["横長"], Trait.Size, Trait.Motion, Trait.Color));
        Assert.Equal("Size=8x8 Color=mono Motion=yes", Read(works["動く"], Trait.Size, Trait.Motion, Trait.Color));
        Assert.Equal("Motion=no", Read(works["止まる"], Trait.Motion));
    }

    /// <summary>壊れたものは「分からない」と覚え、つながっていないものは、次の機会に読む。</summary>
    [Fact]
    public void Broken_IsUnknown_ButMissing_IsTriedAgain()
    {
        File.WriteAllBytes(At("あとで壊れる本.zip"), Book(Plain, Plain));
        File.WriteAllBytes(At("絵.png"), Picture(Plain));
        var works = Scan();
        File.WriteAllBytes(At("あとで壊れる本.zip"), [1, 2, 3, 4, 5]);
        Assert.Equal("Pages=? Color=? Age=?", Read(works["あとで壊れる本"], Trait.Pages, Trait.Color, Trait.Age));
        File.Delete(At("絵.png"));
        Assert.ThrowsAny<IOException>(() => Read(works["絵"], Trait.Size));
        _volumes.Volumes.Clear();
        Assert.ThrowsAny<IOException>(() => Read(works["絵"], Trait.Subject));
        Assert.ThrowsAny<IOException>(() => Read(works["あとで壊れる本"], Trait.Pages));
    }

    /// <summary>読んだことは覚え、ファイルが変わるまで読み直さない。</summary>
    [Fact]
    public void Traits_AreKept_UntilTheFileChanges()
    {
        File.WriteAllBytes(At("一冊目.zip"), Book(Plain, Plain));
        File.WriteAllBytes(At("二冊目.zip"), Book(Plain, Plain, Plain));
        var works = Scan();
        var (first, second) = (works["一冊目"], works["二冊目"]);
        _library.SaveTraits([(first, Trait.Pages, "2"), (first, Trait.Script, SplitParts.No), (second, Trait.Pages, "3"), (second, Trait.Origin, "")]);

        var traits = Known(first, second with { SizeBytes = second.SizeBytes + 1 });
        Assert.Equal(("2", null, null), (traits.Trait(first, Trait.Pages), traits.Trait(first, Trait.Age), traits.Trait(first, Trait.Script))); // 台本はあとから足せるので、毎回見る
        Assert.Null(traits.Trait(second, Trait.Pages));
        Assert.Equal(("3", ""), (Known(second).Trait(second, Trait.Pages), Known(second).Trait(second, Trait.Origin)));
        _library.SaveTraits([(second, Trait.Pages, "4")]);
        Assert.Equal("4", Known(second).Trait(second, Trait.Pages));

        // 覚えたあとで変わったファイルも、読んでいないものとみなす
        Assert.Null(Known(second).Trait(second with { ModifiedAt = DateTime.UtcNow }, Trait.Pages));
    }

    [Fact]
    public void Seen_ComesFromTheReadingRecords()
    {
        foreach (var name in new[] { "まだの本.zip", "途中の本.zip", "読んだ本.zip", "途中の動画.mp4", "見た動画.mp4" })
            File.WriteAllBytes(At(name), Book(Plain, Plain));
        var works = Scan();
        _library.SaveProgress(works["途中の本"], 1, null);
        _library.SaveProgress(works["読んだ本"], 1, null);
        _library.AddViewEvent(new ViewEvent(works["読んだ本"].Id, DateTime.UtcNow, 90, ViewKind.Read, 2, true));
        _library.SaveProgress(works["途中の動画"], null, 5_000);
        _library.SaveProgress(works["見た動画"], null, 0); // 最後まで流すと、続きからは最初に戻る
        var traits = Known([.. works.Values]);
        Assert.Equal("まだの本 New, 見た動画 Finished, 読んだ本 Finished, 途中の動画 Started, 途中の本 Started",
            string.Join(", ", works.Values.OrderBy(w => w.Title, StringComparer.Ordinal).Select(w => $"{w.Title} {traits.Seen(w)}")));
    }

    [Fact]
    public void Script_IsATextBesideTheSound_NotAnyDocument()
    {
        foreach (var path in new[]
        {
            @"台本つき\01 朝の話.mp3", @"台本つき\02 夜の話.mp3", @"台本つき\台本.txt", @"台本なし\01 海の話.mp3", @"台本なし\02 山の話.mp3", @"台本なし\はじめにお読みください.txt",
            @"動画\字幕つき.mp4", @"動画\字幕つき.ja.srt", @"動画\字幕なし.mp4", @"動画\ほかの映画.srt", @"動画\覚え書き.txt",
        })
            File.WriteAllBytes(At(path), [1, 2, 3, 4]);
        var works = Scan();
        Assert.Equal("Script=yes", Read(works["台本つき"], Trait.Script));
        Assert.Equal("Script=no", Read(works["台本なし"], Trait.Script));
        Assert.Equal("Script=yes", Read(works["字幕つき"], Trait.Script));
        Assert.Equal("Script=no", Read(works["字幕なし"], Trait.Script));
    }

    /// <summary>黄ばんだ紙や青い印刷の白黒は白黒、少しでも別の色があればカラー。</summary>
    [Fact]
    public void Color_IgnoresTintedPaper()
    {
        byte[] Page(Func<int, int, (byte R, byte G, byte B)> dot) =>
            [.. Enumerable.Range(0, 400).SelectMany(i => dot(i % 20, i / 20) is var (r, g, b) ? new[] { b, g, r, (byte)255 } : [])];
        double Share(Func<int, int, (byte R, byte G, byte B)> dot) => TraitReader.ColoredShare(Page(dot), 20, 20, 80);

        Assert.Equal(0, Share((x, _) => x % 4 == 0 ? ((byte)20, (byte)20, (byte)20) : ((byte)250, (byte)250, (byte)250)));
        Assert.Equal(0, Share((x, _) => x % 4 == 0 ? ((byte)25, (byte)22, (byte)17) : ((byte)245, (byte)225, (byte)180))); // 黄ばんだ紙
        Assert.InRange(Share((x, y) => y < 4 ? ((byte)220, (byte)40, (byte)60) : ((byte)250, (byte)250, (byte)250)), 0.15, 0.25); // 上の 2 割だけが赤
        Assert.Equal(1, Share((_, _) => ((byte)20, (byte)40, (byte)220)));
    }

    [Fact]
    public void Language_IsDecidedByKana()
    {
        Assert.Equal(SplitParts.Japanese, TraitReader.LanguageOf("今日はとてもいい天気なので、海まで歩いてみました"));
        Assert.Equal(SplitParts.Foreign, TraitReader.LanguageOf("It is a very fine day, so we walked to the sea."));
        Assert.Equal(SplitParts.Foreign, TraitReader.LanguageOf("今天天气很好所以我们走到海边去看看风景然后回家吃饭"));
        Assert.Null(TraitReader.LanguageOf("ふふ…… 12"));
    }

    /// <summary>読んだ画像のベクトルは「意味で探す」にも使え、覚えてあるベクトルからは、ファイルを読まずに決まる。</summary>
    [Fact]
    public void Vectors_AreSharedWithSearch()
    {
        File.WriteAllBytes(At("昼ごはん.png"), Picture(Food));
        File.WriteAllBytes(At("青い絵.png"), Picture(Hero));
        var works = Scan();
        using (var reader = Reader())
        {
            foreach (var work in works.Values)
                reader.Read(work, [Trait.Subject], default);
            reader.SaveVectors();
        }
        Assert.Empty(_library.UnreadPictures(_sense.ModelName));

        _sense.Images = 0;
        var traits = new WorkTraits();
        _library.FillSense(traits, new PictureSense(_sense), [.. works.Values], _library.GetRoots());
        Assert.Equal(("food", SplitParts.Photo, SplitParts.Drawing, 0),
            (traits.Trait(works["昼ごはん"], Trait.Subject), traits.Trait(works["昼ごはん"], Trait.Photo), traits.Trait(works["青い絵"], Trait.Photo), _sense.Images));
        Assert.Equal("food", Known([.. works.Values]).Trait(works["昼ごはん"], Trait.Subject));
    }

    /// <summary>モデルが入っていなければ、分からないとして残さず、読まない。</summary>
    [Fact]
    public void WithoutTheModel_NothingIsDecided()
    {
        File.WriteAllBytes(At("絵.png"), Picture(Plain));
        var works = Scan();
        using var reader = new TraitReader(_library, _library.GetRoots(), new WorkTraits(), new TraitTools(() => null, () => null, () => null, n => n, null));
        Assert.All(reader.Read(works["絵"], [Trait.Age, Trait.Photo, Trait.Subject, Trait.Origin, Trait.Language], default), t => Assert.Equal(SplitParts.Unknown, t.Value));
    }

    private static SKColor ColorOf(string path)
    {
        using var bitmap = SKBitmap.Decode(path);
        return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }

    private static bool Near(SKColor a, SKColor b) => Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue) < 40;

    private sealed class ColorTagger : IImageTagger
    {
        private int _count;

        public int TakeCount() => Interlocked.Exchange(ref _count, 0);

        public IReadOnlyList<AiTagScore> Tag(string imagePath) => Analyze(imagePath).Tags;

        public AiImageAnalysis Analyze(string imagePath)
        {
            _count++;
            var color = ColorOf(imagePath);
            return new(Near(color, Hero) ? [new("hero", .9f)] : [], [new(Near(color, Adult) ? "explicit" : "general", .9f)]);
        }

        public void Dispose() { }
    }

    /// <summary>0 = 写真、1 = 絵、2 = 食べ物、3 = 人。</summary>
    private sealed class ColorSense : ISemanticModel
    {
        public int Images { get; set; }

        public string ModelName => "fake-colors";

        public float[] EmbedImage(string path)
        {
            Images++;
            var color = ColorOf(path);
            return Near(color, Food) ? [.7f, 0, .7f, 0] : Near(color, Adult) ? [.7f, 0, 0, .7f] : [0, 1, 0, 0];
        }

        public float[] EmbedText(string text) =>
            text.Contains("料理", StringComparison.Ordinal) || text.Contains("食べ物", StringComparison.Ordinal) ? [0, 0, 1, 0]
            : text is "人の写真" or "女性の写真" or "男性の写真" ? [0, 0, 0, 1]
            : text is "写真" or "実写" ? [1, 0, 0, 0]
            : text.Contains("イラスト", StringComparison.Ordinal) || text.Contains("絵", StringComparison.Ordinal) ? [0, 1, 0, 0] : [0, 0, 0, 0];

        public void Dispose() { }
    }

    private sealed class Text(string text) : IPictureTextReader
    {
        public string Read(PageBitmap picture) => text;
    }
}
