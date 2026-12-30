namespace MediaShelf.Core.Jobs;

/// <summary>裏の作業の優先（小さいほど先）。</summary>
public enum JobPriority
{
    /// <summary>持ち主が押して始めたもの。</summary>
    Started,
    /// <summary>新しく入ったものの処理。</summary>
    New,
    /// <summary>見張りなどの定期のもの。</summary>
    Scheduled,
}

public enum JobState
{
    Waiting,
    Running,
    /// <summary>持ち主が休ませた・ビューアを開いているなどで、続きから待っている。</summary>
    Resting,
    Done,
    /// <summary>続けて失敗したので止めた（理由は <see cref="BackgroundJob.Reason"/>）。</summary>
    Failed,
    /// <summary>持ち主が止めた。</summary>
    Stopped,
}

/// <summary>作業が使うもの（物理ディスク・GPU など）。同じ Key は、同時に Limit 個の作業までしか使えない。</summary>
public sealed record JobResource(string Key, int Limit, string Label)
{
    public static JobResource Gpu { get; } = new("gpu", 1, "GPU");

    public static JobResource HeavyCpu { get; } = new("cpu-heavy", Math.Max(1, Environment.ProcessorCount / 2), "CPU");

    public static JobResource Net { get; } = new("net", 3, "ネット");

    /// <summary>物理ディスク。頭を動かすディスク（分からないものも）は 1 つずつ、SSD は 2 つまで。</summary>
    public static JobResource Disk(int number, bool? solid, string label) => new($"disk:{number}", solid == true ? 2 : 1, label);
}

/// <summary>今の PC の使われ方（休むかを決める）。</summary>
public sealed record JobConditions
{
    public bool Viewing { get; init; }

    /// <summary>動画を流している（一時停止でない）。持ち主が始めた作業も、ファイルの途中で休む。</summary>
    public bool Playing { get; init; }

    public bool Gaming { get; init; }

    /// <summary>全画面で出しているほかのアプリの名前（名前が分からなければ空、なければ null）。</summary>
    public string? FullScreenApp { get; init; }

    public bool OnBattery { get; init; }
    public bool PhoneBusy { get; init; }

    /// <summary>窓を出さずに動いている（スマホのために起きた）。</summary>
    public bool Hidden { get; init; }

    /// <summary>最後に触ってからの時間。</summary>
    public TimeSpan Idle { get; init; }

    /// <summary>持ち主がほかのことをしている（なければ null）。今なぜ休んでいて、いつ動き出すかを書く。</summary>
    public string? BusyReason => Viewing ? "ビューアで見ているので休んでいます。閉じると、自動で続けます"
        : Gaming ? "ゲーム中なので休んでいます。終わると、自動で続けます"
        : FullScreenApp is { } app ? $"{(app.Length > 0 ? $"「{app}」" : "ほかのアプリ")}が画面いっぱいに出ているので休んでいます。全画面をやめると、自動で続けます"
        : OnBattery ? "電池で動いているので休んでいます。電源につなぐと、自動で続けます"
        : PhoneBusy ? "スマホから見ているので休んでいます。見終わると、自動で続けます"
        : null;
}

/// <summary>閉じても続きから始めるために残すもの。</summary>
public sealed record JobRecord(string Id, string Kind, string Name, JobPriority Priority, JobState State, string? Mark, string? Reason,
    DateTime CreatedUtc, DateTime UpdatedUtc);

/// <summary>作業の置き場（ライブラリの DB）。</summary>
public interface IJobStore
{
    IReadOnlyList<JobRecord> Load();

    void Save(JobRecord job);

    void Delete(string id);
}
