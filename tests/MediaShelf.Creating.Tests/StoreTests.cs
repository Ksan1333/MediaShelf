using System.Text.Json.Nodes;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Creating.Tests;

/// <summary>ごみ箱の代わり（テストでは本物のごみ箱に入れず、別のフォルダーへ移す）。</summary>
sealed class FakeTrash(string dir) : IRecycleBin
{
    public List<string> Moved { get; } = [];
    public string? CheckAvailable(string fullPath) => null;
    public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths)
    {
        Directory.CreateDirectory(dir);
        foreach (var p in fullPaths) { File.Move(p, Path.Combine(dir, Guid.NewGuid().ToString("N"))); Moved.Add(p); }
        return null;
    }
}

/// <summary>kiln.db を C# で読み書きする。表は、本物のエンジンの migrate で作る（形がずれたら気づけるように）。</summary>
public sealed class StoreTests : IAsyncLifetime
{
    readonly string home = Directory.CreateTempSubdirectory("mediashelf-kiln-").FullName;
    string Data => CreateFolder.NewPath(home);
    KilnStore store = null!;
    FakeTrash trash = null!;

    public async Task InitializeAsync()
    {
        store = new KilnStore(Data);
        trash = new FakeTrash(Path.Combine(home, "trash"));
        if (RealEngineFactAttribute.Exe is not { } exe) return;
        Assert.Equal(KilnDbState.Missing, store.State());
        await using var h = new EngineHost(exe, home, TimeSpan.Zero);
        await h.MigrateAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(home, true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    void Sql(string sql)
    {
        using var c = new SqliteConnection($"Data Source={store.DbPath}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    string AddImage(int id, string verdict = "fired", string positive = "1girl, sunset", int rating = 0, long at = 1000, string? combo = null)
    {
        var path = Path.Combine(store.ImagesDir, $"{id}.png");
        Directory.CreateDirectory(store.ImagesDir);
        File.WriteAllText(path, "x");
        Sql($"""
            INSERT INTO images(id,path,verdict,positive,checkpoint,loras,rating,created_at,seed,combo)
            VALUES({id},'{path}','{verdict}','{positive}','a/base.safetensors','["x/ink.safetensors"]',{rating},{at},-1,{(combo is null ? "NULL" : $"'{combo}'")})
            """);
        return path;
    }

    [RealEngineFact]
    public void Out_FiltersByTabTagsStarsAndText()
    {
        Assert.Equal(KilnDbState.Ready, store.State());
        AddImage(1, positive: "masterpiece, (sunset:1.2), 1girl", rating: 6, at: 3000);
        AddImage(2, positive: "night city", at: 2000);
        AddImage(3, "cracked", at: 1000);
        Sql("INSERT INTO refs(id,source,source_id,page_url,file,prompt,gen,saved_at) VALUES(1,'civitai','9','https://example.com/9','refs/civitai/1/9.png','sunset, sea','{\"steps\":20}',2500)");

        Assert.Equal([1, 2], store.Out(new(OutTab.All), 10).Select(i => i.Image!.Id)); // 参考画像は「参考画像」だけ（2027-01-02）
        Assert.Equal([3], store.Out(new(OutTab.Rejected), 10).Select(i => i.Image!.Id));
        Assert.Equal([1], store.Out(new(OutTab.All) { Tags = ["Sunset"] }, 10).Select(i => i.Image!.Id));
        Assert.Equal([1], store.Out(new(OutTab.All) { Stars = [6] }, 10).Select(i => i.Image!.Id));
        Assert.Equal([2], store.Out(new(OutTab.Adopted) { Text = "city ink" }, 10).Select(i => i.Image!.Id));
        Assert.Empty(store.Out(new(OutTab.Adopted) { Text = "100%" }, 10));
        var r = store.Out(new(OutTab.Refs), 10).Single().Ref!;
        Assert.Equal((Path.Combine(store.ImagesDir, "refs", "civitai", "1", "9.png"), 20), (r.File, r.Gen!.Steps));
        Assert.Contains(("sunset", 1), store.OutTags(new(OutTab.All), 5));
        Assert.Equal(new OutCounts(2, 1, 0, 0, 1), store.Counts());
        Assert.Equal(ulong.MaxValue, store.Images([1])[0].Seed); // シードは 64 ビットを符号なしで使う
    }

    /// <summary>設定は項目だけを書き、エンジンだけが知る項目・まだ知らない項目を消さない。</summary>
    [RealEngineFact]
    public async Task Settings_WritesOneItem_AndEngineReadsIt()
    {
        Sql("INSERT INTO settings(key,value) VALUES('app','{\"default_target\":7,\"future\":{\"a\":1}}')");
        store.SetSetting("lora_words", new JsonObject { ["ink"] = "水彩, \"引用\"" });
        store.SetSetting("wildcard_order", new JsonArray("b", "a"));
        var s = store.Settings();
        Assert.Equal((7, 1, "水彩, \"引用\""), ((int)s["default_target"]!, (int)s["future"]!["a"]!, (string)s["lora_words"]!["ink"]!));
        store.SaveWildcard("a", ["x", " x ", ""]);
        store.SaveWildcard("b", ["y"]);
        Assert.Equal(["b", "a"], store.Wildcards().Select(w => w.Name));
        Assert.Equal(["x"], store.Wildcards()[1].Items);

        // 同じ DB を本物のエンジンと同時に開いて、両方から書ける
        await using var h = new EngineHost(RealEngineFactAttribute.Exe!, home, TimeSpan.Zero);
        Assert.Equal(7, (await h.CallAsync<JsonObject>("get_settings"))["default_target"]!.GetValue<int>());
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => store.SaveRecipe(new(0, $"r{i}", "b", "sdxl", ["t"], "", 0, 0, 0))))
            .Concat(Enumerable.Range(0, 20).Select(i => h.CallAsync("set_queue_paused", new { paused = i % 2 == 0 }))));
        Assert.Equal(20, (await h.CallAsync<JsonArray>("list_recipes", new { query = "" })).Count);

        Sql("UPDATE settings SET value='{壊れた' WHERE key='app'");
        Assert.Throws<KilnSettingsBrokenException>(() => store.SetSetting("default_target", 1));
    }

    [RealEngineFact]
    public void RecipesAndCharacters_RoundTrip()
    {
        var id = store.SaveRecipe(new(0, " 夜景 ", "night, {髪型}", "illustrious", ["夜"], "", 9, 0, 0));
        store.UseRecipe(id);
        var r = store.Recipes().Single();
        Assert.Equal(("夜景", 5, 1, "夜"), (r.Name, r.Rating, r.Uses, r.Tags[0]));
        store.SaveRecipe(r with { Name = "夜" });
        Assert.Equal((id, "夜", 1), (store.Recipes().Single().Id, store.Recipes()[0].Name, store.Recipes()[0].Uses));
        var c = store.SaveCharacter(new(0, "見本", "sdxl", "red hair", [new("x.safetensors", 0.8)], " ", "", 0));
        Assert.Equal((0.8, null), (store.Characters()[0].Loras[0].Strength, store.Characters()[0].Checkpoint));
        store.DeleteCharacter(c);
        store.DeleteRecipe(id);
        Assert.Empty(store.Characters());
        Assert.Empty(store.Recipes());
    }

    /// <summary>片付けは、古くて★のない除外だけ。画像のフォルダーの外（ライブラリに入れたもの）には触れない。</summary>
    [RealEngineFact]
    public void CleanRejected_OnlyOldUnstarredInsideFolder()
    {
        var files = new KilnFiles(store, trash);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var old = AddImage(1, "cracked", at: now - 8 * 86400);
        AddImage(2, "cracked", rating: 3, at: now - 8 * 86400);
        AddImage(3, "bisque", at: now - 86400);
        AddImage(4, at: now - 8 * 86400);
        var moved = AddImage(5, "bisque", at: now - 8 * 86400);
        var outside = Path.Combine(home, "library.png");
        File.Move(moved, outside);
        Assert.True(store.MoveImage(moved, outside));

        Assert.Equal((1, 1), (files.CleanRejected(7, apply: false).Items, files.CleanRejected(7, false).Failed.Count));
        Assert.Empty(trash.Moved);
        files.CleanRejected(7, apply: true);
        Assert.Equal([old], trash.Moved);
        Assert.True(File.Exists(outside));
        Assert.Equal([2, 5, 3], store.Out(new(OutTab.Rejected), 10).Select(i => i.Image!.Id).OrderBy(i => i == 3 ? 9 : i));
    }

    /// <summary>LoRA の詳細に出す絵: 名前が同じものだけ（ink と inkwell を取り違えない）。採用したものが先。</summary>
    [RealEngineFact]
    public void ImagesWithLora_MatchesTheWholeName()
    {
        AddImage(1, "cracked", at: 30);
        AddImage(2, at: 10);
        Sql("INSERT INTO images(id,path,verdict,positive,checkpoint,loras,rating,created_at,seed) VALUES(3,'p3','fired','x','a/base.safetensors','[\"x/inkwell.safetensors\"]',0,40,-1)");
        Assert.Equal([2L, 1L], store.ImagesWithLora("ink.safetensors", 10).Select(i => i.Id));
        Assert.Equal([3L], store.ImagesWithLora("y/inkwell.safetensors", 10).Select(i => i.Id));
        Assert.Empty(store.ImagesWithLora("none.safetensors", 10));
        Assert.Equal([3L, 2L, 1L], store.ImagesWithCheckpoint("z/base.safetensors", 10).Select(i => i.Id));
        Assert.Empty(store.ImagesWithCheckpoint("bas.safetensors", 10));
    }

    [RealEngineFact]
    public void Usage_CountsEachNameOncePerImage()
    {
        AddImage(1, at: 10);
        AddImage(2, "cracked", at: 20);
        Assert.Equal(new KilnUse("ink", 2, 1, 0, 20), store.Usage()["ink"]);
        Assert.Equal(2, store.Usage()["base"].Images);
    }

    [RealEngineFact]
    public void NextScheduled_IgnoresPausedAndUnscheduled()
    {
        Sql("INSERT INTO queue(position,label,target,request,created_at) VALUES(1,'a',1,'{}',1)");
        Assert.Null(store.NextScheduled());
        Sql("INSERT INTO queue(position,label,target,request,created_at,scheduled_at) VALUES(2,'b',1,'{}',1,5000)");
        Assert.Equal(5000, store.NextScheduled()!.Value.ToUnixTimeSeconds());
        Assert.Equal(["a", "b"], store.Queue().Select(q => q.Label));
        Sql("INSERT INTO settings(key,value) VALUES('queue_paused','1')");
        Assert.Null(store.NextScheduled());
    }

    [RealEngineFact]
    public async Task Models_MoveOffAndOn_WithSidecar()
    {
        var (comfy, archive) = (Path.Combine(home, "comfy"), Path.Combine(home, "off"));
        var lora = Path.Combine(comfy, "models", "loras", "Illustrious", "ink.safetensors");
        Directory.CreateDirectory(Path.GetDirectoryName(lora)!);
        File.WriteAllText(lora, "model");
        File.WriteAllText(lora + ".civitai.json", """{"modelName":"Ink Wash","baseModel":"Illustrious","tags":["style"]}""");
        store.SetSetting("comfy_dir", comfy);
        var models = new ModelFiles(store, trash);
        var on = models.List().Single();
        Assert.Equal(("LORA", "Illustrious/ink.safetensors", "Ink Wash", "絵柄", false), (on.Kind, on.Name, on.Title, on.Genre, on.Archived));
        // 前に読んだものを覚えていても、付随情報が変わったら読み直す。ON と OFF は別々に読める
        Assert.Same(on, models.List(false).Single());
        Assert.Empty(models.List(true));
        File.WriteAllText(lora + ".civitai.json", """{"modelName":"Ink Wash 2","baseModel":"Illustrious","tags":["style"]}""");
        Assert.Equal("Ink Wash 2", (on = models.List().Single()).Title);
        await Assert.ThrowsAsync<IOException>(() => models.SetActiveAsync(on, false));
        Assert.NotNull(models.CheckArchive(Path.Combine(comfy, "models", "loras")));
        Assert.Null(models.CheckArchive(archive));
        store.SetSetting("model_archive_dir", archive);

        using (File.OpenRead(lora)) await Assert.ThrowsAsync<IOException>(() => models.SetActiveAsync(on, false));
        await models.SetActiveAsync(on, false);
        var off = models.List().Single();
        Assert.True(off.Archived && off.Sidecar is not null && !File.Exists(lora) && !File.Exists(lora + ".civitai.json"));

        // 戻す先に中身の違う同じ名前があれば、どちらも消さない
        File.WriteAllText(lora, "other");
        await Assert.ThrowsAsync<IOException>(() => models.SetActiveAsync(off, true));
        Assert.True(File.Exists(off.Path));
        File.Delete(lora);
        await models.SetActiveAsync(off, true);
        Assert.Equal("model", File.ReadAllText(lora));
        Assert.Null(models.Delete(models.List().Single()));
        Assert.Equal(2, trash.Moved.Count);
        Assert.NotNull(models.Delete(new("LORA", "x", Path.Combine(home, "x.safetensors"), 1, null, false, null)));
    }
}

public class RuleTests
{
    /// <summary>生成エンジンの kiln-core のテストと同じ例（C# と Rust で決まりがずれないように）。</summary>
    [Theory]
    [InlineData("styles/pastelWashStyle_v2.safetensors", "絵柄")]
    [InlineData("school-uniform-outfit.safetensors", "服装")]
    [InlineData("LoRAKneelingPose.safetensors", "ポーズ")]
    [InlineData("Anima\\anima-v1-character-heroine_v2.safetensors", "キャラ")]
    [InlineData("soft_backlight_glow.safetensors", "効果")]
    [InlineData("detail-slider.safetensors", "画質・調整")]
    [InlineData("夕焼けの背景.safetensors", "背景")]
    [InlineData("purposeful_exposed_highlight.safetensors", null)]
    [InlineData("lifestyler.safetensors", null)]
    public void Genre_FromName(string name, string? genre) => Assert.Equal(genre, LoraInfo.Genre(name, null));

