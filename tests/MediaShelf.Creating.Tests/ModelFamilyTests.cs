using System.Buffers.Binary;
using System.Text;

namespace MediaShelf.Creating.Tests;

/// <summary>モデルと LoRA の系統（2026-12-17 ユーザー「組みの中にAnimaとそうでないものが混ざってることがある。自動ではじいてほしい」）。</summary>
public sealed class ModelFamilyTests : IDisposable
{
    readonly string home = Directory.CreateTempSubdirectory("mediashelf-family").FullName;

    public void Dispose() => Directory.Delete(home, true);

    [Theory]
    [InlineData("Anima", ModelFamily.Anima)]
    [InlineData("anima_v1", ModelFamily.Anima)]
    [InlineData("Illustrious", ModelFamily.Sdxl)]
    [InlineData("NoobAI", ModelFamily.Sdxl)]
    [InlineData("Pony", ModelFamily.Sdxl)]
    [InlineData("SDXL 1.0", ModelFamily.Sdxl)]
    [InlineData("SDXL Animagine", ModelFamily.Sdxl)]
    [InlineData("Flux.1 D", ModelFamily.Flux)]
    [InlineData("SD 1.5", ModelFamily.Sd15)]
    [InlineData("ZImageTurbo", ModelFamily.ZImage)]
    [InlineData("Z-Image", ModelFamily.ZImage)]
    [InlineData("z_image", ModelFamily.ZImage)]
    [InlineData("Qwen-Image-2.1", ModelFamily.QwenImage21)]
    [InlineData("qwen_image_2.1", ModelFamily.QwenImage21)]
    [InlineData("Qwen", null)]
    [InlineData("Qwen-Image-2511", null)]
    [InlineData("Wan Video", null)]
    [InlineData("", null)]
    public void NameTellsTheFamily(string name, ModelFamily? family) => Assert.Equal(family, ModelFamilies.OfName(name));

    /// <summary>付随情報 → フォルダーの名前 → ファイルの見出しの順。ファイルの名前だけでは決めない。</summary>
    [Fact]
    public void SidecarThenFolderThenHeader()
    {
        var none = Path.Combine(home, "none.safetensors");
        Assert.Equal(ModelFamily.Sdxl, ModelFamilies.Of("LORA", "Anima/a.safetensors", none, new() { BaseModel = "Illustrious" }));
        Assert.Null(ModelFamilies.Of("LORA", "Anima/a.safetensors", none, new() { BaseModel = "Wan Video" })); // 知らない系統は推測しない
        Assert.Equal(ModelFamily.Anima, ModelFamilies.Of("LORA", "Anima/a.safetensors", none, null));
        Assert.Null(ModelFamilies.Of("LORA", "anima-look.safetensors", none, null));
        Assert.Null(ModelFamilies.Of("VAE", "Anima/a.safetensors", none, null));

        Assert.Equal(ModelFamily.Anima, ModelFamilies.Of("LORA", "a.safetensors", Header("a", "diffusion_model.blocks.0.self_attn.q_proj.lora_A.weight"), null));
        Assert.Equal(ModelFamily.Anima, ModelFamilies.Of("Checkpoint", "b.safetensors", Header("b", "net.blocks.0.adaln_modulation_mlp.1.weight"), null));
        Assert.Equal(ModelFamily.Sdxl, ModelFamilies.Of("LORA", "c.safetensors", Header("c", "lora_unet_input_blocks_4_1_proj_in.alpha", "lora_te2_text_model_encoder.alpha"), null));
        Assert.Equal(ModelFamily.Flux, ModelFamilies.Of("LORA", "d.safetensors", Header("d", "lora_unet_double_blocks_0_img_attn_proj.alpha"), null));
        Assert.Equal(ModelFamily.ZImage, ModelFamilies.Of("Checkpoint", "z.safetensors", Header("z", "model.diffusion_model.cap_pad_token"), null));
        Assert.Equal(ModelFamily.QwenImage21, ModelFamilies.Of("Checkpoint", "q.safetensors", Header("q", "transformer_blocks.0.img_mlp.gate_up.weight"), null));
        Assert.Null(ModelFamilies.Of("LORA", "e.safetensors", Header("e", "diffusion_model.blocks.0.self_attn.q.lora_A.weight"), null)); // Wan（動画）
        File.WriteAllText(none, "壊れたファイル");
        Assert.Null(ModelFamilies.Of("LORA", "none.safetensors", none, null));
    }

    /// <summary>系統が違うときだけはじく。どちらかが分からなければ使える。</summary>
    [Fact]
    public void OnlyKnownDifferencesAreRejected()
    {
        Assert.True(ModelFamilies.Fits(ModelFamily.Anima, ModelFamily.Anima));
        Assert.False(ModelFamilies.Fits(ModelFamily.Anima, ModelFamily.Sdxl));
        Assert.False(ModelFamilies.Fits(ModelFamily.Sdxl, ModelFamily.Anima));
        Assert.True(ModelFamilies.Fits(null, ModelFamily.Anima));
        Assert.True(ModelFamilies.Fits(ModelFamily.Sdxl, null));
    }

    string Header(string name, params string[] keys)
    {
        var json = Encoding.UTF8.GetBytes("{\"__metadata__\":{\"x\":\"llm_adapter\"}," + string.Join(",", keys.Select(k => $"\"{k}\":{{\"dtype\":\"F16\",\"shape\":[1],\"data_offsets\":[0,2]}}")) + "}");
        var length = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(length, (ulong)json.Length);
        var path = Path.Combine(home, name + ".safetensors");
        File.WriteAllBytes(path, [.. length, .. json, 0, 0]);
        return path;
    }
}
