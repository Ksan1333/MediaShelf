using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>右の欄の「このページ」: モデル・画像・投稿・Hugging Face のリポジトリの中身。</summary>
internal sealed partial class SitePanel
{
    private string Base => _hub.Setting("civitai_base", "https://civitai.red").TrimEnd('/');

    private string UrlOf(SiteItem item) => item switch
    {
        SiteItem.Model m => $"{Base}/models/{m.Id}{(m.VersionId is { } v ? $"?modelVersionId={v}" : "")}",
        SiteItem.Image i => $"{Base}/images/{i.Id}",
        SiteItem.Post p => $"{Base}/posts/{p.Id}",
        _ => "",
    };

    /// <summary>Civitai のページの中身を読む（読んであれば、それを返す）。</summary>
    public async Task<ImportResult> ImportAsync(SiteItem item)
    {
        if (_answers.GetValueOrDefault(item) is ImportResult known)
            return known;
        var result = await _hub.CallAsync<ImportResult>("civitai_import", new { url = UrlOf(item) });
        _answers[item] = result;
        return result;
    }

    public void Remember(SiteItem item, ImportResult answer) => _answers[item] = answer;

    private void DrawPage(StackPanel body)
    {
        if (_item is not { } item)
        {
            DrawGuide(body);
            return;
        }
        if (!_answers.TryGetValue(item, out var answer))
        {
            if (!_hub.HasEngine)
            {
                _parts.Text(body, "Section", "生成エンジンが見つからないので、中身を見られません", bottom: 8).TextWrapping = TextWrapping.Wrap;
                _parts.Text(body, "Sub", "モデルのダウンロードと参考画像の保存も、生成エンジンが行います。MediaShelf を入れ直してください。サイトを見るだけなら、このまま使えます。");
                return;
            }
            _parts.Text(body, "Sub", "読み込んでいます…");
            _ = LoadAsync(item);
            return;
        }
        switch (answer)
        {
            case string error:
                _parts.Text(body, "Warn", error, bottom: 10);
                body.Children.Add(Left(Press("もう一度読み込む", () => { _answers.Remove(item); Draw(); })));
                break;
            case HfRepo repo:
                DrawRepo(body, repo, (item as SiteItem.HfRepo)?.File);
                break;
            case ImportResult { Kind: "model" } result when CivitaiModel.Of(result.Model) is { } model:
                DrawModel(body, result, model);
                break;
            case ImportResult { Kind: "image", Image: { } image } result:
                DrawImage(body, result, image);
                break;
            case ImportResult { Kind: "post" } result:
                DrawPost(body, result);
                break;
            default:
                _parts.Text(body, "Sub", "このページの中身は読めませんでした。");
                break;
        }
    }

    private async Task LoadAsync(SiteItem item)
    {
        if (_loading == item)
            return;
        _loading = item;
        try
        {
            await Task.Delay(250); // 続けてページを移る間は、読まない
            if (item != _item || _answers.ContainsKey(item))
                return;
            if (item is SiteItem.HfRepo repo)
                _answers[item] = await _hub.CallAsync<HfRepo>("hf_repo", new { id = repo.Repo });
            else
                await ImportAsync(item);
        }
        catch (EngineException e) { _answers[item] = e.Message; }
        finally
        {
            if (_loading == item)
                _loading = null;
        }
        if (item == _item)
            Draw();
    }

    private void DrawGuide(StackPanel body)
    {
        _parts.Text(body, "Section", _site.Name, bottom: 6);
        _parts.Text(body, "Sub", _site.Note, bottom: 12);
        if (_site.IsCivitai)
        {
            _parts.Text(body, "Sub", "モデル・画像・投稿のページを開くと、ここに中身（版・大きさ・使われたモデル・プロンプト）が出ます。");
            _parts.Label(body, "探し方");
            foreach (var (label, query) in CreateSites.Picks)
                body.Children.Add(Left(Press(label, () => Open($"{Base}/models?{query}"))));
        }
        else if (_site.Id == "hf")
            _parts.Text(body, "Sub", "リポジトリのページを開くと、ここにモデルのファイルの一覧が出ます。", bottom: 14);
        else
            _parts.Text(body, "Sub", "プロンプトの文字を選んで右クリックすると、「生成のプロンプトに使う」で生成の画面に入れられます。", bottom: 14);
        _parts.Text(body, "Sub", "成人向けの作品は、サイトでログインして、サイトの設定で表示を入れると見られます。ログインは MediaShelf が覚えます。", 6);
    }

