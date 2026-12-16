using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>「集める › サイト」に並べる、Kiln から移したサイト 1 つ。</summary>
/// <param name="Id">アイコンの名前と、画面の前回の状態に使う。</param>
/// <param name="Search">言葉で探すページ（確かなものだけ。なければ null で、ページの中の検索欄を使う）。</param>
internal sealed record CreateSite(string Id, string Name, string Home, string[] Hosts, string Note, Func<string, string>? Search = null)
{
    /// <summary>サイトのアイコンを覚えるときの提供元の名前（集めるのサイトと重ならないように頭を付ける）。</summary>
    public string Source => "kiln-" + Id;

    public bool IsCivitai => Id == "civitai";
}

/// <summary>ページが指すもの（Civitai のモデル・画像・投稿、Hugging Face のリポジトリ）。</summary>
internal abstract record SiteItem
{
    public sealed record Model(long Id, long? VersionId) : SiteItem;

    public sealed record Image(long Id) : SiteItem;

    public sealed record Post(long Id) : SiteItem;

    public sealed record HfRepo(string Repo, string? File) : SiteItem;
}

/// <summary>ページに重ねたボタンの状態（s: local・off・saved・busy・queued・fail、p: 進み具合 %）。</summary>
internal sealed record SiteButton(string S, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? P = null);

/// <summary>
/// Kiln から移したサイト（2026-12-16。Kiln の統合の段階 4）。一覧・URL の読み取り・重ねるボタンの状態。
/// pixiv は、集めるのサイトの pixiv 1 つにまとめた。
/// </summary>
internal static partial class CreateSites
{
    public static IReadOnlyList<CreateSite> All { get; } =
    [
        new("civitai", "Civitai", "https://civitai.red/models", ["civitai.red", "civitai.com", "civitai.green"],
            "モデル・LoRA の配布サイト。絵の右上の「DL」で ComfyUI に置き、「保存」で参考画像に保存します。", q => "https://civitai.red/search/models?query=" + Uri.EscapeDataString(q)),
        new("hf", "Hugging Face", "https://huggingface.co/models?pipeline_tag=text-to-image&sort=trending", ["huggingface.co"],
            "モデルの配布サイト。「Files」のモデルのファイルの横の「ComfyUIに置く」を押すと、右の欄で種類を選んで置けます。", q => "https://huggingface.co/models?search=" + Uri.EscapeDataString(q)),
        new("aipictors", "AIピクターズ", "https://www.aipictors.com/", ["aipictors.com"], "日本の AI イラストの投稿サイト。作品のページに生成の情報が載っていることがあります。"),
        new("chichipui", "ちちぷい", "https://www.chichi-pui.com/", ["chichi-pui.com"], "日本の AI イラストの投稿サイト。作品のページにプロンプトが載っていることがあります。"),
        new("pixai", "PixAI", "https://pixai.art/", ["pixai.art"], "アニメ系の AI イラストの投稿・生成サイト。"),
        new("tensorart", "Tensor.Art", "https://tensor.art/", ["tensor.art"], "モデルの配布と AI イラストの投稿サイト。"),
        new("moescape", "Moescape", "https://moescape.ai/", ["moescape.ai"], "アニメ系の AI イラストの投稿サイト。"),
    ];

    /// <summary>探し方のおすすめ（押すとその条件の一覧を開く）。</summary>
    public static IReadOnlyList<(string Label, string Query)> Picks { get; } =
    [
        ("人気のモデル（Illustrious）", "types=Checkpoint&baseModels=Illustrious&sort=Most%20Downloaded&period=AllTime"),
        ("人気のモデル（Pony）", "types=Checkpoint&baseModels=Pony&sort=Most%20Downloaded&period=AllTime"),
        ("人気のモデル（SDXL）", "types=Checkpoint&baseModels=SDXL%201.0&sort=Most%20Downloaded&period=AllTime"),
        ("人気の LoRA（Illustrious）", "types=LORA&baseModels=Illustrious&sort=Most%20Downloaded&period=AllTime"),
        ("評価の高いモデル（Illustrious）", "types=Checkpoint&baseModels=Illustrious&sort=Highest%20Rated&period=AllTime"),
    ];

    private static string HostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? HostOf(uri) : "";

    private static string HostOf(Uri uri) => uri.Host.ToLowerInvariant() is var h && h.StartsWith("www.", StringComparison.Ordinal) ? h[4..] : uri.Host.ToLowerInvariant();

