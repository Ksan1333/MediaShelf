using System.Text.Json;

namespace MediaShelf.Creating;

/// <summary>生成した画像の 1 枚（kiln.db の images）。</summary>
public sealed record KilnImage
{
    /// <summary>★6（いちばん良いもの）。</summary>
    public const int God = 6;

    public long Id { get; init; }
    public long? RunId { get; init; }
    public string Path { get; init; } = "";
    /// <summary>fired（採用）・cracked（破綻）・bisque（指示不足）。</summary>
    public string Verdict { get; init; } = "";
    public string[] Reasons { get; init; } = [];
    public ulong? Seed { get; init; }
    public string Positive { get; init; } = "";
    public string Negative { get; init; } = "";
    public string? Checkpoint { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Rating { get; init; }
    public long CreatedAt { get; init; }
    public string[] Tags { get; init; } = [];
    public string? Upscaled { get; init; }
    public int? Steps { get; init; }
    public double? Cfg { get; init; }
    public string? Sampler { get; init; }
    public string? Scheduler { get; init; }
    public string[] Loras { get; init; } = [];
    /// <summary>画像を見る LLM のレビュー（JSON のまま）。</summary>
    public JsonElement? Review { get; init; }
    public string? InitImage { get; init; }
    public double? InitDenoise { get; init; }
    public string[] Marks { get; init; } = [];

    public bool Adopted => Verdict == "fired";
}

/// <summary>参考画像（サイトの画面で保存した画像と、その生成情報）。</summary>
public sealed record KilnRef
{
    public long Id { get; init; }
    public string Source { get; init; } = "";
    public string SourceId { get; init; } = "";
    public string? PostId { get; init; }
    public string PageUrl { get; init; } = "";
    /// <summary>画像のファイル（読むときに画像のフォルダーとつないだ、絶対の場所）。</summary>
    public string File { get; init; } = "";
    public string? Thumb { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string? Author { get; init; }
    public string BaseModel { get; init; } = "";
    public string Prompt { get; init; } = "";
    public string Negative { get; init; } = "";
    public KilnGen? Gen { get; init; }
    public long SavedAt { get; init; }
    public long? FavoriteAt { get; init; }
}

/// <summary>参考画像の生成情報（サイトに書かれていたもの）。</summary>
public sealed record KilnGen
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int GenWidth { get; init; }
    public int GenHeight { get; init; }
    public string? Prompt { get; init; }
    public ulong? Seed { get; init; }
    public int? Steps { get; init; }
    public double? Cfg { get; init; }
    public string? SamplerRaw { get; init; }
    public string? Sampler { get; init; }
    public string? Scheduler { get; init; }
    public KilnResource[]? Resources { get; init; }
}

public sealed record KilnResource(string Kind, string Name, double Weight, long? VersionId, string? Hash);

public sealed record KilnRefPost(string Title, string Detail, string[] Tags, string? PublishedAt, string? Author);

/// <summary>保存したプロンプト。</summary>
public sealed record KilnRecipe(long Id, string Name, string Body, string BaseModel, string[] Tags, string Note, int Rating, int Uses, long UpdatedAt);

public sealed record KilnWildcard(string Name, string[] Items);

public sealed record KilnLora(string Name, double Strength);

public sealed record KilnCharacter(long Id, string Name, string BaseModel, string Tags, KilnLora[] Loras, string? Checkpoint, string Note, long UpdatedAt);

/// <summary>動画（kiln.db の clips）。</summary>
public sealed record KilnClip
{
    public long Id { get; init; }
    public string SourceKind { get; init; } = "";
    public long? SourceId { get; init; }
    public string? SourcePath { get; init; }
    public string Path { get; init; } = "";
    public string? Thumb { get; init; }
    public string? LastFrame { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Frames { get; init; }
    public int Fps { get; init; }
    public string Tier { get; init; } = "";
    public string? Model { get; init; }
    public string Motion { get; init; } = "";
    public long? Seed { get; init; }
    /// <summary>shaped（良い）・slumped（不良）・failed（失敗）。</summary>
    public string Verdict { get; init; } = "";
    public string[] Reasons { get; init; } = [];
    public bool Adopted { get; init; }
    public int Rating { get; init; }
    public long? ElapsedMs { get; init; }
    public long CreatedAt { get; init; }
}

public sealed record KilnQueueItem(long Id, string Label, int Target, string Status, long? ScheduledAt, long? RunId, string? Message, long CreatedAt, string Kind);

/// <summary>ほかのアプリの依頼でできた画像。</summary>
public sealed record KilnAppImage(string Path, int Width, int Height, long Seed);

/// <summary>ほかのアプリの依頼 1 つ（予約・生成の記録と合わせたもの。Ahead は、予約で前に待っている数）。</summary>
public sealed record KilnAppJob(string App, long QueueId, long? RunId, string? Message, int Target, string? QueueStatus, string? QueueMessage, string? RunStatus, int Ahead, IReadOnlyList<KilnAppImage> Images);

/// <summary>組み合わせ探索の 1 回。</summary>
public sealed record KilnExploreRun(long RunId, string Prompt, string Status, long CreatedAt, long? FinishedAt, int Images, int Fired, int Cracked, int Rated, int Left);

/// <summary>モデル・LoRA を使った回数。Key はフォルダーと拡張子を除いた小文字の名前。</summary>
public sealed record KilnUse(string Key, int Images, int Fired, int Clips, long LastUsed);

public enum OutTab { All, Adopted, Refs, Explore, Clips, Rejected }

/// <summary>生成結果の絞り込み。</summary>
public sealed record OutFilter(OutTab Tab)
{
    public string[] Tags { get; init; } = [];
    /// <summary>yyyy-MM-dd（この PC の日付）。</summary>
    public string? Day { get; init; }
    /// <summary>★（0＝★なし）。空ならすべて。絞るときは参考画像を並べない。</summary>
    public int[] Stars { get; init; } = [];
    /// <summary>プロンプト・モデル・LoRA に含まれる語（空白で区切ると、すべてを含むもの）。</summary>
    public string Text { get; init; } = "";
}

/// <summary>生成結果に並べる 1 件（画像か参考画像のどちらか）。</summary>
public sealed record OutItem(KilnImage? Image, KilnRef? Ref)
{
    public long At => Image?.CreatedAt ?? Ref!.SavedAt;
}

public sealed record OutCounts(int Adopted, int Refs, int Explore, int Clips, int Rejected);