    private string? ModelsRoot => _hub.IsReady ? _hub.Store.ModelsRoot : null;

    private string Destination => ModelsRoot is { } root ? $"置き先：ComfyUIのmodels（自動）\n{root}" : "ComfyUI の場所がまだ決まっていません（設定の「作る」）";

    // ---- モデル ----

    private readonly Dictionary<long, long> _versions = [];
    private readonly Dictionary<long, CivitaiImage[]> _examples = [];

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static string KindOf(string kind) => kind is "LoCon" or "DoRA" ? "LORA" : kind;

    private static string KindLabel(string kind) => KindOf(kind) switch { "Checkpoint" => "モデル", "LORA" => "LoRA", "TextualInversion" => "Embedding", var k => k };

    private static string SizeOf(CivitaiVersion? version) => version?.Main is { } file ? Sizes.Text((long)(file.SizeKb * 1024)) : "";

    private void DrawModel(StackPanel body, ImportResult result, CivitaiModel model)
    {
        var chosen = _versions.GetValueOrDefault(model.Id, result.VersionId);
        var version = model.Versions.FirstOrDefault(v => v.Id == chosen) ?? model.Versions.FirstOrDefault();
        if (version?.PreviewUrl is { } preview)
            body.Children.Add(Picture(preview, 450, 260));
        _parts.Text(body, "Section", model.Name, bottom: 4).TextWrapping = TextWrapping.Wrap;
        _parts.Text(body, "Sub", Join(KindLabel(model.Kind), version?.BaseModel, SizeOf(version), model.Creator));
        _parts.Text(body, "Sub", $"DL {model.Downloads:N0}・" + (model.CommercialOk switch { true => "商用利用できます", false => "商用利用できません", _ => "商用利用は要確認" }), 2, 8);
        if (version is null)
            return;
        var local = result.Installed?.GetValueOrDefault(Key(version.Id));
        var off = result.Archived?.GetValueOrDefault(Key(version.Id));
        if (model.Versions.Length > 1)
        {
            string Held(long id) => result.Installed?.ContainsKey(Key(id)) == true ? "・手持ち" : result.Archived?.ContainsKey(Key(id)) == true ? "・OFF" : "";
            _parts.Pick(body, "版", () => [.. model.Versions.Select(v => (Key(v.Id), $"{v.Name}（{v.BaseModel}）{Held(v.Id)}"))], () => Key(version.Id),
                v => { _versions[model.Id] = long.Parse(v, CultureInfo.InvariantCulture); _later.Start(); });
        }
        if (version.TrainedWords is { Length: > 0 } words)
            _parts.Text(body, "Sub", "トリガー語：" + string.Join(", ", words), 10);

        var row = _parts.Row(body, 12);
        if (local is not null)
        {
            _parts.Text(body, "Sub", "手持ちにあります（ON）", 2);
            if (KindOf(model.Kind) == "Checkpoint")
                row.Children.Add(Press("このモデルで生成", () => _shell.OpenGenerate(new GeneratePreset { Label = "モデル", Checkpoint = local, BaseModel = CreatePages.GuessBase(version.BaseModel) }), Main));
            else if (KindOf(model.Kind) == "LORA")
                row.Children.Add(Press("このLoRAで生成", () => _shell.OpenGenerate(new GeneratePreset { Label = "LoRA", AddLora = (local, version.TrainedWords ?? []) }), Main));
        }
        else if (off is not null)
        {
            _parts.Text(body, "Sub", "OFF（退避中）です。ComfyUI からは見えません", 2);
            row.Children.Add(Press("ONにする（ComfyUIに戻す）", () => _ = TurnOnAsync(off), Main));
        }
        else
        {
            var live = _hub.Downloads.FirstOrDefault(d => d.IsActive && d.VersionId == version.Id);
            var button = Press(live is null ? "DL（ComfyUIに置く）" : $"ダウンロード中　{live.Detail}", () => _ = DownloadAsync(model, version.Id, archive: false), Main);
            button.IsEnabled = live is null && ModelsRoot is not null && version.Main is not null;
            row.Children.Add(button);
            if (live is null && ModelsRoot is not null && _hub.Store.ArchiveRoot is not null)
                row.Children.Add(Press("退避先（OFF）に置く", () => _ = DownloadAsync(model, version.Id, archive: true)));
            _parts.Text(body, "Sub", Destination, 2);
        }
        if (_pageItem is not SiteItem.Model page || page.Id != model.Id)
            row.Children.Add(Press("ページを開く", () => Open(UrlOf(new SiteItem.Model(model.Id, version.Id)))));

        _parts.Label(body, "作例（プロンプトが公開されているもの）", 18);
        if (!_examples.TryGetValue(version.Id, out var examples))
            body.Children.Add(Left(Press("作例を読み込む", () => _ = LoadExamplesAsync(version.Id))));
        else if (examples.Length == 0)
            _parts.Text(body, "Sub", "ありませんでした。");
        else
            DrawImages(body, examples);
    }

