using System.Diagnostics;
using System.IO;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Features;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>似ている動画（docs/design/features/video-duplicates.md）。</summary>
public sealed class SimilarVideoTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _folder;

    public SimilarVideoTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin());
        _folder = _temp.Combine("E", "架空の録画");
    }

    public void Dispose() => _temp.Dispose();

    private DemoVideos Demo()
    {
        var demo = DemoVideos.Create(_folder);
        (_library.VideoReaderFactory, _library.ImageEmbedderFactory) = (() => demo, () => demo);
        return demo;
    }

    private DuplicateScan Find() => _library.FindSimilarVideos(_library.FindDuplicates([_folder]));

    private static string[] Names(SimilarVideoSet set) => [.. set.Files.Select(f => Path.GetFileName(f.FullPath)).Order(StringComparer.Ordinal)];

    // ---- 比べる部品 ----

    /// <summary>秒ごとに決まった絵の架空の映画（場面は 5 秒ごと）。</summary>
    private static float[] Picture(int movie, double second)
    {
        var random = new Random(movie * 10_000 + (int)(second / 5));
        return OnnxImageEmbedder.Normalize([.. Enumerable.Range(0, 128).Select(_ => random.NextSingle() - 0.5f)]);
    }

    private static IReadOnlyList<float[]?> Grid(double seconds, Func<double, float[]?> at) =>
        [.. Enumerable.Range(0, SimilarVideoFinder.GridCount(seconds)).Select(i => at(i * SimilarVideoFinder.GridStep))];

    private static IReadOnlyList<float[]?> Anchors(double seconds, Func<double, float[]?> at) => [.. SimilarVideoFinder.AnchorTimes(seconds).Select(s => at(s))];

    /// <summary>10 秒の倍数でない所で切られていても、ずれを 1 秒単位で当てる。同じオープニングだけの別の回・ずっと同じ絵の動画は合わせない。</summary>
    /// <summary>粗い見本のふるいは、一致度 90% の組を落とさず、関係のない組のほとんどを落とす。</summary>
    [Fact]
    public void FrameSketch_KeepsSimilarFrames_AndDropsOthers()
    {
        var random = new Random(3);
        float[] Unit(Func<int, double> value)
        {
            var v = Enumerable.Range(0, 1024).Select(value).ToArray();
            var length = Math.Sqrt(v.Sum(x => x * x));
            return [.. v.Select(x => (float)(x / length))];
        }
        var (kept, dropped) = (0, 0);
        for (var n = 0; n < 200; n++)
        {
            var a = Unit(_ => random.NextDouble() - 0.5);
            var noise = Unit(_ => random.NextDouble() - 0.5);
            var similar = Unit(i => a[i] * 0.9 + noise[i] * Math.Sqrt(1 - 0.81));
            if (FrameSketch.Of(a)!.Value.IsNear(FrameSketch.Of(similar)!.Value))
                kept++;
            if (!FrameSketch.Of(a)!.Value.IsNear(FrameSketch.Of(noise)!.Value))
                dropped++;
        }
        Assert.Equal((200, 200), (kept, dropped));
        Assert.Null(FrameSketch.Of(null));
    }

    [Fact]
    public void Parts_AreFoundAtAnyCut_ButNotByAnOpeningOrAStillPicture()
    {
        var movies = new Dictionary<string, (double Seconds, Func<double, float[]?> At)>
        {
            ["本編"] = (1400, s => Picture(1, s)),
            ["切り抜き"] = (200, s => Picture(1, s + 437)),
            ["別の回"] = (1300, s => s < 90 ? Picture(1, s) : Picture(2, s)), // 始まりの 90 秒だけ同じ
            ["静止画"] = (700, _ => Picture(1, 600)),
        };
        var videos = movies.Select(m => new VideoCandidate(m.Key, m.Value.Seconds)).ToList();

        var found = SimilarVideoFinder.FindPartCandidates(videos, k => Grid(movies[k].Seconds, movies[k].At), k => Anchors(movies[k].Seconds, movies[k].At));

        var match = Assert.Single(found);
        Assert.Equal(("切り抜き", "本編"), (match.Short, match.Long));
        Assert.InRange(match.PartAt!.Value, 435, 439);

        var times = Enumerable.Range(0, 120).Select(i => i * 10).Where(t => t >= 437 && t < 637).ToList();
        Assert.NotNull(SimilarVideoFinder.CheckPart([.. times.Select(t => Picture(1, t))], [.. times.Select(t => Picture(1, t))]));
        Assert.Null(SimilarVideoFinder.CheckPart([.. times.Select((t, i) => Picture(i < 8 ? 1 : 2, t))], [.. times.Select(t => Picture(1, t))])); // 8 枚は続けて合うが、全体の 7 割に足りない
    }

    [Fact]
    public void Whole_ComparesOnlyCloseLengths_AndSkipsUnusableFrames()
    {
        float[]?[] Five(int movie, params int[] black) => [.. Enumerable.Range(0, 5).Select(i => black.Contains(i) ? null : Picture(movie, i * 100))];
        var frames = new Dictionary<string, float[]?[]> { ["a"] = Five(1), ["a2"] = Five(1, 0), ["違う長さ"] = Five(1), ["別物"] = Five(2), ["ほぼ黒"] = Five(1, 0, 1, 2) };
        List<VideoCandidate> videos = [new("a", 100), new("a2", 102.5), new("違う長さ", 110), new("別物", 100), new("ほぼ黒", 100)];

        Assert.Equal(["a", "a2", "別物", "ほぼ黒"], SimilarVideoFinder.NeedPositions(videos).OrderBy(k => videos.FindIndex(v => v.Key == k)));
        var match = Assert.Single(SimilarVideoFinder.FindWhole(videos, k => frames[k]));
        Assert.Equal(("a", "a2"), (match.Short, match.Long));
        Assert.Null(match.PartAt);
    }

    // ---- 覚える所 ----

    [Fact]
    public void Index_RemembersFrames_AndIsRemadeWhenBroken()
    {
        var path = _temp.Combine("data", IndexStore.FileName);
        var index = new IndexStore(path);
        var probe = new VideoProbe("A", 10, "1", 12.5, 1920, 1080, 8_000_000, "hevc");
        index.SaveVideoProbe(probe);
        index.SaveFrames("A", "m", [new(1000, Picture(1, 0)), new(2000, null)]);

        Assert.Equal(probe, index.GetVideoProbes()["A"]);
        var frames = index.GetFrames("A", "m");
        Assert.InRange(SimilarImageFinder.Dot(frames[1000]!, Picture(1, 0), 128), 0.995f, 1f);
        Assert.Null(frames[2000]);
        Assert.Empty(index.GetFrames("A", "ほかのモデル"));
        index.SaveVideoProbe(probe with { ModifiedAt = "2" }); // 変わったら、前のコマは消す
        Assert.Empty(index.GetFrames("A", "m"));

        foreach (var file in new[] { path + "-wal", path + "-shm" })
            File.Delete(file);
        File.WriteAllBytes(path, [.. Enumerable.Repeat((byte)7, 5000)]);
        Assert.Empty(new IndexStore(path).GetVideoProbes());
    }

    // ---- ライブラリ ----

    [Fact]
    public void Library_FindsSimilarVideos_SuggestsTheBetterOne_AndRemembers()
    {
        var demo = Demo();
        File.Copy(Path.Combine(_folder, "架空の解説.mp4"), Path.Combine(_folder, "架空の解説 - コピー.mp4")); // 中身が同じものは 1 本にまとめる

        var scan = Find();

        Assert.Equal(5, scan.SimilarVideos);
        Assert.Equal(2, scan.SimilarVideoSets.Count);
        var same = scan.SimilarVideoSets.Single(s => !s.HasPart);
        Assert.Equal(["架空の運動会.mov", "架空の運動会_編集.mp4"], Names(same));
        Assert.Equal("架空の運動会.mov", Path.GetFileName(same.SuggestedPath)); // 同じ解像度ならビットレート
        var part = scan.SimilarVideoSets.Single(s => s.HasPart);
        Assert.InRange(part.Files.Single(f => f.PartAt is not null).PartAt!.Value, 80, 90);
        Assert.Equal("架空の旅.mkv", Path.GetFileName(part.SuggestedPath));

        demo.Extracted.Clear();
        Assert.Equal(2, Find().SimilarVideoSets.Count);
        Assert.Empty(demo.Extracted);

        File.AppendAllText(Path.Combine(_folder, "架空の旅.mkv"), "変えた");
        Find();
        Assert.Equal(["架空の旅.mkv"], demo.Extracted.Distinct());
    }

    [Fact]
    public void Library_SaysWhyVideosAreNotCompared_WithoutFfmpeg()
    {
        Demo();
        _library.VideoReaderFactory = () => null;
        var scan = Find();
        Assert.Contains("ffmpeg が見つからないので、動画は比べていません", scan.SimilarVideoProblem);
        Assert.Empty(scan.SimilarVideoSets);
    }

    [Fact]
    public void SuggestedVideo_IsTheWhole_ThenResolution_ThenBitRate_ThenNewerFormat()
    {
        static DuplicateFile File(string name, int width, long rate, string codec, double? part = null) =>
            new(name, "", name, 1, "0", false, default) { PixelWidth = width, PixelHeight = 1080, PartAt = part, Video = new(name, 1, "0", 10, width, 1080, rate, codec) };
        string Pick(params DuplicateFile[] files) => LibraryService.SuggestVideoToKeep(files).FullPath;
        Assert.Equal("全体", Pick(File("切り抜き", 3840, 9, "av1", 10), File("全体", 1280, 1, "h264")));
        Assert.Equal("大きい", Pick(File("小さい", 1280, 9, "av1"), File("大きい", 1920, 1, "h264")));
        Assert.Equal("太い", Pick(File("細い", 1920, 1, "av1"), File("太い", 1920, 9, "h264")));
        Assert.Equal("新しい", Pick(File("古い", 1920, 5, "h264"), File("新しい", 1920, 5, "hevc")));
    }

    [Fact]
    public void Ffmpeg_DescriptionIsRead()
    {
        var info = FfmpegVideoReader.Parse("""
            Input #0, matroska,webm, from 'a.mkv':
              Duration: 01:02:03.50, start: 0.000000, bitrate: 2500 kb/s
              Stream #0:0: Video: mjpeg (Baseline), yuvj420p, 600x600 [SAR 1:1 DAR 1:1], 90k tbr (attached pic)
              Stream #0:1(und): Video: hevc (Main) (hev1 / 0x31766568), yuv420p(tv), 1920x1080 [SAR 1:1 DAR 16:9], 23.98 fps, 24 tbr (default)
            """);
        Assert.Equal(new VideoInfo(3723.5, 1920, 1080, 2_500_000, "hevc"), info);
        Assert.Null(FfmpegVideoReader.Parse("a.mp4: Invalid data found when processing input"));
    }

    // ---- 画面 ----

    private ShellViewModel Page(ViewSettingsStore? settings = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs(), settings: settings, players: new PlaybackTests.FakeFactory());
        shell.SetFeature(Feature.SimilarVideos, true);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_folder);
        return shell;
    }

    /// <summary>重複の結果を先に出し、動画は裏で調べてから左のツリーに足す。組を選ぶとその組だけを出し、無視もできる。機能を切ると探さない。</summary>
    [Fact]
    public async Task Page_AddsSimilarVideosAfterTheOtherResults()
    {
        Demo();
        var shell = Page();
        await shell.FindDuplicatesCommand.ExecuteAsync(null);
        Assert.True(shell.HasDuplicateResult);
        await shell.SimilarVideosFound;

        var node = Assert.Single(shell.DuplicateTree, n => n.Key == ShellViewModel.SimilarVideoKind);
        Assert.Equal((2, 2), (node.Count, node.Children.Count));
        shell.OpenSideNode(node);
        Assert.True(shell.IsSimilarVideoKindShown);
        Assert.Equal(2, shell.DuplicateGroups.Count);

        shell.OpenSideNode(node.Children.Single(c => c.Header == "架空の運動会"));
        var group = Assert.Single(shell.DuplicateGroups);
        Assert.Equal("一致 100%・長さの差 0.4 秒", group.HeaderText);
        Assert.Equal("架空の運動会.mov", Assert.Single(group.Files, f => f.IsSuggested).Name);
        Assert.StartsWith("1920×1080・32 Mbps・H.264・12:04・", group.Files.Single(f => f.IsSuggested).VideoText);
        Assert.All(group.Files, f => Assert.False(f.IsChecked)); // 提案は自動では選ばない

        shell.IgnoreDuplicateGroupCommand.Execute(group.Files[0]);
        await shell.FindDuplicatesCommand.ExecuteAsync(null);
        await shell.SimilarVideosFound;
        Assert.Equal(1, Assert.Single(shell.DuplicateTree, n => n.Key == ShellViewModel.SimilarVideoKind).Count);

        shell.SetFeature(Feature.SimilarVideos, false);
        await shell.FindDuplicatesCommand.ExecuteAsync(null);
        await shell.SimilarVideosFound;
        Assert.DoesNotContain(shell.DuplicateTree, n => n.Key == ShellViewModel.SimilarVideoKind);
    }

    /// <summary>切り抜きは、長いほうの同じ場面から並べて再生し、ずれたら右を合わせ直す。</summary>
    [Fact]
    public void Compare_StartsBothAtTheSameScene_AndKeepsThemTogether()
    {
        Demo();
        var shell = Page();
        shell.FindDuplicates();
        shell.OpenSideNode(shell.DuplicateTree.Single(n => n.Key == ShellViewModel.SimilarVideoKind));
        var group = shell.DuplicateGroups.Single(g => g.SimilarVideo!.HasPart);
        var at = group.Files.Single(f => f.File.PartAt is not null).File.PartAt!.Value;
        var players = new List<PlaybackTests.FakePlayer>();
        using var compare = new VideoCompareViewModel(new Players(players), group.TitleText, [.. group.Files.OrderBy(f => f.IsSuggested ? 0 : 1)]);

        compare.Open(1, 2);
        Assert.Equal((at, 0), (players[0].LoadedStart, players[1].LoadedStart));
        Assert.Equal((false, true), (players[0].IsMuted, players[1].IsMuted));
        Assert.Equal(180, compare.Length);

        compare.Position = 30;
        Assert.Equal((at + 30, 30), (players[0].SeekedTo, players[1].SeekedTo));
        compare.TogglePlayCommand.Execute(null);
        players[0].SetPosition(at + 40);
        players[1].SetPosition(38);
        compare.Tick();
        Assert.Equal(40, compare.Position);
        Assert.Equal(40, players[1].SeekedTo);

        compare.ToggleSoundCommand.Execute(null);
        Assert.Equal((true, false), (players[0].IsMuted, players[1].IsMuted));
        players[0].SetPosition(at + 180);
        compare.Tick();
        Assert.False(compare.IsPlaying);
    }

    private sealed class NullOpener : MediaShelf.Core.Platform.IFileOpener
    {
        public MediaShelf.Core.Platform.OpenResult Open(string fullPath) => MediaShelf.Core.Platform.OpenResult.Opened;

        public MediaShelf.Core.Platform.OpenResult Reveal(string fullPath) => MediaShelf.Core.Platform.OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }

    private sealed class Players(List<PlaybackTests.FakePlayer> made) : IMediaPlayerFactory
    {
        public IMediaPlayer Create(PlayerOptions options)
        {
            made.Add(new PlaybackTests.FakePlayer());
            return made[^1];
        }
    }

    // ---- 本物の ffmpeg とモデル（この PC にあるときだけ） ----

    /// <summary>別の形式・解像度に変えたもの、始まりを切ったものは組になり、長さが同じでも中身の違う動画は組にならない。</summary>
    [Fact]
    public void RealFfmpeg_FindsConvertedAndCutVideos()
    {
        var ffmpeg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".ksanhub\MediaShelf\collect\tools\ffmpeg.exe");
        if (!File.Exists(ffmpeg) || OnnxImageEmbedder.BundledModelPath() is null)
            return;
        Directory.CreateDirectory(_folder);
        void Run(string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo(ffmpeg, "-hide_banner -nostdin -loglevel error -y " + arguments) { CreateNoWindow = true, WorkingDirectory = _folder })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        // 場面の変わる 90 秒の動画を 2 つ（中身は別）
        static string Movie(params (string Source, int Seconds)[] scenes) =>
            string.Join(' ', scenes.Select(s => $"-f lavfi -t {s.Seconds} -i \"{s.Source}\""))
            + $" -filter_complex \"{string.Concat(scenes.Select((_, i) => $"[{i}:v]scale=640:360,setsar=1,fps=12,format=yuv420p[v{i}];"))}{string.Concat(scenes.Select((_, i) => $"[v{i}]"))}concat=n={scenes.Length}:v=1[o]\" -map [o] -c:v libx264 -preset ultrafast ";
        Run(Movie(("testsrc2", 14), ("mandelbrot", 17), ("smptehdbars", 12), ("gradients=seed=1:nb_colors=5", 13), ("rgbtestsrc", 11), ("pal75bars", 12), ("allrgb", 11)) + "a.mkv");
        Run(Movie(("gradients=seed=9:nb_colors=3:type=radial", 12), ("testsrc", 14), ("sierpinski", 15), ("yuvtestsrc", 13), ("gradients=seed=22:nb_colors=8:type=spiral", 17), ("mandelbrot=start_x=-1.2:start_y=0.1", 19)) + "b.mkv");
        Run("-i a.mkv -c:v libx265 -preset ultrafast -vf scale=320:180 a_small.mp4");
        Run("-ss 7 -i a.mkv -c:v libvpx -deadline realtime -b:v 800k a_cut.webm");
        _library.VideoReaderFactory = () => new FfmpegVideoReader(ffmpeg);

        var set = Assert.Single(Find().SimilarVideoSets);

        Assert.Equal(["a.mkv", "a_cut.webm", "a_small.mp4"], Names(set));
        Assert.InRange(set.Files.Single(f => f.PartAt is not null).PartAt!.Value, 6, 8);
        Assert.Equal("a.mkv", Path.GetFileName(set.SuggestedPath));
        Assert.DoesNotContain(Directory.EnumerateFiles(_folder), f => f.EndsWith(".rgb", StringComparison.Ordinal));
    }
}
