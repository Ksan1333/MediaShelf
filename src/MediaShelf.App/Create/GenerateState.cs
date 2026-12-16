using System.Text.Json.Serialization;

namespace MediaShelf.App.Create;

/// <summary>生成の画面（画像）の設定。前回のまま始められるように create.json に覚える。シードは覚えない。</summary>
public sealed class GenerateState
{
    /// <summary>作りたい絵（日本語）。</summary>
    public string Request { get; set; } = "";
    public string Body { get; set; } = "";
    /// <summary>最後にプロンプトを考えてもらったときの <see cref="Request"/> と、その答え。手で直していなければ、文を変えたとき考え直す。</summary>
    public string DraftedFrom { get; set; } = "";
    public string DraftedBody { get; set; } = "";
    public string BaseModel { get; set; } = "illustrious";
    public string Orientation { get; set; } = "portrait";
    public bool OrientationPicked { get; set; }
    /// <summary>手で決めた大きさ（null ならベースモデルと構図から）。</summary>
    public int[]? Size { get; set; }
    public string Checkpoint { get; set; } = "";
    public int Steps { get; set; } = 28;
    public double Cfg { get; set; } = 5.5;
    public string Sampler { get; set; } = "euler_ancestral";
    public string Scheduler { get; set; } = "normal";
    public int ClipSkip { get; set; } = 1;
    public List<LoraSpec> Loras { get; set; } = [];
    public HiresSpec? Hires { get; set; }
    public string KeyTags { get; set; } = "";
    public Dictionary<string, string> Variables { get; set; } = [];
    public List<string> NegativePresets { get; set; } = [];
    public string ExtraNegative { get; set; } = "";
    /// <summary>空でなければ、ネガティブをこれだけにする。</summary>
    public string OwnNegative { get; set; } = "";
    public string InitImage { get; set; } = "";
    public int InitWidth { get; set; }
    public int InitHeight { get; set; }
    public double InitDenoise { get; set; } = 0.6;
    public bool Upscale { get; set; }
    public bool ThenClip { get; set; }
    public string ClipTier { get; set; } = "standard";
    public string ClipMotion { get; set; } = "";
    public long? WorkflowId { get; set; }

    [JsonIgnore]
    public ulong? Seed { get; set; }

    /// <summary>プロンプトを、先に「作りたい絵」から考える（まだない・考えたまま文だけを変えた）。</summary>
    [JsonIgnore]
    public bool NeedsDraft => Request.Trim().Length > 0 && (Body.Trim().Length == 0 || Request.Trim() != DraftedFrom && Body == DraftedBody);

    /// <summary>生成する大きさ。</summary>
    public (int Width, int Height) SizeFor(bool img2img)
    {
        if (Size is [var w, var h])
            return (w, h);
        var best = PromptText.Size(BaseModel, Orientation);
        return img2img && InitWidth > 0 ? PromptText.FitToImage(InitWidth, InitHeight, best) : best;
    }
}