    private async Task LoadExamplesAsync(long version)
    {
        try { _examples[version] = await _hub.CallAsync<CivitaiImage[]>("civitai_examples", new { versionId = version, nsfw = true }); }
        catch (EngineException e) { _status(e.Message); }
        Draw();
    }

    private async Task DownloadAsync(CivitaiModel model, long version, bool archive, bool skipSync = false) =>
        _status(await _hub.TryAsync(() => _hub.CallAsync("civitai_download", new { req = new { model = model.Raw, versionId = version, archive, skipCivitaiSync = skipSync } }))
            ?? $"「{model.Name}」のダウンロードを始めました");

    private async Task TurnOnAsync(string path)
    {
        var error = await _hub.TryAsync(async () =>
        {
            var model = (await Task.Run(_hub.Models.List)).FirstOrDefault(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase))
                ?? throw new IOException("ファイルが見つかりません。モデルの画面で確かめてください");
            _status($"「{model.Title}」を ComfyUI に戻しています");
            await _hub.Models.SetActiveAsync(model, true);
        });
        _status(error ?? "ONにしました");
        if (error is null)
            _hub.RaiseModels();
    }

    // ---- 画像 ----

    private void DrawImage(StackPanel body, ImportResult result, CivitaiImage image)
    {
        body.Children.Add(Picture(image.Url, 640, 320, image.IsVideo));
        _parts.Text(body, "Section", $"{(image.IsVideo ? "動画" : "画像")} #{image.ImageId}", bottom: 4);
        _parts.Text(body, "Sub", Join(image.Username, image.BaseModel, image.Width > 0 ? $"{image.Width}×{image.Height}" : null), bottom: 10);
        var row = _parts.Row(body);
        row.Children.Add(SaveButton(image.ImageId, "参考画像に保存"));
        if (image.PostId is { } post)
        {
            row.Children.Add(Press("投稿ごと保存", () => _ = SaveImages(new { postIds = new[] { post } })));
            row.Children.Add(Press("投稿を開く", () => Open(UrlOf(new SiteItem.Post(post)))));
        }
        var prompt = result.Prompt ?? "";
        var use = _parts.Row(body, 4);
        var generate = Press("生成の画面に入れる", () => _shell.OpenGenerate(PresetOf(result, image)), Main);
        var keep = Press("プロンプトを保存", () => SavePrompt(result, image));
        generate.IsEnabled = keep.IsEnabled = prompt.Length > 0;
        use.Children.Add(generate);
        use.Children.Add(keep);

        _parts.Label(body, "使われたもの");
        var resources = result.Resources ?? [];
        if (resources.Length == 0)
            _parts.Text(body, "Sub", "使われたモデルの情報が書かれていません。プロンプトと設定だけを入れます。");
        foreach (var r in resources)
            DrawResource(body, r);
        var missing = resources.Where(r => r is { Local: null, Archived: null, VersionId: not null } && CivitaiModel.Of(r.Model) is not null).ToList();
        if (missing.Count > 1)
            body.Children.Add(Left(Press($"足りないものをまとめてダウンロード（{missing.Count}件）", () => _ = DownloadAllAsync(missing))));
        if (resources.Any(r => r.Local is null && r.Kind is "Checkpoint" or "LORA"))
            _parts.Text(body, "Warn", "手持ちにないもの・OFF のものは、生成の画面に入りません。先に置いてから入れてください。", 4);

        _parts.Label(body, "プロンプト");
        ReadOnly(body, "プロンプト", prompt);
        if (!string.IsNullOrEmpty(result.Negative))
        {
            _parts.Label(body, "ネガティブ");
            ReadOnly(body, "ネガティブ", result.Negative);
        }
        _parts.Label(body, "設定");
        foreach (var line in SettingLines(image))
            _parts.Text(body, "Sub", line, bottom: 3);
    }

    internal static IEnumerable<string> SettingLines(CivitaiImage i)
    {
        var (w, h) = SizeOf(i);
        if (w > 0)
            yield return $"大きさ　{w}×{h}" + (i.Hires is not null && w != i.Width ? $" → {i.Width}×{i.Height}" : "");
        if (i.Seed is { } seed)
            yield return $"シード　{seed}";
        if (i.Steps is { } steps)
            yield return $"ステップ　{steps}" + (i.Cfg is { } cfg ? $"・CFG {cfg:0.##}" : "");
        if (i.SamplerRaw is { Length: > 0 } sampler)
            yield return $"サンプラー　{sampler}" + (i.Sampler is null ? "（読み替えられないので、生成の画面の設定のまま）" : "");
        if (i.Hires is { } hires)
            yield return $"高解像度化　{hires.Scale:0.##}倍・強さ {hires.Denoise:0.##}（生成の画面には入りません）";
    }

    /// <summary>生成した大きさ（高解像度化の前）。分からなければ画像の大きさ。</summary>
    private static (int Width, int Height) SizeOf(CivitaiImage i) => (i.GenWidth > 0 ? i.GenWidth : i.Width, i.GenHeight > 0 ? i.GenHeight : i.Height);

    /// <summary>画像の生成情報から、生成の画面に入れる内容。モデルと LoRA は、手持ち（ON）のものだけ。</summary>
    internal static GeneratePreset PresetOf(ImportResult r, CivitaiImage image)
    {
        var mine = (r.Resources ?? []).Where(x => x.Local is not null).ToList();
        var size = SizeOf(image);
        return new GeneratePreset
        {
            Label = "Civitai の設定", Mode = "txt2img", Body = r.Prompt, Negative = r.Negative, BaseModel = r.BaseModel ?? CreatePages.GuessBase(image.BaseModel),
            Checkpoint = mine.FirstOrDefault(x => x.Kind == "Checkpoint")?.Local,
            // 同じファイルが 2 度書かれていても 1 つだけ（重ねると強さが倍になる）
            Loras = [.. mine.Where(x => x.Kind == "LORA").DistinctBy(x => CreateHub.LoraKey(x.Local!)).Select(x => new LoraSpec(x.Local!, x.Weight == 0 ? 1 : x.Weight))],
            Seed = image.Seed, Size = size is { Width: > 0, Height: > 0 } ? size : null, Steps = image.Steps, Cfg = image.Cfg, Sampler = image.Sampler, Scheduler = image.Scheduler,
        };
    }

    private void SavePrompt(ImportResult r, CivitaiImage image)
    {
        var model = r.Resources?.FirstOrDefault(x => x.Kind == "Checkpoint")?.Name;
        var name = string.IsNullOrEmpty(model) ? $"Civitai の画像 #{image.ImageId}" : $"{model} の画像 #{image.ImageId}";
        string[] note = ["Civitai: " + r.Url, .. string.IsNullOrEmpty(r.Negative) ? Array.Empty<string>() : ["ネガティブ: " + r.Negative], .. SettingLines(image)];
        try
        {
            _hub.Store.SaveRecipe(new KilnRecipe(0, name, r.Prompt ?? "", r.BaseModel ?? CreatePages.GuessBase(image.BaseModel), ["civitai"], string.Join("\n", note), 0, 0, 0));
            _status($"「{name}」をプロンプトに保存しました");
        }
        catch (SqliteException e) { _status("保存できませんでした: " + e.Message); }
    }

    private void DrawResource(StackPanel body, CivitaiResource r)
    {
        var model = CivitaiModel.Of(r.Model);
        var version = model?.Versions.FirstOrDefault(v => v.Id == r.VersionId);
        var card = Card(body);
        _parts.Text(card, "Sub", $"{KindLabel(r.Kind)}　{model?.Name ?? r.Name}" + (r.Kind == "LORA" ? $"　強さ {r.Weight:0.##}" : "")).Foreground = _parts.Brush("TextBrush");
        var held = r.Local is not null ? "手持ち（ON）" : r.Archived is not null ? "OFF（退避中）" : model is null ? r.Note ?? "Civitai で見つかりませんでした" : "手持ちにありません";
        _parts.Text(card, r.Local is null ? "Warn" : "Sub", Join(held, version?.BaseModel, SizeOf(version)), 2, 6);
        var row = _parts.Row(card);
        if (r is { Local: null, Archived: { } off })
            row.Children.Add(Press("ONにする", () => _ = TurnOnAsync(off)));
        else if (r.Local is null && model is not null && r.VersionId is { } id)
        {
            var live = _hub.Downloads.FirstOrDefault(d => d.IsActive && d.VersionId == id);
            var button = Press(live?.Detail ?? "DL（ComfyUIに置く）", () => _ = DownloadAsync(model, id, archive: false));
            button.IsEnabled = live is null && ModelsRoot is not null;
            row.Children.Add(button);
        }
        if (model is not null)
            row.Children.Add(Press("ページを開く", () => Open(UrlOf(new SiteItem.Model(model.Id, r.VersionId)))));
        else if (r is { Local: null, Archived: null, Name.Length: > 0 })
            row.Children.Add(Press("サイトで探す", () => Open(CreateSites.ModelSearch(r.Name))));
    }

    private async Task DownloadAllAsync(IEnumerable<CivitaiResource> missing)
    {
        foreach (var r in missing)
        {
            if (CivitaiModel.Of(r.Model) is { } model && r.VersionId is { } id && !_hub.Downloads.Any(d => d.IsActive && d.VersionId == id))
                await DownloadAsync(model, id, archive: false);
        }
    }

    // ---- 投稿 ----

    private void DrawPost(StackPanel body, ImportResult result)
    {
        var images = result.Images ?? [];
        var saved = images.Count(i => _hub.SavedImages.Contains(i.ImageId));
        _parts.Text(body, "Section", $"投稿 #{result.PostId}", bottom: 4);
        _parts.Text(body, "Sub", $"画像・動画 {images.Length}件（プロンプトあり {images.Count(i => i.Prompt.Trim().Length > 0)}件）・保存済み {saved}件", bottom: 10);
        if (images.Length == 0)
        {
            _parts.Text(body, "Warn", "この投稿の画像を読めませんでした。非公開・審査中・削除済みか、Civitai が混み合っている可能性があります。");
            return;
        }
        var all = Press(saved == images.Length ? "すべて保存済み" : $"まとめて参考画像に保存（{images.Length - saved}件）", () => _ = SaveImages(new { postIds = new[] { result.PostId } }), Main);
        all.IsEnabled = saved < images.Length;
        body.Children.Add(Left(all));
        DrawImages(body, images);
    }

    private void DrawImages(StackPanel body, IEnumerable<CivitaiImage> images)
    {
        var wall = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(wall);
        foreach (var i in images.Take(60))
        {
            var cell = new StackPanel { Width = 160, Margin = new Thickness(0, 0, 10, 12) };
            var open = new Button
            {
                Style = _parts.Style("Tile"), Content = Picture(i.Url, 320, 170, i.IsVideo), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                ToolTip = i.Prompt.Length > 0 ? i.Prompt[..Math.Min(300, i.Prompt.Length)] : "プロンプトはありません",
            };
            AutomationProperties.SetName(open, $"画像 #{i.ImageId} のページを開く");
            open.Click += (_, _) => Open(UrlOf(new SiteItem.Image(i.ImageId)));
            cell.Children.Add(open);
            cell.Children.Add(SaveButton(i.ImageId, "保存"));
            wall.Children.Add(cell);
        }
    }

    private Button SaveButton(long image, string label)
    {
        var saved = _hub.SavedImages.Contains(image);
        var saving = _hub.Downloads.Any(d => d.IsActive && d.ImageIds.Contains(image));
        var button = Press(saved ? "保存済み" : saving ? "保存中" : label, () => _ = SaveImages(new { imageIds = new[] { image }, wholePost = false }));
        (button.IsEnabled, button.HorizontalAlignment) = (!saved && !saving, HorizontalAlignment.Left);
        return button;
    }

    // ---- Hugging Face ----

    private static readonly (string Value, string Label)[] HfKinds =
    [
        ("", "自動（ファイルごとに見分ける）"), ("Checkpoint", "モデル（checkpoints）"), ("LORA", "LoRA"), ("TextualInversion", "Embedding"), ("VAE", "VAE"), ("TextEncoder", "テキストエンコーダー"),
        ("Upscaler", "アップスケーラー"), ("Controlnet", "ControlNet"), ("DiffusionModel", "拡散モデル（動画など）"),
    ];

    private static readonly (string Value, string Label)[] HfBases = [("", "わからない"), ("Illustrious", "Illustrious"), ("Pony", "Pony"), ("SDXL 1.0", "SDXL 1.0"), ("Flux.1 D", "Flux.1 D"), ("SD 1.5", "SD 1.5")];

    /// <summary>ページごとに選んだ、置く種類（空なら、ファイルごとに自動）とベースモデル。</summary>
    private readonly Dictionary<string, (string Kind, string Base)> _hfChoices = [];

    private void DrawRepo(StackPanel body, HfRepo repo, string? focus)
    {
        var model = repo.Model;
        var key = $"{model.Id}/{focus}";
        if (!_hfChoices.ContainsKey(key))
            _hfChoices[key] = ("", HfBases.Any(b => b.Value == model.BaseModel) ? model.BaseModel : "");
        _parts.Text(body, "Section", model.Id, bottom: 4).TextWrapping = TextWrapping.Wrap;
        _parts.Text(body, "Sub", $"DL {model.Downloads:N0}・いいね {model.Likes:N0}・" + (model.License is { Length: > 0 } license ? $"ライセンス {license}" : "ライセンスは要確認"));
        if (model.Gated)
            _parts.Text(body, "Warn", "利用条件への同意が要ります。このページで同意してから、設定の「作る」でトークンを登録してください。", 4);
        _parts.Label(body, "置く種類");
        _parts.Pick(body, "置く種類", () => HfKinds, () => _hfChoices[key].Kind, v =>
        {
            _hfChoices[key] = (v, _hfChoices[key].Base);
            Dispatcher.BeginInvoke(Draw); // 下の「置き先」を書き直す
        });
        _parts.Label(body, "ベースモデル");
        _parts.Pick(body, "ベースモデル", () => HfBases, () => _hfChoices[key].Base, v => _hfChoices[key] = (_hfChoices[key].Kind, v));
        _parts.Text(body, "Sub", Destination, 10, 10);
        if (repo.Files.Length == 0)
            _parts.Text(body, "Sub", "モデルのファイルがありません。");
        // 押したファイルを先に
        foreach (var f in repo.Files.OrderByDescending(f => f.Path == focus))
        {
            var file = $"{model.Id}/{f.Path}";
            var held = Mine.HfOn.Contains(file) ? "手持ち" : Mine.HfOff.Contains(file) ? "OFF（退避中）" : "";
            var card = Card(body);
            _parts.Text(card, "Sub", f.Path).Foreground = _parts.Brush("TextBrush");
            _parts.Text(card, "Sub", Join(Sizes.Text(f.Size), held, f.Path.Contains('/') ? "部品（単体では読み込めないことがあります）" : ""), 2, 6);
            if (!f.Path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) && !f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                _parts.Text(card, "Warn", "この形式は置けません（safetensors・gguf だけ）", bottom: 6);
            else if (held.Length == 0)
            {
                var kind = _hfChoices[key].Kind is { Length: > 0 } picked ? picked : CreateSites.GuessKind(model.Id, model.Tags, f.Path, f.Size);
                _parts.Text(card, "Sub", $"置き先：{ModelFiles.Folders.First(x => x.Kind == kind).Folder}（{ModelFiles.Folders.First(x => x.Kind == kind).Label}）", bottom: 6);
                if (kind is "Checkpoint" or "DiffusionModel" && CreateSites.IsDiffusersPart(f.Path))
                    _parts.Text(card, "Warn", "Diffusers用に分けたファイルなので、置いても生成には使えません。", bottom: 6);
                var live = _hub.Downloads.FirstOrDefault(d => d.IsActive && d.Key == "hf:" + file);
                var button = Press(live?.Detail ?? "ComfyUIに置く", () => _ = DownloadHfAsync(repo, f, (kind, _hfChoices[key].Base)));
                button.IsEnabled = live is null && ModelsRoot is not null;
                card.Children.Add(Left(button));
            }
        }
    }

    private async Task DownloadHfAsync(HfRepo repo, HfFile file, (string Kind, string Base) choice) =>
        _status(await _hub.TryAsync(() => _hub.CallAsync("hf_download",
                new { req = new { repo = repo.Model.Id, path = file.Path, kind = choice.Kind, baseModel = choice.Base, sha256 = file.Sha256, license = repo.Model.License } }))
            ?? $"「{file.Path}」のダウンロードを始めました（{Sizes.Text(file.Size)}）");
}
