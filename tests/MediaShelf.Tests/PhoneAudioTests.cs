using System.IO;
using MediaShelf.App.Remote;
using MediaShelf.App.Services;
using MediaShelf.Data;
using MediaShelf.Playback;
using MediaShelf.Remote.Shelf;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>スマホの音声の画面に渡すもの：台本の行の時刻・字幕・片側だけの音・両方から出す作品か。作品と文はすべて架空。</summary>
public sealed class PhoneAudioTests : IDisposable
{
    private const string Lyrics = "[00:01.00]今日は架空の島の朝を歩きます\n[00:05.00]波の音がとても静かに聞こえます\n[00:09.50]夕方になったら灯台へ向かいましょう";
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Put(string relative, string text = "x")
    {
        var path = _temp.Combine("E", "棚", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private LibraryShelf OpenShelf()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(_temp.Combine("E", "棚"));
        library.ScanRoot(library.GetRoots().Single());
        return new LibraryShelf(library, database, AppComposition.CreateThumbnails(_temp.Combine("data")), _temp.Combine("cache"));
    }

    [Fact]
    public void Script_FollowsTheSubtitleBesideTheTrack()
    {
        var first = Put(@"[RJ01000001] 架空の朗読\mp3\01 島.mp3");
        var second = Put(@"[RJ01000001] 架空の朗読\mp3\02 灯台.mp3");
        var lyrics = Put(@"[RJ01000001] 架空の朗読\mp3\01 島.lrc", Lyrics);
        var script = Put(@"[RJ01000001] 架空の朗読\台本.txt");
        using var shelf = OpenShelf();

        Assert.Equal(_temp.Combine("E", "棚", "[RJ01000001] 架空の朗読"), shelf.AlbumFolder(first));
        Assert.Equal([1000, 5000, 9500], shelf.Transcript(first).Select(l => l.StartMs));
        Assert.All(shelf.Transcript(first), l => Assert.True(l.EndMs > l.StartMs));
        Assert.Empty(shelf.Transcript(second));

        const string Text = "架空の朗読 台本\r\n\r\n（足音）\r\n今日は、架空の島の朝を歩きます。\r\n波の音が、とても静かに聞こえます。\r\n夕方になったら、灯台へ向かいましょう。";
        var followed = shelf.FollowScript(first, script, Text)!;
        Assert.Equal((6, null), (followed.Lines.Count, followed.Why));
        Assert.Equal([null, null, null, 1000, 5000, 9500], followed.Starts!);
        Assert.True(followed.Covered > 0.5, $"{followed.Covered}"); // 曲の台本なら、言葉の半分より多くが合う（AudioApi.SurelyThis）
        Assert.Equal((null, "no_words"), (shelf.FollowScript(second, script, Text)!.Starts, shelf.FollowScript(second, script, Text)!.Why));
        Assert.Equal("no_match", shelf.FollowScript(first, script, "まったく別の架空の文章です\nここには同じ言葉がひとつもありません")!.Why);

        // 字幕そのものを開いたとき：時刻の印は出さず、その曲のものなら送る
        var own = shelf.FollowScript(first, lyrics, Lyrics)!;
        Assert.Equal(("今日は架空の島の朝を歩きます", 1000), (own.Lines[0], own.Starts![0]));
        Assert.Equal((null, "other_track"), (shelf.FollowScript(second, lyrics, Lyrics)!.Starts, shelf.FollowScript(second, lyrics, Lyrics)!.Why));
    }

    [Fact]
    public void BothSides_IsRememberedForTheWholeWork()
    {
        var first = Put(@"[RJ01000001] 架空の朗読\01 島.mp3");
        var second = Put(@"[RJ01000001] 架空の朗読\02 灯台.mp3");
        var single = Put("架空の一曲.mp3");
        var outside = _temp.Combine("E", "外の曲.mp3");
        File.WriteAllText(outside, "x");
        using var shelf = OpenShelf();

        Assert.False(shelf.BothSides(first));
        Assert.True(shelf.SetBothSides(first, true));
        Assert.True(shelf.BothSides(second)); // 作品ごと
        Assert.False(shelf.BothSides(single));
        Assert.True(shelf.SetBothSides(second, false));
        Assert.False(shelf.BothSides(first));
        Assert.Null(shelf.AlbumFolder(single)); // 1 曲だけの作品
        Assert.Equal((false, false, null), (shelf.SetBothSides(outside, true), shelf.BothSides(outside), shelf.AlbumFolder(outside)));
    }

    /// <summary>字幕を探す所を、PC の音声の画面とそろえる（2026-12-24 ユーザー「GO で字幕が正しく出てない気がする」）。</summary>
    [Fact]
    public void Captions_AreFoundInTheOtherFoldersOfTheWork_LikeOnThePc()
    {
        var wav = Put(@"[RJ01000001] 架空の朗読\wav\01 島.wav");
        Put(@"[RJ01000001] 架空の朗読\mp3\01 島.mp3");
        Put(@"[RJ01000001] 架空の朗読\字幕\01 島.lrc", Lyrics);
        var other = Put(@"[RJ01000001] 架空の朗読\wav\02 灯台.wav");
        using var shelf = OpenShelf();
        Assert.Equal((ShelfWords.File, ShelfWords.None), (shelf.WordsOf(wav), shelf.WordsOf(other)));
        Assert.Equal([1000, 5000, 9500], shelf.Transcript(wav).Select(l => l.StartMs));
        Assert.Empty(shelf.Transcript(other));
    }

    /// <summary>中国語の字幕は飛ばし、ほかのフォルダーの日本語の字幕か、聞き取りを使う（PC と同じ）。</summary>
    [Fact]
    public void Captions_InChinese_AreSkipped()
    {
        const string translated = "[00:01.00]晚上好，今天晚上下着安静的雨呢。\n[00:05.00]我们坐在窗边慢慢喝一杯热茶吧。";
        var first = Put(@"[RJ01000001] 架空の朗読\01 島.mp3");
        Put(@"[RJ01000001] 架空の朗読\01 島.lrc", translated);
        Put(@"[RJ01000001] 架空の朗読\字幕\01 島.lrc", Lyrics);
        var second = Put(@"[RJ01000001] 架空の朗読\02 灯台.mp3");
        Put(@"[RJ01000001] 架空の朗読\02 灯台.lrc", translated);
        using var shelf = OpenShelf();
        Assert.Equal((ShelfWords.File, ShelfWords.None), (shelf.WordsOf(first), shelf.WordsOf(second)));
        Assert.Equal([1000, 5000, 9500], shelf.Transcript(first).Select(l => l.StartMs));
        Assert.Empty(shelf.Transcript(second));
    }

    [Fact]
    public void OnlySide_IsMeasuredOnThePc()
    {
        var left = Put(@"架空\左だけ.wav");
        var both = Put(@"架空\両方.wav");
        TestMedia.WriteStereo(left, 0.4, 0);
        TestMedia.WriteStereo(both, 0.4, 0.4);
        using var shelf = OpenShelf();
        Assert.Equal(("left", null), (shelf.OnlySide(left, CancellationToken.None), shelf.OnlySide(both, CancellationToken.None)));
    }
}