    public static CreateSite? Of(string? url)
    {
        var host = HostOf(url);
        return host.Length == 0 ? null : All.FirstOrDefault(s => s.Hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal)));
    }

    public static bool IsCivitai(string? url) => HostOf(url) is "civitai.com" or "civitai.red" or "civitai.green";

    /// <summary>ページが指すもの。一覧・ほかのサイトなら null。</summary>
    public static SiteItem? ItemOf(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        if (IsCivitai(url))
        {
            if (CivitaiPath().Match(uri.AbsolutePath) is not { Success: true } m || !long.TryParse(m.Groups[2].Value, out var id))
                return null;
            return m.Groups[1].Value switch
            {
                "models" => new SiteItem.Model(id, VersionInQuery().Match(uri.Query) is { Success: true } v && long.TryParse(v.Groups[1].Value, out var version) ? version : null),
                "images" => new SiteItem.Image(id),
                _ => new SiteItem.Post(id),
            };
        }
        return HostOf(uri) == "huggingface.co" ? HfRepoOf(uri) : null;
    }

    private static SiteItem.HfRepo? HfRepoOf(Uri uri)
    {
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || HfReserved.Contains(parts[0]) || !IsHfName(parts[0]) || !IsHfName(parts[1]))
            return null;
        var file = parts.Length > 4 && parts[2] is "blob" or "resolve" ? Uri.UnescapeDataString(string.Join('/', parts[4..])) : null;
        return new($"{parts[0]}/{parts[1]}", file);
    }

    private static bool IsHfName(string text) => text is not ("." or "..") && HfName().IsMatch(text);

    /// <summary>Hugging Face の、リポジトリではない最初の階層。</summary>
    private static readonly HashSet<string> HfReserved =
    [
        "models", "datasets", "spaces", "docs", "blog", "settings", "login", "join", "organizations", "papers", "pricing", "enterprise", "collections", "tasks", "learn",
        "chat", "posts", "search", "new", "notifications", "api", "huggingface", "welcome", "terms-of-service", "privacy",
    ];

    private static readonly string[] Weights = [".safetensors", ".sft", ".ckpt", ".pt", ".pth", ".bin", ".gguf"];

    /// <summary>サイトのダウンロードのうち、ブラウザで落とさずに ComfyUI に置くもの（モデルのファイル）。ほかは null。</summary>
    public static SiteAction? DownloadOf(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        if (IsCivitai(url))
            return CivitaiDownload().Match(uri.AbsolutePath) is { Success: true } m && long.TryParse(m.Groups[1].Value, out var id) ? new SiteAction { T = "version", Id = id } : null;
        return HostOf(uri) == "huggingface.co" && uri.AbsolutePath.Contains("/resolve/", StringComparison.Ordinal) && HfRepoOf(uri) is { File: { } file } repo
            && Weights.Any(w => file.EndsWith(w, StringComparison.OrdinalIgnoreCase)) ? new SiteAction { T = "hf", Repo = repo.Repo, Path = file } : null;
    }

    public enum NewWindow { Here, Popup, Deny }

    /// <summary>新しい窓を開こうとしたとき。ふつうのリンクは同じ画面で、ログインの窓は小さな窓のまま開く。</summary>
    public static NewWindow Decide(string url, bool sized)
    {
        if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return NewWindow.Popup;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return NewWindow.Deny;
        var host = HostOf(uri);
        return sized || LoginHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal)) ? NewWindow.Popup : NewWindow.Here;
    }

    private static readonly string[] LoginHosts =
    [
        "accounts.google.com", "discord.com", "github.com", "x.com", "twitter.com", "appleid.apple.com", "facebook.com", "login.microsoftonline.com", "login.live.com",
        "reddit.com", "access.line.me", "patreon.com", "id.twitch.tv", "accounts.pixiv.net", "oauth.secure.pixiv.net",
    ];

    /// <summary>Civitai でモデルを名前で探すページ（名前しか書かれていないモデル用）。</summary>
    public static string ModelSearch(string name) =>
        All[0].Search!(Regex.Replace(Regex.Replace(name.Split('/', '\\')[^1], @"\.(safetensors|ckpt|pt|pth|bin|gguf)$", "", RegexOptions.IgnoreCase), "_+", " ").Trim());

    /// <summary>Civitai の画像の URL を、頼んだ幅のものにする。動画は 1 コマの静止画にする。</summary>
    public static string Thumb(string url, int width, bool video = false)
    {
        if (!video)
            return ImageWidth().Replace(url, $"/width={width}/");
        var clean = url.Split('?', '#')[0];
        var at = clean.LastIndexOf('/');
        if (at < 0)
            return url;
        var (head, name) = (clean[..at], clean[(at + 1)..]);
        if (head.LastIndexOf('/') is >= 0 and var slash && head[(slash + 1)..].Contains('='))
            head = head[..slash];
        return $"{head}/anim=false,transcode=true,width={width}/{(name.LastIndexOf('.') is > 0 and var dot ? name[..dot] : name)}.jpeg";
    }

    /// <summary>ファイルの名前と大きさから、置く種類の見当をつける（Hugging Face）。</summary>
    public static string GuessKind(string repo, string[] tags, string path, long size)
    {
        var name = $"{repo} {path}".ToLowerInvariant();
        return name.Contains("lora") || tags.Any(t => t.Contains("lora", StringComparison.OrdinalIgnoreCase)) ? "LORA"
            : Regex.IsMatch(name, @"\bvae\b|[_-]vae") ? "VAE"
            : Regex.IsMatch(name, @"text[_-]?encoder|\bclip_[lg]\b|t5xxl|umt5") ? "TextEncoder"
            : Regex.IsMatch(name, @"upscal|esrgan|\b\dx[_-]") ? "Upscaler"
            : name.Contains("controlnet") ? "Controlnet"
            : size is > 0 and < 400L << 20 ? "LORA" : "Checkpoint";
    }

    // ---- 重ねるボタンの状態 ----

    /// <summary>手持ちのモデル（ON・OFF）を、Civitai のモデルの番号と、Hugging Face のファイル（持ち主/名前/ファイル）に分ける。</summary>
    public sealed record Mine(HashSet<long> On, HashSet<long> Off, HashSet<string> HfOn, HashSet<string> HfOff)
    {
        public static Mine Of(IEnumerable<LocalModel> models)
        {
            var mine = new Mine([], [], [], []);
            foreach (var m in models)
            {
                if (m.Sidecar is not { } s)
                    continue;
                if (s.ModelId > 0)
                    (m.Archived ? mine.Off : mine.On).Add(s.ModelId);
                else if (s.Url.Contains("huggingface.co", StringComparison.Ordinal) && s.VersionName.Length > 0)
                    (m.Archived ? mine.HfOff : mine.HfOn).Add($"{s.ModelName}/{s.VersionName}");
            }
            return mine;
        }
    }

    /// <summary>ページに見えているもの（m:モデル・i:画像・f:Hugging Face のファイル）それぞれの、ボタンの状態。何もなければ入れない。</summary>
    public static Dictionary<string, SiteButton> Buttons(IEnumerable<string> keys, Mine mine, IReadOnlyCollection<CreateDownload> downloads,
        IReadOnlySet<long> pending, IReadOnlySet<long> failed, IReadOnlySet<long> saved)
    {
        static SiteButton Live(CreateDownload d) => d.State == "waiting" ? new("queued") : new("busy", d.Total is > 0 ? (int)d.Percent : -1);
        var result = new Dictionary<string, SiteButton>();
        foreach (var key in keys)
        {
            SiteButton? state = null;
            if (key.StartsWith("m:", StringComparison.Ordinal) && long.TryParse(key[2..], out var model))
            {
                var mineDownloads = downloads.Where(d => d.ModelId == model).ToList();
                state = mineDownloads.Where(d => d.IsActive).OrderBy(d => d.State == "waiting").FirstOrDefault() is { } live ? Live(live)
                    : mine.On.Contains(model) ? new("local") : mine.Off.Contains(model) ? new("off") : pending.Contains(model) ? new("queued")
                    : failed.Contains(model) || mineDownloads.Any(d => d.IsFailed) ? new("fail") : null;
            }
            else if (key.StartsWith("i:", StringComparison.Ordinal) && long.TryParse(key[2..], out var image))
                state = saved.Contains(image) ? new("saved") : downloads.Any(d => d is { IsActive: true } && d.ImageIds.Contains(image)) ? new("busy") : null;
            else if (key.StartsWith("f:", StringComparison.Ordinal))
            {
                var file = key[2..];
                state = downloads.FirstOrDefault(d => d.IsActive && d.Key == "hf:" + file) is { } live ? Live(live)
                    : mine.HfOn.Contains(file) ? new("local") : mine.HfOff.Contains(file) ? new("off") : null;
            }
            if (state is not null)
                result[key] = state;
        }
        return result;
    }

    [GeneratedRegex(@"^/(models|images|posts)/(\d+)")]
    private static partial Regex CivitaiPath();

    [GeneratedRegex(@"[?&]modelVersionId=(\d+)")]
    private static partial Regex VersionInQuery();

    [GeneratedRegex(@"^/api/download/models/(\d+)")]
    private static partial Regex CivitaiDownload();

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex HfName();

    [GeneratedRegex(@"/(original=true|width=\d+)/")]
    private static partial Regex ImageWidth();
}

