using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>
/// AI で画像にタグ（v0.51.0）: WD タガーの前処理・タグの選び方・日本語の表・モデルの取得（大きさと SHA-256）、
/// 右クリックで画像・写真に「AI:」のタグを付け、手で外したタグは付け直さないこと。推論は偽のタガーで確かめる。
/// </summary>
public sealed class AiTagTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public AiTagTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin(), new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    // ---- 名前（翻訳対応表） ----

    [Fact]
    public void Names_TranslateKnownTags_AndKeepTheRestInEnglish()
    {
        var names = AiTagNames.Create(null);

        Assert.True(AiTagNames.BuiltInCount > 9000);
        Assert.Equal("長い髪", names.TagFor("long_hair"));
        Assert.Equal("女性1人", names.TagFor("1girl")); // MediaShelf の表の訳が Gallery の訳（「1人」）より先
        Assert.Equal("傘を持っている", names.TagFor("holding_umbrella")); // Gallery の表から足した行
        Assert.Equal("太もも (thick thighs)", names.TagFor("thick_thighs")); // 「太もも」は thighs が使う → 英語を添える
        Assert.Equal("レースの縁取り", names.TagFor("lace_trim")); // v0.53.0 で訳した行（Gallery の表にもなかった）
        Assert.Equal("クレイジー・オリー (ホロライブ)", names.TagFor("kureiji_ollie")); // Gallery の誤訳（九十九佐命）を直した
        Assert.Equal("イオリ・リン子 (ガンダムビルドファイターズ)", names.TagFor("iori_rinko")); // 調べて訳したキャラクター
        Assert.Equal("アーリ (League of Legends)", names.TagFor("ahri_(league_of_legends)")); // Gallery の誤訳（アカリ）を直した
        Assert.Equal("oozora subaru (work)", names.TagFor("oozora_subaru_(work)")); // 表にない → 英語のまま、_ は空白
        Assert.Equal("困った顔", names.TagFor(">_<")); // v0.53.0 で顔文字にも訳が付いた
        Assert.Equal("._.", names.TagFor("._.")); // 表にない顔文字の _ はそのまま
    }

    [Fact]
    public void BuiltInTable_ReadsWithoutWarnings_AndGivesEachTagItsOwnName()
    {
        using var stream = typeof(AiTagNames).Assembly.GetManifestResourceStream("MediaShelf.AiTags.ja.txt")!;
        using var reader = new StreamReader(stream);
        var (entries, warnings) = AiTagNames.Parse(reader.ReadToEnd());

        Assert.Empty(warnings);
        Assert.Equal(AiTagNames.BuiltInCount, entries.Count);
        // 別の英語のタグが同じ「AI:」のタグにまとまらない
        Assert.Empty(entries.GroupBy(e => MediaShelf.Core.Catalog.TagNames.Key(AiTagNames.Axis + ":" + e.Value))
            .Where(g => g.Count() > 1).Select(g => g.Key));
    }

    [Fact]
    public void Names_UserLinesWin_AndBadLinesAreWarned()
    {
        var names = AiTagNames.Create("# メモ\nlong_hair = ロングヘア\nholding umbrella = 傘を持つ\n\n訳だけ\n=_= = 細目");
        var (entries, warnings) = AiTagNames.Parse("long_hair = ロングヘア\n訳だけ\nsmile =");

        Assert.Equal("ロングヘア", names.TagFor("long_hair"));
        Assert.Equal("傘を持つ", names.TagFor("holding_umbrella"));
        Assert.Equal("細目", names.TagFor("=_="));
        Assert.Equal("笑顔", names.TagFor("smile")); // ほかはアプリの表のまま
        Assert.Single(entries);
        Assert.Equal(["2 行目: 「英語 = 日本語」の形で書いてください", "3 行目: 「英語 = 日本語」の形で書いてください"], warnings);
    }

    // ---- タグの選び方 ----

    [Fact]
    public void Select_UsesTheThresholds_SkipsRatings_AndSortsByScore()
    {
        var labels = WdTagLabel.Parse(new StringReader(
            "tag_id,name,category,count\n1,general,9,10\n2,long_hair,0,10\n3,smile,0,10\n4,架空のキャラ,4,10\n5,別のキャラ,4,10\n"));

        var tags = WdTagger.Select(labels, [0.99f, 0.36f, 0.34f, 0.9f, 0.84f]);

        Assert.Equal(["架空のキャラ", "long_hair"], tags.Select(t => t.Name));
        Assert.Equal([new AiTagScore("general", 0.99f)], WdTagger.Ratings(labels, [0.99f, 0.36f, 0.34f, 0.9f, 0.84f])); // 年齢区分は別に返す（2026-11-21）
        Assert.Throws<InvalidDataException>(() => WdTagger.Select(labels, [0.5f]));
        Assert.Throws<InvalidDataException>(() => WdTagLabel.Parse(new StringReader("name,count\n")));
    }

    /// <summary>
    /// 年齢区分（2026-11-21。MediaShelf Pocket と同じ決め方）: 60% 以上のタグの名前の完全一致（大文字・空白はそろえる）と、
    /// いちばん確からしいモデルの年齢区分のタグ（0.3 を超えたときだけ）の、高いほう。どちらにも当たらなければ一般。
    /// </summary>
    [Fact]
    public void AgeRating_UsesExactTagNames_AndTheModelRating_LikeMediaShelfPocket()
    {
        static AiTagScore T(string name, float score) => new(name, score);

        // Pocket の前の版は部分一致で「collar」が「collarbone」に当たっていた。似た名前・ふつうのタグでは上げない
        Assert.Equal(AgeRating.General, AgeRatingClassifier.Classify([T("long_hair", 0.9f), T("collarbone", 0.9f), T("bikini_armor", 0.9f), T("blush", 0.9f)], []));
        Assert.Equal(AgeRating.R15, AgeRatingClassifier.Classify([T("cleavage", 0.7f)], []));
        Assert.Equal(AgeRating.R18, AgeRatingClassifier.Classify([T("cleavage", 0.7f), T("Completely Nude", 0.65f)], []));
        Assert.Equal(AgeRating.General, AgeRatingClassifier.Classify([T("nipples", 0.59f)], [])); // 60% 未満のタグは見ない
        Assert.Equal(AgeRating.R18, AgeRatingClassifier.Classify([T("nipples", 0.6f)], []));

        Assert.Equal(AgeRating.R18, AgeRatingClassifier.Classify([],
            [T("general", 0.1f), T("sensitive", 0.2f), T("questionable", 0.25f), T("explicit", 0.45f)]));
        Assert.Equal(AgeRating.R15, AgeRatingClassifier.Classify([], [T("sensitive", 0.3f), T("questionable", 0.31f)]));
        Assert.Equal(AgeRating.General, AgeRatingClassifier.Classify([], [T("explicit", 0.3f)])); // 0.3 ちょうどは使わない
        Assert.Equal(AgeRating.General, AgeRatingClassifier.Classify([], [T("sensitive", 0.9f)])); // sensitive は一般
        Assert.Equal(AgeRating.R15, AgeRatingClassifier.Classify([T("bikini", 0.8f)], [T("general", 0.9f)])); // 高いほう
        Assert.Equal(AgeRating.R18, AgeRatingClassifier.Classify([T("bikini", 0.8f)], [T("rating:explicit", 0.9f)])); // 古い書き方も読む
        Assert.Null(AgeRatingClassifier.ForRatingTag("long_hair"));
    }

    [Fact]
    public void Preprocess_PadsToAWhiteSquare_AndUsesBgr()
    {
        using var red = new SKBitmap(new SKImageInfo(8, 4, SKColorType.Bgra8888, SKAlphaType.Premul));
        red.Erase(SKColors.Red);

        var pixels = WdTagger.Preprocess(red, 8);

        Assert.Equal(8 * 8 * 3, pixels.Length);
        float[] At(int x, int y) => pixels.AsSpan((y * 8 + x) * 3, 3).ToArray();
        Assert.All(At(4, 0), v => Assert.True(v > 240, $"上の余白は白: {v}"));
        Assert.All(At(4, 7), v => Assert.True(v > 240, $"下の余白は白: {v}"));
        var (b, g, r) = (At(4, 3)[0], At(4, 3)[1], At(4, 3)[2]);
        Assert.True(r > 240 && b < 40 && g < 40, $"真ん中は赤（BGR の順）: {b} {g} {r}");

        using var clear = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Premul));
        clear.Erase(SKColors.Transparent);
        Assert.All(WdTagger.Preprocess(clear, 4), v => Assert.Equal(255f, v)); // 透明は白
    }

    [Fact]
    public void Decode_ReadsJapanesePaths_AndTiffThroughWindows_AndExplainsUnreadableFiles()
    {
        var directory = _temp.Combine("読み込み");
        Directory.CreateDirectory(directory);
        var png = Path.Combine(directory, "赤い画像.png");
        using (var red = new SKBitmap(6, 3))
        {
            red.Erase(SKColors.Red);
            using var stream = File.Create(png);
            red.Encode(stream, SKEncodedImageFormat.Png, 100);
        }
        var tiff = Path.Combine(directory, "青い画像.tif"); // Skia は TIFF を読めない → Windows（WIC）で読む
        var blue = System.Windows.Media.Imaging.BitmapSource.Create(5, 4, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null,
            Enumerable.Repeat(new byte[] { 255, 0, 0, 255 }, 20).SelectMany(p => p).ToArray(), 5 * 4);
        var encoder = new System.Windows.Media.Imaging.TiffBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(blue));
        using (var stream = File.Create(tiff))
            encoder.Save(stream);
        var broken = Path.Combine(directory, "壊れた.avif");
        File.WriteAllBytes(broken, [1, 2, 3, 4]);

        using (var bitmap = WdTagger.Decode(png))
            Assert.Equal((6, 3, SKColors.Red), (bitmap.Width, bitmap.Height, bitmap.GetPixel(2, 1)));
        using (var bitmap = WdTagger.Decode(tiff))
            Assert.Equal((5, 4, SKColors.Blue), (bitmap.Width, bitmap.Height, bitmap.GetPixel(2, 1)));
        var error = Assert.Throws<InvalidDataException>(() => WdTagger.Decode(broken));
        Assert.Contains(".avif", error.Message);
    }

    // ---- モデルの取得 ----

    private static AiModelFile FileOf(string name, byte[] bytes) =>
        new(name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));

    [Fact]
    public async Task Install_FetchesThePinnedRevision_AndChecksTheHash()
    {
        var (model, labels) = ("偽のモデル"u8.ToArray(), "tag_id,name,category,count\n"u8.ToArray());
        var server = new FakeServer(new() { ["model.onnx"] = model, ["selected_tags.csv"] = labels });
        var files = new[] { FileOf("model.onnx", model), FileOf("selected_tags.csv", labels) };
        var directory = _temp.Combine("models");
        long last = 0;

        await AiTagModel.InstallAsync(new HttpClient(server), directory, new SyncProgress(b => last = b), CancellationToken.None, files);

        Assert.True(AiTagModel.IsInstalled(directory, files));
        Assert.Equal(model.Length + labels.Length, last);
        Assert.All(server.Requested, uri => Assert.StartsWith(
            "https://huggingface.co/SmilingWolf/wd-vit-tagger-v3/resolve/7f6b584d0bd3f55c4531f14ba3d4761b2bccdc0f/", uri.ToString()));
        Assert.Empty(Directory.GetFiles(directory, "*.part"));

        // 2 回目は取らない
        server.Requested.Clear();
        await AiTagModel.InstallAsync(new HttpClient(server), directory, null, CancellationToken.None, files);
        Assert.Empty(server.Requested);
    }

    [Fact]
    public async Task Install_WithADifferentFile_LeavesNothing()
    {
        var expected = "本物"u8.ToArray();
        var server = new FakeServer(new() { ["model.onnx"] = "偽物"u8.ToArray() }); // 同じ大きさで中身が違う
        var directory = _temp.Combine("models");
        var files = new[] { FileOf("model.onnx", expected) };

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            AiTagModel.InstallAsync(new HttpClient(server), directory, null, CancellationToken.None, files));

        Assert.Contains("SHA-256", error.Message);
        Assert.Empty(Directory.GetFiles(directory));
        Assert.False(AiTagModel.IsInstalled(directory, files));

        var longer = new FakeServer(new() { ["model.onnx"] = "本物より長い"u8.ToArray() });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AiTagModel.InstallAsync(new HttpClient(longer), directory, null, CancellationToken.None, files));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task Shell_InstallsTheModelFromSettings_AndShowsTheState()
    {
        var bytes = "偽のモデル"u8.ToArray();
        var shell = Shell();
        shell.AiModelFiles = [FileOf("model.onnx", bytes)];
        shell.AiModelHttp = new HttpClient(new FakeServer(new() { ["model.onnx"] = bytes }));
        Assert.Equal("未導入", shell.AiModelStatus);

        await shell.InstallAiModelCommand.ExecuteAsync(null);

        Assert.True(shell.IsAiModelInstalled);
        Assert.Equal("導入済み", shell.AiModelStatus);
        Assert.True(File.Exists(Path.Combine(_temp.Combine("data"), "models", "wd-vit-tagger-v3", "model.onnx")));
        Assert.False(shell.InstallAiModelCommand.CanExecute(null));
    }

    [Fact]
    public async Task Shell_InstallFailure_IsShown()
    {
        var shell = Shell();
        shell.AiModelFiles = [FileOf("model.onnx", "本物"u8.ToArray())];
        shell.AiModelHttp = new HttpClient(new FakeServer([])); // 404

        await shell.InstallAiModelCommand.ExecuteAsync(null);

        Assert.False(shell.IsAiModelInstalled);
        Assert.StartsWith("未導入（", shell.AiModelStatus);
    }

    // ---- 閉じたあとの続き（2026-12-19。docs/design/features/background-jobs.md） ----

    [Fact]
    public async Task ClosedHalfway_ContinuesWithTheRest_NextTime()
    {
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var images = shell.Works.Where(w => ShellViewModel.IsAiTagTarget(w.Work)).Select(w => w.Work).ToList();
        Assert.True(images.Count >= 2);
        // 1 枚だけ付け終えて閉じた
        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.First(w => w.Work.Id == images[0].Id));
        Assert.Single(tagger.Seen);
        SpinWait.SpinUntil(() => _library.Jobs.Load() is [{ State: MediaShelf.Core.Jobs.JobState.Done }], 10_000); // 記録は裏で書く
        var ended = Assert.Single(_library.Jobs.Load());
        Assert.Equal((MediaShelf.Core.Jobs.JobState.Done, null), (ended.State, ended.Mark));
        var now = DateTime.UtcNow;
        _library.Jobs.Save(new("途中の作業", "ai-tags", "AI のタグを付ける", MediaShelf.Core.Jobs.JobPriority.Started, MediaShelf.Core.Jobs.JobState.Running,
            System.Text.Json.JsonSerializer.Serialize(images.Select(w => w.Id)), null, now, now));

        var next = new FakeTagger();
        var again = Shell(next);
        await again.ResumeJobsAsync();
        Assert.Equal(images.Count - 1, next.Seen.Count); // 付け終えた分は読まない
        again.StopPlaybackForExit(); // 裏で書き終わるのを待つ
        Assert.DoesNotContain(_library.Jobs.Load(), j => j.Id == "途中の作業" || j.State == MediaShelf.Core.Jobs.JobState.Running);

        var third = new FakeTagger();
        await Shell(third).ResumeJobsAsync(); // もう続きはない
        Assert.Empty(third.Seen);
    }

    // ---- 右クリックで付ける ----

    private ShellViewModel Shell(IImageTagger? tagger = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs(),
            thumbnails: new ThumbnailService(_temp.Combine("thumbs"), new CoverShell()), dataDirectory: _temp.Combine("data")));
        if (tagger is not null)
        {
            var model = "偽のモデル"u8.ToArray();
            shell.AiModelFiles = [FileOf("model.onnx", model)];
            var directory = AiTagModel.DirectoryIn(_temp.Combine("data"));
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "model.onnx"), model);
            shell.AiTaggerFactory = _ => tagger;
        }
        shell.Reload();
        return shell;
    }

    private static List<WorkRow> SelectAll(ShellViewModel shell, Func<WorkRow, bool> which)
    {
        var rows = shell.Works.Where(which).ToList();
        shell.SelectedItem = rows[0];
        foreach (var row in rows)
            row.IsSelected = true;
        shell.NotifyListSelectionChanged();
        return rows;
    }

    private IReadOnlyList<string> TagsOf(string id) => _library.ListWorks([id]).Single().Tags;

    [Fact]
    public async Task TagWithAi_TagsImagesPhotosAndMangaCovers_UnderAi_AndRemovedTagsStayRemoved()
    {
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var rows = SelectAll(shell, _ => true);
        var targets = rows.Where(r => ShellViewModel.IsAiTagTarget(r.Work)).ToList();
        Assert.True(targets.Count >= 2);
        Assert.True(shell.CanTagWithAiMenu);
        Assert.Equal($"AI でタグを付ける（{targets.Count} 件）", shell.TagWithAiMenuText);

        await shell.TagWithAiCommand.ExecuteAsync(rows[0]);

        // 画像・写真はそのファイルを、マンガ（ZIP・CBZ・PDF）は表紙を一時ファイルにして読み、読んだら消す（v0.53.0）
        Assert.Contains(targets, t => t.Work.Kind == MediaShelf.Core.Model.MediaKind.Manga);
        Assert.DoesNotContain(targets, t => t.Work.Kind is MediaShelf.Core.Model.MediaKind.Video or MediaShelf.Core.Model.MediaKind.Audio
            or MediaShelf.Core.Model.MediaKind.Game);
        // 画像はルートと合わせた実在のパスで渡す（v0.53.1: 相対パスのまま渡して読めなかった）
        Assert.Empty(tagger.Missing);
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        var images = targets.Where(t => t.Work.Kind != MediaShelf.Core.Model.MediaKind.Manga).Select(t => Path.Combine(rootPath, t.Work.SourcePath));
        Assert.Equal(images.Order(), tagger.Seen.Where(p => !p.Contains("ai-covers", StringComparison.Ordinal)).Order());
        var covers = tagger.Seen.Where(p => p.Contains("ai-covers", StringComparison.Ordinal)).ToList();
        Assert.Equal(targets.Count(t => t.Work.Kind == MediaShelf.Core.Model.MediaKind.Manga), covers.Count);
        Assert.All(covers, c => Assert.False(File.Exists(c)));
        Assert.Equal($"AI のタグを {targets.Count * 2} 件付け、年齢区分を {targets.Count} 件決めました（一般 {targets.Count}）", shell.StatusText);
        Assert.All(targets, t => Assert.Equal(["smile のような何か", "長い髪"], TagsOf(t.Work.Id).Order(StringComparer.Ordinal)));
        Assert.All(rows.Except(targets), r => Assert.DoesNotContain("長い髪", TagsOf(r.Work.Id))); // 対象でない作品には付けない
        Assert.False(shell.IsAiTagging);

        // 手で外したタグは、もう一度指示しても戻らない。v0.54.0: AI のタグを付けた作品は読み直さない（2026-11-04 ユーザー決定）
        var first = targets[0].Work.Id;
        Assert.Null(_library.SetTagsForWorks(_library.ListWorks([first]), ["smile のような何か"], []));
        tagger.Seen.Clear();
        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == first));
        Assert.Equal(["smile のような何か"], TagsOf(first));
        Assert.Empty(tagger.Seen);
        Assert.Equal($"選んだ {targets.Count} 件は、すべて AI のタグと年齢区分を付け済みです（付け直すときは、右クリックの「AI のタグと年齢区分を外す」のあとにもう一度）", shell.StatusText);

        // 付け済みと、まだの作品を一緒に選ぶと、まだの作品だけを読む
        Assert.Equal(2, _library.RemoveAiTags([targets[1].Work.Id])); // その作品の AI のタグ 2 つ
        var again = SelectAll(shell, w => ShellViewModel.IsAiTagTarget(w.Work));
        await shell.TagWithAiCommand.ExecuteAsync(again[0]);
        Assert.Single(tagger.Seen);
        Assert.Equal($"AI のタグを 2 件付け、年齢区分を 1 件決めました（一般 1）・付け済みの {targets.Count - 1} 件は飛ばしました", shell.StatusText);
    }

    /// <summary>
    /// 2026-11-21（ユーザー希望「AI分析でSFWかR-15かR-18か自動でタグ付けして保存するようにしてほしい」）: AI で読むと年齢区分も決めて保存する。
    /// AI の区分はフォルダーの既定より先（同日のユーザー決定「AI を優先する」）、手で決めた区分よりあと。一覧の区分・ぼかし・右クリックの項目に出る。
    /// 「AI のタグと年齢区分を外す」で外すと、フォルダーの既定に戻る。
    /// </summary>
    [Fact]
    public async Task TagWithAi_DecidesTheAgeRating_BeforeTheFolderDefault_ButAfterYourOwn()
    {
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        var rootId = _library.GetRoots().Single().Root.Id;
        _library.SetFolderSetting(new FolderSetting(rootId, "", null, AgeRating.R18)); // ライブラリ全体の既定は R18
        var answers = new Dictionary<string, AiImageAnalysis>(StringComparer.OrdinalIgnoreCase);
        var tagger = new RatingTagger(path => answers.TryGetValue(path, out var answer) ? answer
            : new([new("long_hair", 0.9f)], [new("general", 0.9f), new("explicit", 0.05f)]));
        var shell = TestShell.ShowAllMedia(Shell(tagger));
        var images = shell.Works.Select(w => w.Work).Where(w => ShellViewModel.IsAiTagTarget(w) && w.Kind != MediaKind.Manga).Take(4).ToList();
        Assert.Equal(4, images.Count);
        var (explicitTag, questionable, manual, general) = (images[0], images[1], images[2], images[3]);
        answers[Path.Combine(rootPath, explicitTag.SourcePath)] = new([new("long_hair", 0.9f), new("nipples", 0.8f)], [new("general", 0.6f)]);
        answers[Path.Combine(rootPath, questionable.SourcePath)] = new([new("long_hair", 0.9f)], [new("general", 0.2f), new("questionable", 0.7f)]);
        _library.SetWorkAgeRating(manual, AgeRating.R15); // 手で決めた区分
        shell.Reload();
        var rows = SelectAll(shell, w => ShellViewModel.IsAiTagTarget(w.Work));
        Assert.Equal("R18（フォルダー）", shell.Works.Single(w => w.Work.Id == general.Id).AgeLabel);

        await shell.TagWithAiCommand.ExecuteAsync(rows[0]);

        Assert.Contains($"年齢区分を {rows.Count} 件決めました（R18 1・R15 1・一般 {rows.Count - 2}。手で決めた区分のある 1 件は、そちらを使います）", shell.StatusText);
        AgeRating? Ai(WorkSummary work) => _library.ListWorks([work.Id]).Single().AiAgeRating;
        Assert.Equal((AgeRating.R18, AgeRating.R15, AgeRating.General, AgeRating.General), (Ai(explicitTag), Ai(questionable), Ai(manual), Ai(general)));
        WorkRow Row(WorkSummary work) => shell.Works.Single(w => w.Work.Id == work.Id);
        Assert.Equal(("R18（AI）", "R15（AI）", "R15", "一般（AI）"), (Row(explicitTag).AgeLabel, Row(questionable).AgeLabel, Row(manual).AgeLabel, Row(general).AgeLabel));
        Assert.Equal(AgeRating.General, Row(general).Work.EffectiveAgeRating); // フォルダーの R18 より AI の一般が先
        Assert.Equal(AgeRating.R15, Row(manual).Work.EffectiveAgeRating); // 手で決めた区分は AI より先
        Assert.Equal("AI の判定に従う（一般）", Row(manual).InheritedAgeText);
        Assert.True(Row(explicitTag).IsBlurred); // 既定は R18 をぼかす
        Assert.False(Row(general).IsBlurred);
        Assert.All(shell.Works.Where(w => !ShellViewModel.IsAiTagTarget(w.Work) && w.Work.Kind != MediaKind.Manga), w => Assert.Equal("R18（フォルダー）", w.AgeLabel));
        Assert.DoesNotContain(TagsOf(explicitTag.Id), t => t.Contains("general", StringComparison.Ordinal)); // 年齢区分のタグはタグにしない

        // 外すと、フォルダーの既定に戻る
        foreach (var row in shell.Works)
            row.IsSelected = false;
        shell.NotifyListSelectionChanged();
        await shell.RemoveAiTagsCommand.ExecuteAsync(Row(general));
        Assert.Equal("AI のタグを 1 件外しました・AI が決めた年齢区分を 1 件外しました", shell.StatusText);
        Assert.Null(Ai(general));
        Assert.Equal("R18（フォルダー）", Row(general).AgeLabel);
        Assert.Equal("フォルダーに従う（R18）", Row(general).InheritedAgeText);
        Assert.True(Row(general).IsBlurred);
    }

    /// <summary>
    /// 2026-11-21: 前の版で AI のタグだけを付けた作品（年齢区分がない）は、もう一度「AI でタグを付ける」を選ぶと読み直して区分を決める。
    /// 付けた覚えのあるタグは付け直さない（手で外したタグも戻らない）。
    /// </summary>
    [Fact]
    public async Task TagWithAi_ReadsWorksTaggedByAnOlderVersionAgain_OnlyToDecideTheAgeRating()
    {
        var tagger = new FakeTagger();
        var shell = TestShell.ShowAllMedia(Shell(tagger));
        var work = shell.Works.Select(w => w.Work).First(w => ShellViewModel.IsAiTagTarget(w) && w.Kind != MediaKind.Manga);
        _library.ApplyAiTags(new Dictionary<string, IReadOnlyList<(string Name, double Score)>> { [work.Id] = [("長い髪", 0.9), ("smile のような何か", 0.7)] });
        Assert.Null(_library.SetTagsForWorks(_library.ListWorks([work.Id]), ["smile のような何か"], [])); // 「長い髪」は手で外した
        shell.Reload();
        Assert.Null(shell.Works.Single(w => w.Work.Id == work.Id).Work.AiAgeRating);

        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == work.Id));

        Assert.Single(tagger.Seen);
        Assert.Equal("AI のタグを 0 件付け、年齢区分を 1 件決めました（一般 1）", shell.StatusText);
        Assert.Equal(["smile のような何か"], TagsOf(work.Id));
        Assert.Equal(AgeRating.General, _library.ListWorks([work.Id]).Single().AiAgeRating);

        // 区分を決めたあとは読み直さない
        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == work.Id));
        Assert.Single(tagger.Seen);
    }

    /// <summary>
    /// v0.68.0（2026-11-05 ユーザー決定「AI: は名前から消す」「信頼率が60%以下のものは出さない」）: 信頼率を残し、60% 以下は付けない。
    /// 自分で前から付けていた同じ名前のタグは 1 つにまとまり、「AI のタグを外す」でも外さない。名前を変えても信頼率は付いてくる。
    /// </summary>
    [Fact]
    public async Task TagWithAi_KeepsTheScore_SkipsSixtyPercentAndBelow_AndLeavesYourOwnSameNamedTag()
    {
        var shell = Shell(new FakeTagger());
        var row = shell.Works.First(w => ShellViewModel.IsAiTagTarget(w.Work));
        var id = row.Work.Id;
        Assert.Null(_library.SetTagsForWorks(_library.ListWorks([id]), ["長い髪"], [])); // 先に自分で付けていた
        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == id));

        Assert.Equal(["smile のような何か", "長い髪"], TagsOf(id).Order(StringComparer.Ordinal)); // 「ちょうど60%」は付かない
        var scores = _library.GetAiTagScores(id);
        Assert.Equal(0.9, scores["長い髪"]!.Value, 3);
        Assert.Equal(0.7, scores["smile のような何か"]!.Value, 3);
        Assert.True(_library.ListWorks([id]).Single().HasAiTags);

        var tag = _library.GetTagInfos().Single(t => t.Name == "smile のような何か");
        Assert.Null(_library.RenameTag(tag, "ほほえみ"));
        Assert.Equal(0.7, _library.GetAiTagScores(id)["ほほえみ"]!.Value, 3);

        Assert.Equal(1, _library.RemoveAiTags([id])); // AI が足した「ほほえみ」だけ
        Assert.Equal(["長い髪"], TagsOf(id));
        Assert.Empty(_library.GetAiTagScores(id));
        Assert.False(_library.ListWorks([id]).Single().HasAiTags);
    }

    /// <summary>v0.68.0: 前の版の「AI:長い髪」は「長い髪」になり、自分の同じ名前のタグ・別名へまとまる。付けた覚え・整理の規則も付け替える。</summary>
    [Fact]
    public void Migrating_RemovesTheAiPrefix_AndMergesIntoSameNamedTags()
    {
        var path = _temp.Combine("old", "library.db");
        var old = new CatalogDatabase(path, Schema.Migrations.Take(24).ToList());
        old.Migrate();
        using (var connection = old.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO volumes (id, volume_guid, serial, label, last_mount, last_seen_at) VALUES ('v1', 'g1', 1, 'X', 'X:\', '2026-01-01');
                INSERT INTO library_roots (id, volume_id, relative_root, root_key, display_name, created_at) VALUES ('r1', 'v1', 'lib', 'LIB', 'lib', '2026-01-01');
                INSERT INTO works (id, root_id, source_path, path_key, unit, kind, title, created_at, updated_at)
                    VALUES ('w1', 'r1', 'a.png', 'A', 'file', 'image', 'a', '2026-01-01', '2026-01-01'),
                           ('w2', 'r1', 'b.png', 'B', 'file', 'image', 'b', '2026-01-01', '2026-01-01');
                INSERT INTO tags (id, name, name_key, created_at) VALUES
                    ('t1', 'AI:長い髪', 'ai:長い髪', '2026-01-01'), ('t2', '長い髪', '長い髪', '2026-01-01'),
                    ('t3', 'AI:空', 'ai:空', '2026-01-01'), ('t4', 'AI:笑顔', 'ai:笑顔', '2026-01-01'), ('t5', 'スマイル', 'スマイル', '2026-01-01');
                INSERT INTO tag_aliases (alias_key, alias, tag_id, created_at) VALUES ('笑顔', '笑顔', 't5', '2026-01-01');
                INSERT INTO work_tags (work_id, tag_id, added_at) VALUES
                    ('w1', 't1', '2026-01-01'), ('w1', 't2', '2026-01-01'), ('w2', 't1', '2026-01-01'), ('w2', 't3', '2026-01-01'), ('w2', 't4', '2026-01-01');
                INSERT INTO auto_tags (work_id, tag_key, created_at) VALUES
                    ('w1', 'ai:長い髪', '2026-01-01'), ('w2', 'ai:長い髪', '2026-01-01'), ('w2', 'ai:空', '2026-01-01'), ('w2', 'ai:笑顔', '2026-01-01'),
                    ('w2', '自動のタグ', '2026-01-01');
                """;
            command.ExecuteNonQuery();
        }

        var migrated = new CatalogDatabase(path);
        migrated.Migrate();

        var store = new CatalogStore(migrated);
        var works = store.ListWorks().ToDictionary(w => w.Id);
        Assert.Equal(["長い髪"], works["w1"].Tags);
        Assert.Equal(["スマイル", "空", "長い髪"], works["w2"].Tags.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(store.GetTagInfos(), t => t.Name.StartsWith("AI:", StringComparison.Ordinal));
        Assert.False(works["w1"].HasAiTags); // 自分で付けていた「長い髪」は AI が足したものではない
        Assert.True(works["w2"].HasAiTags);
        Assert.Equal(["w1", "w2"], store.GetAiTaggedWorkIds().Order(StringComparer.Ordinal));
        Assert.Equal(["スマイル", "空", "長い髪"], store.GetAiTagScores("w2").Keys.Order(StringComparer.Ordinal));
        Assert.All(store.GetAiTagScores("w2").Values, Assert.Null); // 前の版の信頼率は分からない
        Assert.Equal(3, store.RemoveAiTags(["w2"])); // w2 の AI のタグ 3 つ
        Assert.Equal(["長い髪"], store.ListWorks(["w1"]).Single().Tags); // w1 の自分のタグは残る
        store.RemoveAiTags();
        Assert.Equal(["長い髪"], store.ListWorks(["w1"]).Single().Tags);
    }

    [Fact]
    public async Task TagWithAi_ShowsItsProgressInItsOwnSlot_NotInTheMessage()
    {
        // v0.54.0: 進み具合は作業ごとの欄に出す（走査と AI の進み具合が 1 つの文を取り合ってちかちかしていた。2026-11-04 ユーザー指摘）
        ShellViewModel? shell = null;
        var seen = new List<(string Message, string[] Activities)>();
        var tagger = new FakeTagger { OnTag = () => seen.Add((shell!.StatusText, shell.Activities.Select(a => a.Text).ToArray())) };
        shell = Shell(tagger);
        shell.StatusText = "前の知らせ";
        var rows = SelectAll(shell, w => ShellViewModel.IsAiTagTarget(w.Work));

        await shell.TagWithAiCommand.ExecuteAsync(rows[0]);

        Assert.Equal(rows.Count, seen.Count);
        Assert.All(seen, s => Assert.Equal("前の知らせ", s.Message)); // 知らせの欄は書き換えない
        Assert.All(seen, s => Assert.StartsWith("AI でタグを付けています… ", Assert.Single(s.Activities)));
        Assert.Empty(shell.Activities); // 終わったら欄を消す
        Assert.StartsWith("AI のタグを ", shell.StatusText);
    }

    [Fact]
    public async Task RemoveAiTags_RemovesOnlyAiTags_AndTaggingAgainAddsThemBack()
    {
        var shell = Shell(new FakeTagger());
        var row = shell.Works.First(w => ShellViewModel.IsAiTagTarget(w.Work));
        var id = row.Work.Id;
        Assert.Null(_library.SetTagsForWorks(_library.ListWorks([id]), ["自分のタグ"], []));
        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == id));
        Assert.Equal(3, TagsOf(id).Count);

        await shell.RemoveAiTagsCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == id));

        Assert.Equal(["自分のタグ"], TagsOf(id));
        Assert.Equal("AI のタグを 2 件外しました・AI が決めた年齢区分を 1 件外しました", shell.StatusText);
        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == id));
        Assert.Equal(3, TagsOf(id).Count); // まとめて外したあとは、指示すれば付け直す

        // 2026-11-22: 設定の「すべて外す」は、ライブラリの外のファイルを AI で読んだ結果も消す
        _library.SaveFileAiResults([(_temp.Combine("ライブラリの外", "架空の画像.png"), 10, DateTime.UtcNow, AgeRating.General, [("長い髪", 0.9)])]);
        await shell.RemoveAllAiTagsCommand.ExecuteAsync(null);
        Assert.Equal(["自分のタグ"], TagsOf(id));
        Assert.False(_library.HasFileAiResults());
        Assert.Equal("AI のタグを 2 件外しました・AI が決めた年齢区分を 1 件外しました・ライブラリの外のファイル 1 件の AI のタグと年齢区分を外しました", shell.StatusText);
    }

    [Fact]
    public async Task TagWithAi_UsesTheBuiltInDanbooruTable_CountsUnreadableImages_AndCanBeStopped()
    {
        var tagger = new FakeTagger { FailFirst = true };
        var shell = Shell(tagger);
        var rows = SelectAll(shell, w => ShellViewModel.IsAiTagTarget(w.Work));

        await shell.TagWithAiCommand.ExecuteAsync(rows[0]);

        Assert.Contains("読めない画像 1 件（", shell.StatusText); // 1 枚目の名前と理由も出す
        Assert.Contains(rows.Skip(1), r => TagsOf(r.Work.Id).Contains("長い髪"));

        ShellViewModel? other = null;
        var stopping = new FakeTagger { OnTag = () => other!.CancelAiTaggingCommand.Execute(null) };
        other = Shell(stopping);
        var all = SelectAll(other, w => ShellViewModel.IsAiTagTarget(w.Work));
        _library.RemoveAiTags();
        await other.TagWithAiCommand.ExecuteAsync(all[0]);
        Assert.Single(stopping.Seen);
        Assert.EndsWith($"（1 / {all.Count} 件で止めました）", other.StatusText);
    }

    /// <summary>ほかの接続（走査の代わり）で DB の書き込みを押さえる。Dispose で放す。</summary>
    private Microsoft.Data.Sqlite.SqliteConnection HoldWriteLock()
    {
        var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = _temp.Combine("data", "library.db"),
            Pooling = false,
        }.ToString());
        connection.Open();
        using var begin = connection.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE;";
        begin.ExecuteNonQuery();
        return connection;
    }

    [Fact]
    public async Task TagWithAi_WaitsWhileTheLibraryIsBusy_ThenSaves()
    {
        // v0.53.2: 起動時の走査し直し（大きいルートを 1 回で書く）と重なると「database is locked」でアプリが落ちていた
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var rows = SelectAll(shell, w => ShellViewModel.IsAiTagTarget(w.Work));
        var statuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
        shell.Activities.CollectionChanged += (_, e) => // v0.54.0: 進み具合は AI のタグの欄に出る
        {
            foreach (StatusActivity activity in e.NewItems ?? Array.Empty<StatusActivity>())
                activity.PropertyChanged += (_, _) => statuses.Enqueue(activity.Text);
        };
        var held = HoldWriteLock();
        var release = Task.Delay(TimeSpan.FromSeconds(6.5)).ContinueWith(_ => held.Dispose(), TaskScheduler.Default); // busy_timeout（5 秒）より長く押さえる

        await shell.TagWithAiCommand.ExecuteAsync(rows[0]);
        await release;

        Assert.Equal($"AI のタグを {rows.Count * 2} 件付け、年齢区分を {rows.Count} 件決めました（一般 {rows.Count}）", shell.StatusText);
        // v0.53.3: 待っている間は「1 / 1」のまま止まって見えないよう、待っていると出す
        Assert.Contains(statuses, s => s.StartsWith("AI のタグを保存するのを待っています（ライブラリが使用中・走査中など）", StringComparison.Ordinal));
        Assert.All(rows, r => Assert.Contains("長い髪", TagsOf(r.Work.Id)));
    }

    [Fact]
    public async Task TagWithAi_WhenTheLibraryStaysBusy_ReportsInsteadOfCrashing()
    {
        var shell = Shell(new FakeTagger());
        shell.AiSaveWaitLimit = TimeSpan.Zero;
        var rows = SelectAll(shell, w => ShellViewModel.IsAiTagTarget(w.Work));

        using (HoldWriteLock())
            await shell.TagWithAiCommand.ExecuteAsync(rows[0]); // 例外を外へ出さない

        Assert.StartsWith("AI のタグを途中で保存できませんでした: ライブラリが使用中（走査中など）のため", shell.StatusText);
        Assert.False(shell.IsAiTagging);
        Assert.True(shell.TagWithAiCommand.CanExecute(rows[0])); // もう一度指示できる
    }

    [Fact]
    public async Task TagWithAi_WithoutTheModel_AsksToInstallIt()
    {
        var shell = Shell();
        var row = shell.Works.First(w => ShellViewModel.IsAiTagTarget(w.Work));

        await shell.TagWithAiCommand.ExecuteAsync(row);

        Assert.StartsWith("先に設定の「ライブラリ」の「タグ」で、AI のモデルを入れてください", shell.StatusText);
        var other = shell.Works.First(w => !ShellViewModel.IsAiTagTarget(w.Work));
        await shell.TagWithAiCommand.ExecuteAsync(other);
        Assert.Equal("AI でタグを付けられるのは、画像（GIF・写真を含む）と、ドキュメント（表紙）の作品です", shell.StatusText);
    }

    /// <summary>
    /// 本物のモデルで架空の画像を読む（MEDIASHELF_WD_MODEL にモデルのフォルダーがあるときだけ。約 379 MB なので普段は飛ばす）。
    /// </summary>
    [Fact]
    public void RealModel_ReadsAFictionalImage()
    {
        if (Environment.GetEnvironmentVariable("MEDIASHELF_WD_MODEL") is not { Length: > 0 } directory || !AiTagModel.IsInstalled(directory))
            return;
        var path = _temp.Combine("架空の画像.png");
        using (var bitmap = new SKBitmap(448, 448))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 6 };
            canvas.DrawCircle(224, 224, 150, paint);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
        }
        using var tagger = new WdTagger(directory);

        var tags = tagger.Tag(path);
        var analysis = tagger.Analyze(path); // 2026-11-21: 年齢区分のタグも読む

        Assert.NotEmpty(tags);
        Assert.Equal(tags, analysis.Tags);
        Assert.Equal(["general", "sensitive", "questionable", "explicit"], analysis.Ratings.Select(r => r.Name));
        Assert.Equal(AgeRating.General, AgeRatingClassifier.Classify(analysis.Tags, analysis.Ratings)); // 架空の丸の絵は一般
        Assert.All(tags, t => Assert.InRange(t.Score, WdTagger.GeneralThreshold, 1f));
        Assert.Contains(tags, t => t.Name == "monochrome");

        // 色の順（BGR）が合っていれば、赤い背景は赤と読む
        var redPath = _temp.Combine("架空の赤い画像.png");
        using (var bitmap = new SKBitmap(448, 448))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Red);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(redPath, data.ToArray());
        }
        var red = tagger.Tag(redPath);
        Assert.Contains(red, t => t.Name.StartsWith("red_", StringComparison.Ordinal));
        Assert.DoesNotContain(red, t => t.Name.StartsWith("blue_", StringComparison.Ordinal));
        // 読んだタグは見返せるように一時フォルダーに書く（前はモデルの隣に書いていた。アプリが使っているモデルのフォルダーを渡しても、そこには書かない）
        var report = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", "wd-real-tags.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllLines(report,
            [.. tags.Select(t => $"{t.Name} {t.Score:F3}"), "--", .. analysis.Ratings.Select(t => $"{t.Name} {t.Score:F3}"), "--", .. red.Select(t => $"{t.Name} {t.Score:F3}")]);
    }

    /// <summary>PDF の表紙（Windows のサムネイル）の代わりに、小さな画像を返す。</summary>
    private sealed class CoverShell : IShellThumbnailProvider
    {
        public RawImage? GetThumbnail(string fullPath, int size, bool iconOnly) => new(8, 8, new byte[8 * 8 * 4]);
    }


    /// <summary>v0.79.0（2026-11-06 ユーザー希望）: 設定を入れると、走査で新しく登録した画像だけに AI のタグを付ける。切っていれば付けない。</summary>
    [Fact]
    public async Task AiTagOnRegister_TagsOnlyNewlyRegisteredImages_WhenTheSettingIsOn()
    {
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var root = _library.GetRoots().Single().CurrentPath!;
        var picture = Directory.GetFiles(root, "*.png", SearchOption.AllDirectories).First();

        Assert.True(shell.AiTagWhenRegistered); // v0.80.0: 既定は付ける（2026-11-06 ユーザー希望「最初から入れてほしい」）
        shell.AiTagWhenRegistered = false;
        // 切っているとき: 新しい画像があっても付けない
        File.Copy(picture, Path.Combine(Path.GetDirectoryName(picture)!, "新しい画像1.png"));
        await shell.ScanAllCommand.ExecuteAsync(null);
        await shell.RegisteredAiTagging;
        Assert.Empty(tagger.Seen);

        shell.AiTagWhenRegistered = true;
        var added = Path.Combine(Path.GetDirectoryName(picture)!, "新しい画像2.png");
        File.Copy(picture, added);
        await shell.ScanAllCommand.ExecuteAsync(null);
        await shell.RegisteredAiTagging;

        Assert.Equal([added], tagger.Seen); // 前からあった作品（新しい画像1 を含む）は読まない
        var work = _library.ListWorks().Single(w => w.SourcePath.EndsWith("新しい画像2.png", StringComparison.Ordinal));
        Assert.Contains("長い髪", work.Tags);
        Assert.Contains("登録した 1 件に AI のタグを", shell.StatusText);

        // 新しい作品がない走査では動かない
        await shell.ScanAllCommand.ExecuteAsync(null);
        await shell.RegisteredAiTagging;
        Assert.Single(tagger.Seen);
    }

    /// <summary>タグを付けている間に登録した作品は、終わってから付ける（前は飛ばしたままだった）。</summary>
    [Fact]
    public async Task AiTagOnRegister_TagsWorksRegisteredWhileTagging()
    {
        using var gate = new ManualResetEventSlim();
        var tagger = new FakeTagger { OnTag = () => gate.Wait(TimeSpan.FromSeconds(20)) };
        var shell = Shell(tagger);
        var picture = Directory.GetFiles(_library.GetRoots().Single().CurrentPath!, "*.png", SearchOption.AllDirectories).First();
        string Add(string name)
        {
            var path = Path.Combine(Path.GetDirectoryName(picture)!, name);
            File.Copy(picture, path);
            return path;
        }
        var first = Add("架空の画像1.png");
        await shell.ScanAllCommand.ExecuteAsync(null);
        var tagging = shell.RegisteredAiTagging;
        for (var i = 0; i < 500 && tagger.Seen.Count == 0; i++)
            await Task.Delay(10);
        Assert.True(shell.IsAiTagging);
        var second = Add("架空の画像2.png");
        await shell.ScanAllCommand.ExecuteAsync(null);
        gate.Set();
        await tagging;
        await shell.RegisteredAiTagging;

        Assert.Equal([first, second], tagger.Seen);
        Assert.False(shell.IsAiTagging);
    }

    /// <summary>v0.80.0: 登録したときの AI のタグは既定で付ける。v0.79.0 で保存した「切」（AiTagWhenRegistered）は引き継がない。</summary>
    [Fact]
    public void AiTagWhenRegistered_IsOnByDefault_AndIgnoresTheOffSavedByV079()
    {
        var path = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", Guid.NewGuid().ToString("N"), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, "{\"AiTagOnRegister\": false, \"InboxMoveImmediately\": true}");
            Assert.True(new ViewSettingsStore(path).Load().AiTagWhenRegistered);
            Assert.True(new ViewSettings().AiTagWhenRegistered);
            new ViewSettingsStore(path).Save(new ViewSettings(AiTagWhenRegistered: false));
            Assert.False(new ViewSettingsStore(path).Load().AiTagWhenRegistered);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    // ---- フォルダー画面から付ける（2026-11-22 ユーザー希望「フォルダ別でもAI分析できるようにしてほしい」） ----

    /// <summary>フォルダー画面で PC のフォルダーを開く（読み終わるまで待つ）。</summary>
    private static async Task OpenFolderPageAsync(ShellViewModel shell, string path)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(path));
        await shell.FolderLoading;
    }

    private static List<WorkRow> SelectDiskFiles(ShellViewModel shell)
    {
        var files = shell.Items.OfType<WorkRow>().Where(r => r.IsDiskFile).ToList();
        shell.SelectedItem = files[0];
        foreach (var file in files)
            file.IsSelected = true;
        shell.NotifyListSelectionChanged();
        return files;
    }

    /// <summary>フォルダー画面のファイル（PC のファイルの行）の右クリックから、ライブラリのその作品に AI でタグを付ける・外す。</summary>
    [Fact]
    public void FolderPage_FileMenu_TagsTheLibraryWorksOfTheSelectedFiles() => UiThread.Run(async () =>
    {
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        await OpenFolderPageAsync(shell, Path.Combine(rootPath, "60_picture", "架空のCG集"));
        var files = SelectDiskFiles(shell);
        Assert.Equal(3, files.Count); // 001.png・002.png・003.png

        Assert.True(shell.CanTagWithAiMenu && shell.ShowAiInDiskFileMenu);
        Assert.False(shell.HasAiTagsInTargets);
        Assert.Equal("AI でタグを付ける（3 件）", shell.TagWithAiMenuText);

        await shell.TagWithAiCommand.ExecuteAsync(files[0]);

        Assert.Equal(files.Select(f => f.Work.SourcePath).Order(StringComparer.OrdinalIgnoreCase), tagger.Seen.Order(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase); // ライブラリの作品のファイルを読む
        var works = _library.ListWorks().Where(w => w.SourcePath.StartsWith(@"60_picture\架空のCG集\", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, works.Count);
        Assert.All(works, w => Assert.Equal(["smile のような何か", "長い髪"], w.Tags.Order(StringComparer.Ordinal)));
        Assert.All(works, w => Assert.Equal(AgeRating.General, w.AiAgeRating));
        Assert.Equal("AI のタグを 6 件付け、年齢区分を 3 件決めました（一般 3）", shell.StatusText);
        Assert.Same(files[0], shell.SelectedItem); // 付けたあとも同じファイルを選んだまま（前は選びが外れていた）
        Assert.All(files, f => Assert.True(f.IsSelected));

        // 付けたあとは「AI のタグと年齢区分を外す」も出て、ライブラリの作品から外す
        Assert.True(shell.HasAiTagsInTargets);
        await shell.RemoveAiTagsCommand.ExecuteAsync(files[0]);
        Assert.Equal("AI のタグを 6 件外しました・AI が決めた年齢区分を 3 件外しました", shell.StatusText);
        Assert.All(_library.ListWorks(works.Select(w => w.Id).ToList()), w => Assert.True(w.Tags.Count == 0 && w.AiAgeRating is null));
    });

    /// <summary>
    /// フォルダー画面の一覧のフォルダーのカード（前から中の作品が相手）と、左のツリーのフォルダー（2026-11-22 から同じメニュー）から、中の作品に付ける。
    /// フォルダーの設定は選んだ項目に付け、名前を変えたあとはツリーを読み直さないので、ツリーから開いたときはどちらも出さない。
    /// </summary>
    [Fact]
    public void FolderPage_FolderCardAndTreeFolder_TagTheWorksInside() => UiThread.Run(async () =>
    {
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        var node = new SideTreeNode(SideNodeKind.Folder, "60_picture", Path.Combine(rootPath, "60_picture"));
        Assert.Null(shell.CardForTreeNode(node)); // フォルダー画面の外では、フォルダーの行にメニューを出さない
        await OpenFolderPageAsync(shell, Path.Combine(rootPath, "60_picture"));
        var inside = _library.ListWorks().Where(w => w.SourcePath.StartsWith(@"60_picture\", StringComparison.Ordinal) && ShellViewModel.IsAiTagTarget(w)).ToList();
        Assert.Equal(5, inside.Count); // 架空のCG集の 3 枚と @camera の 2 枚

        var card = shell.Items.OfType<FolderItem>().Single(f => f.Title == "架空のCG集");
        shell.PrepareCardMenu(card);
        // 2026-11-22: 中を探すのは押してから（ライブラリに入っていない画像も読む）なので、件数ではなく「中の画像・ドキュメントすべて」
        Assert.Equal("AI でタグを付ける（中の画像・ドキュメントすべて）", shell.TagWithAiMenuText);
        Assert.True(shell.CardCanChangeFolderSettings && shell.CardCanRenameFolder);
        Assert.False(shell.HasAiTagsInTargets);
        shell.EndCardMenu(card);

        var treeCard = Assert.IsType<FolderItem>(shell.CardForTreeNode(node));
        shell.PrepareCardMenu(treeCard);
        Assert.True(shell.CanTagWithAiMenu && shell.CardIsFolder && shell.CardCanReveal);
        Assert.Equal("AI でタグを付ける（中の画像・ドキュメントすべて）", shell.TagWithAiMenuText);
        Assert.False(shell.CardCanChangeFolderSettings || shell.CardCanRenameFolder);

        await shell.TagWithAiCommand.ExecuteAsync(null);
        shell.EndCardMenu(treeCard);

        Assert.Same(card, shell.SelectedItem); // 一覧で選んでいたカードはそのまま（中の作品は一覧のファイルの行ではない）
        Assert.Equal(5, tagger.Seen.Count);
        Assert.All(_library.ListWorks(inside.Select(w => w.Id).ToList()), w => Assert.Equal(["smile のような何か", "長い髪"], w.Tags.Order(StringComparer.Ordinal)));
        Assert.Equal("AI のタグを 10 件付け、年齢区分を 5 件決めました（一般 5）", shell.StatusText);
    });

    /// <summary>
    /// 2026-11-22（ユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」）: ライブラリに入っていないファイル（登録したフォルダーの外）にも付ける。
    /// 結果はファイルの場所で残し、フォルダー画面のファイルの行の年齢区分（札・ぼかし）とタグに出す。開き直しても残り、付け済みなら読み直さず、
    /// 読んだあとに変わったファイルは読み直す。外すと消える。
    /// </summary>
    [Fact]
    public void FolderPage_FilesOutsideTheLibrary_AreTagged_AndKeepTheirResults() => UiThread.Run(async () =>
    {
        var tagger = new RatingTagger(path => path.EndsWith("架空の画像.png", StringComparison.OrdinalIgnoreCase)
            ? new([new("long_hair", 0.9f), new("nipples", 0.8f)], [new("general", 0.6f)])
            : new([new("long_hair", 0.9f)], [new("general", 0.9f)]));
        var shell = Shell(tagger);
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        var picture = Path.Combine(rootPath, "60_picture", "架空のCG集", "001.png");
        var outside = _temp.Combine("ライブラリの外");
        Directory.CreateDirectory(outside);
        File.Copy(picture, Path.Combine(outside, "架空の画像.png"));
        File.Copy(Path.Combine(rootPath, "60_picture", "架空のCG集", "002.png"), Path.Combine(outside, "架空の二枚目.png"));
        File.WriteAllText(Path.Combine(outside, "メモ.txt"), "架空のメモ");

        await OpenFolderPageAsync(shell, outside);
        var files = SelectDiskFiles(shell);
        Assert.Equal(3, files.Count);
        Assert.True(shell.CanTagWithAiMenu && shell.ShowAiInDiskFileMenu);
        Assert.False(shell.HasAiTagsInTargets);
        Assert.Equal("AI でタグを付ける（2 件）", shell.TagWithAiMenuText); // テキストは読まない

        await shell.TagWithAiCommand.ExecuteAsync(files[0]);

        Assert.Equal(2, tagger.Seen.Count);
        Assert.All(tagger.Seen, p => Assert.StartsWith(outside, p, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("AI のタグを 3 件付け、年齢区分を 2 件決めました（R18 1・一般 1）", shell.StatusText);
        WorkRow Row(string name) => shell.Items.OfType<WorkRow>().Single(r => r.Title == name);
        Assert.Equal(("R18（AI）", "一般（AI）", ""), (Row("架空の画像.png").AgeLabel, Row("架空の二枚目.png").AgeLabel, Row("メモ.txt").AgeLabel));
        Assert.True(Row("架空の画像.png").IsBlurred && Row("架空の画像.png").HasAgeBadge); // 既定は R18 をぼかす
        Assert.False(Row("架空の二枚目.png").IsBlurred);
        Assert.Equal(["長い髪"], Row("架空の二枚目.png").Work.Tags);
        Assert.Same(files[0], shell.SelectedItem); // 行はそのまま（選んだまま）
        Assert.All(files, f => Assert.True(f.IsSelected));
        Assert.True(shell.HasAiTagsInTargets);

        // 開き直しても残る（ファイルの場所で残す）。付け済みのファイルは読み直さない
        await OpenFolderPageAsync(shell, rootPath);
        await OpenFolderPageAsync(shell, outside);
        Assert.Equal("R18（AI）", Row("架空の画像.png").AgeLabel);
        tagger.Seen.Clear();
        var again = SelectDiskFiles(shell);
        await shell.TagWithAiCommand.ExecuteAsync(again[0]);
        Assert.Empty(tagger.Seen);
        Assert.Equal("選んだ 2 件は、すべて AI のタグと年齢区分を付け済みです（付け直すときは、右クリックの「AI のタグと年齢区分を外す」のあとにもう一度）", shell.StatusText);

        // 読んだあとに変わったファイルは、前の結果を使わず、もう一度読む
        File.SetLastWriteTimeUtc(Path.Combine(outside, "架空の二枚目.png"), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        await OpenFolderPageAsync(shell, rootPath);
        await OpenFolderPageAsync(shell, outside);
        Assert.Equal("", Row("架空の二枚目.png").AgeLabel);
        again = SelectDiskFiles(shell);
        await shell.TagWithAiCommand.ExecuteAsync(again[0]);
        Assert.Single(tagger.Seen);
        Assert.Equal("一般（AI）", Row("架空の二枚目.png").AgeLabel);

        // 外すと消える
        await shell.RemoveAiTagsCommand.ExecuteAsync(again[0]);
        Assert.Equal("ライブラリの外のファイル 2 件の AI のタグと年齢区分を外しました", shell.StatusText);
        Assert.Equal(("", ""), (Row("架空の画像.png").AgeLabel, Row("架空の二枚目.png").AgeLabel));
        Assert.False(Row("架空の画像.png").IsBlurred);
        Assert.False(_library.HasFileAiResults());
    });

    /// <summary>
    /// 登録したフォルダーの中の、まだ走査していないファイルにも付ける（ライブラリの作品のファイルは作品に、まだのファイルはファイルの場所で残す）。
    /// フォルダー画面のファイルの行には、ライブラリの作品の区分も出す。あとで走査して作品になると、結果を作品へ移す（読み直さない）。
    /// </summary>
    [Fact]
    public void FolderPage_UnscannedFile_IsTagged_AndItsResultMovesToTheWorkWhenScanned() => UiThread.Run(async () =>
    {
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        var folder = Path.Combine(rootPath, "60_picture", "架空のCG集");
        var added = Path.Combine(folder, "004.png");
        File.Copy(Path.Combine(folder, "001.png"), added);

        await OpenFolderPageAsync(shell, folder);
        var files = SelectDiskFiles(shell);
        Assert.Equal(4, files.Count);
        Assert.Equal("AI でタグを付ける（4 件）", shell.TagWithAiMenuText);
        await shell.TagWithAiCommand.ExecuteAsync(files[0]);

        Assert.Equal(4, tagger.Seen.Count);
        Assert.Equal("AI のタグを 8 件付け、年齢区分を 4 件決めました（一般 4）", shell.StatusText);
        Assert.Equal(3, _library.ListWorks().Count(w => w.SourcePath.StartsWith(@"60_picture\架空のCG集\", StringComparison.Ordinal) && w.AiAgeRating is not null));
        Assert.True(_library.HasFileAiResults()); // 004.png はファイルの場所で残す
        Assert.All(files, f => Assert.Equal("一般（AI）", f.AgeLabel)); // ライブラリの作品のファイルの行にも、作品の区分を出す

        // 走査して作品になったら、結果を作品へ移す（読み直さない）
        tagger.Seen.Clear();
        await shell.ScanAllCommand.ExecuteAsync(null);
        await shell.RegisteredAiTagging;
        Assert.Empty(tagger.Seen);
        var work = _library.ListWorks().Single(w => w.SourcePath.EndsWith("004.png", StringComparison.Ordinal));
        Assert.Equal(AgeRating.General, work.AiAgeRating);
        Assert.Contains("長い髪", work.Tags); // 走査が付けるフォルダーのタグもある
        Assert.Contains("smile のような何か", work.Tags);
        Assert.True(work.HasAiTags);
        Assert.False(_library.HasFileAiResults());
    });

    /// <summary>
    /// 登録したフォルダーの外のフォルダー（一覧のカード）から、中（下のフォルダーも）の画像・ドキュメント（ZIP は表紙）に付ける。隠しファイル・テキストは読まない。
    /// 付け済みなら知らせ、フォルダーの右クリックから外せる。
    /// </summary>
    [Fact]
    public void FolderPage_FolderOutsideTheLibrary_TagsTheFilesInside_AndCanRemoveThem() => UiThread.Run(async () =>
    {
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        var picture = Path.Combine(rootPath, "60_picture", "架空のCG集", "001.png");
        var outside = _temp.Combine("ライブラリの外");
        Directory.CreateDirectory(Path.Combine(outside, "下のフォルダー"));
        File.Copy(picture, Path.Combine(outside, "一.png"));
        File.Copy(picture, Path.Combine(outside, "下のフォルダー", "二.png"));
        File.Copy(Path.Combine(rootPath, "30_manga", "架空作者 (架空サークル)", "202401 架空のまんが 第1巻.zip"), Path.Combine(outside, "下のフォルダー", "三.zip"));
        var hidden = Path.Combine(outside, "隠し.png");
        File.Copy(picture, hidden);
        File.SetAttributes(hidden, FileAttributes.Hidden);
        File.WriteAllText(Path.Combine(outside, "メモ.txt"), "架空のメモ");

        await OpenFolderPageAsync(shell, _temp.Path);
        var card = shell.Items.OfType<FolderItem>().Single(f => f.Title == "ライブラリの外");
        shell.PrepareCardMenu(card);
        Assert.True(shell.CanTagWithAiMenu);
        Assert.False(shell.HasAiTagsInTargets);
        Assert.Equal("AI でタグを付ける（中の画像・ドキュメントすべて）", shell.TagWithAiMenuText);
        await shell.TagWithAiCommand.ExecuteAsync(null);
        shell.EndCardMenu(card);

        Assert.Equal(3, tagger.Seen.Count); // 一.png・下のフォルダー\二.png・三.zip の表紙
        Assert.Single(tagger.Seen, p => p.Contains("ai-covers", StringComparison.Ordinal));
        Assert.DoesNotContain(tagger.Seen, p => p.EndsWith("隠し.png", StringComparison.Ordinal));
        Assert.Equal("AI のタグを 6 件付け、年齢区分を 3 件決めました（一般 3）", shell.StatusText);

        // もう一度: 付け済み。フォルダーの右クリックから外せる
        tagger.Seen.Clear();
        shell.PrepareCardMenu(card);
        Assert.True(shell.HasAiTagsInTargets);
        await shell.TagWithAiCommand.ExecuteAsync(null);
        Assert.Empty(tagger.Seen);
        Assert.Equal("「ライブラリの外」の中の 3 件は、すべて AI のタグと年齢区分を付け済みです（付け直すときは、右クリックの「AI のタグと年齢区分を外す」のあとにもう一度）",
            shell.StatusText);
        await shell.RemoveAiTagsCommand.ExecuteAsync(null);
        shell.EndCardMenu(card);
        Assert.Equal("ライブラリの外のファイル 3 件の AI のタグと年齢区分を外しました", shell.StatusText);
        Assert.False(_library.HasFileAiResults());
        shell.PrepareCardMenu(card);
        Assert.False(shell.HasAiTagsInTargets);
        shell.EndCardMenu(card);
    });

    /// <summary>
    /// 登録したフォルダーの中のフォルダーから付けるとき、ライブラリの作品のファイル（音声作品の表紙・音声の ZIP など）は、ライブラリの外のファイルとして読まない。
    /// まだ走査していない画像は読む。
    /// </summary>
    [Fact]
    public void FolderPage_FolderInTheLibrary_LeavesTheFilesOfWorksToTheirWorks() => UiThread.Run(async () =>
    {
        var tagger = new FakeTagger();
        var shell = Shell(tagger);
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        var added = Path.Combine(rootPath, "40_voice", "架空の新しい画像.png");
        File.Copy(Path.Combine(rootPath, "60_picture", "架空のCG集", "001.png"), added);
        await OpenFolderPageAsync(shell, rootPath);
        var card = shell.Items.OfType<FolderItem>().Single(f => f.Title == "40_voice");
        shell.PrepareCardMenu(card);
        await shell.TagWithAiCommand.ExecuteAsync(null);
        shell.EndCardMenu(card);
        Assert.Equal([added], tagger.Seen);
    });

    /// <summary>ライブラリの外のファイルをビューアで開くと、情報の欄に AI で読んだタグを信頼率の高い順に出す（2026-11-22）。</summary>
    [Fact]
    public void FolderPage_FileOutsideTheLibrary_ShowsItsAiTagsInTheInfoPanel() => UiThread.Run(async () =>
    {
        var shell = Shell(new FakeTagger());
        var rootPath = _library.GetRoots().Single().CurrentPath!;
        var outside = _temp.Combine("ライブラリの外");
        Directory.CreateDirectory(outside);
        File.Copy(Path.Combine(rootPath, "60_picture", "架空のCG集", "001.png"), Path.Combine(outside, "架空の画像.png"));
        await OpenFolderPageAsync(shell, outside);
        var file = Assert.Single(SelectDiskFiles(shell));
        await shell.TagWithAiCommand.ExecuteAsync(file);

        shell.ShowWorkInfoOnOpen = true;
        await shell.OpenItemCommand.ExecuteAsync(file); // フォルダー画面でファイルを開く（ダブルクリック・Enter）
        await shell.WhenWorkInfoLoaded();

        Assert.NotNull(shell.Viewer);
        Assert.Equal([("長い髪", "90%"), ("smile のような何か", "70%")], shell.WorkInfoTags.Select(t => (t.Name, t.ScoreText)));
    });

    private sealed class FakeTagger : IImageTagger
    {
        public List<string> Seen { get; } = [];
        public bool FailFirst { get; init; }
        public Action? OnTag { get; init; }

        /// <summary>渡されたときに無かったパス（相対パスで渡すと、ここに入る。v0.53.1）。</summary>
        public List<string> Missing { get; } = [];

        public IReadOnlyList<AiTagScore> Tag(string imagePath)
        {
            lock (Seen)
            {
                Seen.Add(imagePath);
                if (!Path.IsPathFullyQualified(imagePath) || !File.Exists(imagePath))
                    Missing.Add(imagePath);
            }
            OnTag?.Invoke();
            if (FailFirst && Seen.Count == 1)
                throw new InvalidDataException("画像を読めません");
            return [new("long_hair", 0.9f), new("smile_のような何か", 0.7f), new("ちょうど60%", 0.6f)]; // v0.68.0: 60% 以下は付けない
        }

        public void Dispose() { }
    }

    /// <summary>年齢区分のタグも返す偽のタガー（渡されたパスで返すものを決める。2026-11-21）。</summary>
    private sealed class RatingTagger(Func<string, AiImageAnalysis> analyze) : IImageTagger
    {
        public List<string> Seen { get; } = [];

        public IReadOnlyList<AiTagScore> Tag(string imagePath) => Analyze(imagePath).Tags;

        public AiImageAnalysis Analyze(string imagePath)
        {
            lock (Seen)
                Seen.Add(imagePath);
            return analyze(imagePath);
        }

        public void Dispose() { }
    }

    private sealed class FakeServer(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!);
            var name = request.RequestUri!.Segments[^1];
            return Task.FromResult(files.TryGetValue(name, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
