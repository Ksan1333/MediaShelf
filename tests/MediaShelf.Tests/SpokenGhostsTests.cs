using MediaShelf.App.Transcription;
using MediaShelf.Data;

namespace MediaShelf.Tests;

/// <summary>Whisper が作り出した文を外し、本当に言ったかもしれない文は残す。</summary>
public sealed class SpokenGhostsTests
{
    private static SpokenLine Line(double start, double seconds, string text, string? words = null) => new((int)(start * 1000), (int)((start + seconds) * 1000), text, words);

    private static string[] Left(params SpokenLine[] lines) => [.. SpokenGhosts.Remove(lines).Select(l => l.Text)];

    [Fact]
    public void LongGreetings_AreRemoved_ButSpokenOnesStay()
    {
        // 30 秒出たままの挨拶が 2 回以上・言葉の時刻がばらばらの挨拶
        Assert.Equal(["こんにちは"], Left(Line(0, 2, "こんにちは"), Line(60, 28, "おやすみなさい"), Line(90, 13, "おやすみなさい。")));
        Assert.Equal([], Left(Line(60, 14, "おやすみなさい", "7|0:0 1:5260 2:11320 3:11520")));
        Assert.Equal([], Left(Line(60, 5, "お疲れ様でした", "7|0:0 1:2100 2:4200")));
        // ふつうの長さで言った挨拶は、何回あっても残す
        Assert.Equal(3, Left(Line(0, 1.5, "おやすみなさい"), Line(30, 2, "おやすみなさい♡", "7|0:0 3:700 5:1100"), Line(60, 2, "お疲れ様でした")).Length);
        // 1 回だけの長い挨拶は、本当に言ったかもしれないので、出す長さだけを縮める
        var only = Assert.Single(SpokenGhosts.Remove([Line(100, 30, "おやすみなさい")]));
        Assert.Equal((100_000, 104_000), (only.StartMs, only.EndMs));
        // 挨拶が文の中にあるだけなら、長くても残す
        Assert.Equal(2, Left(Line(0, 12, "おやすみなさい、また明日も来るからね"), Line(20, 12, "おやすみなさい、また明日も来るからね")).Length);
    }

    [Fact]
    public void SameSentenceAgainAndAgain_IsRemoved_WithItsNeighbors()
    {
        var run = Enumerable.Range(0, 5).Select(i => Line(10 + (i * 3), 3, "架空の猫は目覚めがとても良かったです。"));
        Assert.Equal(["触ってもいい?", "さっきより大きいね"], Left(
            [Line(0, 2, "触ってもいい?"), Line(5, 5, "架空の猫の目覚めがとても良かったです。"), .. run, Line(40, 2, "さっきより大きいね")]));
        // 3 回までは残す（言い直し・歌の繰り返し）
        Assert.Equal(3, Left([.. Enumerable.Range(0, 3).Select(i => Line(i * 3, 3, "架空の猫は目覚めがとても良かったです。"))]).Length);
    }

    [Theory]
    [InlineData("やめてください")] // 短い言葉は、続けて言う
    [InlineData("すごい気持ちいいです、もうだめ♡")]
    [InlineData("あ゛あ゛ああああああああっ")]
    [InlineData("ああああああああああああ")]
    [InlineData("Oh my god, oh my god")]
    public void VoicesAndShortWords_MayRepeat(string text) =>
        Assert.Equal(8, Left([.. Enumerable.Range(0, 8).Select(i => Line(i * 2, 2, text))]).Length);

    [Fact]
    public void CreditsAndEmptyLines_AreRemoved()
    {
        Assert.Equal(["この動画の字幕、見やすいね"], Left(Line(0, 2, "この動画は字幕作成者のみで作成されました。"), Line(3, 2, "…"), Line(6, 2, "…。"), Line(8, 2, "…?"),
            Line(9, 2, "Subtitles by the Amara.org community"), Line(12, 3, "この動画の字幕、見やすいね")));
        SpokenLine[] plain = [Line(0, 2, "おはようございます"), Line(3, 2, "はい")];
        Assert.Same(plain, SpokenGhosts.Remove(plain)); // 外すものがなければ、そのまま
        Assert.Empty(SpokenGhosts.Remove([]));
    }
}