/// <summary>ページに重ねたボタンで押されたこと（create-overlay.js）。ページの中で積まれたものなので、種類と値を確かめてから使う。</summary>
internal sealed record SiteAction
{
    /// <summary>model・image・version・hf。</summary>
    public string T { get; init; } = "";
    public long Id { get; init; }
    public long? V { get; init; }
    /// <summary>画像の投稿ごと保存する。</summary>
    public bool Whole { get; init; }
    public string? Repo { get; init; }
    public string? Path { get; init; }
}

/// <summary>ページから取ったもの（__mediaShelfSite.take）。</summary>
internal sealed record SiteTake(SiteAction[] Actions, string[] Keys);

// ---- 生成エンジンの答え（Kiln の api.ts と同じ形） ----

public sealed record CivitaiFile(long Id, string Name, double SizeKb, string Format, bool Primary);

public sealed record CivitaiVersion(long Id, string Name, string BaseModel, string[]? TrainedWords, CivitaiFile[] Files, string? PreviewUrl, string[]? Previews)
{
    /// <summary>本体のファイル（生成エンジンと同じ選び方）。</summary>
    public CivitaiFile? Main => Files.FirstOrDefault(f => f.Primary) ?? Files.FirstOrDefault(f => f.Name.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) ?? Files.FirstOrDefault();
}

