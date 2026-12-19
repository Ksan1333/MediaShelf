using System.Text.Json.Serialization;

namespace MediaShelf.App.Create;

// 生成エンジンに送る・返ってくる形（engine/src の同じ名前の型と合わせる）。引数の名前は camelCase、生成の設定（GenParams）の中だけ snake_case。

public sealed record LoraSpec(string Name, double Strength);

public sealed record HiresSpec(double Scale, int Steps, double Denoise, double? Cfg, string Upscaler);

public sealed record InitImageSpec(string Path, double Denoise);

public sealed record ModelParts(
    [property: JsonPropertyName("text_encoder")] string? TextEncoder,
    [property: JsonPropertyName("clip_type")] string ClipType,
    string? Vae);

public sealed record GenParams
{
    public string Positive { get; init; } = "";
    public string Negative { get; init; } = "";
    public ulong Seed { get; init; }
    public int Steps { get; init; }
    public double Cfg { get; init; }
    [JsonPropertyName("sampler_name")] public string SamplerName { get; init; } = "";
    public string Scheduler { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public string? Checkpoint { get; init; }
    [JsonPropertyName("filename_prefix")] public string FilenamePrefix { get; init; } = "kiln";
    public IReadOnlyList<LoraSpec> Loras { get; init; } = [];
    [JsonPropertyName("clip_skip")] public int? ClipSkip { get; init; }
    public HiresSpec? Hires { get; init; }
    [JsonPropertyName("init_image")] public InitImageSpec? InitImage { get; init; }
    public ModelParts? Parts { get; init; }
}

public sealed record AfterFire(string Tier, int Count, string Motion, bool Fast);

public sealed record ExploreLora(string Name, string? Trigger);

public sealed record ExploreLoraGroup(string Name, IReadOnlyList<ExploreLora> Loras);

public sealed record ExploreWords(string Name, IReadOnlyList<string> Options);

public sealed record ExploreRequest
{
    public IReadOnlyList<ExploreLoraGroup> LoraGroups { get; init; } = [];
    public IReadOnlyList<ExploreLora> Loras { get; init; } = [];
    public int LoraMin { get; init; }
    public int LoraMax { get; init; }
    public IReadOnlyList<double> Strengths { get; init; } = [];
    public IReadOnlyList<ExploreWords> Words { get; init; } = [];
    public bool Learn { get; init; }
    public long? Until { get; init; }
    public int Cap { get; init; }
}

public sealed record RunRequest
{
    public string BaseUrl { get; init; } = "";
    public GenParams Params { get; init; } = new();
    public int Target { get; init; }
    public int? MaxAttempts { get; init; }
    public string Gate { get; init; } = "standard";
    public IReadOnlyList<string> KeyTags { get; init; } = [];
    public object? Thermal => null;
    public IReadOnlyDictionary<string, string> Variables { get; init; } = new Dictionary<string, string>();
    public ulong? FixedSeed { get; init; }
    public long? WorkflowId { get; init; }
    public bool Upscale { get; init; }
    public AfterFire? Rokuro { get; init; }
    public ExploreRequest? Explore { get; init; }
    /// <summary>ほかのアプリの依頼（できた画像を生成結果に入れない）。</summary>
    public AppJob? App { get; init; }
}

/// <summary>頼んだアプリの名前と、受け付けの番号。</summary>
public sealed record AppJob(string Name, string Job);

public sealed record ClipSource(string SourceKind, long? SourceId, string SourcePath, string? SourcePrompt, long? ParentClipId, string Motion);

public sealed record ClipRequest
{
    public IReadOnlyList<ClipSource> Items { get; init; } = [];
    public string Tier { get; init; } = "standard";
    public int? Frames { get; init; }
    public int Count { get; init; } = 1;
    public ulong? Seed { get; init; }
    public int? Steps { get; init; }
    public double? Cfg { get; init; }
    public bool Fast { get; init; }
    public string? Negative { get; init; }
    public string? Orientation { get; init; }
}

public sealed record Composed(string Positive, string Negative);

public sealed record Draft(string Body, string? Note, string? Orientation, string? Style);

public sealed record Recommendation(string BaseModel, int Width, int Height, int Steps, double Cfg, string Sampler, string Scheduler, string[] Reasons);

public sealed record CheckWarning(string Level, string Message);

public sealed record DoctorCheck(string Label, string Level, string Detail, string Fix);

public sealed record MotionIdea(string Motion, string SummaryJa);

public sealed record RerunItem(long Id, string Label);

public sealed record RerunResult(int Queued, string[] Failed, bool Paused);

public sealed record ExportResult(string Dir, string[] Written, string[] Failed);

public sealed record RunLast(long Id, string Path, string Verdict, string[] Reasons);

public sealed record RunUpdate(long RunId, string Phase, int Fired, int Cracked, int Bisque, int Target, int MaxAttempts, RunLast? Last, string? Message, bool Img2img);

public sealed record StepProgress(long Id, int Attempt, double Fraction, int? Step, int? Steps);

/// <summary>アップスケールの順番待ち（Waiting は待っている理由: run・heat・comfy）。</summary>
public sealed record UpscaleStatus(long? Current, long[] Pending, int Done, int Failed, int Dropped, int Total, string? Waiting, string? Error)
{
    public bool IsActive => Current is not null || Pending.Length > 0;
}

public sealed record DownloadUpdate(string Key, string Name, string State, long Received, long? Total, string Dest, string? Message, long? ModelId, long? VersionId);

public sealed record ClipUpdate(long JobId, string Phase, int Item, int Items, int Shaped, int Attempts, int Count, int MaxAttempts, string? Message);

public sealed record ProcStatus(string State, int? Code, string? Reason, int? Pid, string? Command, string[]? Log);
