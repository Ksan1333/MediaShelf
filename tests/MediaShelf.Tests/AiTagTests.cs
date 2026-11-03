using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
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
        Assert.Equal("AI:長い髪", names.TagFor("long_hair"));
        Assert.Equal("AI:女性1人", names.TagFor("1girl")); // MediaShelf の表の訳が Gallery の訳（「1人」）より先
        Assert.Equal("AI:傘を持っている", names.TagFor("holding_umbrella")); // Gallery の表から足した行
        Assert.Equal("AI:太もも (thick thighs)", names.TagFor("thick_thighs")); // 「太もも」は thighs が使う → 英語を添える
        Assert.Equal("AI:レースの縁取り", names.TagFor("lace_trim")); // v0.53.0 で訳した行（Gallery の表にもなかった）
        Assert.Equal("AI:クレイジー・オリー (ホロライブ)", names.TagFor("kureiji_ollie")); // Gallery の誤訳（九十九佐命）を直した
        Assert.Equal("AI:イオリ・リン子 (ガンダムビルドファイターズ)", names.TagFor("iori_rinko")); // 調べて訳したキャラクター
        Assert.Equal("AI:アーリ (League of Legends)", names.TagFor("ahri_(league_of_legends)")); // Gallery の誤訳（アカリ）を直した
        Assert.Equal("AI:oozora subaru (work)", names.TagFor("oozora_subaru_(work)")); // 表にない → 英語のまま、_ は空白
        Assert.Equal("AI:困った顔", names.TagFor(">_<")); // v0.53.0 で顔文字にも訳が付いた
        Assert.Equal("AI:._.", names.TagFor("._.")); // 表にない顔文字の _ はそのまま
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

        Assert.Equal("AI:ロングヘア", names.TagFor("long_hair"));
        Assert.Equal("AI:傘を持つ", names.TagFor("holding_umbrella"));
        Assert.Equal("AI:細目", names.TagFor("=_="));
        Assert.Equal("AI:笑顔", names.TagFor("smile")); // ほかはアプリの表のまま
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
        Assert.Throws<InvalidDataException>(() => WdTagger.Select(labels, [0.5f]));
        Assert.Throws<InvalidDataException>(() => WdTagLabel.Parse(new StringReader("name,count\n")));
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

    // ---- 右クリックで付ける ----

    private ShellViewModel Shell(FakeTagger? tagger = null)
    {
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs(),
            thumbnails: new ThumbnailService(_temp.Combine("thumbs"), new CoverShell()), dataDirectory: _temp.Combine("data"));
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
        Assert.Equal($"AI のタグを {targets.Count * 2} 件付けました", shell.StatusText);
        Assert.All(targets, t => Assert.Equal(["AI:smile のような何か", "AI:長い髪"], TagsOf(t.Work.Id).Order(StringComparer.Ordinal)));
        Assert.All(rows.Except(targets), r => Assert.DoesNotContain(TagsOf(r.Work.Id), t => t.StartsWith("AI:", StringComparison.Ordinal)));
        Assert.False(shell.IsAiTagging);

        // 手で外したタグは、もう一度指示しても戻らない。v0.54.0: AI のタグを付けた作品は読み直さない（2026-11-04 ユーザー決定）
        var first = targets[0].Work.Id;
        Assert.Null(_library.SetTagsForWorks(_library.ListWorks([first]), ["AI:smile のような何か"], []));
        tagger.Seen.Clear();
        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == first));
        Assert.Equal(["AI:smile のような何か"], TagsOf(first));
        Assert.Empty(tagger.Seen);
        Assert.Equal($"選んだ {targets.Count} 件は、すべて AI のタグを付け済みです（付け直すときは、右クリックの「AI のタグを外す」のあとにもう一度）", shell.StatusText);

        // 付け済みと、まだの作品を一緒に選ぶと、まだの作品だけを読む
        Assert.Equal(2, _library.RemoveAiTags([targets[1].Work.Id])); // その作品の AI のタグ 2 つ
        var again = SelectAll(shell, w => ShellViewModel.IsAiTagTarget(w.Work));
        await shell.TagWithAiCommand.ExecuteAsync(again[0]);
        Assert.Single(tagger.Seen);
        Assert.Equal($"AI のタグを 2 件付けました・付け済みの {targets.Count - 1} 件は飛ばしました", shell.StatusText);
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
        Assert.Equal("AI のタグを 2 件外しました", shell.StatusText);
        await shell.TagWithAiCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == id));
        Assert.Equal(3, TagsOf(id).Count); // まとめて外したあとは、指示すれば付け直す

        await shell.RemoveAllAiTagsCommand.ExecuteAsync(null);
        Assert.Equal(["自分のタグ"], TagsOf(id));
    }

    [Fact]
    public async Task TagWithAi_UsesTheUserTranslation_CountsUnreadableImages_AndCanBeStopped()
    {
        var tagger = new FakeTagger { FailFirst = true };
        var shell = Shell(tagger);
        shell.AiTagTranslationText = "long_hair = ロングヘア";
        var rows = SelectAll(shell, w => ShellViewModel.IsAiTagTarget(w.Work));

        await shell.TagWithAiCommand.ExecuteAsync(rows[0]);

        Assert.Contains("読めない画像 1 件（", shell.StatusText); // 1 枚目の名前と理由も出す
        Assert.Contains(rows.Skip(1), r => TagsOf(r.Work.Id).Contains("AI:ロングヘア"));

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

        Assert.Equal($"AI のタグを {rows.Count * 2} 件付けました", shell.StatusText);
        // v0.53.3: 待っている間は「1 / 1」のまま止まって見えないよう、待っていると出す
        Assert.Contains(statuses, s => s.StartsWith("AI のタグを保存するのを待っています（ライブラリが使用中・走査中など）", StringComparison.Ordinal));
        Assert.All(rows, r => Assert.Contains("AI:長い髪", TagsOf(r.Work.Id)));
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

        Assert.StartsWith("先に設定の「AI で画像にタグ」でモデルを入れてください", shell.StatusText);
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

        Assert.NotEmpty(tags);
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
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(directory)!, "wd-real-tags.txt"),
            [.. tags.Select(t => $"{t.Name} {t.Score:F3}"), "--", .. red.Select(t => $"{t.Name} {t.Score:F3}")]);
    }

    /// <summary>PDF の表紙（Windows のサムネイル）の代わりに、小さな画像を返す。</summary>
    private sealed class CoverShell : IShellThumbnailProvider
    {
        public RawImage? GetThumbnail(string fullPath, int size, bool iconOnly) => new(8, 8, new byte[8 * 8 * 4]);
    }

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
            return [new("long_hair", 0.9f), new("smile_のような何か", 0.5f)];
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