    [Fact]
    public void Genre_CategoryFirst_ConceptLast()
    {
        static string? G(string title, params string[] tags) => LoraInfo.Genre("x.safetensors", new() { ModelName = title, Tags = tags });
        Assert.Equal("キャラ", G("Untitled", "anime", "character", "clothing"));
        Assert.Equal("画質・調整", G("Untitled", "concept", "detailed"));
        Assert.Equal("絵柄", G("Rainy Window Style", "concept"));
        Assert.Equal("シチュエーション", G("Untitled", "concept"));
        Assert.Equal("ポーズ", G("Made-up Pose Style", "poses"));
        Assert.Equal(" lo ra pose kana style v 2 ", LoraInfo.WordsOf("LoRAPose kanaStyleV2"));
    }

    [Fact]
    public void Tags_SplitLikeTheEngine()
    {
        Assert.Equal(["long hair", "sunset", "sea"], PromptTags.OfImage("masterpiece, (long_hair:1.2) BREAK sunset, <lora:x:1>, {色}, __pose__, score_9", ["sea", "Sunset"]));
        Assert.Equal(["色", "髪型"], PromptTags.Variables("{色} a {髪型} {色} {a,b}"));
        Assert.Equal(["pose", "a_b"], PromptTags.Wildcards("__pose__, __a_b__ __x y__"));
    }

