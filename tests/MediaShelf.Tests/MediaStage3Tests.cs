using System.IO;
using System.IO.Compression;
using System.Text;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Reading;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.56.0: メディアの定義の段階 3（docs/design/media-definitions.md §9・§10）。拡張子の絞り込み（§7。D10）、
/// 新しい形式（epub・psd・clip・html。D11）を一覧に出して既定のアプリで開く（D14）、AI 生成画像のプロンプトを読む。
/// rar・7z は 2026-11-28 から ZIP と同じ書庫（ADR 0009）なので、ここでの「既定のアプリで開く形式」の例は架空の mobi にした。
/// ファイル名・プロンプトはすべて架空。
/// </summary>
public sealed class MediaStage3Tests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public MediaStage3Tests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose() => _temp.Dispose();

    private void Write(string relative, byte[]? bytes = null)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes ?? [1, 2, 3]);
    }

    private void WriteBookZip(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in new[] { "001.jpg", "002.jpg" })
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write([1, 2, 3]);
        }
    }

    private void AddAndScan()
    {
        Directory.CreateDirectory(_rootPath);
        if (_library.GetRoots().Count == 0)
            _library.AddRoot(_rootPath);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
    }

    private IReadOnlyList<string> Paths() => _library.ListWorks().Select(w => w.SourcePath).Order(StringComparer.Ordinal).ToList();

    private ShellViewModel Shell(Opener? opener = null, Dialogs? dialogs = null, Clipboard? clipboard = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, opener ?? new Opener(), dialogs ?? new Dialogs(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), clipboard: clipboard));
        shell.Reload();
        return shell;
    }

    private static IReadOnlyList<string> Titles(ShellViewModel shell, string nav)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == nav);
        return shell.Works.Select(w => w.Title).Order(StringComparer.Ordinal).ToList();
    }

    private static void OnUi(Func<Task> body) => UiThread.Run(body);

    private MediaDefinition Media(string key) => _library.GetMediaDefinitions().Single(m => m.Id == key);

    private static MediaEditRequest RequestOf(MediaDefinition media, IReadOnlyList<string>? extensions = null, bool? readAiPrompt = null) =>
        new(media.Name, media.Icon, media.OpenAs, extensions ?? media.Extensions, media.Folders, media.Grouping, readAiPrompt ?? media.ReadAiPrompt);

    // ---- 候補と、作品にする形式 ----

    [Fact]
    public void NewFormats_AreCandidates_ButNotCheckedAtFirst()
    {
        // D11: 足すが初期は OFF。rar・7z（cbr・cb7）は 2026-11-28 から ZIP と同じ書庫なので初期で ON（ADR 0009）
        Assert.Equal(["zip", "cbz", "rar", "cbr", "7z", "cb7", "pdf", "epub"], MediaExtensions.CandidatesOf(MediaKind.Manga));
        Assert.Equal(["zip", "cbz", "rar", "cbr", "7z", "cb7", "pdf"], MediaExtensions.DefaultsOf(MediaKind.Manga));
        Assert.Contains("psd", MediaExtensions.CandidatesOf(MediaKind.Image));
        Assert.Contains("clip", MediaExtensions.CandidatesOf(MediaKind.Image));
        Assert.Contains("html", MediaExtensions.CandidatesOf(MediaKind.Game));
        Assert.DoesNotContain(_library.GetMediaDefinitions(), m => m.Extensions.Any(MediaExtensions.IsExternal));
        Assert.All(_library.GetMediaDefinitions(), m => Assert.False(m.ReadAiPrompt));
    }

    [Fact]
    public void ScanFormats_ComeFromTheMediaExtensions_FirstMediaDecidesTheKind()
    {
        var document = new MediaDefinition("d", "ドキュメント", "book", MediaKind.Manga, "document", 2, false, ["zip", "rar", "epub"], []);
        var cg = new MediaDefinition("c", "CG", "palette", MediaKind.Image, null, 5, false, ["png", "epub", "psd", "mobi"], []);
        var game = new MediaDefinition("g", "ゲーム", "gamepad", MediaKind.Game, "game", 4, false, ["exe", "html"], []);

        var formats = ScanFormats.From([cg, document, game]);

        Assert.Equal(MediaKind.Manga, formats.KindOf("架空.epub")); // 並びが先のドキュメントの開き方
        Assert.Equal(MediaKind.Image, formats.KindOf("架空.PSD"));
        Assert.Equal(MediaKind.Image, formats.KindOf("架空.mobi")); // その他の拡張子も
        Assert.Null(formats.KindOf("架空.zip")); // 決まった種類はいつもどおり
        Assert.Null(formats.KindOf("架空.rar")); // RAR も 2026-11-28 から決まった種類（書庫）
        Assert.Null(formats.KindOf("架空.lzh")); // 入れていない
        Assert.True(formats.HtmlGames);
        Assert.False(formats.SameAs(ScanFormats.None));
        Assert.True(ScanFormats.From([document]).SameAs(ScanFormats.From([document])));
    }

    // ---- 走査 ----

    private void NewFormatLibrary()
    {
        Write(@"30_manga\架空の本.mobi");
        Write(@"30_manga\架空の小説.epub");
        WriteBookZip(@"30_manga\架空の本2.zip");
        Write(@"60_picture\架空の絵.psd");
        Write(@"60_picture\架空の絵.png");
        Write(@"50_game\架空のブラウザゲーム\index.html");
        Write(@"50_game\架空のブラウザゲーム\js\main.js");
        Write(@"50_game\架空のブラウザゲーム\img\title.png");
        Write(@"50_game\架空のブラウザゲーム\img\chara.png");
    }

    [Fact]
    public void NewFormats_AreNotWorks_UntilAMediaHasTheirExtension()
    {
        NewFormatLibrary();
        AddAndScan();

        var paths = Paths();
        Assert.DoesNotContain(@"30_manga\架空の本.mobi", paths);
        Assert.DoesNotContain(@"60_picture\架空の絵.psd", paths);
        Assert.DoesNotContain(@"50_game\架空のブラウザゲーム", paths);
        Assert.Contains(@"50_game\架空のブラウザゲーム\img\title.png", paths); // 今までどおり画像は 1 枚ずつ
    }

    [Fact]
    public void NewFormats_BecomeWorks_WithTheMediaKind_AndWindowsThumbnails()
    {
        NewFormatLibrary();
        AddAndScan();
        var document = Media(BuiltinMedia.Document);
        var image = Media(BuiltinMedia.Image);
        var game = Media(BuiltinMedia.Game);
        _library.SaveMediaDefinition(document.Id, document.Name, document.Icon, document.OpenAs, [.. document.Extensions, "mobi", "epub"], document.Folders, null);
        _library.SaveMediaDefinition(image.Id, image.Name, image.Icon, image.OpenAs, [.. image.Extensions, "psd"], image.Folders, null);
        _library.SaveMediaDefinition(game.Id, game.Name, game.Icon, game.OpenAs, [.. game.Extensions, "html"], game.Folders, null);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));

        var works = _library.ListWorks().ToDictionary(w => w.SourcePath);
        var mobi = works[@"30_manga\架空の本.mobi"];
        Assert.Equal((MediaKind.Manga, WorkUnit.File, "mobi", ThumbnailMode.Shell), (mobi.Kind, mobi.Unit, mobi.Extension, mobi.ThumbnailMode));
        Assert.Equal("架空の本", mobi.Title);
        Assert.StartsWith(WorkDetector.ExternalFileReason, mobi.Reason);
        Assert.Equal(MediaKind.Manga, works[@"30_manga\架空の小説.epub"].Kind);
        Assert.Equal((MediaKind.Image, "psd"), (works[@"60_picture\架空の絵.psd"].Kind, works[@"60_picture\架空の絵.psd"].Extension));
        Assert.True(MediaExtensions.IsExternalFile(mobi));
        Assert.False(MediaExtensions.IsExternalFile(works[@"60_picture\架空の絵.png"]));

        // HTML5 ゲーム: index.html のフォルダーが 1 作品（中の画像は 1 枚ずつにしない）
        var html = works[@"50_game\架空のブラウザゲーム"];
        Assert.Equal((MediaKind.Game, WorkUnit.Folder, WorkDetector.HtmlGameReason, "html"), (html.Kind, html.Unit, html.Reason, html.Extension));
        Assert.Equal(ThumbnailMode.Image, html.ThumbnailMode);
        Assert.DoesNotContain(@"50_game\架空のブラウザゲーム\img\title.png", works.Keys);
    }

    [Fact]
    public void BuiltinMedia_ShowNewFormats_OnlyWhenTheirExtensionIsChecked()
    {
        var html = new WorkSummary("w", "r", @"g\架空", WorkUnit.Folder, MediaKind.Game, "架空", AgeRating.Unrated, false, null,
            Availability.Online, 0, DateTime.UtcNow) { MainExtension = "html" };
        var exe = html with { MainExtension = "exe" };
        var game = new MediaDefinition("g", "ゲーム", "gamepad", MediaKind.Game, "game", 4, false, ["exe", "swf", "zip"], [new MediaFolder("r", "")]);

        Assert.True(new MediaMatcher(game).Contains(exe)); // フォルダーの作品はいつもどおり種類で入れる
        Assert.False(new MediaMatcher(game).Contains(html)); // html を外していれば出さない
        Assert.True(new MediaMatcher(game with { Extensions = ["exe", "html"] }).Contains(html));
    }

    [Fact]
    public void TurningAFormatOff_RemovesItsWorks_InsteadOfMarkingThemMissing()
    {
        NewFormatLibrary();
        AddAndScan();
        var document = Media(BuiltinMedia.Document);
        _library.SaveMediaDefinition(document.Id, document.Name, document.Icon, document.OpenAs, [.. document.Extensions, "mobi"], document.Folders, null);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
        Assert.Contains(@"30_manga\架空の本.mobi", Paths());

        _library.SaveMediaDefinition(document.Id, document.Name, document.Icon, document.OpenAs, document.Extensions, document.Folders, null);
        var summary = _library.ScanRoot(Assert.Single(_library.GetRoots()))!;

        Assert.DoesNotContain(@"30_manga\架空の本.mobi", Paths()); // ファイルはあるので「見つからない」にしない
        Assert.Equal(0, summary.Missing);
        Assert.True(File.Exists(Path.Combine(_rootPath, @"30_manga\架空の本.mobi"))); // ファイルには触れない
    }

    [Fact]
    public void TurningAFormatOff_KeepsWorksWithTags()
    {
        NewFormatLibrary();
        AddAndScan();
        var document = Media(BuiltinMedia.Document);
        _library.SaveMediaDefinition(document.Id, document.Name, document.Icon, document.OpenAs, [.. document.Extensions, "mobi"], document.Folders, null);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
        var mobi = _library.ListWorks().Single(w => w.SourcePath == @"30_manga\架空の本.mobi");
        _library.SetFavorite([mobi], true);

        _library.SaveMediaDefinition(document.Id, document.Name, document.Icon, document.OpenAs, document.Extensions, document.Folders, null);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));

        Assert.True(_library.ListWorks().Single(w => w.Id == mobi.Id).IsFavorite); // 手で付けたものは消さない（これまでどおり）
    }

    // ---- アプリ: 拡張子を入れると走査し、既定のアプリで開く ----

    [Fact]
    public void CheckingANewFormat_Rescans_ShowsItInTheMedia_AndOpensItWithTheDefaultApp() => OnUi(async () =>
    {
        NewFormatLibrary();
        AddAndScan();
        var opener = new Opener();
        var shell = Shell(opener);
        Assert.Equal(["架空の本2"], Titles(shell, "ドキュメント"));

        var document = Media(BuiltinMedia.Document);
        Assert.True(await shell.SaveMediaAsync(document.Id, RequestOf(document, [.. document.Extensions, "mobi"])));

        Assert.Contains("走査して反映しました", shell.StatusText);
        Assert.Equal(["架空の本", "架空の本2"], Titles(shell, "ドキュメント"));
        var row = shell.Works.Single(w => w.Title == "架空の本");
        Assert.Equal("開く（既定のアプリ）", row.OpenMenuText);
        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Equal(Path.Combine(_rootPath, @"30_manga\架空の本.mobi"), Assert.Single(opener.Opened));
        Assert.False(ShellViewModel.CanOpenInApp(row.Work)); // アプリ内のビューアでは開かない
        Assert.False(ShellViewModel.IsAiTagTarget(row.Work));
    });

    [Fact]
    public void HtmlGame_OpensIndexHtmlInTheBrowser_NotTheGameLauncher() => OnUi(async () =>
    {
        NewFormatLibrary();
        AddAndScan();
        var opener = new Opener();
        var shell = Shell(opener);
        var game = Media(BuiltinMedia.Game);
        await shell.SaveMediaAsync(game.Id, RequestOf(game, [.. game.Extensions, "html"]));
        shell.SetMediaShown(BuiltinMedia.Game, true);

        var row = shell.NavItems.Single(n => n.Label == "ゲーム") is var nav && Titles(shell, "ゲーム").Contains("架空のブラウザゲーム")
            ? shell.Works.Single(w => w.Title == "架空のブラウザゲーム")
            : throw new InvalidOperationException("HTML5 ゲームがゲームに出ていません");
        Assert.Equal("ブラウザで開く", row.OpenMenuText);
        Assert.False(row.IsGameFolder); // 「起動の設定…」は出さない
        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Equal(Path.Combine(_rootPath, @"50_game\架空のブラウザゲーム\index.html"), Assert.Single(opener.Opened));
    });

    // ---- メディアの絞り込み（2026-11-13 拡張子から置き換え） ----

    [Fact]
    public void MediaFilter_ListsTheShownMedia_AndKeepsOnlyTheirWorks() => OnUi(async () =>
    {
        Write(@"60_picture\a.png");
        Write(@"60_picture\c.jpg");
        Write(@"10_video\d.mp4");
        AddAndScan();
        var shell = Shell();
        shell.SetMediaShown(BuiltinMedia.Image, true);
        shell.SetMediaShown(BuiltinMedia.Video, true);
        await Task.Yield();

        Assert.Equal(["a", "c", "d"], Titles(shell, "メディア別"));
        Assert.Contains("画像", shell.MediaFilters.Select(m => m.Name));
        Assert.Contains("動画", shell.MediaFilters.Select(m => m.Name));
        Assert.Equal("メディア", shell.MediaFilterLabel);

        shell.CheckMedia("動画");
        Assert.Equal(["d"], shell.Works.Select(w => w.Title));
        Assert.True(shell.HasActiveFilter);
        Assert.Equal("メディア: 動画", shell.MediaFilterLabel);

        shell.CheckMedia("画像"); // どれかに入る作品
        Assert.Equal(3, shell.Works.Count);

        shell.ClearFiltersCommand.Execute(null);
        Assert.False(shell.HasMediaFilter);

        // 項目を切り替えると、チェックは外す
        shell.CheckMedia("動画");
        Assert.Equal(["a", "c"], Titles(shell, "画像"));
        Assert.False(shell.HasMediaFilter);
    });

    // ---- AI 生成画像のプロンプト ----

    private static byte[] Png(params (string Type, byte[] Data)[] chunks)
    {
        using var stream = new MemoryStream();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            stream.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
            stream.Write(Encoding.ASCII.GetBytes(type));
            stream.Write(data);
            stream.Write([0, 0, 0, 0]); // CRC（読むときは見ない）
        }
        Chunk("IHDR", new byte[13]);
        foreach (var (type, data) in chunks)
            Chunk(type, data);
        Chunk("IDAT", new byte[64]);
        Chunk("IEND", []);
        return stream.ToArray();
    }

    private static byte[] Text(string key, string value) => [.. Encoding.Latin1.GetBytes(key), 0, .. Encoding.UTF8.GetBytes(value)];

    private static byte[] InternationalText(string key, string value)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(Encoding.UTF8.GetBytes(value));
        return [.. Encoding.Latin1.GetBytes(key), 0, 1, 0, 0, 0, .. compressed.ToArray()];
    }

    private const string WebUiParameters =
        "架空の少女, 青い空, masterpiece\nNegative prompt: 架空の悪い例, lowres\nSteps: 20, Sampler: Euler a, CFG scale: 7, Seed: 1234";

    [Fact]
    public void WebUiParameters_AreSplitIntoPromptNegativeAndSettings()
    {
        var info = AiPromptReader.Read(new MemoryStream(Png(("tEXt", Text("parameters", WebUiParameters)))))!;

        Assert.Equal("Stable Diffusion WebUI", info.Source);
        Assert.Equal("架空の少女, 青い空, masterpiece", info.Prompt);
        Assert.Equal("架空の悪い例, lowres", info.NegativePrompt);
        Assert.Equal("Steps: 20, Sampler: Euler a, CFG scale: 7, Seed: 1234", info.Settings);
    }

    [Fact]
    public void CompressedInternationalText_IsRead()
    {
        var info = AiPromptReader.Read(new MemoryStream(Png(("iTXt", InternationalText("parameters", "架空の猫\nSteps: 5")))))!;

        Assert.Equal(("架空の猫", null, "Steps: 5"), (info.Prompt, info.NegativePrompt, info.Settings));
    }

    [Fact]
    public void ComfyUiPrompt_FollowsTheSamplerToThePositiveAndNegativeTexts()
    {
        const string json = """
            {
              "3": { "class_type": "KSampler", "inputs": { "seed": 42, "steps": 25, "cfg": 6.5, "sampler_name": "euler",
                     "positive": ["6", 0], "negative": ["7", 0], "model": ["4", 0] } },
              "4": { "class_type": "CheckpointLoaderSimple", "inputs": { "ckpt_name": "架空のモデル.safetensors" } },
              "6": { "class_type": "CLIPTextEncode", "inputs": { "text": "架空の街並み, 夕焼け", "clip": ["4", 1] } },
              "7": { "class_type": "CLIPTextEncode", "inputs": { "text": "ぼやけ", "clip": ["4", 1] } }
            }
            """;
        var info = AiPromptReader.Read(new MemoryStream(Png(("tEXt", Text("prompt", json)))))!;

        Assert.Equal("ComfyUI", info.Source);
        Assert.Equal("架空の街並み, 夕焼け", info.Prompt);
        Assert.Equal("ぼやけ", info.NegativePrompt);
        Assert.Equal("model: 架空のモデル.safetensors, seed: 42, steps: 25, cfg: 6.5, sampler_name: euler", info.Settings);
    }

    [Fact]
    public void ImagesWithoutGenerationInfo_ReturnNull()
    {
        Assert.Null(AiPromptReader.Read(new MemoryStream(Png(("tEXt", Text("Software", "架空の画像ソフト"))))));
        Assert.Null(AiPromptReader.Read(new MemoryStream([0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]))); // JPEG
        Assert.Null(AiPromptReader.Read(new MemoryStream(Png()))); // テキストなし
    }

    [Fact]
    public void Prompts_AreShownOnlyForMediaThatReadThem_AndCanBeCopied() => OnUi(async () =>
    {
        Write(@"60_picture\架空の生成画像.png", Png(("tEXt", Text("parameters", WebUiParameters))));
        Write(@"60_picture\架空の写真.jpg");
        AddAndScan();
        var dialogs = new Dialogs();
        var clipboard = new Clipboard();
        var shell = Shell(dialogs: dialogs, clipboard: clipboard);
        shell.SetMediaShown(BuiltinMedia.Image, true);
        Titles(shell, "画像");
        var png = shell.Works.Single(w => w.Title == "架空の生成画像");
        Assert.False(shell.CanShowAiPrompt(png.Work)); // 初期は読まない

        var image = Media(BuiltinMedia.Image);
        await shell.SaveMediaAsync(image.Id, RequestOf(image, readAiPrompt: true));
        Assert.True(Media(BuiltinMedia.Image).ReadAiPrompt); // 保存される
        Titles(shell, "画像");
        png = shell.Works.Single(w => w.Title == "架空の生成画像");
        Assert.True(shell.CanShowAiPrompt(png.Work));
        Assert.False(shell.CanShowAiPrompt(shell.Works.Single(w => w.Title == "架空の写真").Work)); // PNG だけ

        await shell.ShowAiPromptCommand.ExecuteAsync(png);
        var (heading, info) = dialogs.Shown!.Value;
        Assert.Equal("「架空の生成画像」の生成の情報", heading);
        Assert.Equal("架空の少女, 青い空, masterpiece", info.Prompt);
        Assert.True(dialogs.Copy!("架空のプロンプト"));
        Assert.Equal("架空のプロンプト", clipboard.Text);
    });

    [Fact]
    public void ReadAiPrompt_IsSavedInTheDatabase()
    {
        var image = Media(BuiltinMedia.Image);
        _library.SaveMediaDefinition(image.Id, image.Name, image.Icon, image.OpenAs, image.Extensions, image.Folders, null, readAiPrompt: true);
        var added = _library.AddMediaDefinition("架空の AI 画像", "palette", MediaKind.Image, ["png"], [], null, readAiPrompt: true);

        Assert.True(Media(BuiltinMedia.Image).ReadAiPrompt);
        Assert.True(_library.GetMediaDefinitions().Single(m => m.Id == added.Id).ReadAiPrompt);
        Assert.False(Media(BuiltinMedia.Video).ReadAiPrompt);
    }

    private sealed class Opener : IFileOpener
    {
        public List<string> Opened { get; } = [];

        public OpenResult Open(string fullPath)
        {
            Opened.Add(fullPath);
            return OpenResult.Opened;
        }

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Clipboard : IClipboardService
    {
        public string? Text { get; private set; }

        public bool SetText(string text)
        {
            Text = text;
            return true;
        }
    }

    private sealed class Dialogs : IDialogService
    {
        public (string Heading, AiPromptInfo Info)? Shown { get; private set; }

        public Func<string, bool>? Copy { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public void ShowAiPrompt(string heading, AiPromptInfo info, Func<string, bool> copy) => (Shown, Copy) = ((heading, info), copy);
    }
}
