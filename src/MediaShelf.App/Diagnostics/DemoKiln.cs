using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using MediaShelf.App.Create;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Creating;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 「作る」の見本の画面とテストのための、架空の生成の記録（2026-12-16）。本物の kiln.db は読まない。
/// 絵は番号から決まる色の丸と山だけ（<see cref="DemoComike.Picture"/>）。モデルのファイルは中身のない小さなもの。
/// </summary>
public static class DemoKiln
{
    private static readonly (int W, int H)[] Sizes = [(832, 1216), (1216, 832), (1024, 1024), (832, 1216), (1344, 768), (896, 1152)];

    private static readonly string[] Prompts =
    [
        "masterpiece, best quality, 1girl, silver hair, school uniform, classroom, window, sunset, smile",
        "masterpiece, best quality, scenery, mountain, lake, morning mist, no humans, wide shot",
        "masterpiece, best quality, 1girl, kimono, night, lantern, festival, looking at viewer",
        "masterpiece, best quality, cat, sitting, windowsill, rain, cozy, soft lighting",
    ];

    /// <summary>表だけの、空の生成の記録を作る。</summary>
    public static void CreateDatabase(string ksanHome)
    {
        var folder = Directory.CreateDirectory(CreateFolder.NewPath(ksanHome)).FullName;
        using var stream = typeof(DemoKiln).Assembly.GetManifestResourceStream("MediaShelf.kiln-schema.sql")!;
        using var reader = new StreamReader(stream);
        using var db = Open(folder);
        Run(db, "PRAGMA journal_mode = WAL;"); // 本物（生成エンジンが開いたもの）と同じく、読んでいる間も書ける
        Run(db, reader.ReadToEnd());
    }

