using System.IO;
using System.Text.Json;
using MediaShelf.App.Create;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;
using NewWindow = MediaShelf.App.Create.CreateSites.NewWindow;

namespace MediaShelf.Tests;

/// <summary>Kiln から移したサイト（URL の読み取り・重ねるボタンの状態・右クリックのメニュー）。</summary>
public sealed class CreateSitesTests
{
    /// <summary>モデル・画像・投稿・リポジトリのページだけを、指すものとして読む。</summary>
    [Fact]
    public void ItemOf_ReadsThePage()
    {
        Assert.Equal(new SiteItem.Model(12, 34), CreateSites.ItemOf("https://civitai.com/models/12/some-name?modelVersionId=34"));
        Assert.Equal(new SiteItem.Model(12, null), CreateSites.ItemOf("https://www.civitai.red/models/12"));
        Assert.Equal(new SiteItem.Image(56), CreateSites.ItemOf("https://civitai.green/images/56"));
        Assert.Equal(new SiteItem.Post(78), CreateSites.ItemOf("https://civitai.red/posts/78"));
        Assert.Equal(new SiteItem.HfRepo("owner/name", null), CreateSites.ItemOf("https://huggingface.co/owner/name/tree/main"));
        Assert.Equal(new SiteItem.HfRepo("owner/name", "vae/a b.safetensors"), CreateSites.ItemOf("https://huggingface.co/owner/name/blob/main/vae/a%20b.safetensors"));
        foreach (var other in new[] { null, "", "about:blank", "https://civitai.red/models", "https://example.invalid/models/12", "https://huggingface.co/datasets/owner/name", "https://huggingface.co/models", "https://civitai.red.example.invalid/models/1" })
            Assert.Null(CreateSites.ItemOf(other));
    }

    /// <summary>2026-12-22 ユーザー「置く場所を自動で設定してくれるように」: Hugging Face のファイルを、1 つずつ合うフォルダーに見分ける。</summary>
    [Theory]
    [InlineData("diffusion_models/qwen_image_2.1_int8_convrot.safetensors", 7_256_783_064, "Checkpoint")] // 生成の一覧に出るのは checkpoints だけ
    [InlineData("text_encoders/qwen3vl_8b_w4a8.safetensors", 6_312_105_364, "TextEncoder")]
    [InlineData("vae/qwen_image_2.1_vae_bf16.safetensors", 675_509_688, "VAE")]
    [InlineData("loras/qwen_image_2.1_turbo_lora_avg_rank_178_bf16.safetensors", 913_314_512, "LORA")]
    [InlineData("omni_v0.2/qwen-image-2.1-omni-v0.2-INT8-ConvRot-comfy.safetensors", 7_256_791_144, "Checkpoint")]
    [InlineData("omni_v0.2/qwen-image-2.1-omni-v0.2-Q4_K_M.gguf", 4_474_346_272, "DiffusionModel")]
    [InlineData("split_files/diffusion_models/wan2.2_ti2v_5B_fp16.safetensors", 9_999_658_848, "DiffusionModel")]
    [InlineData("split_files/text_encoders/umt5_xxl_fp8_e4m3fn_scaled.safetensors", 6_735_906_897, "TextEncoder")]
    [InlineData("qwen_3_4b_fp8_mixed.safetensors", 5_631_994_051, "TextEncoder")]
    [InlineData("ae.safetensors", 335_304_388, "VAE")]
    [InlineData("my-style.safetensors", 228_000_000, "LORA")]
    public void GuessKind_PicksTheFolder_ForEachFile(string path, long size, string kind) =>
        Assert.Equal(kind, CreateSites.GuessKind("owner/demo", [], path, size));

    [Fact]
    public void GuessKind_TrustsTheSize_OverLoraTags()
    {
        Assert.Equal("Checkpoint", CreateSites.GuessKind("owner/merged-lora", ["lora"], "model.safetensors", 7L << 30));
        Assert.Equal("LORA", CreateSites.GuessKind("owner/demo", ["lora"], "turbo-8step.safetensors", 671_150_696));
        Assert.True(CreateSites.IsDiffusersPart("transformer/diffusion_pytorch_model-00001-of-00003.safetensors"));
        Assert.False(CreateSites.IsDiffusersPart("demo-model-v1.safetensors"));
    }

    [Fact]
    public void Of_FindsTheSite()
    {
        Assert.Equal("civitai", CreateSites.Of("https://civitai.com/")?.Id);
        Assert.Equal("hf", CreateSites.Of("https://huggingface.co/owner/name")?.Id);
        Assert.Equal(["civitai", "hf"], CreateSites.All.Select(s => s.Id));
        Assert.Null(CreateSites.Of("https://notcivitai.com/"));
        Assert.Null(CreateSites.Of("file:///C:/civitai.com"));
    }

    /// <summary>モデルのファイルのダウンロードだけを、ComfyUI に置くほうへ回す。</summary>
    [Fact]
    public void DownloadOf_TakesOnlyModels()
    {
        Assert.Equal(new SiteAction { T = "version", Id = 99 }, CreateSites.DownloadOf("https://civitai.red/api/download/models/99?type=Model"));
        Assert.Equal(new SiteAction { T = "hf", Repo = "owner/name", Path = "a.gguf" }, CreateSites.DownloadOf("https://huggingface.co/owner/name/resolve/main/a.gguf?download=true"));
        Assert.Null(CreateSites.DownloadOf("https://huggingface.co/owner/name/resolve/main/readme.md"));
        Assert.Null(CreateSites.DownloadOf("https://example.invalid/api/download/models/99"));
    }

