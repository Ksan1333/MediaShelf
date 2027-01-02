using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Playback;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// P2-3: 動画・音声の再生（§5.4 / §5.6）。本物の libmpv をウィンドウなし・音なしで動かすテストと、偽のプレイヤーで
/// 続きから・二重再生の防止・次の曲・繰り返しを確かめるテスト。
/// </summary>
public sealed class PlaybackTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static PlayerOptions Headless(double volume = 100) => new(VideoWindow: 0, AudioOutput: false, Volume: volume);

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

    // ---- libmpv（本物） ----

    [Fact]
    public async Task Mpv_OpensAJapanesePath_ReadsTracks_AndSeeksExactly()
    {
        var folder = _temp.Combine("日本語 フォルダー");
        Directory.CreateDirectory(folder);
        var video = Path.Combine(folder, "架空アニメ - 01.mkv");
        TestMedia.WriteVideo(video);
        File.WriteAllText(Path.Combine(folder, "架空アニメ - 01.ja.ass"), Ass("テスト字幕"));
        var before = SHA256.HashData(File.ReadAllBytes(video));

        using var player = MpvPlayer.Create(Headless());
        var loaded = new TaskCompletionSource();
        player.FileLoaded += () => loaded.TrySetResult();
        player.Load(video, paused: true);
        await loaded.Task.WaitAsync(Timeout);
        await WaitUntil(() => player.Duration is > 0 && player.Tracks.Count >= 3, "長さとトラック");

        Assert.InRange(player.Duration!.Value, 2.8, 3.3);
        Assert.Contains(player.Tracks, t => t.Kind == TrackKind.Video);
        Assert.Contains(player.Tracks, t => t.Kind == TrackKind.Audio);
        var subtitle = Assert.Single(player.Tracks, t => t.Kind == TrackKind.Subtitle);
        Assert.True(subtitle.IsExternal); // 「動画名.ja.ass」を自動で読む
        Assert.Equal("ja", subtitle.Language);

        player.Seek(1.5);
        try
        {
            await WaitUntil(() => Math.Abs(player.Position - 1.5) < 0.01, "1.5 秒へのシーク");
        }
        catch (TimeoutException ex)
        {
            // 2026-12-15 に 1 度だけ届かなかった（同じことを 2 万回以上くり返しても出ない）。次に出たときに分かるよう、様子を書く
            throw new TimeoutException($"{ex.Message}: 今は {player.Position} 秒・一時停止 {player.IsPaused}・長さ {player.Duration}", ex);
        }

        player.Dispose();
        await player.Closed.WaitAsync(Timeout);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(video))); // 元ファイルは変えない
        File.Delete(video); // 閉じたあとはファイルを手放している
    }

    /// <summary>
    /// 起こした文の字幕は、動画にほかの字幕がなければ選び、あれば一覧に足すだけにする（元の字幕を隠さない）。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mpv_TranscriptSubtitle_DoesNotHideTheVideosOwn(bool hasOwn)
    {
        var folder = _temp.Combine(hasOwn ? "字幕あり" : "字幕なし");
        Directory.CreateDirectory(folder);
        var video = Path.Combine(folder, "架空アニメ - 01.mkv");
        TestMedia.WriteVideo(video);
        if (hasOwn)
            File.WriteAllText(Path.Combine(folder, "架空アニメ - 01.ja.ass"), Ass("元の字幕"));
        var transcript = Path.Combine(_temp.Combine("一時"), "文字起こし.srt");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, "1\r\n00:00:00,000 --> 00:00:02,000\r\n起こした文\r\n");

        using var player = MpvPlayer.Create(Headless());
        player.AddSubtitleOnLoad(transcript);
        player.Load(video, paused: true);
        await WaitUntil(() => player.Tracks.Count(t => t.Kind == TrackKind.Subtitle) == (hasOwn ? 2 : 1), "字幕のトラック");
        await WaitUntil(() => player.Tracks.Any(t => t.Kind == TrackKind.Subtitle && t.IsSelected), "選んだ字幕");

        var selected = Assert.Single(player.Tracks, t => t.Kind == TrackKind.Subtitle && t.IsSelected);
        Assert.Equal(hasOwn ? "ass" : "subrip", selected.Codec);
        Assert.Contains(player.Tracks, t => t.Kind == TrackKind.Subtitle && t.Title == "文字起こし");
    }

    [Fact]
    public async Task Mpv_PlayingToTheEnd_ReportsFinished()
    {
        var audio = _temp.Combine("曲.mp3");
        TestMedia.WriteAudio(audio, seconds: 1);
        using var player = MpvPlayer.Create(Headless());
        var ended = new TaskCompletionSource<PlaybackEnd>();
        player.Ended += end => ended.TrySetResult(end);

        player.Load(audio, start: 0.5);

        var result = await ended.Task.WaitAsync(Timeout);
        Assert.Equal(PlaybackEndReason.Finished, result.Reason);
    }

    [Fact]
    public async Task Mpv_BrokenFile_ReportsTheReason()
    {
        var broken = _temp.Combine("壊れた.mp4");
        File.WriteAllBytes(broken, new byte[4096]);
        using var player = MpvPlayer.Create(Headless());
        var ended = new TaskCompletionSource<PlaybackEnd>();
        player.Ended += end => ended.TrySetResult(end);

        player.Load(broken);

        var result = await ended.Task.WaitAsync(Timeout);
        Assert.Equal(PlaybackEndReason.Failed, result.Reason);
        Assert.Contains("壊れて", result.Error);
    }

    [Fact]
    public async Task Mpv_DoubleClickAndMouseMoveOnTheVideo_AreReportedToTheApp()
    {
        using var player = MpvPlayer.Create(Headless());
        var inputs = new System.Collections.Concurrent.ConcurrentQueue<PlayerInput>();
        player.Input += inputs.Enqueue;

        player.PressKey("MBTN_LEFT_DBL");
        await WaitUntil(() => inputs.Contains(PlayerInput.DoubleClick), "ダブルクリック");
        player.PressKey("MBTN_RIGHT"); // v0.72.0: 右クリックで作品の操作のメニュー
        await WaitUntil(() => inputs.Contains(PlayerInput.RightClick), "右クリック");
        player.PressKey("WHEEL_UP"); // 2026-11-08: ホイールで戻す・進める
        await WaitUntil(() => inputs.Contains(PlayerInput.WheelUp), "ホイールを上へ");
        player.PressKey("WHEEL_DOWN");
        await WaitUntil(() => inputs.Contains(PlayerInput.WheelDown), "ホイールを下へ");
        player.PressKey("MOUSE_MOVE");
        player.PressKey("MOUSE_MOVE");
        await WaitUntil(() => inputs.Contains(PlayerInput.MouseMove), "マウスの移動");
        player.PressKey("SPACE"); // ほかのキーは mpv では何もしない（アプリが受ける）
        await Task.Delay(300);
        Assert.Equal(1, inputs.Count(i => i == PlayerInput.MouseMove)); // 続けて動かしても間引く
        Assert.False(player.IsPaused);
    }

    /// <summary>再生の途中でディスクが 4 秒固まっても、先読みした分で流れ続ける（mpv の既定の先読みでは止まる）。</summary>
    [Fact]
    public async Task Mpv_KeepsPlaying_WhileTheDiskIsStuck()
    {
        var video = _temp.Combine("架空の動画.mkv");
        TestMedia.WriteVideo(video, seconds: 14, width: 1280, height: 720);
        async Task<(double Moved, int Waits)> PlayAsync(int readAhead)
        {
            var zip = _temp.Combine($"先読み {readAhead}.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                archive.CreateEntryFromFile(video, "a.mkv", CompressionLevel.NoCompression);
            using var free = new ManualResetEventSlim(true);
            ZipMedia.SlowDisks[zip] = () => free.Wait(Timeout);
            var waits = 0;
            using var player = MpvPlayer.Create(Headless() with { ReadAheadMb = readAhead });
            player.Stalled += _ => Interlocked.Increment(ref waits);
            player.Load(ZipMedia.Url(zip, "a.mkv"));
            await WaitUntil(() => player.Position > 2, "再生が進む");
            free.Reset();
            var from = player.Position;
            await Task.Delay(4000);
            var moved = player.Position - from;
            free.Set();
            player.Dispose();
            await player.Closed.WaitAsync(Timeout);
            return (moved, waits);
        }

        var results = await Task.WhenAll(PlayAsync(0), PlayAsync(PlayerOptions.ShortReadAhead));

        Assert.True(results[0].Moved < 3, $"まねた詰まりで、前の設定は止まる: {results[0]}");
        Assert.True(results[1].Moved > 3.5 && results[1].Waits == 0, $"先読みした分で流れ続ける: {results[1]}");
    }

    /// <summary>PC の中のファイルも、終わりまで（または決めた量まで）先に読んでおく。</summary>
    [Fact]
    public async Task Mpv_ReadsFarAhead_OfAFileOnThisPc()
    {
        var video = _temp.Combine("架空の動画.mkv");
        TestMedia.WriteVideo(video, seconds: 30);
        using var player = MpvPlayer.Create(Headless());
        player.Load(video);
        await WaitUntil(() => double.TryParse(player.Get("demuxer-cache-duration"), System.Globalization.CultureInfo.InvariantCulture, out var ahead) && ahead > 20, "先読み");
        Assert.True(player.Position < 10);
    }

    /// <summary>2026-11-22 動画カードのスクラブ: 途中のコマを位置ごとに JPEG に書く（日本語のパス・ウィンドウなし）。</summary>
    [Fact]
    public void VideoFrames_WritesAFramePerPosition()
    {
        var video = _temp.Combine("日本語 フォルダー", "架空の動画.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(video)!);
        TestMedia.WriteVideo(video, seconds: 4);
        var outputs = new[] { 0.1, 0.5, 0.9 }.Select((_, i) => _temp.Combine("コマ", i + ".jpg")).ToArray();
        Directory.CreateDirectory(_temp.Combine("コマ"));

        var written = VideoFrames.Extract(video, [0.1, 0.5, 0.9], outputs, width: 160);

        Assert.Equal(3, written);
        foreach (var output in outputs)
        {
            var image = new System.Windows.Media.Imaging.JpegBitmapDecoder(new Uri(output), System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
            Assert.Equal(160, image.PixelWidth);
            Assert.Equal(90, image.PixelHeight);
        }
        Assert.Empty(Directory.GetDirectories(_temp.Combine("コマ"))); // 途中のフォルダーは消す
        Assert.NotEqual(File.ReadAllBytes(outputs[0]), File.ReadAllBytes(outputs[2])); // 違う位置のコマ
    }

    [Fact]
    public async Task Mpv_SavesTheCurrentFrame_WithoutAWindow()
    {
        var video = _temp.Combine("映像.webm");
        TestMedia.WriteVideo(video, hue: 200);
        using var player = MpvPlayer.Create(Headless());
        var loaded = new TaskCompletionSource();
        player.FileLoaded += () => loaded.TrySetResult();
        player.Load(video, start: 1);
        await loaded.Task.WaitAsync(Timeout);
        await WaitUntil(() => player.Position > 1.2, "再生が進む");

        var frame = _temp.Combine("frame.png");
        Assert.True(player.SaveFrame(frame));
        Assert.True(new FileInfo(frame).Length > 1000);
    }

    [Fact]
    public async Task Mpv_VolumeAndSpeed_AreApplied()
    {
        var audio = _temp.Combine("曲.flac");
        TestMedia.WriteAudio(audio);
        using var player = MpvPlayer.Create(Headless(volume: 40));
        player.Load(audio, paused: true);
        await WaitUntil(() => player.Duration is > 0, "読み込み");
        Assert.Equal(40, player.Volume);

        player.SetVolume(70);
        player.SetSpeed(1.5);
        player.SetMuted(true);

        await WaitUntil(() => player.Volume == 70 && player.Speed == 1.5 && player.IsMuted, "音量・速度・消音");
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.NoCompression)]
    public async Task Mpv_PlaysAudioInsideAZip_WithShiftJisNames_WithoutExtracting(CompressionLevel level)
    {
        var mp3 = _temp.Combine("src.mp3");
        TestMedia.WriteAudio(mp3, seconds: 3);
        var zip = _temp.Combine("RJ00000009.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create, ZipNames.NameEncoding)) // UTF-8 の印のない名前
            archive.CreateEntryFromFile(mp3, "架空の作品/本編/SEなし/1.帰り道.mp3", level);
        var before = SHA256.HashData(File.ReadAllBytes(zip));
        var files = Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories).Length;

        using var player = MpvPlayer.Create(Headless() with { VideoEnabled = false });
        var loaded = new TaskCompletionSource();
        player.FileLoaded += () => loaded.TrySetResult();
        player.Load(ZipMedia.Url(zip, "架空の作品/本編/SEなし/1.帰り道.mp3"), start: 2);
        await loaded.Task.WaitAsync(Timeout);
        await WaitUntil(() => player.Duration is > 2.8 && player.Position >= 2, "ZIP の中の曲の途中から");

        player.Seek(0.5); // 後ろへのシーク（圧縮されたエントリは読み直す）
        await WaitUntil(() => Math.Abs(player.Position - 0.5) < 0.3, "後ろへのシーク");

        var ended = new TaskCompletionSource<PlaybackEnd>();
        player.Ended += end => ended.TrySetResult(end);
        player.Load(ZipMedia.Url(zip, "架空の作品/ない曲.mp3"));
        Assert.Equal(PlaybackEndReason.Failed, (await ended.Task.WaitAsync(Timeout)).Reason);

        player.Dispose();
        await player.Closed.WaitAsync(Timeout);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(zip))); // 元の ZIP は変えない
        Assert.Equal(files, Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories).Length); // 展開して書き出さない
        File.Delete(zip); // 閉じたあとは手放している
    }

    [Fact]
    public void ZipMediaUrl_RoundTrips()
    {
        var url = ZipMedia.Url(@"E:\音声\RJ 01|2.zip", "作品/01 #1 100%.wav");
        Assert.True(ZipMedia.TryParse(url, out var zip, out var entry));
        Assert.Equal((@"E:\音声\RJ 01|2.zip", "作品/01 #1 100%.wav"), (zip, entry));
        Assert.False(ZipMedia.TryParse(@"C:\曲.mp3", out _, out _));
    }

    [Fact]
    public void TestMedia_RejectsUnknownFormats() =>
        Assert.Throws<ArgumentException>(() => TestMedia.WriteAudio(_temp.Combine("x.xyz")));

    private static string Ass(string text) =>
        "[Script Info]\nScriptType: v4.00+\n\n[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n"
        + "Style: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,1,0,2,10,10,10,1\n\n[Events]\n"
        + "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
        + $"Dialogue: 0,0:00:00.00,0:00:03.00,Default,,0,0,0,,{text}\n";

    // ---- プレイヤーの動き（偽のプレイヤー） ----

    private static IReadOnlyList<PlaylistItem> Tracks(int count) =>
        Enumerable.Range(1, count).Select(i => new PlaylistItem($@"C:\fake\{i:00}.mp3", $"{i:00}")).ToList();

    [Fact]
    public void Player_StartsFromTheGivenTrackAndPosition()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(3), isVideo: false, startIndex: 1, startSeconds: 42);

        Assert.Equal(@"C:\fake\02.mp3", fake.LoadedPath);
        Assert.Equal(42, fake.LoadedStart);
        Assert.Equal("2 / 3", player.ItemText);
    }

    /// <summary>文字に起こした動画は、起こした文の字幕を足して開く（2026-12-21）。起こしていない動画・音声には足さない。</summary>
    [Fact]
    public void Player_AddsTheTranscriptAsASubtitle_ToTranscribedVideos()
    {
        var fake = new FakePlayer();
        string? Subtitle(string path) => path.EndsWith("01.mp3", StringComparison.Ordinal) ? @"C:	emp\文字起こし.srt" : null;
        using (new PlayerViewModel(fake, "作品", Tracks(3), isVideo: true, transcriptSubtitle: Subtitle))
            Assert.Equal([@"C:	emp\文字起こし.srt"], fake.SubtitlesOnLoad);
        var other = new FakePlayer();
        using (var player = new PlayerViewModel(other, "作品", Tracks(3), isVideo: true, startIndex: 1, transcriptSubtitle: Subtitle))
            Assert.Equal([null], other.SubtitlesOnLoad);
        var audio = new FakePlayer();
        using (new PlayerViewModel(audio, "作品", Tracks(3), isVideo: false, transcriptSubtitle: Subtitle))
            Assert.Equal([null], audio.SubtitlesOnLoad); // 音声には字幕を出さない
    }

    [Fact]
    public void Player_AtTheEndOfATrack_GoesToTheNext_AndAfterTheLastReportsTheStart()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(2), isVideo: false);
        var reports = new List<(int, double)>();
        player.ProgressChanged += (i, s) => reports.Add((i, s));

        fake.Finish();
        Assert.Equal(1, player.Index);
        Assert.Equal(@"C:\fake\02.mp3", fake.LoadedPath);

        fake.Finish();
        Assert.True(player.IsFinished);
        Assert.Equal((0, 0d), reports[^1]); // 最後まで聴いたら、次は最初から
        Assert.Equal((0, 0d), player.ResumePoint);

        player.TogglePause(); // 終わった後の再生ボタンは最初から
        Assert.Equal(@"C:\fake\01.mp3", fake.LoadedPath);
        Assert.False(player.IsFinished);
    }

    [Fact]
    public void Player_ReportsTheEndOfTheWork_AndTheMouseOnTheVideo()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(2), isVideo: true);
        var finished = 0;
        var inputs = new List<PlayerInput>();
        player.PlaylistFinished += () => finished++;
        player.Input += inputs.Add;

        fake.Finish();
        Assert.Equal(0, finished); // 次の話がある
        fake.Finish();
        Assert.Equal(1, finished);

        fake.Raise(PlayerInput.DoubleClick);
        fake.Raise(PlayerInput.MouseMove);
        Assert.Equal([PlayerInput.DoubleClick, PlayerInput.MouseMove], inputs);
        player.Dispose();
        fake.Raise(PlayerInput.DoubleClick); // 閉じた後は知らせない
        Assert.Equal(2, inputs.Count);
    }

    [Fact]
    public void Player_Repeat_OneAndAll()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(2), isVideo: false);

        player.CycleRepeatCommand.Execute(null);
        Assert.Equal(RepeatMode.All, player.Repeat);
        fake.Finish();
        fake.Finish();
        Assert.Equal(0, player.Index); // 全曲の繰り返し: 最後の次は最初

        player.CycleRepeatCommand.Execute(null);
        Assert.Equal(RepeatMode.One, player.Repeat);
        var loads = fake.Loads;
        fake.Finish();
        Assert.Equal(loads, fake.Loads); // 1 曲の繰り返し: 同じ曲の先頭へ
        Assert.Equal(0, fake.SeekedTo);
        Assert.Equal(0, player.Index);
    }

    [Fact]
    public void Player_Previous_RestartsTheTrackWhenItHasPlayedForAWhile()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(3), isVideo: false, startIndex: 2);
        fake.Loaded();
        fake.SetPosition(30);

        player.PreviousItem();
        Assert.Equal(2, player.Index);
        Assert.Equal(0, fake.SeekedTo);

        fake.SetPosition(1);
        player.PreviousItem();
        Assert.Equal(1, player.Index);
    }

    [Fact]
    public void Player_ReportsProgress_WhenPausedAndEveryFewSeconds()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(1), isVideo: true);
        fake.Loaded();
        var reports = new List<double>();
        player.ProgressChanged += (_, s) => reports.Add(s);

        fake.SetPosition(1);
        fake.SetPosition(3);
        Assert.Empty(reports); // 5 秒たつまでは保存しない
        fake.SetPosition(6);
        Assert.Equal([6d], reports);
        fake.SetPosition(7, paused: true);
        Assert.Equal([6d, 7d], reports); // 一時停止したら保存する
        Assert.Equal("0:07 / 1:00", player.TimeText);
    }

    /// <summary>
    /// 2026-11-23 ユーザー指摘「動画ビュワーで毎回音量をセットしても勝手に変わる」: 開いたときの値をプレイヤーへ送り返さず、音量の設定も書き換えない
    /// （前は mpv から音量が届く前の 100 を読んで、設定を 100 に戻していた）。
    /// </summary>
    [Fact]
    public void Player_InitialVolume_IsNotReported()
    {
        var fake = new FakePlayer { Volume = 100 };
        double? saved = null;
        using var player = new PlayerViewModel(fake, "作品", Tracks(1), isVideo: false);
        player.VolumeChanged += v => saved = v;
        Assert.Null(saved);
        Assert.Equal(100, player.Volume);
    }

    [Fact]
    public void Mpv_Volume_IsTheGivenValue_BeforeEvents()
    {
        using var player = MpvPlayer.Create(Headless(volume: 35));
        Assert.Equal(35, player.Volume);
    }

    [Fact]
    public void Player_VolumeAndSpeed_GoToThePlayer()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(1), isVideo: false);
        double? saved = null;
        player.VolumeChanged += v => saved = v;

        player.VolumeDownCommand.Execute(null);
        player.FasterCommand.Execute(null);

        Assert.Equal(95, fake.Volume);
        Assert.Equal(95, saved);
        Assert.Equal(1.25, fake.Speed);
        player.CycleSpeedCommand.Execute(null);
        Assert.Equal(1.5, fake.Speed);
    }

    [Fact]
    public void Player_FailedFile_ShowsTheReason()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(1), isVideo: true);

        fake.Fail("対応していない形式か、ファイルが壊れています");

        Assert.Equal("対応していない形式か、ファイルが壊れています", player.Error);
        Assert.False(player.IsLoading);
        Assert.True(player.IsPaused); // ボタンは「▶」に戻す
        var loads = fake.Loads;
        player.TogglePause();
        Assert.Equal(loads + 1, fake.Loads); // ▶ で読み込み直す
        Assert.Null(player.Error);
    }

    [Fact]
    public void Player_ListsTracksAndChapters()
    {
        var fake = new FakePlayer
        {
            Tracks =
            [
                new MediaTrack(1, TrackKind.Video, null, null, "h264", false, true),
                new MediaTrack(1, TrackKind.Audio, "日本語", "jpn", "aac", false, true),
                new MediaTrack(2, TrackKind.Audio, "English", "eng", "aac", false, false),
                new MediaTrack(1, TrackKind.Subtitle, null, "ja", "ass", true, true),
            ],
            Chapters = [new MediaChapter(0, "OP", 0), new MediaChapter(1, "本編", 90)],
            Chapter = 0,
        };
        using var player = new PlayerViewModel(fake, "作品", Tracks(1), isVideo: true);
        fake.Loaded();

        Assert.True(player.HasManyAudioTracks);
        Assert.True(player.HasSubtitles);
        Assert.True(player.HasChapters);
        player.SelectTrackCommand.Execute(player.AudioTracks[1]);
        Assert.Equal((TrackKind.Audio, (long?)2), fake.Selected);
        player.HideSubtitlesCommand.Execute(null);
        Assert.Equal((TrackKind.Subtitle, (long?)null), fake.Selected);
        player.NextChapterCommand.Execute(null);
        Assert.Equal(1, fake.ChapterSet);
    }

    [Fact]
    public void Clock_FormatsMinutesAndHours()
    {
        Assert.Equal("0:05", PlayerViewModel.Clock(5.9));
        Assert.Equal("12:03", PlayerViewModel.Clock(723));
        Assert.Equal("1:02:03", PlayerViewModel.Clock(3723));
    }

    // ---- 一覧から再生する ----

    private (LibraryService Library, ShellViewModel Shell, CountingFactory Factory) DemoShell(IMediaPlayerFactory? inner = null, IFileOpener? opener = null,
        TimeSpan? checkPatience = null, Action<string>? warm = null)
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single());
        var factory = new CountingFactory(inner ?? new HeadlessFactory());
        var shell = TestShell.Flat(new ShellViewModel(library, opener ?? new NullOpener(), new NullDialogs(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), players: factory)
        {
            CheckPatience = checkPatience ?? TimeSpan.FromSeconds(30), // いつも同じ流れになるように、確かめ終わるまで待つ
            WarmVideo = warm,
        });
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return (library, shell, factory);
    }

    /// <summary>動画は開いたタブのもの: 新しいタブにはかぶせず、流したまま下の再生バーに出し、戻るとそのまま見られる。</summary>
    [Fact]
    public async Task Video_StaysInItsTab_AndKeepsPlayingWhileAnotherTabIsShown()
    {
        var (_, shell, factory) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空の動画作品");
        var place = shell.ActiveTab.Title;
        await shell.OpenCommand.ExecuteAsync(row);
        var player = Assert.IsType<PlayerViewModel>(shell.Player);
        var tab = shell.ActiveTab;
        Assert.Equal((true, row.Title), (shell.IsVideoOpen, tab.Title));

        shell.NewTabCommand.Execute(null);
        Assert.Equal((false, true, true, false), (shell.IsVideoOpen, shell.IsMediaListVisible == false, shell.ShowMiniPlayerBar, shell.IsContentsOpen));
        Assert.Equal(("ホーム", row.Title), (shell.ActiveTab.Title, tab.Title));
        Assert.Same(player, shell.Player); // 止めない
        Assert.Null(shell.ViewerCurrent);

        shell.ReturnToVideoCommand.Execute(null);
        Assert.Same(tab, shell.ActiveTab);
        Assert.Equal((true, false, row.Title), (shell.IsVideoOpen, shell.ShowMiniPlayerBar, tab.Title));
        Assert.Equal(row.Work.Id, shell.ViewerCurrent?.Work.Id);
        Assert.Single(factory.Created); // 読み直していない

        // ほかのタブから止めると、動画のタブは一覧の名前に戻る
        shell.NextTabCommand.Execute(null);
        player.CloseCommand.Execute(null);
        Assert.Equal((null, false, place), (shell.Player, shell.ShowMiniPlayerBar, tab.Title));
    }

    [Fact]
    public async Task Video_StopsWithItsTab_AndOpeningItAgainReturnsToThatTab()
    {
        var (_, shell, factory) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空の動画作品");
        await shell.OpenCommand.ExecuteAsync(row);
        var tab = shell.ActiveTab;
        shell.DuplicateTabCommand.Execute(null);
        Assert.True(shell.IsVideoAway);
        await shell.OpenCommand.ExecuteAsync(row); // ほかのタブで流している動画
        Assert.Same(tab, shell.ActiveTab);
        Assert.Single(factory.Created);

        shell.NextTabCommand.Execute(null);
        shell.CloseTabCommand.Execute(tab);
        Assert.Null(shell.Player);
        Assert.Single(shell.ScreenTabs);

        // 今のタブを閉じても、動画は次のタブに残らない
        await shell.OpenCommand.ExecuteAsync(row);
        shell.NewTabCommand.Execute(null);
        shell.PreviousTabCommand.Execute(null);
        Assert.True(shell.IsVideoOpen);
        shell.CloseTabCommand.Execute(null);
        Assert.Equal((null, false), (shell.Player, shell.IsVideoOpen));
    }

    /// <summary>ファイルの確かめを待たずに開き始め、あとからファイルがないと分かったら、閉じて理由を出す（混んでいる HDD では、確かめるだけで数秒かかる）。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingVideo_ClosesWithTheReason_EvenIfItIsKnownLate(bool isLate) => UiThread.Run(async () =>
    {
        var (_, shell, factory) = DemoShell(new FakeFactory(), checkPatience: isLate ? TimeSpan.Zero : TimeSpan.FromSeconds(30));
        var row = Row(shell, "夜明けの記録");
        await shell.OpenCommand.ExecuteAsync(row);
        Assert.NotNull(shell.Player); // あれば、どちらでも開く
        await Task.Delay(300);
        Assert.NotNull(shell.Player);
        shell.ClosePlayerCommand.Execute(null);

        File.Delete(Directory.EnumerateFiles(_temp.Combine("E"), Path.GetFileName(row.Work.SourcePath), SearchOption.AllDirectories).Single());
        await shell.OpenCommand.ExecuteAsync(row);
        await WaitUntil(() => shell.Player is null && shell.StatusText.Contains("再生できません", StringComparison.Ordinal), "理由");
        Assert.Contains(row.Title, shell.StatusText);
        Assert.Equal(isLate ? 2 : 1, factory.Created.Count);
        Assert.True(factory.Created.All(p => p.IsDisposed));
    });

    /// <summary>続きからは、近くのすぐ出せるコマから始める（正確な位置のコマを作るより早く映る）。</summary>
    [Fact]
    public async Task ResumingAVideo_StartsNearTheSavedPosition()
    {
        var (library, shell, factory) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空の動画作品");
        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Equal((0, false), (factory.Created[^1].Fake.LoadedStart, factory.Created[^1].Fake.IsNear)); // まだ見ていない
        shell.ClosePlayerCommand.Execute(null);
        await shell.WhenProgressSaved();
        library.SaveProgress(row.Work, 0, 30_000);
        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Equal((30, true), (factory.Created[^1].Fake.LoadedStart, factory.Created[^1].Fake.IsNear));
        shell.ClosePlayerCommand.Execute(null);
    }

    /// <summary>最初のコマが出て、今の動画の先読みが足りてから、一覧の次の動画の始まりを読んでおく。</summary>
    [Fact]
    public async Task NextVideo_IsReadAhead_OnlyAfterTheCurrentOneHasEnough()
    {
        var warmed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (_, shell, factory) = DemoShell(new FakeFactory(), warm: warmed.Enqueue);
        var videos = shell.Works.Where(w => w.Work.Kind == MediaKind.Video).ToList();
        var (now, next) = videos.Zip(videos.Skip(1)).First(p => p.First.Work.Unit == WorkUnit.File && p.Second.Work.Unit == WorkUnit.File);
        await shell.OpenCommand.ExecuteAsync(now);
        var fake = factory.Created.Single().Fake;
        fake.ReadAhead = 3;
        fake.Loaded();
        fake.ShowFirstFrame();
        await Task.Delay(700);
        Assert.Empty(warmed);
        fake.ReadAhead = 60;
        await WaitUntil(() => !warmed.IsEmpty, "次の動画");
        Assert.Equal(Path.GetFileName(next.Work.SourcePath), Path.GetFileName(Assert.Single(warmed)));
        shell.ClosePlayerCommand.Execute(null);
    }

    /// <summary>読み込めている所と、途中で読み込みを待っていることが、画面に届く。次の曲・動画へ移ると消える。</summary>
    [Fact]
    public void Player_ShowsTheLoadedPart_AndWaiting()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", [new PlaylistItem("a.mp4", "a"), new PlaylistItem("b.mp4", "b")], isVideo: true);
        Assert.Equal((true, 0), (player.IsWaiting, player.LoadedRanges.Count));
        fake.Loaded();
        fake.SetLoaded([new(0, 12)], isBuffering: false);
        Assert.Equal((false, new LoadedRange(0, 12)), (player.IsWaiting, Assert.Single(player.LoadedRanges)));
        fake.SetLoaded([new(0, 12)], isBuffering: true);
        Assert.Equal((false, true), (player.IsLoading, player.IsWaiting));
        player.NextItem();
        Assert.Equal((true, 0), (player.IsLoading, player.LoadedRanges.Count));
    }

    /// <summary>動画を見ている間、元のファイルを読むサムネイルは、先読みに余裕ができるまで待つ（作ってあるものはすぐ出す）。</summary>
    [Fact]
    public async Task Thumbnails_LetThePlayingVideoReadFirst()
    {
        var (_, shell, factory) = DemoShell(new FakeFactory());
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空の動画作品"));
        var fake = factory.Created.Single().Fake;
        fake.ReadAhead = 3;
        var image = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, new byte[4], 4);
        image.Freeze();
        Assert.True(shell.IsWatchingVideo);
        Assert.Same(image, await shell.ReadThumbnailAsync(() => image, () => throw new InvalidOperationException("読まない")).WaitAsync(Timeout));

        var made = 0;
        var waiting = shell.ReadThumbnailAsync(() => null, () => { Interlocked.Increment(ref made); return image; });
        await Task.Delay(700);
        Assert.Equal(0, made);
        fake.ReadAhead = 60;
        Assert.Same(image, await waiting.WaitAsync(Timeout));
        shell.ClosePlayerCommand.Execute(null);
    }

    private static WorkRow Row(ShellViewModel shell, string title) => shell.Works.First(w => w.Title.Contains(title, StringComparison.Ordinal));

    /// <summary>音声の作品を開く（メニューが出るだけで再生しない）→「続きから再生」（fromStart なら「最初から再生」）。</summary>
    private static async Task<PlayerViewModel> PlayAudioAsync(ShellViewModel shell, WorkRow row, bool fromStart = false)
    {
        var before = shell.Player;
        await shell.OpenCommand.ExecuteAsync(row);
        var contents = Assert.IsType<WorkContentsViewModel>(shell.Contents);
        Assert.Same(before, shell.Player); // 開いただけでは再生しない
        (fromStart ? contents.PlayFromStartCommand : contents.ResumeCommand).Execute(null);
        await WaitUntil(() => shell.Player is not null && !ReferenceEquals(shell.Player, before), "再生");
        return shell.Player!;
    }

    [Fact]
    public async Task Audio_PlaysInTheMiniPlayer_AndResumesFromTheSavedTrackAndPosition()
    {
        var (library, shell, _) = DemoShell();
        var row = Row(shell, "架空の音声作品");

        var player = await PlayAudioAsync(shell, row);
        Assert.True(shell.IsMiniPlayerVisible);
        Assert.False(shell.IsVideoOpen);
        Assert.Equal(2, player.Items.Count);
        Assert.Equal("mp3 / 01 はじまり.mp3", player.ItemTitle); // フォルダーの中の曲を自然順に
        player.NextItem();
        await WaitUntil(() => !player.IsLoading, "2 曲目の読み込み");
        player.Seek(1.0);
        await WaitUntil(() => Math.Abs(player.Position - 1.0) < 0.3, "1 秒へのシーク");

        shell.ClosePlayerCommand.Execute(null);
        await shell.WhenProgressSaved();
        Assert.Null(shell.Player);
        Assert.Same(row, shell.SelectedItem);
        var progress = library.GetProgress(row.Work)!;
        Assert.Equal(1, progress.Page);
        Assert.InRange(progress.PositionMs!.Value, 700, 1600);

        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Null(shell.Player); // 開いただけでは再生しない
        Assert.Equal("02 おわり.mp3（2 曲目）の " + PlayerViewModel.Clock(progress.PositionMs.Value / 1000.0) + " から", shell.Contents!.ResumeText);
        shell.Contents.ResumeCommand.Execute(null);
        await WaitUntil(() => shell.Player is not null && shell.StatusText.Contains("続きから", StringComparison.Ordinal), "続きから再生"); // 知らせは、プレイヤーを出したあとに替わる
        Assert.Equal(1, shell.Player!.Index);
        Assert.Contains("続きから", shell.StatusText);

        // 最初から再生
        shell.Contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => shell.Player is { Index: 0 }, "最初から再生");
        Assert.Equal(0, shell.Player!.Index);
        shell.ClosePlayerCommand.Execute(null);
    }

    [Fact]
    public async Task Audio_PrefersMp3OverTheSameTrackInWav_AndShowsTheWork()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空の音声作品");

        var player = await PlayAudioAsync(shell, row);
        Assert.Null(shell.Contents!.ResumeText); // 初めてなら「再生」だけ
        Assert.Equal(["mp3 / 01 はじまり.mp3", "mp3 / 02 おわり.mp3"], player.Items.Select(i => i.Title)); // wav/ の同じ曲は流さない
        Assert.Same(row, player.Work); // ミニプレイヤーのサムネイル
        shell.ClosePlayerCommand.Execute(null);
    }

    [Fact]
    public async Task AudioZip_IsOneAudioWorkNamedAfterItsFolder_AndPlaysTheMp3TracksInside()
    {
        var (library, shell, _) = DemoShell();
        var row = Row(shell, "架空のささやき"); // RJ00000004.zip（中の名前は Shift_JIS）
        Assert.Equal((MediaKind.Audio, WorkUnit.File), (row.Work.Kind, row.Work.Unit));
        Assert.Equal(ThumbnailMode.ZipFirstImage, row.Work.ThumbnailMode); // 中のイラスト
        Assert.Contains(row.Work.Facts, f => f.Value == "dlsite:RJ00000004"); // 番号は値として残る

        var player = await PlayAudioAsync(shell, row);
        Assert.True(shell.IsMiniPlayerVisible);
        // 作品名のフォルダーは省く。wav は流さない。同じ曲の別版（SEなし）は流さず、最初のフォルダー（SEあり）だけ
        Assert.Equal(["SEあり / mp3 / 01 おはよう.mp3", "SEあり / mp3 / 02 おやすみ.mp3"], player.Items.Select(i => i.Title));
        Assert.Equal(["SEあり / mp3", "SEあり / mp3"], player.Items.Select(i => i.Group));
        Assert.Equal("01 おはよう.mp3", player.Items[0].Name);
        await WaitUntil(() => !player.IsLoading && player.Duration > 2, "ZIP の中の 1 曲目");
        Assert.Null(player.Error);
        player.NextItem();
        await WaitUntil(() => !player.IsLoading && player.Duration > 2 && player.Index == 1, "ZIP の中の 2 曲目");
        Assert.Null(player.Error);
        shell.ClosePlayerCommand.Execute(null);
        await shell.WhenProgressSaved();
        Assert.Equal(1, library.GetProgress(row.Work)!.Page);
    }

    // ---- 作品の中身の画面 ----

    [Fact]
    public async Task Contents_ShowTheFoldersInsideTheZip_AndPlayOnlyTheChosenFolder()
    {
        var (library, shell, _) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空のささやき");
        Assert.True(row.HasContents);
        Assert.False(Row(shell, "架空アニメ - 01").HasContents);

        await shell.ShowContentsCommand.ExecuteAsync(row);

        var contents = Assert.IsType<WorkContentsViewModel>(shell.Contents);
        Assert.True(shell.IsContentsOpen);
        // フォルダーが先、自然順。作品名のフォルダーは省く
        Assert.Equal(["SEあり", "SEなし", "イラスト", "台本.txt"], contents.Roots.Select(n => n.Name));
        var withSe = contents.Roots[0];
        Assert.Equal(["mp3", "wav"], withSe.Children.Select(n => n.Name));
        Assert.Equal("4 曲", withSe.Detail);
        Assert.True(withSe.CanPlayFolder);
        Assert.False(contents.Roots[2].CanPlayFolder); // イラストだけのフォルダー
        Assert.True(withSe.Children[0].IsExpanded); // 曲のあるフォルダーは開いておく

        // SEなし の曲を選ぶと、SEなし の曲だけを流す（SEあり と混ぜない）
        var withoutSe = contents.Roots[1].Children[0].Children[0];
        await contents.ActivateCommand.ExecuteAsync(withoutSe);
        await WaitUntil(() => shell.Player is not null, "再生");
        Assert.Equal(["SEなし / mp3 / 01 おはよう.mp3"], shell.Player!.Items.Select(i => i.Title));
        await WaitUntil(() => withoutSe.IsCurrent, "流している曲の印"); // テストでは、再生が始まってから印が付くまでの間が見える
        Assert.True(shell.IsContentsOpen); // 再生しても中身の画面は開いたまま

        // フォルダーを再生: SEあり の mp3 だけ（wav の同じ曲は流さない）。曲が変わると印も移る
        contents.PlayFolderCommand.Execute(withSe);
        await WaitUntil(() => shell.Player?.Items.Count == 2, "フォルダーの再生");
        Assert.Equal(["SEあり / mp3 / 01 おはよう.mp3", "SEあり / mp3 / 02 おやすみ.mp3"], shell.Player!.Items.Select(i => i.Title));
        shell.Player.NextItem();
        Assert.True(withSe.Children[0].Children[1].IsCurrent);
        Assert.False(withSe.Children[0].Children[0].IsCurrent);

        // 続きからは作品の既定の一覧での番号で保存する（2 曲目 = 既定でも 2 曲目）
        shell.ClosePlayerCommand.Execute(null);
        await shell.WhenProgressSaved();
        Assert.Equal(1, library.GetProgress(row.Work)!.Page);
        Assert.All(contents.AllNodes, n => Assert.False(n.IsCurrent));

        shell.CloseContentsCommand.Execute(null);
        Assert.False(shell.IsContentsOpen);
    }

    [Fact]
    public async Task Contents_PlayingAWavOnlyTrack_DoesNotOverwriteTheResumePoint()
    {
        var (library, shell, _) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空のささやき");
        library.SaveProgress(row.Work, 2, 5_000);
        await shell.ShowContentsCommand.ExecuteAsync(row);
        var wav = shell.Contents!.Roots[0].Children[1].Children[0]; // SEあり/wav/01（既定の一覧にない）

        await shell.Contents.ActivateCommand.ExecuteAsync(wav);
        await WaitUntil(() => shell.Player is not null, "再生");
        Assert.Equal(["SEあり / wav / 01 おはよう.wav", "SEあり / wav / 02 おやすみ.wav"], shell.Player!.Items.Select(i => i.Title));
        shell.ClosePlayerCommand.Execute(null);
        await shell.WhenProgressSaved();

        var progress = library.GetProgress(row.Work)!;
        Assert.Equal((2, 5_000L), (progress.Page, progress.PositionMs)); // 続きからはそのまま
    }

    [Fact]
    public async Task Contents_PreviewImagesAndShiftJisTextInsideTheZip_WithoutExtracting()
    {
        var (library, shell, _) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空のささやき");
        var zip = library.FullPathOf(row.Work, library.GetRoots())!;
        var before = File.ReadAllBytes(zip);
        // index.db（曲の長さを覚える）は、開いたときにできる
        int Files() => Directory.GetFileSystemEntries(_temp.Path, "*", SearchOption.AllDirectories).Count(f => !Path.GetFileName(f).StartsWith("index.db", StringComparison.Ordinal));
        var files = Files();
        await shell.ShowContentsCommand.ExecuteAsync(row);
        var contents = shell.Contents!;

        await contents.SelectAsync(contents.Roots[3]); // 台本.txt（Shift_JIS）
        Assert.StartsWith("デモ用の架空の台本です。", contents.First.Text);
        Assert.Equal("台本.txt", contents.First.Title);

        var gallery = Assert.Single(contents.Roots[2].Children); // イラスト/ の画像はサムネイルの並び 1 行
        Assert.True(gallery.IsGallery);
        Assert.Equal("1 個", contents.Roots[2].Detail);
        await contents.LoadThumbnailsCommand.ExecuteAsync(gallery);
        Assert.NotNull(gallery.Images[0].Thumbnail);
        await contents.SelectAsync(gallery.Images[0]); // 表紙.png
        Assert.Equal((PaneKind.Image, "表紙.png", ""), (contents.First.Kind, contents.First.Title, contents.First.Text));
        Assert.NotNull(contents.First.Image);
        Assert.Null(shell.Player); // 画像・テキストを選んでも再生しない

        Assert.Equal(before, File.ReadAllBytes(zip));
        // 展開したファイルがない（DB の WAL 等は増えうるので、データの場所以外を数える）
        Assert.Equal(files, Files());
    }

    [Fact]
    public async Task Contents_FilesThatCannotBeShown_SayWhy()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空のささやき");
        ContentEntry Entry(string path) => new(path, 3, Path.Combine(_temp.Path, path));
        var contents = new WorkContentsViewModel(row, [Entry("01.lrc"), Entry("02.pdf"), Entry("03.txt")], (_, _) => [0x61, 0x62, 0x63]);
        var (lrc, pdf, txt) = (contents.Roots[0], contents.Roots[1], contents.Roots[2]);

        await contents.SelectAsync(lrc); // 歌詞はテキストとして見せる
        Assert.Equal("abc", contents.First.Text);
        await contents.SelectAsync(pdf); // 開けないファイルは、黒い画面を出さずにわけを書く
        Assert.Equal((PaneKind.Note, "02.pdf"), (contents.First.Kind, contents.First.Title));
        Assert.NotEqual("", contents.First.Note);
        await contents.ActivateCommand.ExecuteAsync(txt);
        Assert.True(contents.First.IsText);
    }

    [Theory]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, 0xE3, 0x81, 0x82 }, "あ")] // UTF-8（BOM）
    [InlineData(new byte[] { 0xE3, 0x81, 0x82 }, "あ")] // UTF-8
    [InlineData(new byte[] { 0x82, 0xA0 }, "あ")] // Shift_JIS
    [InlineData(new byte[] { 0xFF, 0xFE, 0x42, 0x30 }, "あ")] // UTF-16
    public void Contents_DecodeText(byte[] bytes, string expected) =>
        Assert.Equal(expected, WorkContentsViewModel.DecodeText(bytes));

    [Fact]
    public async Task Contents_OfAFolderWork_ListTheScannedFiles()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        await shell.ShowContentsCommand.ExecuteAsync(Row(shell, "架空の音声作品"));

        var contents = shell.Contents!;
        Assert.Contains(contents.Roots, n => n.Name == "mp3" && n.IsFolder);
        Assert.Contains(contents.Roots, n => n.Name == "wav" && n.IsFolder);
    }

    [Fact]
    public async Task AudioScreen_OpensWithoutPlaying_LeavesThePlayBarWhenClosed_AndOpensAgain()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        var whisper = Row(shell, "架空のささやき");

        // 開くと音声の画面が出る（まだ再生しない）。再生せずに戻ると、何も残らない
        await shell.OpenCommand.ExecuteAsync(whisper);
        Assert.True(shell.IsSheetExpanded);
        Assert.True(shell.IsContentsOpen);
        Assert.Null(shell.Player);
        shell.CloseContentsCommand.Execute(null);
        Assert.False(shell.IsContentsOpen || shell.ShowMiniPlayerBar);

        // 再生してから戻ると再生バーが出て、絵か作品名を押すと同じ中身がまた出る。出している間は、その画面の操作の段を使う
        var player = await PlayAudioAsync(shell, whisper);
        var contents = shell.Contents;
        shell.CloseContentsCommand.Execute(null);
        Assert.False(shell.IsContentsOpen);
        Assert.True(shell.ShowMiniPlayerBar);
        Assert.Same(player, shell.Player); // 再生は続く
        await shell.ToggleContentsCommand.ExecuteAsync(null);
        Assert.True(shell.IsContentsOpen);
        Assert.False(shell.ShowMiniPlayerBar);
        Assert.Same(contents, shell.Contents);

        // 別の作品のメニューを開いてしまうと、次に広げたときは再生中の作品の中身
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空の音声作品"));
        Assert.Equal("架空の音声作品", shell.Contents!.Work.Title);
        Assert.Same(player, shell.Player); // メニューを開いただけでは止めない
        shell.CloseContentsCommand.Execute(null);
        Assert.Null(shell.Contents);
        await shell.ToggleContentsCommand.ExecuteAsync(null);
        Assert.True(shell.IsContentsOpen);
        Assert.Same(whisper, shell.Contents!.Work);
        shell.ClosePlayerCommand.Execute(null);
    }

    [Theory]
    [InlineData(new[] { @"SEあり\01 a.mp3", @"SEあり\02 b.mp3", @"SEなし\01 a.mp3", @"SEなし\02 b.mp3" }, new[] { 0, 1 })] // 別版は最初だけ
    [InlineData(new[] { @"本編\01 a.mp3", @"おまけ\01 c.mp3" }, new[] { 0, 1 })] // 曲が違えば両方
    [InlineData(new[] { @"SEあり\01 a.mp3", @"SEなし\01 a.mp3", @"おまけ\99 z.mp3" }, new[] { 0, 2 })]
    [InlineData(new[] { @"01 a.mp3", @"SEなし\01 a.mp3" }, new[] { 0, 1 })] // 直下の曲が先なら分けない
    [InlineData(new[] { @"01 a.mp3", @"02 b.mp3" }, new[] { 0, 1 })]
    public void FirstVariant_KeepsOnlyTheFirstVersionFolder(string[] paths, int[] expected) =>
        Assert.Equal(expected, PlaylistOrder.FirstVariant(paths));

    [Theory]
    [InlineData(new[] { @"SEあり\01 a.mp3", @"SEなし\01 a.mp3", @"おまけ\99 z.mp3" }, "SEなし", new[] { 1, 2 })] // 選んだ版とおまけ
    [InlineData(new[] { @"SEあり\01 a.mp3", @"SEなし\01 a.mp3" }, "sEなし", new[] { 1 })] // 大文字小文字を問わない
    [InlineData(new[] { @"SEあり\01 a.mp3", @"SEなし\01 a.mp3" }, "消えた版", new[] { 0 })] // 今はない版なら最初
    [InlineData(new[] { @"本編\01 a.mp3", @"おまけ\01 c.mp3" }, "おまけ", new[] { 0, 1 })] // 別版でなければそのまま
    public void FirstVariant_KeepsThePreferredVersionFolder(string[] paths, string preferred, int[] expected) =>
        Assert.Equal(expected, PlaylistOrder.FirstVariant(paths, preferred));

    [Fact]
    public void VariantFolders_ListsTheFoldersWithTheSameTracks()
    {
        Assert.Equal(["SEあり", "SEなし"], PlaylistOrder.VariantFolders([@"SEあり\01 a.mp3", @"SEなし\01 a.mp3", @"おまけ\99 z.mp3"]));
        Assert.Empty(PlaylistOrder.VariantFolders([@"本編\01 a.mp3", @"おまけ\01 c.mp3"]));
        Assert.Empty(PlaylistOrder.VariantFolders([@"01 a.mp3", @"SEなし\01 a.mp3"]));
    }

    [Fact]
    public async Task Contents_DefaultVariant_IsRememberedPerWork_AndPlayedByResume()
    {
        var (library, shell, _) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空のささやき");
        await shell.ShowContentsCommand.ExecuteAsync(row);
        var contents = shell.Contents!;
        var (withSe, withoutSe, art) = (contents.Roots[0], contents.Roots[1], contents.Roots[2]);
        Assert.Equal(["SEあり", "SEなし"], contents.Variants);
        Assert.True(withSe.IsDefaultVariant); // 選ぶまでは最初のフォルダー
        Assert.False(withSe.CanMakeDefaultVariant);
        Assert.True(withoutSe.CanMakeDefaultVariant);
        Assert.False(art.IsVariant);

        contents.SetDefaultVariantCommand.Execute(withoutSe);
        Assert.True(withoutSe.IsDefaultVariant);
        Assert.False(withSe.IsDefaultVariant);
        contents.PlayFromStartCommand.Execute(null);
        await WaitUntil(() => shell.Player is not null, "再生");
        Assert.Equal(["SEなし / mp3 / 01 おはよう.mp3"], shell.Player!.Items.Select(i => i.Title));
        shell.ClosePlayerCommand.Execute(null);
        Assert.Equal("SEなし", library.GetPreferredVariant(row.Work));
        library.SetBothSides(row.Work, true); // 同じ行の別の設定は、互いに消さない
        Assert.Equal((true, "SEなし"), (library.GetBothSides(row.Work), library.GetPreferredVariant(row.Work)));

        // 開き直しても覚えている
        shell.CloseContentsCommand.Execute(null);
        await shell.ShowContentsCommand.ExecuteAsync(row);
        Assert.True(shell.Contents!.Roots[1].IsDefaultVariant);
        shell.CloseContentsCommand.Execute(null);
    }

    [Fact]
    public async Task BrowserWork_PlaysTheTopVideosThenDataVideosThenVoices_AndOpensTheHtmlOnlyWhenAsked()
    {
        var opener = new RecordingOpener();
        var (_, shell, _) = DemoShell(new FakeFactory(), opener);
        var row = Row(shell, "架空の夏休み");
        Assert.True(row.IsBrowserWork);
        Assert.False(Row(shell, "架空の音声作品").IsBrowserWork);

        await shell.OpenCommand.ExecuteAsync(row);

        Assert.True(shell.IsVideoOpen);
        Assert.Equal(["A_教室.mkv", "data / video / A_1a.mkv", "data / voice / A_01.mp3", "data / voice / A_02.mp3"], shell.Player!.Items.Select(i => i.Title));
        Assert.Empty(opener.Opened); // 再生では HTML を開かない
        shell.ClosePlayerCommand.Execute(null);

        shell.OpenInBrowserCommand.Execute(row);
        Assert.EndsWith(@"架空の夏休み\架空の夏休み.html", Assert.Single(opener.Opened));
    }

    [Theory]
    [InlineData(new[] { @"w\mp3\01 a.mp3", @"w\wav\01 a.wav", @"w\wav\02 b.wav" }, new[] { @"w\mp3\01 a.mp3", @"w\wav\02 b.wav" })]
    [InlineData(new[] { @"w\【WAV】\01.wav", @"w\【MP3】\01.mp3" }, new[] { @"w\【MP3】\01.mp3" })]
    [InlineData(new[] { @"w\01.wav", @"w\01.mp3", @"w\01.flac" }, new[] { @"w\01.mp3" })]
    [InlineData(new[] { @"w\本編\01.wav", @"w\おまけ\01.mp3" }, new[] { @"w\本編\01.wav", @"w\おまけ\01.mp3" })] // 別の曲
    [InlineData(new[] { @"w\wav\01.wav", @"w\flac\01.flac" }, new[] { @"w\wav\01.wav" })] // mp3 がなければ最初のもの
    public void PreferMp3_KeepsOneFormatPerTrack(string[] paths, string[] expected) =>
        Assert.Equal(expected, PlaylistOrder.PreferMp3(paths));

    [Fact]
    public async Task ActionBar_OnTheVideo_ActsOnThePlayingWork_AndStaysOpen()
    {
        var (library, shell, _) = DemoShell(new FakeFactory());
        var row = Row(shell, "架空アニメ - 01");
        await shell.OpenCommand.ExecuteAsync(row);
        Assert.True(shell.IsVideoOpen);
        Assert.Equal(row.Work.Id, shell.ActionWork!.Work.Id);
        var player = shell.Player;

        await shell.WorkActionCommand.ExecuteAsync("favorite");
        Assert.True(library.ListWorks().Single(w => w.Id == row.Work.Id).IsFavorite);
        Assert.True(shell.IsVideoOpen);

        // 2026-11-08: 名前の入力をキャンセルしたら、再生は止めない（名前を聞く前に閉じない）
        await shell.WorkActionCommand.ExecuteAsync("rename");
        Assert.True(shell.IsVideoOpen);
        Assert.Same(player, shell.Player);
    }

    /// <summary>2026-11-08 ユーザー指摘「シークバーが押しづらい」: ドラッグの間はつまみを再生の位置で引き戻さず、離した位置へ移る。</summary>
    [Fact]
    public void SeekBar_WhileDragging_IsNotPulledBackByPlayback_AndSeeksToTheReleasedPosition()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(1), isVideo: true);
        fake.Loaded();
        fake.SetPosition(5);

        player.BeginScrub();
        player.SeekPosition = 30;
        fake.SetPosition(6); // 再生の知らせがドラッグの途中で届く
        Assert.Equal(30, player.SeekPosition);
        Assert.Contains("0:30", player.TimeText, StringComparison.Ordinal); // 時間もつまみの位置を出す

        player.SeekPosition = 40;
        player.EndScrub();
        Assert.Equal(40, fake.SeekedTo);
        Assert.Equal(40, player.SeekPosition);

        fake.SetPosition(41); // 離したあとはまた再生に合わせて動く
        Assert.Equal(41, player.SeekPosition);
    }

    /// <summary>2026-11-08 ユーザー希望「動画上でスクロールしたら動画が進んだり戻ったりしてほしい」。</summary>
    [Fact]
    public void Wheel_SeeksByTenSeconds_CountsQuickNotches_AndStopsBeforeTheEnd()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(2), isVideo: true);
        fake.Loaded(); // 60 秒
        fake.SetPosition(20);

        player.SeekByWheel(1);
        Assert.Equal(30, fake.SeekedTo);

        fake.SetPosition(20); // シークの結果がまだ届いていない
        player.SeekByWheel(1);
        Assert.Equal(40, fake.SeekedTo); // 目盛りを失わない

        player.SeekByWheel(-3);
        Assert.Equal(10, fake.SeekedTo);
        player.SeekByWheel(-3);
        Assert.Equal(0, fake.SeekedTo); // 先頭で止まる

        player.SeekByWheel(100);
        Assert.Equal(59, fake.SeekedTo); // 回しすぎて次の話へ移らない
        Assert.Equal(0, player.Index);
        player.SeekByWheel(1);
        Assert.Equal(59, fake.SeekedTo);
    }

    /// <summary>「10 秒進む・戻る」を続けて押しても、押した回数だけ動く（前は、シークが終わる前の分が数えられなかった）。</summary>
    [Fact]
    public void StepButtons_CountQuickPresses()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(2), isVideo: false);
        fake.Loaded(); // 60 秒
        fake.SetPosition(20);
        player.SeekForwardCommand.Execute(null);
        fake.SetPosition(20.1); // シークの結果がまだ届いていない
        player.SeekForwardCommand.Execute(null);
        player.SeekForwardCommand.Execute(null);
        Assert.Equal(50, fake.SeekedTo);
        player.SeekBackwardCommand.Execute(null);
        Assert.Equal(40, fake.SeekedTo);

        player.Seek(10); // 自分で動かしたら、そこから数える
        fake.SetPosition(10);
        player.SeekForwardCommand.Execute(null);
        Assert.Equal(20, fake.SeekedTo);
    }

    /// <summary>操作の段の右の端は、お気に入り・情報・削除・「…」だけ。ほかの操作（名前の変更も）は「…」の中にある。</summary>
    private void ActionBar_ShowsFourButtons_AndTheRestIsInTheMoreMenu()
    {
        UiThread.Run(() =>
        {
            var bar = new MediaShelf.App.Views.WorkActions();
            var main = (System.Windows.Controls.StackPanel)bar.FindName("MainActions");
            var buttons = main.Children.OfType<System.Windows.Controls.Button>().ToList();
            Assert.Equal(["favorite", null, "delete", null], buttons.Select(b => b.CommandParameter as string));
            Assert.Equal(["詳細", "削除", "その他"], buttons.Skip(1).Select(System.Windows.Automation.AutomationProperties.GetName));
            Assert.All(buttons, b => Assert.False(b.IsEnabled)); // 作品を見ていないときは、消さずに淡色で残す

            var items = buttons[3].ContextMenu!.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
            foreach (var header in new[] { "情報", "年齢区分", "入れる先" })
                Assert.Contains(items, i => (i.Header as string) == header);
            foreach (var action in new[] { "rename", "tags", "prompt", "reveal", "external", "contents", "browser", "exe", "return", "copy-path", "copy-title", "exclude" })
                Assert.Contains(items, i => (i.CommandParameter as string) == action);
            return Task.CompletedTask;
        });
    }

    /// <summary>ブラウザは WPF の部品より前に描かれるので、動画などを重ねている間は隠し、閉じたら戻す。並べて表示では隠さない（2026-12-17）。</summary>
    private void Browser_IsHidden_WhileAVideoCoversIt() => UiThread.Run(async () =>
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var host = (System.Windows.DependencyObject)view.FindPart("CollectHost")!;
        Assert.False(MediaShelf.App.Collect.BrowserFrame.GetIsCovered(host));

        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空アニメ - 01"));
        Assert.True(shell.IsVideoOpen);
        Assert.True(MediaShelf.App.Collect.BrowserFrame.GetIsCovered(host));

        shell.ClosePlayerCommand.Execute(null);
        UiThread.Layout(view, 1280, 800); // 戻すのは、次の動画が開かないと分かってから
        Assert.False(MediaShelf.App.Collect.BrowserFrame.GetIsCovered(host));
    });

    /// <summary>操作の段は、広いと 1 段。狭いと位置のスライダーを上に分け、もっと狭いと作品の操作を下に分ける。送りは左の端・作品の操作は右の端から動かない。</summary>
    [Theory]
    [InlineData(1000, 1)]
    [InlineData(640, 2)]
    [InlineData(440, 3)]
    [InlineData(380, 4)]
    public void TransportPanel_FoldsWithoutMovingTheEnds(double width, int rows)
    {
        UiThread.Run(() =>
        {
            var parts = new[] { 250d, 10, 180, 150 }.Select(w => new System.Windows.Controls.Border { MinWidth = w, Height = 40 }).ToList();
            var panel = new MediaShelf.App.Views.TransportPanel();
            parts.ForEach(p => panel.Children.Add(p));
            panel.Measure(new System.Windows.Size(width, double.PositiveInfinity));
            panel.Arrange(new System.Windows.Rect(panel.DesiredSize));
            System.Windows.Rect At(int i) => System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(parts[i]);

            Assert.Equal((rows * 40) + ((rows - 1) * 4), panel.DesiredSize.Height);
            Assert.Equal(0, At(0).Left);
            Assert.Equal(width, At(3).Right);
            var pairs = new[] { (0, 1), (0, 2), (0, 3), (1, 2), (1, 3), (2, 3) };
            Assert.All(pairs, p => // どれも重ならない
            {
                var both = System.Windows.Rect.Intersect(At(p.Item1), At(p.Item2));
                Assert.True(both.IsEmpty || both.Width * both.Height == 0, $"{p} が重なる");
            });
            Assert.Equal(rows == 1 ? width - 250 - 180 - 150 - (14 * 3) : width, At(1).Width);

            parts[1].Visibility = System.Windows.Visibility.Collapsed; // 1 ページだけの本: スライダーの段をなくす
            panel.Measure(new System.Windows.Size(1000, double.PositiveInfinity));
            panel.Arrange(new System.Windows.Rect(panel.DesiredSize));
            Assert.Equal((0, 1000), (At(0).Left, At(3).Right));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void SeekBar_DraggingWithoutMoving_StaysAtThePlayingPosition()
    {
        var fake = new FakePlayer();
        using var player = new PlayerViewModel(fake, "作品", Tracks(1), isVideo: true);
        fake.Loaded();
        fake.SetPosition(12);

        player.BeginScrub();
        player.EndScrub();

        Assert.Equal(12, player.SeekPosition);
    }

    // ---- 動画だけ（v0.27.0。並べて表示は v0.35.0 で外した）----

    [Fact]
    public async Task Video_OpensOverTheList_WithTheMediaListInTheSidebar_AndEscCloses()
    {
        var (_, shell, factory) = DemoShell(new FakeFactory());
        var first = Row(shell, "架空アニメ - 01");

        await shell.OpenItemCommand.ExecuteAsync(first);
        var player = shell.Player!;
        Assert.False(factory.Created.Single().IsPaused);
        Assert.True(shell.IsVideoFull);
        Assert.False(shell.ShowDetailPane);
        Assert.True(shell.IsMediaListVisible);
        Assert.False(shell.IsNavVisible);
        Assert.Contains(first, shell.ViewerItems);
        Assert.Contains(shell.ViewerItems, r => r.Title.Contains("架空のまんが", StringComparison.Ordinal));
        Assert.Same(first, shell.ViewerCurrent);
        Assert.Same(first, shell.ActionWork);

        // 再生中の同じ動画をもう一度開いても読み直さない
        await shell.OpenItemCommand.ExecuteAsync(first);
        Assert.Same(player, shell.Player);
        Assert.Single(factory.Created);

        // Esc（一覧に戻る）: 再生をやめ、再生していた作品を選ぶ
        shell.ClosePlayerCommand.Execute(null);
        Assert.Null(shell.Player);
        Assert.True(factory.Created[0].IsDisposed);
        Assert.Same(first, shell.SelectedItem);
        Assert.True(shell.IsNavVisible);
    }

    [Fact]
    public async Task VideoOnly_SidebarList_SwitchesBetweenVideosAndTheViewer()
    {
        var (_, shell, factory) = DemoShell(new FakeFactory());
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空アニメ - 01"));
        Assert.True(shell.IsVideoFull);
        Assert.True(shell.IsMediaListVisible);

        // サイドバーで別の動画: 動画だけのまま切り替える
        shell.ViewerCurrent = Row(shell, "架空アニメ - 02");
        await WaitUntil(() => shell.Player?.Title.Contains("02") == true, "次の動画");
        Assert.True(shell.IsVideoFull);
        Assert.True(factory.Created[0].IsDisposed);

        // サイドバーでマンガ: 再生をやめてビューアだけで開く
        var manga = Row(shell, "架空のまんが 第1巻");
        var said = new System.Collections.Concurrent.ConcurrentQueue<string>(); // 次の知らせで上書きされても気づけるように、残しておく
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(shell.StatusText))
                said.Enqueue(shell.StatusText);
        };
        shell.ViewerCurrent = manga;
        // Viewer が入ったあとも左の一覧を揃えているので、開き終えた知らせまで待つ（ここでは続きが別のスレッドで動く）
        try
        {
            await WaitUntil(() => said.Any(s => s.StartsWith($"「{manga.Title}」", StringComparison.Ordinal) && s.Contains("開きました", StringComparison.Ordinal)), "ビューア");
        }
        catch (TimeoutException)
        {
            Assert.Fail($"開き終えた知らせが来ない: {string.Join(" / ", said)}（Viewer {(shell.Viewer is null ? "なし" : "あり")}、再生 {(shell.Player is null ? "なし" : "あり")}）");
        }
        Assert.Null(shell.Player);
        Assert.True(shell.IsViewerFull);
        Assert.Contains(shell.ViewerItems, r => r.Title.Contains("架空アニメ", StringComparison.Ordinal)); // 動画も一覧に出す
        shell.CloseViewerCommand.Execute(null);
        Assert.True(shell.IsNavVisible);
    }

    /// <summary>
    /// 2026-11-22 ギャラリーと並べる: 左のギャラリーの右クリックの「中身を表示」は、ビューアの帯と同じく見ているビューアを閉じてから出す。
    /// 並べていないときに作品を開いて出す音声のメニュー（下の OpeningAnother_StopsThePreviousPlayback）では、今の再生を止めない。
    /// </summary>
    [Fact]
    public async Task Split_ShowContentsFromTheGallery_ClosesTheViewerFirst()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のまんが 第1巻"));
        Assert.NotNull(shell.Viewer);
        shell.SplitWithGallery = true;
        shell.SetGalleryActive(true);

        await shell.ShowListContentsCommand.ExecuteAsync(Row(shell, "架空の音声作品"));

        Assert.Null(shell.Viewer);
        Assert.False(shell.IsSplitShown);
        Assert.IsType<WorkContentsViewModel>(shell.Contents);
        Assert.True(shell.IsSheetExpanded);
    }

    [Fact]
    public async Task OpeningAnother_StopsThePreviousPlayback()
    {
        var (_, shell, factory) = DemoShell(new FakeFactory());
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空アニメ - 01"));
        var video = shell.Player!;
        Assert.True(shell.IsVideoOpen);

        await PlayAudioAsync(shell, Row(shell, "架空の音声作品"));

        Assert.NotSame(video, shell.Player);
        Assert.True(factory.Created[0].IsDisposed); // 二重再生しない
        Assert.Single(factory.Created, p => !p.IsDisposed);
        Assert.True(shell.IsMiniPlayerVisible);
        Assert.False(shell.IsVideoOpen);
        shell.ClosePlayerCommand.Execute(null);
        Assert.All(factory.Created, p => Assert.True(p.IsDisposed));
    }

    [Fact]
    public async Task Video_NextWork_OpensTheNextEpisodeInTheList()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空アニメ - 01"));
        var first = shell.Player!;

        first.NextWorkCommand.Execute(null);
        await WaitUntil(() => shell.Player is { } player && !ReferenceEquals(player, first), "次の話"); // 入れ替わる途中は、一度 null になる

        Assert.Equal("架空アニメ - 02.mkv", shell.Player!.Title);
        shell.ClosePlayerCommand.Execute(null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutoNextWork_PlaysTheNextWorkOnlyWhenTurnedOn(bool on)
    {
        var factory = new CountingFactory(new FakeFactory());
        var (_, shell, _) = DemoShell(factory);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        shell.AutoNextWork = false;
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空アニメ - 01"));
        var first = shell.Player!;
        Assert.False(first.AutoNextWork);
        // v0.65.0: 設定の「再生」カードをなくし、再生バーの「自動で次へ」で切り替える（画面全体の設定と同じ値）
        if (on)
            first.ToggleAutoNextWorkCommand.Execute(null);
        Assert.Equal(on, shell.AutoNextWork);
        Assert.Equal(on, new ViewSettingsStore(_temp.Combine("data", "settings.json")).Load().AutoNextWork);

        ((FakePlayer)factory.Created[^1].Inner).Finish();
        if (on)
        {
            await WaitUntil(() => shell.Player is { } player && !ReferenceEquals(player, first), "次の作品");
            Assert.Contains("架空アニメ - 02", shell.Player!.Title);
            Assert.False(((FakePlayer)factory.Created[^1].Inner).IsPaused);
            Assert.True(shell.Player.AutoNextWork); // 次の作品のバーも入のまま
        }
        else
        {
            await Task.Delay(200);
            Assert.Same(first, shell.Player);
            Assert.True(first.IsFinished);
        }
        shell.ClosePlayerCommand.Execute(null);
    }

    [Fact]
    public async Task BrokenVideo_ShowsTheReasonInThePlayer()
    {
        var (_, shell, _) = DemoShell();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "夜明けの記録")); // ダミーのバイト列

        await WaitUntil(() => shell.Player!.Error is not null, "理由");
        Assert.Contains("壊れて", shell.Player!.Error);
        shell.ClosePlayerCommand.Execute(null);
    }

    [Fact]
    public async Task PlaybackPartsMissing_ShowsTheReasonInsteadOfCrashing()
    {
        var (_, shell, _) = DemoShell(new FailingFactory());
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空アニメ - 01"));

        Assert.Null(shell.Player);
        Assert.Contains("libmpv-2.dll", shell.StatusText);
    }

    [Fact]
    public void Playable_OnlyVideoAndAudio()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        Assert.True(shell.CanPlay(Row(shell, "架空アニメ - 01").Work));
        Assert.True(shell.CanPlay(Row(shell, "架空の音声作品").Work));
        Assert.False(shell.CanPlay(Row(shell, "第1巻").Work));
        Assert.False(shell.CanPlay(shell.Works.First(w => w.Work.Kind == MediaKind.Game).Work));
    }

    // ---- 整理の画面の小さいビューア（v0.29.0） ----

    [Fact]
    public async Task HoverPreview_OnlyOnTheOrganizingPages_PhotosAndMangaCanBeTurned()
    {
        var (library, shell, _) = DemoShell(new FakeFactory());
        library.SetWorkAgeRating(Row(shell, "001").Work, AgeRating.R18);
        shell.Reload();
        var (photo, manga, audio) = (Row(shell, "001").Work, Row(shell, "架空のまんが 第1巻").Work, Row(shell, "架空の音声作品").Work);

        await shell.ShowHoverPreviewAsync(manga); // 「すべて」では出さない
        Assert.Null(shell.HoverPreview);

        // v0.79.0: 整理の画面はなくした。2026-11-15: 新着の整理でも出さない
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "新着の整理");
        Assert.False(shell.IsHoverPreviewPage);
        await shell.ShowHoverPreviewAsync(manga);
        Assert.Null(shell.HoverPreview);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "要確認");
        Assert.True(shell.IsHoverPreviewPage);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "要確認");
        await shell.ShowHoverPreviewAsync(manga);
        var preview = Assert.IsType<HoverPreviewViewModel>(shell.HoverPreview);
        Assert.True(preview.IsPages);
        Assert.False(preview.Viewer!.IsSpread); // 小さいので見開きにしない
        await preview.Viewer.LoadTask;
        Assert.NotNull(preview.Viewer.DisplayedPages[0].Image);
        preview.NextPageCommand.Execute(null);
        Assert.Equal(1, preview.Viewer.CurrentPage);
        Assert.Contains("ドキュメント", preview.Detail);

        await shell.ShowHoverPreviewAsync(photo);
        Assert.True(shell.HoverPreview!.IsPages);
        Assert.Equal(0, shell.HoverPreview.BlurRadius); // マウスを乗せて外す設定（既定）
        await shell.HoverPreview.Viewer!.LoadTask;
        Assert.NotNull(shell.HoverPreview.Viewer.DisplayedPages[0].Image);

        await shell.ShowHoverPreviewAsync(audio);
        Assert.True(shell.HoverPreview!.IsCard); // 音声はサムネイルだけ

        shell.RevealOnHover = false;
        await shell.ShowHoverPreviewAsync(photo);
        Assert.True(shell.HoverPreview!.BlurRadius > 0); // R18 はぼかしたまま

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "メディア別"); // 画面を移ると閉じる
        Assert.Null(shell.HoverPreview);
    }

    [Fact]
    public async Task HoverPreview_Video_PlaysWithoutSound_AndStopsWhenClosed()
    {
        var factory = new CountingFactory(new FakeFactory());
        var (_, shell, _) = DemoShell(factory);
        var video = Row(shell, "架空アニメ - 01").Work;
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "要確認");

        await shell.ShowHoverPreviewAsync(video);
        var preview = shell.HoverPreview!;
        Assert.True(preview.IsVideo);
        Assert.Null(preview.Player); // 映像のウィンドウができるまで待つ
        Assert.Empty(factory.Created);

        preview.StartVideo(42);
        preview.StartVideo(42); // 2 回目は何もしない
        var player = Assert.Single(factory.Created);
        Assert.Equal((42, false), (factory.Options[0].VideoWindow, factory.Options[0].AudioOutput)); // 音は出さない
        Assert.True(preview.Player!.IsVideo);
        Assert.Null(shell.Player); // 本体の再生とは別

        shell.HideHoverPreview();
        Assert.True(player.IsDisposed);
        Assert.Null(shell.HoverPreview);
        preview.StartVideo(42); // 閉じた後は作らない
        Assert.Single(factory.Created);
    }

    /// <summary>開かずに見るのは Space（クイックルック）だけ。単クリックは選ぶだけで、マウスを乗せて出すのは要確認だけ（設定で切れる）。</summary>
    [Fact]
    public async Task Previews_AreSpace_AndHoverOnTheReviewPage_WhichCanBeTurnedOff()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        var manga = Row(shell, "架空のまんが 第1巻");

        shell.ClickCommand.Execute(manga);
        Assert.Same(manga, shell.SelectedItem);
        Assert.Null(shell.Viewer);
        Assert.Null(shell.HoverPreview);
        Assert.False(shell.CanKeepHoverPreview);
        await shell.ShowHoverPreviewAsync(manga.Work, quickLook: true);
        Assert.True(shell.HoverPreview!.IsPages);
        shell.HideHoverPreview();

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "要確認");
        Assert.True(shell.IsHoverPreviewPage);
        shell.HoverToPreview = false;
        Assert.False(shell.IsHoverPreviewPage);
        await shell.ShowHoverPreviewAsync(manga.Work);
        Assert.Null(shell.HoverPreview);
    }

    [Fact]
    public async Task HoverPreview_ALaterHoverWins()
    {
        var (_, shell, _) = DemoShell(new FakeFactory());
        var manga = Row(shell, "架空のまんが 第1巻").Work;
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "要確認");
        var slow = shell.ShowHoverPreviewAsync(manga);
        shell.HideHoverPreview(); // 読み込み中に離れた
        await slow;
        Assert.Null(shell.HoverPreview);
    }

    // ---- 偽物 ----

    private sealed class HeadlessFactory : IMediaPlayerFactory
    {
        public IMediaPlayer Create(PlayerOptions options) => MpvPlayer.Create(options with { VideoWindow = 0, AudioOutput = false });
    }

    internal sealed class FakeFactory : IMediaPlayerFactory
    {
        public IMediaPlayer Create(PlayerOptions options) => new FakePlayer { Volume = options.Volume };
    }

    private sealed class FailingFactory : IMediaPlayerFactory
    {
        public IMediaPlayer Create(PlayerOptions options) =>
            throw new PlaybackException("再生部品（libmpv-2.dll）を読み込めません。アプリを入れ直してください");
    }

    private sealed class CountingFactory(IMediaPlayerFactory inner) : IMediaPlayerFactory
    {
        public List<TrackedPlayer> Created { get; } = [];
        public List<PlayerOptions> Options { get; } = [];

        public IMediaPlayer Create(PlayerOptions options)
        {
            Options.Add(options);
            var player = new TrackedPlayer(inner.Create(options));
            Created.Add(player);
            return player;
        }
    }

    /// <summary>破棄されたかを数えるための包み。</summary>
    private sealed class TrackedPlayer(IMediaPlayer inner) : IMediaPlayer
    {
        public FakePlayer Fake => (FakePlayer)inner;
        public bool HasReadAhead(double seconds) => inner.HasReadAhead(seconds);
        public bool IsDisposed { get; private set; }
        public IMediaPlayer Inner => inner;
        public double Position => inner.Position;
        public double? Duration => inner.Duration;
        public bool IsPaused => inner.IsPaused;
        public double Volume => inner.Volume;
        public bool IsMuted => inner.IsMuted;
        public double Speed => inner.Speed;
        public int? Chapter => inner.Chapter;
        public IReadOnlyList<MediaTrack> Tracks => inner.Tracks;
        public IReadOnlyList<MediaChapter> Chapters => inner.Chapters;
        public event Action? StateChanged { add => inner.StateChanged += value; remove => inner.StateChanged -= value; }
        public event Action? FileLoaded { add => inner.FileLoaded += value; remove => inner.FileLoaded -= value; }
        public event Action<PlaybackEnd>? Ended { add => inner.Ended += value; remove => inner.Ended -= value; }
        public event Action<PlayerInput>? Input { add => inner.Input += value; remove => inner.Input -= value; }
        public event Action<OpeningTimes>? Opened { add => inner.Opened += value; remove => inner.Opened -= value; }
        public void Load(string path, double start = 0, bool paused = false) => inner.Load(path, start, paused);
        public void LoadNear(string path, double start) => inner.LoadNear(path, start);
        public void SetPaused(bool paused) => inner.SetPaused(paused);
        public void Seek(double seconds) => inner.Seek(seconds);
        public void SetVolume(double volume) => inner.SetVolume(volume);
        public void SetBothSides(bool on) => inner.SetBothSides(on);
        public void SetMuted(bool muted) => inner.SetMuted(muted);
        public void SetSpeed(double speed) => inner.SetSpeed(speed);
        public void SelectTrack(TrackKind kind, long? id) => inner.SelectTrack(kind, id);
        public void SetChapter(int index) => inner.SetChapter(index);
        public bool SaveFrame(string path) => inner.SaveFrame(path);

        public void Dispose()
        {
            IsDisposed = true;
            inner.Dispose();
        }
    }

    /// <summary>命令を記録し、テストから再生の知らせを起こせるプレイヤー。長さは 60 秒。</summary>
    internal sealed class FakePlayer : IMediaPlayer
    {
        public double Position { get; private set; }
        public double? Duration { get; private set; }
        public bool IsPaused { get; private set; }
        public double Volume { get; set; } = 100;
        public bool IsMuted { get; private set; }
        public double Speed { get; private set; } = 1;
        public int? Chapter { get; init; }
        public IReadOnlyList<MediaTrack> Tracks { get; init; } = [];
        public IReadOnlyList<MediaChapter> Chapters { get; init; } = [];
        public string? LoadedPath { get; private set; }
        public double LoadedStart { get; private set; }
        public int Loads { get; private set; }
        public double? SeekedTo { get; private set; }
        public double ReadAhead { get; set; } = double.MaxValue;
        public bool BothSides { get; private set; }
        public void SetBothSides(bool on) => BothSides = on;
        public bool HasReadAhead(double seconds) => ReadAhead >= seconds;
        public (TrackKind, long?)? Selected { get; private set; }
        public int? ChapterSet { get; private set; }

        public event Action? StateChanged;
        public event Action? FileLoaded;
        public event Action<OpeningTimes>? Opened;
        public event Action<PlaybackEnd>? Ended;
        public event Action<PlayerInput>? Input;

        public void Raise(PlayerInput input) => Input?.Invoke(input);

        public void ShowFirstFrame() => Opened?.Invoke(new(0.1, 0.2, null));

        public bool IsNear { get; private set; }
        IReadOnlyList<LoadedRange> IMediaPlayer.Loaded => _ranges;
        private IReadOnlyList<LoadedRange> _ranges = [];
        public bool IsBuffering { get; private set; }

        public void SetLoaded(IReadOnlyList<LoadedRange> ranges, bool isBuffering)
        {
            (_ranges, IsBuffering) = (ranges, isBuffering);
            StateChanged?.Invoke();
        }

        public void LoadNear(string path, double start)
        {
            Load(path, start);
            IsNear = true;
        }

        public List<string?> SubtitlesOnLoad { get; } = [];
        private string? _subtitle;

        public void AddSubtitleOnLoad(string? path) => _subtitle = path;

        public void Load(string path, double start = 0, bool paused = false)
        {
            SubtitlesOnLoad.Add(_subtitle);
            _subtitle = null;
            (LoadedPath, LoadedStart, IsPaused, Position, Duration, IsNear) = (path, start, paused, start, null, false);
            Loads++;
        }

        public void Loaded()
        {
            Duration = 60;
            FileLoaded?.Invoke();
        }

        public void SetPosition(double seconds, bool paused = false)
        {
            (Position, IsPaused) = (seconds, paused);
            StateChanged?.Invoke();
        }

        public void Finish()
        {
            Loaded();
            Position = 60;
            Ended?.Invoke(new PlaybackEnd(PlaybackEndReason.Finished));
        }

        public void Fail(string reason) => Ended?.Invoke(new PlaybackEnd(PlaybackEndReason.Failed, reason));

        public void SetPaused(bool paused) => SetPosition(Position, paused);

        public void Seek(double seconds)
        {
            SeekedTo = seconds;
            SetPosition(seconds, IsPaused);
        }

        public void SetVolume(double volume)
        {
            Volume = volume;
            StateChanged?.Invoke();
        }

        public void SetMuted(bool muted)
        {
            IsMuted = muted;
            StateChanged?.Invoke();
        }

        public void SetSpeed(double speed)
        {
            Speed = speed;
            StateChanged?.Invoke();
        }

        public void SelectTrack(TrackKind kind, long? id) => Selected = (kind, id);

        public void SetChapter(int index) => ChapterSet = index;

        public bool SaveFrame(string path) => false;

        public void Dispose()
        {
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class RecordingOpener : IFileOpener
    {
        public List<string> Opened { get; } = [];

        public OpenResult Open(string fullPath)
        {
            Opened.Add(fullPath);
            return OpenResult.Opened;
        }

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly PlaybackTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void ActionBar_ShowsFourButtons_AndTheRestIsInTheMoreMenu() => _tests.ActionBar_ShowsFourButtons_AndTheRestIsInTheMoreMenu();

        [Fact]
        public void Browser_IsHidden_WhileAVideoCoversIt() => _tests.Browser_IsHidden_WhileAVideoCoversIt();
    }
}
