using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.App.Create;
using MediaShelf.Creating;

namespace MediaShelf.Tests;

/// <summary>Z-Image・Qwen-Image-2.1 と、要る ComfyUI の版（2026-12-19）。</summary>
public sealed class NewImageModelsTests
{
    [Theory]
    [InlineData("Z Image Turbo", "z_image")]
    [InlineData("ZImageTurbo", "z_image")]
    [InlineData("Qwen-Image-2.1", "qwen_image")]
    [InlineData("Illustrious", "illustrious")]
    [InlineData("Flux.1 D", "flux")]
    public void BaseModel_IsGuessedFromTheSite(string name, string id) => Assert.Equal(id, CreatePages.GuessBase(name));

    /// <summary>
    /// モデルを選ぶと、付随情報がなくても（手で置いたモデル）、中身から見分けた系統にベースモデルを合わせる（2026-12-22 ユーザー指定）。
    /// SDXL 系のどれかまで分からないときは、今の選択が SDXL 系ならそのままにする。
    /// </summary>
    [Theory]
    [InlineData("omni-int8.safetensors", null, ModelFamily.QwenImage21, "sd15", "qwen_image")]
    [InlineData("a.safetensors", null, ModelFamily.ZImage, "illustrious", "z_image")]
    [InlineData("a.safetensors", null, ModelFamily.Flux, "illustrious", "flux")]
    [InlineData("a.safetensors", null, ModelFamily.Sd15, "qwen_image", "sd15")]
    [InlineData("Pony/a.safetensors", null, ModelFamily.Sdxl, "illustrious", "pony")]
    [InlineData("fooIllustrious_v2.safetensors", null, ModelFamily.Sdxl, "qwen_image", "illustrious")]
    [InlineData("SDXL 1.0/a.safetensors", null, ModelFamily.Sdxl, "illustrious", "sdxl")]
    [InlineData("a.safetensors", null, ModelFamily.Sdxl, "pony", "pony")]
    [InlineData("a.safetensors", null, ModelFamily.Sdxl, "qwen_image", "sdxl")]
    [InlineData("a.safetensors", null, ModelFamily.Anima, "z_image", "illustrious")]
    [InlineData("a.safetensors", null, ModelFamily.Anima, "pony", "pony")]
    [InlineData("a.safetensors", null, null, "flux", "flux")]
    [InlineData("Pony/a.safetensors", "Illustrious", ModelFamily.Sdxl, "sd15", "illustrious")]
    [InlineData("a.safetensors", "SDXL 1.0", ModelFamily.Sdxl, "illustrious", "sdxl")]
    [InlineData("a.ckpt", "SD 1.4", null, "illustrious", "sd15")]
    [InlineData("pony.safetensors", "Wan Video", null, "illustrious", "illustrious")]
    public void PickingAModel_MatchesTheBaseModel(string name, string? written, ModelFamily? family, string now, string expected)
    {
        var model = new LocalModel("Checkpoint", name, name, 1, written is null ? null : new ModelSidecar { BaseModel = written }, false, null) { Family = family };
        Assert.Equal(expected, CreatePages.BaseFor(model, now));
    }

    [Fact]
    public void AModelThatIsNotFound_KeepsTheBaseModel() => Assert.Equal("pony", CreatePages.BaseFor(null, "pony"));

    /// <summary>要る版は生成エンジンの表（parts.rs）と同じ。ずれると、焼けないモデルを知らせられない。</summary>
    [Fact]
    public void TheNeededVersion_IsTheSameAsTheEngine()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "MediaShelf.slnx")))
            folder = folder.Parent!;
        var engine = File.ReadAllText(Path.Combine(folder.FullName, "engine", "crates", "kiln-core", "src", "parts.rs"));
        var need = Regex.Matches(engine, @"min_comfy: Some\(""([\d.]+)""\)").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Equal(need, Enum.GetValues<ModelFamily>().Select(ModelFamilies.MinComfy).OfType<string>().Distinct());
    }

    [Fact]
    public void AnOldComfyUi_IsToldOnlyWhenAModelNeedsMore()
    {
        ModelFamily?[] all = [ModelFamily.ZImage, null, ModelFamily.QwenImage21];
        Assert.Equal((ModelFamily.QwenImage21, "0.34.0", "0.37.0"), ModelFamilies.NeedsNewer(all, "0.34.0"));
        Assert.Null(ModelFamilies.NeedsNewer(all, "0.49.0"));
        Assert.Null(ModelFamilies.NeedsNewer(all, null));
        Assert.Null(ModelFamilies.NeedsNewer([ModelFamily.ZImage], "0.34.0"));
    }

    /// <summary>ネガティブが効かないモデル・設定では、理由を出して欄を止める。</summary>
    [Fact]
    public void TheNegativeField_TellsWhenItDoesNothing()
    {
        Assert.Contains("効きません", ImageForm.NegativeNote(new GenerateState { BaseModel = "z_image", Cfg = 4 }));
        Assert.Contains("CFG", ImageForm.NegativeNote(new GenerateState { BaseModel = "qwen_image", Cfg = 1 }));
        Assert.Equal("", ImageForm.NegativeNote(new GenerateState { BaseModel = "qwen_image", Cfg = 4 }));
        Assert.Equal("", ImageForm.NegativeNote(new GenerateState { BaseModel = "illustrious", Cfg = 5 }));
    }

    [Fact]
    public void TheGuide_HasTheRecommendedModels()
    {
        var part = Assert.Single(GuidePage.Load(), p => p.Id == "models");
        Assert.NotNull(part.Note);
        Assert.Contains(part.Cards.SelectMany(c => c.Blocks).SelectMany(b => b.Rows ?? []), r => r[0] == "Z-Image Turbo");
    }
}