    /// <param name="ksanHome">一時フォルダー（この下の MediaShelf\create と ComfyUI に書く）。</param>
    public static CreateHub Create(string ksanHome, string uiFolder, bool empty = false)
    {
        // 生成エンジンの代わりに、中身のないファイルを置く（見本では起動しない）
        var exe = Path.Combine(ksanHome, "engine", "kiln-engine.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllBytes(exe, []);
        CreateDatabase(ksanHome);
        if (!empty)
            Fill(ksanHome);
        var reading = new GpuReading("架空のGPU", 61, 84, 7L << 30, 12L << 30, "000.00", 92);
        var hub = new CreateHub(ksanHome, uiFolder, new NoTrash(), exe, () => reading);
        for (var i = 0; i <= 90; i++)
            hub.AddHeat(reading with { TempC = 58 + (int)Math.Round(9 * Math.Sin(i / 14.0)) + i / 20 }, DateTime.Now.AddSeconds((i - 90) * 2));
        return hub;
    }

    /// <summary>画面の名前（--settings-tab）の状態にする。</summary>
    internal static async Task PoseAsync(ICreatePage? page, CreateHub hub, string? tab)
    {
        if (tab == "生成中")
            PoseRun(hub);
        switch (page)
        {
            case GeneratePage p:
                await p.Loading;
                if (tab is "img2img" or "img2vid" or "txt2vid")
                    p.Mode = tab;
                if (tab == "探索")
                {
                    // 系統の違う LoRA（Anima）が混ざった組: 薄くして、使わない
                    p.Image.Explore.State.LoraGroups = [new("絵柄", ["Illustrious/架空の水彩.safetensors", "Anima/架空の淡い色.safetensors", "Illustrious/架空の線画.safetensors"]), new("背景", ["Anima/架空の夜景.safetensors"])];
                    p.ShowExplore();
                    p.Image.Explore.ModelChanged();
                }
                if (tab == "予約")
                    p.ShowQueue();
                if (tab is "仕上げの値" or "生成の値")
                {
                    p.Image.PoseValues(tab == "生成の値");
                    p.OpenNode(tab == "生成の値" ? "values" : "finish");
                }
                if (tab == "Venice")
                {
                    new VeniceSettings { IsOn = true, Model = "fake", ModelName = "架空のモデル" }.Save(hub);
                    p.Image.Assist.Show();
                    p.Image.Assist.Pose("夜の海辺で、灯台を見上げる大人の後ろ姿", [
                        new PromptIdea("灯台を見上げて", "1 adult woman, from behind, looking up, lighthouse, night sky, stars, beach, long coat, wind", "星空を広く入れ、灯台の光を主役にしました", "portrait"),
                        new PromptIdea("波打ちぎわの光", "1 adult man, from behind, shore, lighthouse beam, wet sand, reflection, dark blue sky", "濡れた砂に光を映しました", "landscape"),
                        new PromptIdea("嵐の前", "1 adult woman, from behind, lighthouse, storm clouds, rough sea, umbrella", "暗い雲で、静かさより緊張を出しました", "landscape")]);
                    p.OpenNode("prompt");
                }
                if (tab is "英語にした" or "英語にできない")
                    p.Image.PoseTranslate(tab == "英語にした");
                if (tab is "実写のモデル" or "古いComfyUI")
                    p.Image.PoseNewModel(tab == "古いComfyUI");
                p.Board.Refresh();
                p.Board.Pose(3);
                await p.Pictures;
                break;
            case ResultsPage p:
                await p.Loading;
                if (Enum.TryParse<OutTab>(tab, out var results))
                {
                    p.OpenTab(results);
                    await p.Loading;
                }
                if (tab == "アイコン")
                    p.SetLook(GalleryLook.Cards, CardSize.Medium);
                if (tab == "リスト")
                {
                    p.SetLook(GalleryLook.List, CardSize.Medium);
                    p.SetSort("rating", descending: true);
                    await p.Loading;
                }
                if (tab == "種類ごと")
                {
                    p.SetGroup("kind");
                    await p.Loading;
                }
                await Task.WhenAll(p.Items.Select(p.LoadPictureAsync)); // 窓がないと、タイルが「出た」ことにならない
                if (tab == "選んだ")
                    p.Select(p.Items[1]);
                if (tab == "仕分け")
                {
                    await p.OpenDeckAsync();
                    await p.Deck!.PictureLoading;
                }
                if (tab == "開いた")
                    await p.OpenAsync(p.Items[1]); // ビューア（情報の欄つき）
                break;
            case ModelsPage p:
                if (tab == "古いComfyUI")
                {
                    var comfy = hub.Setting("comfy_dir", "");
                    File.WriteAllText(Path.Combine(comfy, "comfyui_version.py"), "__version__ = \"0.34.0\"");
                    AddModel(Path.Combine(comfy, "models", "checkpoints", "Qwen", "架空のQwenモデル.safetensors"), "Qwen-Image-2.1");
                    hub.RaiseModels();
                }
                await p.Loading;
                if (tab is "詳細" or "モデルの詳細") // 右の詳細（2026-12-22）: LoRA か、チェックポイントを選んだところ
                {
                    p.PickFirst(tab == "詳細" ? "LORA" : "Checkpoint");
                    await p.DetailLoading;
                }
                break;
            case GuidePage p:
                p.Open(tab);
                break;
            case PromptsPage p:
                if (tab == nameof(PromptsPage.Tab.Library))
                    WriteLibrary(hub.Store.DataDir);
                if (Enum.TryParse<PromptsPage.Tab>(tab, out var prompts))
                    p.Open(prompts);
                await p.Loading;
                if (tab == nameof(PromptsPage.Tab.Library))
                    p.PickRow(0); // 記事を 1 つ開いて、中の 1 つを選んだところ
                if (tab == "近い画像")
                    p.PickRow(1);
                await p.SideLoading;
                break;
            case TrendsPage p:
                await p.Loading;
                p.Pose();
                break;
        }
    }

    /// <summary>参考プロンプトの見本（架空のサイトのもの）。</summary>
    internal static void WriteLibrary(string dataDir)
    {
        var items = Enumerable.Range(1, 40).Select(i => new LibraryPrompt($"架空の灯台 {i:00}", i % 2 == 0 ? "架空の海辺のプロンプト集" : "架空の服のプロンプト集", $"https://example.com/{i}", [i % 4 < 2 ? "長い文" : "単語"],
            i % 2 == 0 ? $"A lighthouse on a cliff at dusk, number {i}, calm sea, soft light." : $"[Outfit] A thick grey sweater and a long wool coat, variation {i}. [Pose] Standing by a window.")
        {
            Genre = i > 36 ? "" : i % 2 == 0 ? "画面づくり：背景・場所" : i % 3 == 0 ? "服・小物：和服・民族衣装" : "服・小物：全身コーデ",
            Images = i % 5 == 0 ? [] : [.. Enumerable.Range(1, i % 4 + 1).Select(n => $"https://example.com/{i}-{n}.png")], Shared = i % 3 == 0,
        }).ToList();
        foreach (var item in items)
        {
            foreach (var url in item.Images)
                Save(Path.Combine(PromptLibrary.PicturesOf(dataDir), PromptLibrary.PictureName(item, url)!), url.Length + url[^5] * 3, 832, 1216);
        }
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(PromptLibrary.FolderOf(dataDir)).FullName, "demo.json"),
            System.Text.Json.JsonSerializer.Serialize(new { name = "架空のサイト", items }));
    }

    /// <summary>4 枚のうち 3 枚までできたところ（ほかの画面では、「裏の作業」になる）。</summary>
    internal static void PoseRun(CreateHub hub)
    {
        hub.Run.Reset(4, 20, clip: false, explore: false);
        hub.Run.Phase = RunPhase.Running;
        var images = hub.Store.Out(new OutFilter(OutTab.Adopted), 3);
        for (var i = 0; i < images.Count; i++)
            hub.OnEngineEvent("run-update", JsonSerializer.SerializeToElement(new
            {
                runId = 1, phase = "firing", target = 4, fired = i + 1, cracked = i / 2, bisque = 0, attempt = i + 2, maxAttempts = 20,
                last = new { id = images[i].Image!.Id, path = images[i].Image!.Path, verdict = "fired", reasons = Array.Empty<string>() },
            }, EngineProtocol.Json));
        hub.RefreshQueue();
    }

    /// <summary>モデルのダウンロードと参考画像の保存が進んでいるところ。</summary>
    internal static void AddDownloads(CreateHub hub)
    {
        hub.Track(new DownloadUpdate("901-1", "架空の夜景モデル v2.0", "done", 6_900_000_000, 6_900_000_000, "", null, 901, 9012));
        hub.Track(new DownloadUpdate("refs-1", "投稿 #7001", "downloading", 5, 12, "", null, null, null));
        hub.Track(new DownloadUpdate("902-1", "架空の水彩 LoRA v1.2", "downloading", 96_000_000, 228_000_000, "", null, 902, 9021));
    }

    /// <summary>Kiln から移したサイトの画面（ページの中身はブラウザが描くので写らない）。kind は --dialog の site-model・site-image・site-post。</summary>
    internal static void Pose(CreateSitePage page, string? kind)
    {
        SitePanel.DemoPicture = url => DemoComike.Picture(url.Length * 31 + url[^5], 320, 448, null);
        if (page.Site.Id == "hf")
        {
            page.Pose(new SiteItem.HfRepo("kakuu/demo-model", null), new HfRepo(new HfModel("kakuu/demo-model", 12840, 96, false, "apache-2.0", "SDXL 1.0", ["text-to-image"]),
                [new HfFile("demo-model-v1.safetensors", 6_900_000_000, null), new HfFile("demo-model-Q8.gguf", 3_400_000_000, null), new HfFile("vae/demo-vae.safetensors", 330_000_000, null), new HfFile("demo-old.ckpt", 4_200_000_000, null)]));
            return;
        }
        static object Version(long id, string name) => new
        {
            id, name, baseModel = "Illustrious", trainedWords = new[] { "demo style", "pale color" }, previewUrl = $"https://example.invalid/width=450/{id}.jpeg", previews = Array.Empty<string>(),
            files = new[] { new { id = id * 10, name = "demo.safetensors", sizeKb = 222_656.0, format = "SafeTensor", primary = true } },
        };
        static JsonElement Model(long id, string name, string kind) => JsonSerializer.SerializeToElement(new
        {
            id, name, kind, nsfw = false, creator = "架空の作者", downloads = 48210, commercialOk = true, versions = new[] { Version(id * 10 + 1, "v1.2"), Version(id * 10, "v1.0") },
        }, EngineProtocol.Json);
        static CivitaiImage Image(long id) => new(id, 7001, "image", $"https://example.invalid/width=450/{id}.jpeg", 1248, 1824, 832, 1216, new(1.5, 12, 0.4, "4x", null), "架空の投稿者",
            "Illustrious", Prompts[(int)(id % Prompts.Length)], "worst quality, low quality", 123456789, 28, 5.5, "Euler a", "euler_ancestral", "normal", 2);
        var none = new ImportResult("", "https://example.invalid/", null, 0, null, null, null, null, null, null, null, 0, null);
        switch (kind)
        {
            case "site-model":
                page.Pose(new SiteItem.Model(902, null), none with { Kind = "model", Model = Model(902, "架空の水彩 LoRA", "LORA"), VersionId = 9021, Installed = new() { ["9020"] = "Illustrious/架空の水彩.safetensors" }, Archived = [] });
                break;
            case "site-image":
                page.Pose(new SiteItem.Image(81001), none with
                {
                    Kind = "image", Image = Image(81001), Prompt = Prompts[0], Negative = "worst quality, low quality", BaseModel = "illustrious",
                    Resources =
                    [
                        new("Checkpoint", "架空の絵柄モデル", 1, Model(901, "架空の絵柄モデル", "Checkpoint"), 9011, "Illustrious/架空の絵柄モデル.safetensors", null, null),
                        new("LORA", "架空の水彩 LoRA", 0.8, Model(902, "架空の水彩 LoRA", "LORA"), 9021, null, null, null),
                    ],
                });
                break;
            case "site-post":
                page.Pose(new SiteItem.Post(7001), none with { Kind = "post", PostId = 7001, Images = [.. Enumerable.Range(1, 7).Select(i => Image(i < 3 ? i : 81000 + i))] });
                break;
            default:
                page.Pose(null, null);
                break;
        }
    }

    private static void Fill(string ksanHome)
    {
        var (data, comfy) = (CreateFolder.NewPath(ksanHome), Path.Combine(ksanHome, "ComfyUI"));
        using var db = Open(data);
        var settings = new JsonObject
        {
            ["comfy_dir"] = comfy,
            ["model_archive_dir"] = Path.Combine(ksanHome, "archive"),
            ["llm"] = new JsonObject { ["provider"] = "ollama", ["base_url"] = "http://127.0.0.1:11434", ["model"] = "架空のモデル:12b", ["unload_after"] = true },
            ["lora_words"] = new JsonObject { ["illustrious/架空の水彩.safetensors"] = "watercolor, pale color" },
        };
        Run(db, "INSERT INTO settings(key,value) VALUES('app',@1)", settings.ToJsonString());
        foreach (var name in new[] { "checkpoints/Illustrious/架空の絵柄モデル.safetensors", "checkpoints/Illustrious/架空の写実モデル.safetensors", "loras/Illustrious/架空の水彩.safetensors", "loras/Illustrious/架空の線画.safetensors", "loras/Illustrious/架空の衣装.safetensors", "loras/Anima/架空の淡い色.safetensors", "loras/Anima/架空の夜景.safetensors", "vae/架空のVAE.safetensors", "upscale_models/架空の4倍.pth" })
            AddModel(Path.Combine(comfy, "models", name));
        AddModel(Path.Combine(ksanHome, "archive", "loras", "Illustrious", "架空の古い絵柄.safetensors"));

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Run(db, "INSERT INTO runs(id,prompt,target,max_attempts,status,fired,cracked,bisque,created_at,finished_at,explore) VALUES(1,@1,12,60,'done',12,2,1,@2,@3,NULL),(2,@1,200,1000,'cancelled',6,1,0,@2,@3,'{}')",
            Prompts[0], now - 7200, now - 3600);
        for (var i = 1; i <= 22; i++)
        {
            var (w, h) = Sizes[i % Sizes.Length];
            var path = Save(Path.Combine(data, "images", $"demo-{i:00}.png"), i, w, h);
            var verdict = i % 9 == 0 ? "cracked" : i % 11 == 0 ? "bisque" : "fired";
            Run(db, """
                INSERT INTO images(id,run_id,path,verdict,reasons,seed,positive,negative,checkpoint,width,height,rating,created_at,tags,steps,cfg,sampler,scheduler,loras,combo)
                VALUES(@1,@2,@3,@4,@5,@6,@7,'worst quality, low quality',@8,@9,@10,@11,@12,'[]',28,5.5,'euler_ancestral','normal',@13,@14)
                """, i, i > 15 ? 2 : 1, path, verdict, verdict == "cracked" ? "[\"手の指が多い\"]" : verdict == "bisque" ? "[\"指示した服がない\"]" : "[]", 1000 + i, Prompts[i % Prompts.Length],
                "Illustrious/架空の絵柄モデル.safetensors", w, h, i % 5 == 0 ? 5 : i % 4 == 0 ? 4 : 0, now - (22 - i) * 5400, i % 2 == 0 ? "[\"Illustrious/架空の水彩.safetensors\"]" : "[]", i > 15 ? "{}" : null);
        }
        for (var i = 1; i <= 4; i++)
        {
            var (w, h) = Sizes[i];
            Save(Path.Combine(data, "images", "refs", "civitai", $"{i}.png"), 60 + i, w, h);
            Run(db, "INSERT INTO refs(source,source_id,page_url,file,width,height,author,base_model,prompt,gen,saved_at) VALUES('civitai',@1,@2,@3,@4,@5,'架空の投稿者','Illustrious',@6,'{\"steps\":28,\"cfg\":5}',@7)",
                $"{i}", $"https://example.invalid/{i}", $"refs/civitai/{i}.png", w, h, Prompts[i % Prompts.Length], now - 80000 - i);
        }
        Run(db, """
            INSERT INTO recipes(name,body,base_model,tags,note,rating,uses,updated_at) VALUES
              ('夕方の教室',@1,'illustrious','["教室","夕方"]','窓の光を強めにすると雰囲気が出る',5,14,@3),('朝の湖',@2,'illustrious','["風景"]','',4,6,@3)
            """, Prompts[0], Prompts[1], now);
        foreach (var (name, items) in new[] { ("時間帯", new[] { "morning", "noon", "sunset", "night" }), ("表情", ["smile", "surprised", "serious"]), ("場所", ["classroom", "beach", "forest", "city street"]) })
            Run(db, "INSERT INTO wildcards(name,items) VALUES(@1,@2)", name, JsonSerializer.Serialize(items));
        Run(db, "INSERT INTO characters(name,base_model,tags,updated_at) VALUES('架空のキャラA','illustrious','silver hair, blue eyes, school uniform',@1)", now);
        Run(db, "INSERT INTO queue(position,label,target,request,created_at,scheduled_at) VALUES(1,'夕方の教室',8,'{}',@1,NULL),(2,'朝の湖',4,'{}',@1,@2)", now, now + 30000);
        Run(db, "INSERT INTO queue(position,label,target,request,created_at,status,message) VALUES(0,'雨の街',6,'{}',@1,'interrupted','途中で止まりました')", now - 4000);
    }

    private static void AddModel(string path, string? baseModel = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[64 * 1024]);
        if (path.EndsWith(".pth", StringComparison.Ordinal) || path.Contains("vae", StringComparison.Ordinal))
            return;
        var name = Path.GetFileNameWithoutExtension(path);
        Save(Path.ChangeExtension(path, ".preview.png"), name.Length * 37 + name[3], 512, 704);
        File.WriteAllText(path + ".civitai.json", JsonSerializer.Serialize(new ModelSidecar
        {
            ModelName = name, VersionName = "v1.0", BaseModel = baseModel ?? (path.Contains("Anima", StringComparison.Ordinal) ? "Anima" : "Illustrious"), TrainedWords = path.Contains("loras", StringComparison.Ordinal) ? ["demo style"] : [],
            Url = "https://example.invalid/models", Tags = path.Contains("衣装", StringComparison.Ordinal) ? ["clothing"] : ["style"],
        }, EngineProtocol.Json));
    }

    private static string Save(string path, int seed, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(DemoComike.Picture(seed * 47 + 11, width / 2, height / 2, null)));
        using var file = File.Create(path);
        encoder.Save(file);
        return path;
    }

    private static SqliteConnection Open(string folder)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "kiln.db"), Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static void Run(SqliteConnection db, string sql, params object?[] args)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i++)
            command.Parameters.AddWithValue("@" + (i + 1), args[i] ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private sealed class NoTrash : IRecycleBin
    {
        public string? CheckAvailable(string fullPath) => null;

        public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths) => "見本では動かしません";
    }
}
