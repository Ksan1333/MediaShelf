using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>字幕のファイルの読み取りと、台本の行に時刻を付けるもの（2026-12-23）。文はどれも架空。</summary>
public sealed class ScriptAlignTests
{
    [Fact]
    public void Lrc_ReadsTimes_Offset_RepeatedTags_AndEmptyLinesAsEnds()
    {
        var lines = TimedText.Parse("[ti:架空の曲]\n[offset:+500]\n[00:01.50]おはよう\n[00:04.00]\n[00:10.00][00:20.00]くり返す<00:11.00>歌\n", "01.lrc");
        Assert.Equal([new(1000, 3500, "おはよう"), new(9500, 19500, "くり返す歌"), new(19500, null, "くり返す歌")], lines);
    }

    [Fact]
    public void SrtAndVtt_ReadCues_WithoutTags()
    {
        var srt = TimedText.Parse("1\r\n00:00:01,000 --> 00:00:02,500\r\n<i>おはよう</i>\r\n  ございます\r\n\r\n2\r\n01:00:00,000 --> 01:00:01,000\r\nまたね\r\n", "a.srt");
        Assert.Equal([new(1000, 2500, "おはよう ございます"), new(3_600_000, 3_601_000, "またね")], srt);
        var vtt = TimedText.Parse("WEBVTT\n\n00:05.250 --> 00:06.000 align:start\n<v 架空>やあ\n", "a.vtt");
        Assert.Equal([new(5250, 6000, "やあ")], vtt);

        // 記号の書き方（.vtt）と、間に空の行がない .srt の番号は、文に出さない
        Assert.Equal([new(1000, 2000, "A & B <3 です")], TimedText.Parse("WEBVTT\n\n00:01.000 --> 00:02.000\nA &amp; B &lt;3&nbsp;です\n", "a.vtt"));
        Assert.Equal([new(1000, 2000, "はい"), new(3000, 4000, "10"), new(5000, 6000, "20")],
            TimedText.Parse("1\n00:00:01,000 --> 00:00:02,000\nはい\n2\n00:00:03,000 --> 00:00:04,000\n10\n3\n00:00:05,000 --> 00:00:06,000\n20\n", "a.srt"));
    }

    [Fact]
    public void Ass_ReadsDialogue_KeepingCommasInTheText()
    {
        const string text = "[Script Info]\nTitle: 架空\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
            + "Dialogue: 0,0:00:02.50,0:00:04.00,Default,,0,0,0,,{\\an8}おはよう, 世界\\Nまた明日\n";
        Assert.Equal([new(2500, 4000, "おはよう, 世界 また明日")], TimedText.Parse(text, "a.ass"));
    }

    [Theory]
    [InlineData("01 はじまり.lrc", @"mp3\01 はじまり.mp3", true)]
    [InlineData(@"字幕\01 はじまり.mp3.vtt", @"mp3\01 はじまり.mp3", true)]
    [InlineData("01 はじまり.ja.srt", "01 はじまり.wav", true)]
    [InlineData("01.lrc", "01 はじまり.mp3", false)]
    [InlineData("02 おわり.lrc", "01 はじまり.mp3", false)]
    public void Subtitle_BelongsToTheTrackOfTheSameName(string subtitle, string track, bool expected) =>
        Assert.Equal(expected, TimedText.BelongsTo(subtitle, track));

    private static readonly string[] Script =
    [
        "架空の台本　第一話「雨の図書室」", "", "トラック1　雨の図書室", "（ドアの開く音）",
        "司書「いらっしゃいませ。こんな雨の日に、よく来てくれましたね」",
        "司書「窓ぎわの席が空いていますから、どうぞ座ってください」",
        "（椅子を引く音）",
        "司書「今日は、海の本をお探しですか？　それとも星の本でしょうか」",
        "司書「……ふふ、どちらもありますよ」",
        "", "トラック2　夜の天文台",
        "案内係「足もとに気をつけてください。階段は全部で百段あります」",
        "案内係「望遠鏡をのぞくと、土星の輪がはっきり見えますよ」",
        "案内係「あの明るい星は、冬の大三角のひとつです」",
        "案内係「流れ星を見つけたら、願いごとを三回となえてくださいね」",
    ];

    private static readonly TimedLine[] Second = // 2 曲目の文字起こし（かな・聞き間違い・区切りの違い）
    [
        new(2_000, 6_000, "足元に気をつけてください。階段は全部で100段あります。"),
        new(7_000, 13_000, "望遠鏡をのぞくと土星の和がはっきり見えますよ。あの明るい星は"),
        new(13_000, 16_000, "冬の大三角の一つです。"),
        new(20_000, 26_000, "ながれ星を見つけたら、願い事を三回となえてくださいね"),
    ];

    [Fact]
    public void Script_OfTheWholeWork_IsMatchedOnlyToTheTrackBeingPlayed()
    {
        var match = ScriptAlign.Match(Script, Second);
        Assert.True(match.IsGood, $"{match.Covered:0.00}");
        Assert.Equal([11, 12, 13, 14], Enumerable.Range(0, Script.Length).Where(i => match.Starts[i] is not null)); // 1 曲目と見出しには付かない
        Assert.InRange(match.Starts[11]!.Value, 2_000, 2_600);
        Assert.InRange(match.Starts[12]!.Value, 7_000, 7_600);
        Assert.InRange(match.Starts[13]!.Value, 10_500, 13_000); // 文の途中から始まる行は、文の中の場所で割り出す
        Assert.InRange(match.Starts[14]!.Value, 20_000, 21_000);
        Assert.Equal((-1, 11, 12, 14), (ScriptAlign.LineAt(match.Starts, 0), ScriptAlign.LineAt(match.Starts, 5_000), ScriptAlign.LineAt(match.Starts, 8_000), ScriptAlign.LineAt(match.Starts, 99_000)));
    }