/// <param name="Raw">ダウンロードを頼むときに、そのまま返す。</param>
public sealed record CivitaiModel(long Id, string Name, string Kind, bool Nsfw, string? Creator, long Downloads, bool? CommercialOk, CivitaiVersion[] Versions)
{
    [JsonIgnore]
    public JsonElement Raw { get; init; }

    public static CivitaiModel? Of(JsonElement? element) => element is { ValueKind: JsonValueKind.Object } e ? e.Deserialize<CivitaiModel>(EngineProtocol.Json)! with { Raw = e } : null;
}

public sealed record CivitaiHires(double Scale, int Steps, double Denoise, string Upscaler, double? Cfg);

public sealed record CivitaiImage(long ImageId, long? PostId, string Media, string Url, int Width, int Height, int GenWidth, int GenHeight, CivitaiHires? Hires, string? Username,
    string BaseModel, string Prompt, string Negative, ulong? Seed, int? Steps, double? Cfg, string? SamplerRaw, string? Sampler, string? Scheduler, int? ClipSkip)
{
    public bool IsVideo => Media == "video";
}

/// <summary>画像の生成に使われたもの（手持ちなら Local、OFF なら Archived）。</summary>
public sealed record CivitaiResource(string Kind, string Name, double Weight, JsonElement? Model, long? VersionId, string? Local, string? Archived, string? Note);

public sealed record ImportResult(string Kind, string Url, JsonElement? Model, long VersionId, Dictionary<string, string>? Installed, Dictionary<string, string>? Archived,
    CivitaiImage? Image, CivitaiResource[]? Resources, string? BaseModel, string? Prompt, string? Negative, long PostId, CivitaiImage[]? Images);

public sealed record HfModel(string Id, long Downloads, long Likes, bool Gated, string? License, string BaseModel, string[] Tags);

public sealed record HfFile(string Path, long Size, string? Sha256);

public sealed record HfRepo(HfModel Model, HfFile[] Files);

public sealed record SavedCollection(long Id, string Name, string Kind, string Read, bool Own, long[] Models, long[] Posts, long[] Images, int Articles, string? Error);

public sealed record SavedAccount(long Id, string Username);

public sealed record SavedOverview(SavedAccount Account, SavedCollection[] Collections);

public sealed record SavedModel(JsonElement Model, long VersionId, double SizeKb, string? Local, bool OtherVersionLocal, bool Placeable, bool UnsafeFormat);
