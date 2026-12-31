using System.Buffers.Binary;
using System.IO;
using System.Text;
using MediaShelf.Playback;

namespace MediaShelf.Tests;

/// <summary>
/// 動画の始まりの速さ（2026-12-31 ユーザー指摘「動画の読み込みが明らかに他ソフトより遅い」）と、読み込めている所。
/// 再生部品は本物の libmpv を、ウィンドウなし・音なしで動かす。
/// </summary>
public sealed class VideoOpeningTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static PlayerOptions Reused(double volume = 100, double speed = 1) =>
        new(VideoWindow: 0, AudioOutput: false, Volume: volume, Speed: speed, Reuse: true);

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(what);
            await Task.Delay(20);
        }
    }

    private string Video(string name, double seconds)
    {
        var path = _temp.Combine(name);
        TestMedia.WriteVideo(path, seconds);
        return path;
    }

    // ---- 再生部品の使い回し ----

    [Fact]
    public async Task ClosedPlayer_IsUsedAgain_ForTheNextVideo_WithItsOwnSettings()
    {
        var (first, second) = (Video("一本目.mkv", 2), Video("二本目.mkv", 4));
        var factory = new MpvPlayerFactory();
        var one = factory.Create(Reused(volume: 40));
        one.Load(first, paused: true);
        await WaitUntil(() => one.Duration is > 0, "1 本目");
        one.SetMuted(true);
        one.SelectTrack(TrackKind.Audio, null);
        one.SetLoop((0.5, 1));
        await WaitUntil(() => one.IsMuted, "消音");
        one.Dispose();

        var two = factory.Create(Reused(volume: 70, speed: 1.5));
        Assert.Equal((70, 1.5, false), (two.Volume, two.Speed, two.IsMuted));
        Assert.Equal((0, null, 0), (two.Position, two.Duration, two.Tracks.Count)); // 前の動画のものは残らない
        two.Load(second, paused: true);
        await WaitUntil(() => two.Duration is > 3.5 && two.Tracks.Any(t => t is { Kind: TrackKind.Audio, IsSelected: true }), "2 本目");
        Assert.Equal((70, 1.5, false), (two.Volume, two.Speed, two.IsMuted));
        Assert.Equal(1, factory.Made);

        // 閉じた窓口への操作は、次の動画に届かない
        one.SetPaused(false);
        one.SetVolume(5);
        one.Load(first);
        one.Dispose();
        two.Seek(3);
        await WaitUntil(() => Math.Abs(two.Position - 3) < 0.05, "2 本目のシーク");
        Assert.Equal((70, true), (two.Volume, two.IsPaused));

        // 2 つ同時に使うときは、別に作る
        using (factory.Create(Reused()))
            Assert.Equal(2, factory.Made);
        two.Dispose();
        factory.Forget();
        using (factory.Create(Reused()))
            Assert.Equal(3, factory.Made); // 手放したあとは作り直す
        factory.Forget();
    }

    /// <summary>見ている動画も、閉じた直後の動画も、手放すのを待たずに動かせる（消す・移すは、次の動画を出しながら裏で動かす。使い回す再生部品は、閉じても残っている）。</summary>
    [Fact]
    public async Task WatchedVideo_CanBeMovedAndDeleted_WithoutWaiting()
    {
        var (first, moved) = (Video("見ている.mkv", 3), _temp.Combine("移した.mkv"));
        var factory = new MpvPlayerFactory();
        var one = factory.Create(Reused());
        one.Load(first);
        await WaitUntil(() => one.Position > 0.1, "1 本目");
        File.Move(first, moved); // 流しているまま
        one.Dispose();

        var two = factory.Create(Reused());
        two.Load(moved);
        await WaitUntil(() => two.Position > 0.1, "移した先");
        two.Dispose();
        File.Delete(moved); // 閉じた直後
        Assert.False(File.Exists(moved));
        Assert.Equal(1, factory.Made);
        factory.Forget();
    }

    [Fact]
    public async Task PreparedPlayer_IsUsedForTheFirstVideo_AndIsReleasedAfterAWhile()
    {
        var factory = new MpvPlayerFactory { KeepFor = TimeSpan.FromMilliseconds(300) };
        factory.Prepare(Reused());
        factory.Prepare(Reused(volume: 50)); // 音量は使うときに合わせるので、作り直さない
        Assert.Equal(1, factory.Made);
        using (factory.Create(Reused()))
            Assert.Equal(1, factory.Made);
        await Task.Delay(1500);
        using (factory.Create(Reused()))
            Assert.Equal(2, factory.Made);
        factory.Forget();
        factory.Prepare(new PlayerOptions(AudioOutput: false)); // 使い回さない設定のものは、用意しない
        Assert.Equal(2, factory.Made);
    }

    /// <summary>GPU のドライバーが落ちたときの記録だけを見分ける（古い Windows などで、いつも出る失敗では、使い回しをやめない）。</summary>
    [Theory]
    [InlineData("Device lost!\n", true)]
    [InlineData("Couldn't present: DXGI_ERROR_DEVICE_REMOVED (0x887a0005)", true)]
    [InlineData("Failed uploading texture: (0x887a0006)", true)]
    [InlineData("Failed to create v4 swapchain for color space configuration!", false)]
    public void LostDevice_IsToldFromOtherFailures(string text, bool isLost) => Assert.Equal(isLost, MpvPlayer.IsDeviceLost(text));

    /// <summary>続けて別の動画へ進んだとき、前の動画の「開き終えた」「開けない」は届かない。</summary>
    [Fact]
    public async Task OnlyTheRequestedVideo_IsReported_WhenMovingOnQuickly()
    {
        var broken = _temp.Combine("壊れた.mp4");
        File.WriteAllBytes(broken, new byte[4096]);
        var (first, last) = (Video("一本目.mkv", 2), Video("最後.mkv", 5));
        var factory = new MpvPlayerFactory();
        using var player = factory.Create(Reused());
        var (loads, ends, opened) = (0, new List<PlaybackEnd>(), new List<OpeningTimes>());
        player.FileLoaded += () => Interlocked.Increment(ref loads);
        player.Ended += end => { lock (ends) ends.Add(end); };
        player.Opened += times => { lock (opened) opened.Add(times); };
        player.Load(first, paused: true);
        player.Load(broken, paused: true);
        player.Load(last, paused: true);
        await WaitUntil(() => player.Duration is > 4.5 && opened.Count > 0, "最後の動画");
        await Task.Delay(300);

        Assert.Equal((1, 0, 1), (loads, ends.Count, opened.Count));
        Assert.InRange(opened[0].File, 0, opened[0].Total);

        player.Load(broken);
        await WaitUntil(() => ends.Count > 0, "開けない理由");
        Assert.Equal(PlaybackEndReason.Failed, Assert.Single(ends).Reason);
        player.Load(first, paused: true);
        await WaitUntil(() => loads == 2, "開けなかったあとの動画");
        factory.Forget();
    }

    [Fact]
    public async Task LoadedRanges_CoverWhatIsInMemory()
    {
        using var player = MpvPlayer.Create(new(VideoWindow: 0, AudioOutput: false));
        Assert.Empty(player.Loaded);
        player.Load(Video("架空の動画.mkv", 6), start: 2, paused: true);
        await WaitUntil(() => player.Loaded.Count == 1 && player.Loaded[0].End > 5.5, "読み込めている所");
        Assert.InRange(player.Loaded[0].Start, 0, 2.1);
        Assert.False(player.IsBuffering);

        player.Load(Video("次の動画.mkv", 3), paused: true);
        Assert.Empty(player.Loaded); // 前の動画の分は、すぐ消す
        await WaitUntil(() => player.Loaded.Count == 1 && player.Loaded[0].End is > 2.5 and < 3.5, "次の動画の読み込めている所");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"seekable-ranges\":3}")]
    [InlineData("{こわれた")]
    public void ParseLoaded_IgnoresWhatItCannotRead(string? json) => Assert.Empty(MpvPlayer.ParseLoaded(json));

    [Fact]
    public void ParseLoaded_SortsTheRanges() => Assert.Equal([new(0, 12.5), new(60, 90)],
        MpvPlayer.ParseLoaded("""{"cache-end":90.0,"seekable-ranges":[{"start":60.0,"end":90.0},{"start":0.0,"end":12.5}]}"""));

    /// <summary>続きからは、近くのすぐ出せるコマから始める（あとの正確な移動は、そのまま）。</summary>
    [Fact]
    public async Task LoadNear_StartsAtOrBeforeThePoint()
    {
        using var player = MpvPlayer.Create(new(VideoWindow: 0, AudioOutput: false));
        var opened = new TaskCompletionSource();
        player.Opened += _ => opened.TrySetResult();
        player.LoadNear(Video("架空の動画.mkv", 6), 4);
        await opened.Task.WaitAsync(Timeout);
        player.SetPaused(true);
        Assert.InRange(player.Position, 0, 5);
        player.Seek(4.5);
        await WaitUntil(() => Math.Abs(player.Position - 4.5) < 0.05, "正確な移動");
    }

    // ---- 隣の字幕 ----

    [Fact]
    public void SubtitlesBesideTheVideo_AreFoundByName_TheSameNameFirst()
    {
        foreach (var name in new[] { "架空アニメ - 01.mkv", "架空アニメ - 01.srt", "架空アニメ - 01.ja.ass", "架空アニメ - 01.en-US.vtt", "架空アニメ - 01.idx", "架空アニメ - 01.sub",
            "架空アニメ - 01.jpg", "架空アニメ - 02.srt", "架空アニメ.srt" })
            File.WriteAllText(_temp.Combine(name), "");
        Directory.CreateDirectory(_temp.Combine("架空アニメ - 01.フォルダー.srt"));

        var found = SubtitleFiles.Find(_temp.Combine("架空アニメ - 01.mkv"));

        Assert.Equal([("架空アニメ - 01.idx", null), ("架空アニメ - 01.srt", null), ("架空アニメ - 01.en-US.vtt", "en-US"), ("架空アニメ - 01.ja.ass", "ja")],
            found.Select(f => (Path.GetFileName(f.Path), f.Language)));
        Assert.Empty(SubtitleFiles.Find(_temp.Combine("ないフォルダー", "a.mkv")));
        Assert.Empty(SubtitleFiles.Find("mediashelf-zip://123/a.mp3"));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(".ja", "ja")]
    [InlineData("[jpn]", "jpn")]
    [InlineData(" (en)", "en")]
    [InlineData(".forced", null)]
    [InlineData(".日本語", null)]
    public void SubtitleLanguage_IsReadFromTheEndOfTheName(string rest, string? expected) => Assert.Equal(expected, SubtitleFiles.LanguageOf(rest));

    // ---- どこで待ったか ----

    [Fact]
    public void OpeningWatch_TellsTheLongestWaits_WithoutFileNames()
    {
        var watch = new OpeningWatch();
        watch.OnLog(0.02, "file", "Opening E:\\動画\\架空の名前.mp4\n");
        watch.OnLog(2.52, "ffmpeg", "架空の名前.mp4\n");
        watch.OnLog(2.55, "cplayer", "Set property: time-pos=3 -> 1\n");
        var times = watch.Finish(3.55);
        Assert.Equal("file「Opening E」 のあと 2.5、cplayer「Set property」 のあと 1.0", times.Slow);
        Assert.Equal(3.55, times.Total);

        var quick = new OpeningWatch();
        quick.OnLog(0.01, "file", "Opening");
        Assert.Null(quick.Finish(0.1).Slow);
    }

    // ---- 次の動画の用意 ----

    /// <summary>ftyp・mdat・moov を並べた、形だけの mp4。</summary>
    private static MemoryStream Mp4(params (string Type, int Size)[] boxes)
    {
        var stream = new MemoryStream();
        foreach (var (type, size) in boxes)
        {
            var box = new byte[size];
            BinaryPrimitives.WriteInt32BigEndian(box, size);
            Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
            stream.Write(box);
        }
        return stream;
    }

    [Fact]
    public void VideoHead_ReadsTheBeginning_AndTheIndexWhereverItIs()
    {
        const int mb = 1024 * 1024;
        Assert.Equal([(0, 4 * mb), (32 + (6 * mb), 2 * mb)], VideoHead.Parts(Mp4(("ftyp", 32), ("mdat", 6 * mb), ("moov", 2 * mb))));
        Assert.Equal([(0, 4 * mb), (32, 0)], VideoHead.Parts(Mp4(("ftyp", 32), ("moov", mb), ("mdat", 6 * mb)))); // 索引は、始まりの中にある
        Assert.Equal([(0, 4 * mb), (7 * mb, mb)], VideoHead.Parts(new MemoryStream(new byte[8 * mb]))); // mp4 でない: 終わりの少しも
        Assert.Equal([(0, 100)], VideoHead.Parts(new MemoryStream(new byte[100])));
        VideoHead.Warm(_temp.Combine("ない動画.mp4")); // 読めなくても何も起きない
    }
}
