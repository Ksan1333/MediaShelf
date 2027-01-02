using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

public sealed class WorkDetectorTests
{
    /// <summary>"a\b\c.mp4" 形式のパス一覧から走査ツリーを作る。</summary>
    private static ScannedDirectory Tree(params string[] paths) => Tree(paths.Select(p => (p, (ZipSummary?)null)).ToArray());

    private static ScannedDirectory Tree(params (string Path, ZipSummary? Zip)[] files)
    {
        var root = new ScannedDirectory("", "root");
        foreach (var (path, zip) in files)
        {
            var parts = path.Split('\\');
            var dir = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var next = dir.Directories.FirstOrDefault(d => d.Name == parts[i]);
                if (next is null)
                {
                    next = new ScannedDirectory(string.Join('\\', parts[..(i + 1)]), parts[i]);
                    dir.Directories.Add(next);
                }
                dir = next;
            }
            dir.Files.Add(new ScannedFile(path, parts[^1], 100, DateTime.UtcNow, FileClassifier.Classify(parts[^1]), zip));
        }
        return root;
    }

    private static WorkCandidate Single(IReadOnlyList<WorkCandidate> works, string sourcePath) =>
        Assert.Single(works, w => w.SourcePath == sourcePath);

    [Fact]
    public void VideoFile_WithSidecars()
    {
        var works = WorkDetector.Detect(Tree(
            @"v\clip [abc].mp4", @"v\clip [abc].info.json", @"v\clip [abc].webp", @"v\clip [abc].ja.srt", @"v\other.mp4"));

        Assert.Equal(2, works.Count);
        var clip = Single(works, @"v\clip [abc].mp4");
        Assert.Equal((MediaKind.Video, WorkUnit.File, "clip [abc]"), (clip.Kind, clip.Unit, clip.Title));
        Assert.Equal([AssetRole.Video, AssetRole.Cover, AssetRole.Subtitle, AssetRole.Metadata], clip.Assets.Select(a => a.Role).Order());
    }

    [Fact]
    public void AudioWorkFolder_ByTrackNumbers()
    {
        var works = WorkDetector.Detect(Tree(@"voice\作品\01 a.mp3", @"voice\作品\02 b.mp3", @"voice\作品\cover.jpg"));

        var work = Assert.Single(works);
        Assert.Equal((MediaKind.Audio, WorkUnit.Folder, @"voice\作品"), (work.Kind, work.Unit, work.SourcePath));
        Assert.Contains(work.Assets, a => a.Role == AssetRole.Cover);
    }

    /// <summary>版のフォルダーの名前が「01_」で始まる作品（2026-12-25 ユーザー指摘。版ごとに 1 曲ずつ・絵も 1 枚ずつに分かれていた）。</summary>
    [Fact]
    public void AudioWork_WithNumberedVersionFolders_IsOneWork()
    {
        var works = WorkDetector.Detect(Tree(
            @"6_voice\架空の作品\01_SEあり(推奨)　編集あり\０　はじまり.wav", @"6_voice\架空の作品\01_SEあり(推奨)　編集あり\１　おわり SEあり.wav",
            @"6_voice\架空の作品\01_SEあり(推奨)　編集あり\別の版\０　はじまり.wav", @"6_voice\架空の作品\01_SEあり(推奨)　編集あり\別の版\１　おわり.wav",
            @"6_voice\架空の作品\03_SEなし\０　はじまり.wav", @"6_voice\架空の作品\03_SEなし\１　おわり(SEなし).wav",
            @"6_voice\架空の作品\05_イラスト\立ち絵\１.png", @"6_voice\架空の作品\06_台本\台本.txt", @"6_voice\架空の作品\お読みください.txt"));

        var work = Assert.Single(works);
        Assert.Equal((MediaKind.Audio, WorkUnit.Folder, @"6_voice\架空の作品", "架空の作品"), (work.Kind, work.Unit, work.SourcePath, work.Title));
        Assert.Equal(WorkDetector.VersionedAudioWorkReason, work.Reason);
        Assert.Equal(9, work.Assets.Count);
    }

    /// <summary>版の名前でないフォルダー・違う曲のフォルダー・動画の並ぶフォルダーは、外側でまとめない。</summary>
    [Fact]
    public void Folders_ThatAreNotVersionsOfTheSameTracks_AreNotGathered()
    {
        // 分類用のフォルダーに、別々の作品（曲の番号だけ同じ）が並ぶ
        Assert.DoesNotContain(WorkDetector.Detect(Tree(
            @"voice\棚\作品A\01 あ.mp3", @"voice\棚\作品A\02 い.mp3", @"voice\棚\作品B\01 う.mp3", @"voice\棚\作品B\02 え.mp3")), w => w.SourcePath == @"voice\棚");
        // 版の名前でも、入っている曲が違う
        Assert.DoesNotContain(WorkDetector.Detect(Tree(
            @"voice\棚\01_SEあり\春.mp3", @"voice\棚\01_SEあり\夏.mp3", @"voice\棚\02_SEなし\秋.mp3", @"voice\棚\02_SEなし\冬.mp3")), w => w.SourcePath == @"voice\棚");
        // 分類用のフォルダーそのものは、作品にしない
        Assert.DoesNotContain(WorkDetector.Detect(Tree(
            @"6_voice\01_SEあり\01 a.mp3", @"6_voice\01_SEあり\02 b.mp3", @"6_voice\02_SEなし\01 a.mp3", @"6_voice\02_SEなし\02 b.mp3")), w => w.SourcePath == "6_voice");
        // 動画のほうが多い
        Assert.DoesNotContain(WorkDetector.Detect(Tree(
            @"v\棚\01_SEあり\01 a.mp3", @"v\棚\01_SEあり\02 b.mp3", @"v\棚\02_SEなし\01 a.mp3", @"v\棚\02_SEなし\02 b.mp3",
            @"v\棚\動画\1.mp4", @"v\棚\動画\2.mp4", @"v\棚\動画\3.mp4", @"v\棚\動画\4.mp4", @"v\棚\動画\5.mp4")), w => w.SourcePath == @"v\棚");
    }

    /// <summary>
    /// 本編・台本・画像などのフォルダーに分かれた作品は、外側のフォルダーで 1 作品（2027-01-02 ユーザー指摘「ダブルタップしてもビュワーに行かず中の階層に行く」）。
    /// 形は実際のライブラリのフォルダーと同じで、名前は架空。
    /// </summary>
    [Theory]
    [InlineData(@"本編\00 はじまり.wav", @"本編\01 まんなか.wav", @"本編\SEなし\01 まんなか SEなし.mp3", @"本編\左右逆\01 まんなか 左右逆.wav", @"台本\01.txt", @"画像\01_ジャケット.jpg", "readme.txt")]
    [InlineData("【全編】架空の長い一曲.wav", @"台本類\台本.pdf", @"画像類\表紙.jpg", @"画像類\差分.png")]
    [InlineData(@"本編\#10 あさの話.wav", @"本編\#11 よるの話.wav", @"おまけCG集\1.jpg", @"おまけCG集\2.jpg", @"元になった小説\PDF\1.pdf", "表紙.png")]
    [InlineData(@"01本編\01 あ.mp3", @"01本編\02 い.mp3", @"02本編_効果音なし\01 あ.mp3", @"02本編_効果音なし\02 い.mp3", @"03おまけ_動画部分音声\01 う.mp3", @"03おまけ_動画部分音声\02 え.mp3", @"04表紙等\1.png", "案内.pdf")]
    [InlineData(@"1_wav\1_完全版\1.あ(完全版).wav", @"1_wav\1_完全版\2.い(完全版).wav", @"1_wav\1_完全版\3.う(完全版).wav", @"1_wav\2_SEなし\1.あ(SEなし).wav", @"2_mp3\1_完全版\1.あ(完全版).mp3",
        @"4_すぐ聴く用　合図入り\1.あ(合図入り).wav", @"4_すぐ聴く用　合図入り\2.い(合図入り).wav", @"4_すぐ聴く用　合図入り\3.う(合図入り).wav", @"３_合図の動画\1.mp4", "表紙.png")]
    [InlineData(@"RJ01234567-example.com\01 あ.mp3", @"RJ01234567-example.com\02 い.mp3", @"RJ01234567-example.com\表紙.jpg")]
    public void AudioWork_DividedIntoParts_IsOneWork(params string[] files)
    {
        const string folder = @"6_voice\架空のささやきとやさしい夜の物語【耳かき】";
        var work = Assert.Single(WorkDetector.Detect(Tree([.. files.Select(f => folder + "\\" + f)])));
        Assert.Equal((MediaKind.Audio, WorkUnit.Folder, folder, WorkDetector.PartsAudioWorkReason), (work.Kind, work.Unit, work.SourcePath, work.Reason));
        Assert.Equal(files.Length, work.Assets.Count);
    }

    /// <summary>別々の作品・曲が並ぶ棚は、分け方の名前のフォルダーが混ざっていても、まとめない。</summary>
    [Theory]
    [InlineData(@"特典\01 あ.mp3", @"特典\02 い.mp3", @"架空の作品B\01 う.mp3", @"架空の作品B\02 え.mp3")] // ほかの作品が隣にある
    [InlineData("あさ.mp3", "ひる.mp3", "よる.mp3", "ゆめ.mp3", @"特典\おまけ.mp3")] // 曲がじかに何曲も並ぶ
    [InlineData("架空の作品.zip", @"特典\おまけ.mp3")]
    [InlineData(@"音声作品\架空の作品A\01 あ.mp3", @"音声作品\架空の作品A\02 い.mp3", @"台本\1.txt")]
    [InlineData(@"特典まとめ\あさ.mp3", @"特典まとめ\よる.mp3")]
    [InlineData(@"本編\1.mp4", @"本編\2.mp4", @"特典\あさ.mp3")] // 動画の作品
    [InlineData(@"架空の作品A wav\あさ.wav", @"架空の作品B mp3\よる.mp3")]
    [InlineData(@"画像\1.png", @"音声\あさ.mp3")]
    public void Shelves_WithAPartFolder_AreNotGathered(params string[] files) =>
        Assert.DoesNotContain(WorkDetector.Detect(Tree([.. files.Select(f => @"voice\いろいろな音声を集めた長い名前の棚\" + f)])), w => w.SourcePath == @"voice\いろいろな音声を集めた長い名前の棚");

    [Fact]
    public void AShortFolderName_AroundANumberedFolder_IsAShelf() =>
        Assert.Equal(@"voice\RJ01234567", Assert.Single(WorkDetector.Detect(Tree(@"voice\RJ01234567\あ.mp3", @"voice\RJ01234567\い.mp3"))).SourcePath);

    /// <summary>作者・分類用のフォルダーは、中が番号だけのフォルダー 1 つでも、「特典」があっても、作品にしない。</summary>
    [Theory]
    [InlineData(@"voice\作者^架空のとても長い名前のサークル", @"RJ01234567\あ.mp3")]
    [InlineData(@"6_架空のとても長い名前の音声の棚", @"RJ01234567\あ.mp3")]
    [InlineData(@"voice\作者^架空のサークル", @"特典\あ.mp3")]
    public void AuthorAndCategoryFolders_AreNeverOneWork(string shelf, string file) =>
        Assert.DoesNotContain(WorkDetector.Detect(Tree(shelf + "\\" + file)), w => w.SourcePath == shelf);

    [Fact]
    public void MusicFolder_MakesOneWorkPerTrack_AndSkipsTheJacket()
    {
        // v0.25.0: 音楽フォルダー（受け継ぐ）の中はフォルダーを作品にまとめず、音声を 1 曲ずつの作品にする
        var works = WorkDetector.Detect(
            Tree(@"music\アルバム\01 a.mp3", @"music\アルバム\02 b.mp3", @"music\アルバム\cover.jpg", @"music\アルバム\写真.jpg", @"voice\作品\01 a.mp3", @"voice\作品\02 b.mp3"),
            isMusicFolder: path => path.StartsWith("music", StringComparison.Ordinal));

        Assert.Equal(WorkDetector.MusicTrackReason, Single(works, @"music\アルバム\01 a.mp3").Reason);
        Assert.Equal(WorkUnit.File, Single(works, @"music\アルバム\02 b.mp3").Unit);
        Assert.DoesNotContain(works, w => w.SourcePath.EndsWith("cover.jpg", StringComparison.Ordinal));
        Assert.Equal(MediaKind.Image, Single(works, @"music\アルバム\写真.jpg").Kind); // ジャケット以外の画像はこれまでどおり
        Assert.Equal(WorkUnit.Folder, Single(works, @"voice\作品").Unit); // 音楽フォルダーの外は変わらない
    }

    [Theory]
    [InlineData("RJ01234567 作品")]
    [InlineData("[RJ01234567] 作品")]
    [InlineData("rj01234567")]
    public void RjPrefixedFolder_WithAudio_IsOneWork_WhateverTheLayout(string name)
    {
        // 本編/おまけ・特典動画・1 ファイルだけでも 1 作品
        var works = WorkDetector.Detect(Tree(
            $@"voice\{name}\本編\はじまり.mp3", $@"voice\{name}\おまけ\特典.mp4", $@"voice\{name}\おまけ\深い\追加.wav", $@"voice\{name}\表紙.png"));

        var work = Assert.Single(works);
        Assert.Equal((MediaKind.Audio, WorkUnit.Folder, $@"voice\{name}", 4), (work.Kind, work.Unit, work.SourcePath, work.Assets.Count));
        Assert.Contains(work.Assets, a => a.Role == AssetRole.Video);
    }

    [Fact]
    public void RjPrefixedFolder_WithOnlyVideo_IsOneVideoWork()
    {
        var works = WorkDetector.Detect(Tree(@"[RJ01234567] 作品\本編.mp4", @"[RJ01234567] 作品\おまけ\特典.mp4"));

        var work = Assert.Single(works);
        Assert.Equal((MediaKind.Video, WorkUnit.Folder, 2), (work.Kind, work.Unit, work.Assets.Count));
        Assert.Equal((@"[RJ01234567] 作品\本編.mp4", ThumbnailMode.Shell), (work.ThumbnailPath, work.ThumbnailMode));
    }

    [Fact]
    public void ThumbnailSources_ArePickedPerKind()
    {
        var works = WorkDetector.Detect(Tree(
            (@"v\clip.mp4", null), (@"v\clip.jpg", null), (@"v\raw.mp4", null),
            (@"m\book.zip", new ZipSummary(2, 2, 0, 0, 0, 0)), (@"m\book.pdf", null),
            (@"a\作品\01 a.mp3", null), (@"a\作品\02 b.mp3", null), (@"a\作品\art.png", null),
            (@"g\作品\Game.exe", null), (@"g\trial.zip", new ZipSummary(1, 0, 1, 0, 0, 0)),
            (@"p\photo.jpg", null)));

        (string?, ThumbnailMode) Of(string path) { var w = Single(works, path); return (w.ThumbnailPath, w.ThumbnailMode); }
        Assert.Equal((@"v\clip.jpg", ThumbnailMode.Image), Of(@"v\clip.mp4"));
        Assert.Equal((@"v\raw.mp4", ThumbnailMode.Shell), Of(@"v\raw.mp4"));
        Assert.Equal((@"m\book.zip", ThumbnailMode.ZipFirstImage), Of(@"m\book.zip"));
        Assert.Equal((@"m\book.pdf", ThumbnailMode.Shell), Of(@"m\book.pdf"));
        Assert.Equal((@"a\作品\art.png", ThumbnailMode.Image), Of(@"a\作品"));
        Assert.Equal((@"g\作品\Game.exe", ThumbnailMode.Icon), Of(@"g\作品"));
        Assert.Equal((null, ThumbnailMode.None), Of(@"g\trial.zip"));
        Assert.Equal((@"p\photo.jpg", ThumbnailMode.Image), Of(@"p\photo.jpg"));
    }

    [Fact]
    public void RjInMiddleOfName_DoesNotTriggerRjRule()
    {
        var works = WorkDetector.Detect(Tree(@"v\作品 RJ01234567\はじまり.mp3", @"v\作品 RJ01234567\おわり.mp3"));

        Assert.Equal(2, works.Count);
        Assert.All(works, w => Assert.Equal(WorkUnit.File, w.Unit));
    }

    [Fact]
    public void RjFolder_WithNestedExe_IsNotAudio()
    {
        var works = WorkDetector.Detect(Tree(@"RJ01234567 作品\bgm\theme.ogg", @"RJ01234567 作品\bin\Game.exe"));

        Assert.Equal(MediaKind.Game, Single(works, @"RJ01234567 作品\bin").Kind);
        Assert.Equal(MediaKind.Audio, Single(works, @"RJ01234567 作品\bgm\theme.ogg").Kind);
    }

    [Fact]
    public void AudioWorkFolder_ByFormatSubfolder()
    {
        var works = WorkDetector.Detect(Tree(@"作品\mp3\はじまり.mp3", @"作品\mp3\おわり.mp3", @"作品\表紙.png"));

        var work = Assert.Single(works);
        Assert.Equal((MediaKind.Audio, "作品"), (work.Kind, work.SourcePath));
    }

    /// <summary>番号のあとに区切りのない曲も、1 から順にそろっていれば 1 作品（2027-01-02 ユーザー指摘「ただしくよみこめてない」）。</summary>
    [Fact]
    public void AudioWorkFolder_ByRunningNumbers()
    {
        var work = Assert.Single(WorkDetector.Detect(Tree(@"v\作者^架空\架空の作品\1はじまり.wav", @"v\作者^架空\架空の作品\2まんなか.wav", @"v\作者^架空\架空の作品\3おわり.wav", @"v\作者^架空\架空の作品\thumbnail.jpg")));
        Assert.Equal((WorkUnit.Folder, MediaKind.Audio, "架空の作品", @"v\作者^架空\架空の作品\thumbnail.jpg"), (work.Unit, work.Kind, work.Title, work.ThumbnailPath));
    }

    [Theory]
    [InlineData("1はじまり", "2おわり")] // 2 曲だけでは決めない
    [InlineData("1はじまり", "2まんなか", "4おわり")] // 抜けている
    [InlineData("1はじまり", "2まんなか", "2おわり")]
    [InlineData("17146 架空の声", "17155 架空の声", "17198 架空の声")] // 投稿の番号
    [InlineData("1はじまり", "2まんなか", "3おわり", "おまけ")]
    public void AudioFiles_WithoutRunningNumbers_StayApart(params string[] names)
    {
        var works = WorkDetector.Detect(Tree([.. names.Select(n => $@"v\架空の棚\{n}.mp3")]));
        Assert.Equal(names.Length, works.Count);
    }

    [Fact]
    public void AuthorFolder_EachDeepAudioWorkIsOneWork()
    {
        // 2026-11-12 ユーザー指摘「作者フォルダの中に複数作品があると崩れる？」: 深い作品が曲・PDF・画像の 1 つずつに分かれていた
        var works = WorkDetector.Detect(Tree(
            @"6_voice\作者^架空サークル\架空のささやき\01_本編（WAV）\01_SEあり\T01-01_はじまり.wav",
            @"6_voice\作者^架空サークル\架空のささやき\01_本編（WAV）\01_SEあり\T01-02_おわり.wav",
            @"6_voice\作者^架空サークル\架空のささやき\01_本編（WAV）\02_SEなし\T01-01_はじまり.wav",
            @"6_voice\作者^架空サークル\架空のささやき\特典\シナリオ\台本1.pdf",
            @"6_voice\作者^架空サークル\架空のささやき\表紙.jpg",
            @"6_voice\作者^架空サークル\架空の物語\MP3\SE有り\【1】.mp3",
            @"6_voice\作者^架空サークル\架空の物語\MP3\SE有り\【2】.mp3",
            @"6_voice\作者^架空サークル\架空の物語\本編\トラック05.mp4",
            @"6_voice\作者^架空サークル\単体のおまけ.mp3"));

        Assert.Equal(3, works.Count);
        var first = Single(works, @"6_voice\作者^架空サークル\架空のささやき");
        Assert.Equal((MediaKind.Audio, WorkUnit.Folder, 5), (first.Kind, first.Unit, first.Assets.Count));
        Assert.Equal(@"6_voice\作者^架空サークル\架空のささやき\表紙.jpg", first.ThumbnailPath);
        Assert.Equal((MediaKind.Audio, 3), (Single(works, @"6_voice\作者^架空サークル\架空の物語").Kind, Single(works, @"6_voice\作者^架空サークル\架空の物語").Assets.Count));
        Assert.Equal(WorkUnit.File, Single(works, @"6_voice\作者^架空サークル\単体のおまけ.mp3").Unit);
    }

    [Fact]
    public void AudioWork_Cover_PrefersThePackage_AndSkipsOtherWorksAds()
    {
        var works = WorkDetector.Detect(Tree(
            @"作者^架空\架空の声\本編\01_はじまり.wav", @"作者^架空\架空の声\本編\02_おわり.wav",
            @"作者^架空\架空の声\シリーズ続編情報\別の架空作品\ジャケット.jpg",
            @"作者^架空\架空の声\特典\00_限定差分\01_差分.jpg",
            @"作者^架空\架空の声\特典\イラスト\01_ノーマル.jpg",
            @"作者^架空\架空の声\特典\イラスト\05_パッケージ.jpg",
            @"作者^架空\宣伝だけ\本編\01_a.mp3", @"作者^架空\宣伝だけ\本編\02_b.mp3", @"作者^架空\宣伝だけ\他作品の紹介\x.jpg"));

        Assert.Equal(@"作者^架空\架空の声\特典\イラスト\05_パッケージ.jpg", Single(works, @"作者^架空\架空の声").ThumbnailPath);
        // ほかの作品の画像しかなければ、曲のサムネイル（Windows）にする
        var adsOnly = Single(works, @"作者^架空\宣伝だけ");
        Assert.Equal((ThumbnailMode.Shell, @"作者^架空\宣伝だけ\本編\01_a.mp3"), (adsOnly.ThumbnailMode, adsOnly.ThumbnailPath));
    }

    [Fact]
    public void AuthorFolder_DoesNotMergeVideoOrGameFolders_OrFlatPostFolders()
    {
        var works = WorkDetector.Detect(Tree(
            @"作者^架空\動画の作品\本編\a.mp4", @"作者^架空\動画の作品\本編\b.mp4", @"作者^架空\動画の作品\音\c.mp3",
            @"作者^架空\投稿\きょうのひとこと.m4a", @"作者^架空\投稿\あしたのひとこと.m4a"));

        Assert.DoesNotContain(works, w => w.SourcePath == @"作者^架空\動画の作品");
        Assert.Equal(2, works.Count(w => w.SourcePath.StartsWith(@"作者^架空\投稿\", StringComparison.Ordinal) && w.Unit == WorkUnit.File));
    }

    [Fact]
    public void BrowserWork_HtmlWithMediaFolders_IsOneWorkNamedAfterTheFolder()
    {
        // 「A_01.mp3」のような断片を 1 つずつ作品にしない（2026-10-29 ユーザー決定）
        var works = WorkDetector.Detect(Tree(
            @"サイト\架空の夏\架空の夏.html", @"サイト\架空の夏\readme.txt", @"サイト\架空の夏\A_本編.mp4", @"サイト\架空の夏\0_紹介.png",
            @"サイト\架空の夏\data\video\A_1a.mp4", @"サイト\架空の夏\data\voice\A_01.mp3", @"サイト\架空の夏\data\voice\A_02.mp3",
            @"サイト\架空の夏\data\sys\back.png",
            @"サイト\単体.mp4"));

        Assert.Equal(2, works.Count);
        var work = Single(works, @"サイト\架空の夏");
        Assert.Equal((WorkUnit.Folder, MediaKind.Video, "架空の夏"), (work.Unit, work.Kind, work.Title));
        Assert.Equal(WorkDetector.BrowserWorkReason, work.Reason);
        Assert.Equal(@"サイト\架空の夏\A_本編.mp4", work.ThumbnailPath); // 直下の動画
        Assert.Equal(WorkUnit.File, Single(works, @"サイト\単体.mp4").Unit);
    }

    [Fact]
    public void BrowserWork_AudioOnly_IsAudio_AndAnUnrelatedHtmlDoesNotMergeAFolder()
    {
        var works = WorkDetector.Detect(Tree(
            @"x\声の作品\index.htm", @"x\声の作品\data\voice\c3_2a.wav", @"x\声の作品\data\voice\c3_2b.wav",
            @"x\動画集\説明.html", @"x\動画集\春\一話.mp4", @"x\動画集\夏\二話.mp4"));

        Assert.Equal((WorkUnit.Folder, MediaKind.Audio), (Single(works, @"x\声の作品").Unit, Single(works, @"x\声の作品").Kind));
        // 作品名・index 以外の HTML では、まとめない
        Assert.Equal(WorkUnit.File, Single(works, @"x\動画集\春\一話.mp4").Unit);
        Assert.Equal(WorkUnit.File, Single(works, @"x\動画集\夏\二話.mp4").Unit);
    }

    [Fact]
    public void AudioZip_IsAudio_NamedAfterTheFolderInside_WhenTheFileNameIsOnlyAnId()
    {
        // DLsite の音声作品の ZIP: wav 22・イラスト 6・台本の PDF 1（画像より音声が多い）
        var voice = new ZipSummary(Total: 29, Images: 6, Executables: 0, Audio: 22, Video: 0, Pdf: 1, RootFolder: "架空のささやき");
        var works = WorkDetector.Detect(Tree(
            (@"6_voice\RJ01234567.zip", voice),
            (@"6_voice\架空の作品 [RJ07654321].zip", voice with { RootFolder = "中のフォルダー" }),
            (@"6_voice\RJ01111111.zip", voice with { RootFolder = null }),
            (@"6_voice\画集.zip", new ZipSummary(30, 29, 0, 1, 0, 0))));

        var zip = Single(works, @"6_voice\RJ01234567.zip");
        Assert.Equal((MediaKind.Audio, WorkDetector.AudioZipReason, "架空のささやき"), (zip.Kind, zip.Reason, zip.Title));
        Assert.Equal(ThumbnailMode.ZipFirstImage, zip.ThumbnailMode); // 中のイラスト
        Assert.Contains(zip.Facts, f => f.Value == "dlsite:RJ01234567"); // 番号は値として残る
        Assert.Equal("架空の作品", Single(works, @"6_voice\架空の作品 [RJ07654321].zip").Title); // 名前があればファイル名から
        Assert.Equal("RJ01111111", Single(works, @"6_voice\RJ01111111.zip").Title); // 中が 1 つのフォルダーでなければ番号のまま
        Assert.Equal(MediaKind.Manga, Single(works, @"6_voice\画集.zip").Kind); // BGM が 1 曲あるだけの画像の ZIP はマンガ
    }

    [Fact]
    public void Swf_IsAGame_OneFolderWhenItHoldsASingleSwf_OtherwiseOnePerFile()
    {
        var works = WorkDetector.Detect(Tree(
            @"games\架空のシューティング\shooting.swf", @"games\架空のシューティング\config.xml",
            @"games\集めたもの\a.swf", @"games\集めたもの\b.swf",
            @"games\架空のパズル.swf",
            @"games\プロジェクター版\Game.exe", @"games\プロジェクター版\game.swf"));

        var folder = Single(works, @"games\架空のシューティング");
        Assert.Equal((MediaKind.Game, WorkUnit.Folder, WorkDetector.FlashFolderReason), (folder.Kind, folder.Unit, folder.Reason));
        Assert.Equal((MediaKind.Game, WorkUnit.File), (Single(works, @"games\集めたもの\a.swf").Kind, Single(works, @"games\集めたもの\a.swf").Unit));
        Assert.Equal(MediaKind.Game, Single(works, @"games\集めたもの\b.swf").Kind);
        Assert.Equal(MediaKind.Game, Single(works, @"games\架空のパズル.swf").Kind);
        Assert.Equal("EXE を含むフォルダー", Single(works, @"games\プロジェクター版").Reason);
    }

    [Fact]
    public void DatePrefixedAudio_StaysSingleFiles()
    {
        // P8 の日付（8 桁）はトラック番号とみなさない
        var works = WorkDetector.Detect(Tree(@"11 音楽\20230819-曲A.mp3", @"11 音楽\20230820-曲B.mp3"));

        Assert.Equal(2, works.Count);
        Assert.All(works, w => Assert.Equal((MediaKind.Audio, WorkUnit.File), (w.Kind, w.Unit)));
    }

    [Fact]
    public void RjFolderContainingVideo_IsVideoNotAudio()
    {
        // P14: 種類は名前ではなく中身で決める（RJ でも動画だけなら動画）
        var work = Assert.Single(WorkDetector.Detect(Tree(@"RJ01234567\本編.mp4", @"RJ01234567\おまけ.mp4")));

        Assert.Equal((MediaKind.Video, WorkUnit.Folder), (work.Kind, work.Unit));
    }

    [Fact]
    public void GameFolder_WrapperBecomesWork()
    {
        var works = WorkDetector.Detect(Tree(@"50_game\作品 [RJ01234567] v1.2\作品\Game.exe", @"50_game\作品 [RJ01234567] v1.2\作品\data\a.png"));

        var work = Assert.Single(works);
        Assert.Equal((MediaKind.Game, WorkUnit.Folder, @"50_game\作品 [RJ01234567] v1.2"), (work.Kind, work.Unit, work.SourcePath));
        Assert.Contains(work.Assets, a => a.Role == AssetRole.Executable);
    }

    [Fact]
    public void UnrelatedParent_IsNotTreatedAsWrapper()
    {
        var works = WorkDetector.Detect(Tree(@"games\作品\Game.exe"));

        Assert.Equal(@"games\作品", Assert.Single(works).SourcePath);
    }

    [Fact]
    public void CategoryFolder_WithSingleGame_IsNotItselfAWork()
    {
        var works = WorkDetector.Detect(Tree(@"50_game\作品\Game.exe"));

        Assert.Equal(@"50_game\作品", Assert.Single(works).SourcePath);
    }

    [Fact]
    public void Zip_ClassifiedByContents()
    {
        var works = WorkDetector.Detect(Tree(
            (@"m\book.zip", new ZipSummary(3, 3, 0, 0, 0, 0)),
            (@"m\trial.zip", new ZipSummary(2, 0, 1, 0, 0, 0)),
            (@"m\docs.zip", new ZipSummary(5, 1, 0, 0, 0, 0)),
            (@"m\broken.zip", null)));

        Assert.Equal(MediaKind.Manga, Single(works, @"m\book.zip").Kind);
        Assert.Equal(MediaKind.Game, Single(works, @"m\trial.zip").Kind);
        Assert.True(Single(works, @"m\docs.zip").NeedsReview);
        Assert.True(Single(works, @"m\broken.zip").NeedsReview);
    }

    [Fact]
    public void Pdf_IsManga() =>
        Assert.Equal(MediaKind.Manga, Assert.Single(WorkDetector.Detect(Tree(@"m\本.pdf"))).Kind);

    [Fact]
    public void ImageOnlyFolders_AreAlwaysOnePhotoPerFile()
    {
        var works = WorkDetector.Detect(Tree(
            @"pic\CG集\001.png", @"pic\CG集\002.png", @"pic\CG集\差分\003.png",
            @"pic\旅行\20240101_120000_1.jpg", @"pic\@gif\a.gif"));

        Assert.Equal(5, works.Count);
        Assert.All(works, w => Assert.Equal((MediaKind.Image, WorkUnit.File), (w.Kind, w.Unit)));
    }

    [Fact]
    public void RootItselfIsNeverAWork()
    {
        var works = WorkDetector.Detect(Tree(@"01 a.mp3", @"02 b.mp3"));

        Assert.Equal(2, works.Count);
        Assert.All(works, w => Assert.Equal(WorkUnit.File, w.Unit));
    }

    [Fact]
    public void AssetsAreInNaturalOrder()
    {
        var work = Assert.Single(WorkDetector.Detect(Tree(@"作品\10.mp3", @"作品\2.mp3", @"作品\1.mp3")));
        Assert.Equal([@"作品\1.mp3", @"作品\2.mp3", @"作品\10.mp3"], work.Assets.Select(a => a.RelativePath));
    }
}