    /// <summary>ログインの窓だけを小さな窓で開き、ほかは同じ画面。https・http でないものは開かない。</summary>
    [Fact]
    public void Decide_OpensLoginAsAWindow()
    {
        Assert.Equal(NewWindow.Here, CreateSites.Decide("https://civitai.red/images/1", sized: false));
        Assert.Equal(NewWindow.Popup, CreateSites.Decide("https://accounts.google.com/o/oauth2", sized: false));
        Assert.Equal(NewWindow.Popup, CreateSites.Decide("https://example.invalid/", sized: true));
        Assert.Equal(NewWindow.Deny, CreateSites.Decide("file:///C:/Windows", sized: false));
        Assert.Equal(NewWindow.Deny, CreateSites.Decide("ms-settings:", sized: true));
    }

    [Fact]
    public void Thumb_AsksForASmallPicture()
    {
        Assert.Equal("https://a.invalid/x/width=320/1.jpeg", CreateSites.Thumb("https://a.invalid/x/original=true/1.jpeg", 320));
        Assert.Equal("https://a.invalid/x/anim=false,transcode=true,width=320/1.jpeg", CreateSites.Thumb("https://a.invalid/x/original=true/1.mp4", 320, video: true));
    }

    /// <summary>ボタンの状態は、進んでいるダウンロード → 手持ち → OFF → 待ち → 失敗の順に決める。</summary>
    [Fact]
    public void Buttons_ShowWhatIsHeld()
    {
        CreateDownload Download(string key, string state, long? model, long done = 0, long[]? images = null)
        {
            var d = new CreateDownload(key) { ImageIds = images ?? [] };
            d.Apply(new DownloadUpdate(key, "", state, done, 100, "", null, model, null));
            return d;
        }
        var mine = new CreateSites.Mine([1, 5], [2], ["o/n/a.gguf"], []);
        var buttons = CreateSites.Buttons(["m:1", "m:2", "m:3", "m:4", "m:5", "m:6", "i:10", "i:11", "i:12", "f:o/n/a.gguf", "f:o/n/b.gguf", "x:1"], mine,
            [Download("3-1", "downloading", 3, 40), Download("5-1", "waiting", 5), Download("refs-1", "downloading", null, 1, [11]), Download("hf:o/n/b.gguf", "downloading", null, 7)],
            new HashSet<long> { 4 }, new HashSet<long> { 6 }, new HashSet<long> { 10 });
        Assert.Equal(new Dictionary<string, SiteButton>
        {
            ["m:1"] = new("local"), ["m:2"] = new("off"), ["m:3"] = new("busy", 40), ["m:4"] = new("queued"), ["m:5"] = new("queued"), ["m:6"] = new("fail"),
            ["i:10"] = new("saved"), ["i:11"] = new("busy"), ["f:o/n/a.gguf"] = new("local"), ["f:o/n/b.gguf"] = new("busy", 7),
        }, buttons);
    }

    /// <summary>右クリックのメニューは、リンクの先（なければ今のページ）のもの。Civitai のページだけ。</summary>
    [Fact]
    public void Menu_FollowsTheLink()
    {
        Assert.Equal([new SiteAction { T = "image", Id = 7 }, new SiteAction { T = "image", Id = 7, Whole = true }], CreateSitePage.MenuFor("https://civitai.red/images/7", "https://civitai.red/models/1").Select(m => m.Action));
        Assert.Equal([new SiteAction { T = "model", Id = 1 }], CreateSitePage.MenuFor("https://civitai.red/user/x", "https://civitai.red/models/1").Select(m => m.Action));
        Assert.Empty(CreateSitePage.MenuFor("https://civitai.red/images/7", "https://example.invalid/"));
    }

    /// <summary>画像の生成情報から入れるモデルと LoRA は手持ちのものだけで、同じ LoRA は 1 つにまとめる。</summary>
    [Fact]
    public void PresetOf_TakesOnlyHeldModels()
    {
        var image = new CivitaiImage(1, null, "image", "https://a.invalid/1.jpeg", 1248, 1824, 832, 1216, null, null, "Illustrious", "cat", "bad", 5, 28, 5.5, "Euler a", "euler_ancestral", "normal", null);
        CivitaiResource Used(string kind, string? local, double weight = 0.8) => new(kind, "x", weight, null, null, local, null, null);
        var preset = SitePanel.PresetOf(new ImportResult("image", "", null, 0, null, null, image,
            [Used("Checkpoint", null), Used("LORA", "a/b.safetensors"), Used("LORA", @"A\B.safetensors"), Used("LORA", null)], "illustrious", "cat", "bad", 0, null), image);
        Assert.Equal(("cat", "bad", null, 832, 1216, 5UL), (preset.Body, preset.Negative, preset.Checkpoint, preset.Size!.Value.Item1, preset.Size!.Value.Item2, preset.Seed!.Value));
        Assert.Equal(0.8, Assert.Single(preset.Loras!).Strength);
    }

    /// <summary>重ねるスクリプトが埋め込まれていて、画面が呼ぶ名前を持つ。</summary>
    [Fact]
    public void Overlay_IsEmbedded()
    {
        using var stream = typeof(CreateSites).Assembly.GetManifestResourceStream("MediaShelf.create-overlay.js")!;
        var script = new StreamReader(stream).ReadToEnd();
        Assert.Contains("__mediaShelfSite", script);
        Assert.DoesNotContain("clipboard", script); // ページからクリップボードを読ませない
        Assert.Equal(new SiteTake([new SiteAction { T = "model", Id = 3 }], ["m:3"]).Keys, JsonSerializer.Deserialize<SiteTake>("""{"actions":[{"t":"model","id":3,"v":null}],"keys":["m:3"]}""", JsonSerializerOptions.Web)!.Keys);
    }
}