    [Theory]
    [InlineData(0x10DE, 12, 12, GpuVerdict.Ok)]
    [InlineData(0x10DE, 8, 8, GpuVerdict.ImagesOnly)]
    [InlineData(0x10DE, 6, 6, GpuVerdict.Risky)]
    [InlineData(0x10DE, 12, 0, GpuVerdict.Risky)] // ドライバーを確かめられない
    [InlineData(0x1002, 16, 0, GpuVerdict.Risky)]
    [InlineData(0x8086, 0, 0, GpuVerdict.None)]
    public void Gpu_JudgesInFourSteps(int vendor, int dedicated, int nvml, GpuVerdict want)
    {
        const long gb = 1L << 30;
        GpuAdapter[] list = [new("basic", 0x1414, 0, true), new("gpu", (uint)vendor, dedicated * gb - (dedicated > 0 ? 200 << 20 : 0), false)];
        Assert.Equal(want, Gpu.Judge(list, nvml == 0 ? null : new("gpu", 40, 0, 0, nvml * gb - (10 << 20), "1", null)).Verdict);
    }

    /// <summary>この PC で読めること（GPU のない PC では、落ちずに「ない」と返る）。</summary>
    [Fact]
    public void Gpu_ReadsWithoutThrowing()
    {
        var check = Gpu.Check();
        Assert.True(check.Title.Length > 0);
        if (Gpu.Read() is { } r) Assert.InRange(r.TempC, 1, 120);
    }
}