    /// <summary>言葉ごとの時刻があれば、行の中に長い間があっても、その言葉を話す時刻になる。</summary>
    [Fact]
    public void WordTimes_AreUsedInsideALine()
    {
        var words = WordTimes.Write(10, [(0, 200), (4, 1000), (6, 5000)]);
        Assert.Equal("10|0:200 4:1000 6:5000", words);
        Assert.Equal((200, 600, 1000, 3000, 5000, 5300), (WordTimes.At(words, 0, 10), WordTimes.At(words, 2, 10), WordTimes.At(words, 4, 10), WordTimes.At(words, 5, 10), WordTimes.At(words, 6, 10), WordTimes.At(words, 8, 10)));
        Assert.Equal(1000, WordTimes.At(words, 8, 20)); // 書き方を直して字数が変わった行は、割合で合わせる
        Assert.Null(WordTimes.At(null, 0, 10));
        Assert.Null(WordTimes.At("こわれた", 0, 10));
        Assert.Null(WordTimes.Write(0, [(0, 1)]));

        // 「土星の輪が」のあとに 8 秒の間がある 1 行
        var heard = Second.ToArray();
        heard[1] = heard[1] with { EndMs = 20_000, Words = WordTimes.Write(ScriptAlign.Letters(heard[1].Text).Length, [(0, 0), (11, 1500), (15, 9_500), (22, 11_000)]) };
        heard[2] = heard[2] with { StartMs = 20_000, EndMs = 23_000 };
        heard[3] = heard[3] with { StartMs = 25_000, EndMs = 30_000 };
        Assert.InRange(ScriptAlign.Match(Script, heard).Starts[13]!.Value, 17_500, 18_500);
    }

    /// <summary>台本から作る字幕: 合わなかった行も、間をまたいで早くは出さない。話し終わったら少しして消す。</summary>
    [Fact]
    public void Captions_WaitThroughAPause_AndLeaveAfterTheWords()
    {
        string[] script = ["今日は朝から雨が降っていますね。", "窓の外をずっと眺めていました。", "お茶をいれて待っていましょうか。"];
        TimedLine Heard(int from, int to, string text, params (int, int)[] words) => new(from, to, text, WordTimes.Write(ScriptAlign.Letters(text).Length, words));
        TimedLine[] heard =
        [
            Heard(1_000, 5_000, "今日は朝から雨が降っていますね", (0, 0), (6, 1_000), (12, 2_000)),
            Heard(20_000, 23_000, "まろのそおをずうとなかめてまちた", (0, 0), (7, 1_000), (14, 2_000)), // 聞き間違い
            Heard(40_000, 43_000, "お茶をいれて待っていましょうか", (0, 0), (6, 1_000), (12, 2_000)),
        ];
        var made = ScriptCaptions.Best([string.Join('\n', script)], heard)!;
        Assert.Equal(script, made.Select(l => l.Text));
        Assert.Equal(1_000, made[0].StartMs);
        Assert.InRange(made[1].StartMs, 19_000, 20_500);
        Assert.Equal(40_000, made[2].StartMs);
        Assert.InRange(made[0].EndMs!.Value, 3_500, 6_000);
        Assert.InRange(made[1].EndMs!.Value, 22_500, 25_500);
        Assert.InRange(made[2].EndMs!.Value, 42_000, 45_000);
    }

    [Fact]
    public void AnotherScript_DoesNotMatch()
    {
        var match = ScriptAlign.Match(["店長「本日のおすすめは、きのこのスープと焼きたてのパンです」", "店長「お席へご案内しますね」", "店長「ごゆっくりどうぞ」"], Second);
        Assert.False(match.IsGood);
        Assert.Equal(0, match.Count);
        Assert.False(ScriptAlign.Match([], Second).IsGood);
        Assert.False(ScriptAlign.Match(Script, []).IsGood);
    }

    /// <summary>同じ声のくり返しが何千行あっても、時間がかからず、順番も戻らない。</summary>
    [Fact]
    public void LongRepeatedScript_IsQuick_AndNeverGoesBack()
    {
        var random = new Random(5);
        var script = Enumerable.Range(0, 6000).Select(i => i % 5 == 0 ? new string([.. random.GetItems<char>("あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほまみむめもやゆよらりるれろ", 14)]) : "あああ……はあ……はあ……").ToList();
        var spoken = script.Select((t, i) => new TimedLine(i * 1000, (i * 1000) + 900, t)).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var match = ScriptAlign.Match(script, spoken);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        var starts = match.Starts.OfType<int>().ToList();
        Assert.True(starts.Count > 900, $"{starts.Count}");
        Assert.Equal(starts.Order(), starts);
        Assert.All(Enumerable.Range(0, 6000).Where(i => match.Starts[i] is not null), i => Assert.InRange(match.Starts[i]!.Value, (i * 1000) - 1500, (i * 1000) + 1500));
    }
}
