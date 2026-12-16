namespace MediaShelf.App.Create;

/// <summary>生成の画面に読み込む内容（生成結果・保存したプロンプト・モデルなどから渡す）。null の項目は今の値のまま。</summary>
public sealed record GeneratePreset
{
    /// <summary>読み込んだことを知らせるときの呼び名。</summary>
    public string Label { get; init; } = "";
    /// <summary>txt2img・img2img・img2vid・txt2vid（null なら今のタブ。画像だけが入るときは img2img）。</summary>
    public string? Mode { get; init; }
    public string? Body { get; init; }
    public string? Negative { get; init; }
    public string? BaseModel { get; init; }
    public string? Checkpoint { get; init; }
    public ulong? Seed { get; init; }
    public (int Width, int Height)? Size { get; init; }
    public int? Steps { get; init; }
    public double? Cfg { get; init; }
    public string? Sampler { get; init; }
    public string? Scheduler { get; init; }
    /// <summary>LoRA をこの内容に置き換える。</summary>
    public IReadOnlyList<LoraSpec>? Loras { get; init; }
    /// <summary>LoRA を 1 つ足す（モデルの画面から。トリガー語は本文に足す）。</summary>
    public (string Name, string[] Triggers)? AddLora { get; init; }
    /// <summary>LoRA を足す（キャラクターの組）。</summary>
    public IReadOnlyList<LoraSpec>? AddLoras { get; init; }
    /// <summary>本文の先頭に足す（キャラクターの見た目のタグ）。</summary>
    public string? Prepend { get; init; }
    /// <summary>もとの画像（img2img・img2vid）。</summary>
    public string? InitImage { get; init; }
    public double? InitDenoise { get; init; }
    public long? SourceImageId { get; init; }
    public long? SourceClipId { get; init; }
    public string? Motion { get; init; }
}
