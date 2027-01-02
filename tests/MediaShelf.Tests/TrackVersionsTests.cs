using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>音声の作品の曲を、版と区切りに分ける・台本を字幕にする（2026-12-23）。名前と文はどれも架空。</summary>
public sealed class TrackVersionsTests
{
    private static string Shape(params string[] paths) => string.Join(" | ", TrackVersions.Of(paths)
        .Select(v => $"{v.Name}: {string.Join(", ", v.Chapters.Select(c => $"{c.Name}{(c.Name.Length > 0 ? "=" : "")}{string.Join("+", c.Tracks)}"))}"));

    [Fact]
    public void Folders_WithTheSameTracks_AreVersions_AndOthersAreChapters()
    {
        Assert.Equal("", Shape());
        Assert.Equal(": 0+1", Shape("01 朝.mp3", "02 夜.mp3"));
        Assert.Equal("mp3: 0+1 | wav: 2+3", Shape(@"mp3\01 朝.mp3", @"mp3\02 夜.mp3", @"wav\01 朝.wav", @"wav\02 夜.wav"));
        // 区切りごとに版がある・区切りの中の順が逆でも同じ
        Assert.Equal("mp3: 本編=0, おまけ=2 | wav: 本編=1, おまけ=2", Shape(@"本編\mp3\01 朝.mp3", @"本編\wav\01 朝.wav", @"おまけ\雨.mp3"));
        Assert.Equal("mp3: 本編=0, 特典=1 | wav: 本編=2, 特典=3", Shape(@"mp3\本編\01 朝.mp3", @"mp3\特典\雨.mp3", @"wav\本編\01 朝.wav", @"wav\特典\雨.wav"));
        // おまけは、名前の順では先でも、うしろに
        Assert.Equal(": 本編=1, おまけ=0", Shape(@"おまけ\雨.mp3", @"本編\01 朝.mp3"));
        // 別の曲だけなら、版は 1 つ（ボタンは出さない）
        Assert.Equal(": 1章=0+1, 2章=2", Shape(@"1章\朝.mp3", @"1章\昼.mp3", @"2章\夜.mp3"));
        // 名前に版の言葉が付いていても、同じ曲とみなす
        Assert.Equal("SE有り: 0+1 | SE無し: 2+3", Shape(@"SE有り\01_朝.mp3", @"SE有り\02_夜.mp3", @"SE無し\01_朝(SEなし).mp3", @"SE無し\02_夜(SEなし).mp3"));
        // 1 つのフォルダーに両方・いちばん上と下のフォルダー
        Assert.Equal("mp3: 0+2 | wav: 1+3", Shape("01 朝.mp3", "01 朝.wav", "02 夜.mp3", "02 夜.wav"));
        Assert.Equal("wav: 0 | mp3: 1", Shape("01 朝.wav", @"mp3\01 朝.mp3"));
        // 左右逆も版。形式が混ざる作品では形式も出すので、wav を消したあとの mp3 と見分けられる（2027-01-02）
        Assert.Equal("wav: 0 | SEなし / mp3: 1 | 左右逆 / mp3: 2 | 左右逆 / wav: 3",
            Shape("01 朝.wav", @"SEなし\01 朝 SEなし.mp3", @"左右逆\01 朝 左右逆　SEなし.mp3", @"左右逆\01 朝 左右逆.wav"));
        Assert.Equal("wav: 0 | SEなし / mp3: 1 | 左右逆 / mp3: 2", Shape("01 朝.wav", @"SEなし\01 朝 SEなし.mp3", @"左右逆\01 朝 左右逆　SEなし.mp3"));
    }

    [Fact]
    public void ATrackNameCutInsideAnEmoji_DoesNotStopTheList()
    {
        // Windows のファイル名には、絵文字の途中で切れたもの（片割れのサロゲート）がありうる
        var versions = TrackVersions.Of(["mp3\\01_はじめに\uD83C.mp3", "mp3\\02_おわりに.mp3", "wav\\01_はじめに\uD83C.wav", "wav\\02_おわりに.wav"]);
        Assert.Equal(2, versions.Count);
        Assert.NotEmpty(ScriptAlign.Letters("はじめに\uD83C"));
    }

    [Theory]
    [InlineData("01_はじめに.mp3", 1, "はじめに")]
    [InlineData("#3.耳かき.wav", 3, "耳かき")]
    [InlineData("トラック12：おやすみ.mp3", 12, "おやすみ")]
    [InlineData("Track 02 - rain.mp3", 2, "rain")]
    [InlineData("０４　朝の光.mp3", 4, "朝の光")]
    [InlineData("05雨の音.mp3", 5, "雨の音")]
    [InlineData("3時間の雨.mp3", null, "3時間の雨")]
    [InlineData("2026年の夏.mp3", null, "2026年の夏")]
    [InlineData("01.mp3", null, "01")]
    [InlineData("雨の音.mp3", null, "雨の音")]
    public void Titles_LoseTheirNumber(string file, int? number, string name) => Assert.Equal((number, name), TrackVersions.Title(file));

    [Fact]
    public void Script_BecomesCaptions_WithTheTimesOfWhatWasHeard()
    {
        const string script = "■トラック1\n母「おはよう。今日はいい天気だから、洗濯物を干してしまいましょう」\n（足音）\n母「ふふっ」\n母「お昼ごはんは、冷たいそうめんにしようと思うの」\n";
        TimedLine[] heard = [new(2000, 9000, "おはよう今日はいい天気だから洗濯物を星てしまいましょう"), new(12000, 17000, "お昼ご飯は冷たい素麺にしようと思うの"), new(60000, 62000, "また明日ね")];

        var made = ScriptCaptions.Best(["まったく関係のない文章がここに書いてあります。明日の会議の資料を用意する。", script], heard)!;
        Assert.Equal(["おはよう。今日はいい天気だから、洗濯物を干してしまいましょう", "ふふっ", "お昼ごはんは、冷たいそうめんにしようと思うの", "また明日ね"], made.Select(l => l.Text));
        Assert.InRange(made[0].StartMs, 1900, 2600);
        Assert.InRange(made[1].StartMs, 8000, 12000); // 聞き取れなかった短い文は、前後の間に入れる
        Assert.InRange(made[2].StartMs, 11500, 12500);
        Assert.Equal(60000, made[3].StartMs);
        Assert.All(made.Zip(made.Skip(1)), p => Assert.True(p.First.EndMs <= p.Second.StartMs));
        Assert.Equal((0, -1, 3), (ScriptCaptions.At(made, 3000), ScriptCaptions.At(made, 40000), ScriptCaptions.At(made, 61000)));
        Assert.Equal(-1, ScriptCaptions.At(made, 0));

        Assert.Null(ScriptCaptions.Best(["まったく関係のない文章がここに書いてあります。"], heard));
    }

    [Fact]
    public void LongParagraphs_AreCutIntoReadablePieces()
    {
        var pieces = ScriptCaptions.Split("【朝】\n" + string.Concat(Enumerable.Repeat("今日は少しだけ早く起きて、庭の花に水をあげました。", 6)) + "\nあっ。うん。そうだね。");
        Assert.All(pieces, p => Assert.InRange(p.Length, 1, 60));
        Assert.Equal(7, pieces.Count);
        Assert.Equal("あっ。うん。そうだね。", pieces[^1]);
    }
}
