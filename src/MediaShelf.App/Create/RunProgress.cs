using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.Create;

public enum RunPhase
{
    /// <summary>何も生成していない。</summary>
    None,
    /// <summary>生成エンジンか ComfyUI の起動を待っている。</summary>
    Preparing,
    Running,
    /// <summary>GPU が冷めるのを待っている。</summary>
    Cooling,
    Done,
    GaveUp,
    Cancelled,
    Failed,
}

/// <summary>生成の進み具合（生成エンジンの知らせから）。生成の画面・サイドバー・「裏の作業」で同じものを見る。</summary>
public sealed partial class RunProgress : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(IsShown), nameof(Title), nameof(Short), nameof(StepText), nameof(Fraction))]
    public partial RunPhase Phase { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Short), nameof(StepText), nameof(CountText), nameof(Fraction))]
    public partial int Adopted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Short), nameof(Fraction))]
    public partial int Target { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int Cracked { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int Weak { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int MaxAttempts { get; set; }

    /// <summary>今の 1 枚の進み具合（0〜1）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Fraction))]
    public partial double StepFraction { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepText))]
    public partial int? Step { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepText))]
    public partial int? Steps { get; set; }

    /// <summary>エンジンからの文（冷却の理由・止まった理由・タグの判定なしで続けるなど）。</summary>
    [ObservableProperty]
    public partial string Message { get; set; } = "";

    /// <summary>動画を作っている（画像ではなく）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(StepText))]
    public partial bool IsClip { get; set; }

    /// <summary>組み合わせ探索（採用の数ではそろえず、決めた枚数まで試す）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Short), nameof(Fraction))]
    public partial bool IsExplore { get; set; }

    public long RunId { get; set; }

    /// <summary>これまでに始めた生成の数（予約の順番が来たものも数える）。前の失敗の知らせが、もう古いかを見分ける。</summary>
    public int Starts { get; private set; }

    /// <summary>採用した画像（新しい順）。</summary>
    public ObservableCollection<RunLast> Shots { get; } = [];

    /// <summary>除外した理由（新しい順に 8 つまで）。</summary>
    public List<string> Issues { get; } = [];

    public int Attempts => Adopted + Cracked + Weak;

    public bool IsActive => Phase is RunPhase.Preparing or RunPhase.Running or RunPhase.Cooling;

    public bool IsShown => Phase != RunPhase.None;

    private string Unit => IsClip ? "本" : "枚";

    private int Now => IsExplore ? Attempts : Adopted;

    /// <summary>サイドバーの「生成」の右（● 2/4）。</summary>
    public string Short => IsActive ? Phase == RunPhase.Preparing ? "準備中" : $"{Now}/{Target}" : "";

    public string Title => Phase switch
    {
        RunPhase.Preparing => "生成の準備をしています",
        RunPhase.Running => $"生成しています　{Now} / {Target} {Unit}",
        RunPhase.Cooling => $"GPUが冷めるのを待っています　{Now} / {Target} {Unit}",
        RunPhase.Done => $"採用が{Adopted}{Unit}そろいました",
        RunPhase.GaveUp => $"試行の上限に達しました（採用 {Adopted} / {Target} {Unit}）",
        RunPhase.Cancelled => $"止めました（採用 {Adopted} {Unit}）",
        RunPhase.Failed => "生成が止まりました",
        _ => "",
    };

    public string StepText => Phase switch
    {
        RunPhase.Running => $"{Attempts + 1}{Unit}目を生成しています" + (Steps is { } all && Step is { } at ? $"（ステップ {at} / {all}）" : ""),
        _ => "",
    };

    public string CountText
    {
        get
        {
            var text = $"試行 {Attempts} / 上限 {MaxAttempts}";
            return Cracked + Weak == 0 ? text : text + $"・除外 {Cracked + Weak}（破綻 {Cracked}・指示不足 {Weak}）";
        }
    }

    /// <summary>全体の進み具合（0〜100）。</summary>
    public double Fraction => Phase == RunPhase.Done ? 100 : Target <= 0 ? 0 : Math.Min(100, (Now + (IsActive ? StepFraction : 0)) * 100 / Target);

    public void Reset(int target, int max, bool clip, bool explore)
    {
        (RunId, Adopted, Cracked, Weak, StepFraction, Step, Steps, Message) = (0, 0, 0, 0, 0, null, null, "");
        (Target, MaxAttempts, IsClip, IsExplore) = (target, max, clip, explore);
        Shots.Clear();
        Issues.Clear();
        Starts++;
        Phase = RunPhase.Preparing;
    }

    public void Apply(RunUpdate u)
    {
        if (RunId != u.RunId && RunId != 0 || !IsActive) // 予約の次が始まった・画面を開く前から動いていた
            Reset(u.Target, u.MaxAttempts, clip: false, explore: false);
        RunId = u.RunId;
        if (u.Fired + u.Cracked + u.Bisque > Attempts)
            (StepFraction, Step) = (0, null);
        (Adopted, Cracked, Weak, Target, MaxAttempts) = (u.Fired, u.Cracked, u.Bisque, u.Target, u.MaxAttempts);
        Message = u.Message ?? "";
        if (u.Last is { } last)
        {
            if (last.Verdict == "fired")
            {
                if (Shots.All(s => s.Id != last.Id))
                    Shots.Insert(0, last);
            }
            else
                foreach (var reason in last.Reasons.Where(r => !Issues.Contains(r)))
                {
                    Issues.Insert(0, reason);
                    if (Issues.Count > 8)
                        Issues.RemoveAt(8);
                }
        }
        Phase = u.Phase switch
        {
            "firing" or "notice" => RunPhase.Running,
            "paused" => RunPhase.Cooling,
            "done" => RunPhase.Done,
            "gave_up" => RunPhase.GaveUp,
            "cancelled" => RunPhase.Cancelled,
            _ => RunPhase.Failed,
        };
    }

    /// <summary>動画にしている画像ごとの、できた本数と試した数。</summary>
    private readonly Dictionary<int, (int Shaped, int Attempts)> _clips = [];

    public void Apply(ClipUpdate u)
    {
        if (!IsClip || !IsActive)
            Reset(u.Items * u.Count, u.Items * u.MaxAttempts, clip: true, explore: false);
        if (RunId != u.JobId)
            _clips.Clear();
        RunId = u.JobId;
        // 数は、今の画像の分だけが届く（終わりの知らせは 0）ので、画像ごとに覚えて足す
        if (u.Item < u.Items)
            _clips[u.Item] = (u.Shaped, u.Attempts);
        var made = _clips.Values.Sum(c => c.Shaped);
        (Adopted, Cracked, Target) = (made, Math.Max(0, _clips.Values.Sum(c => c.Attempts) - made), Math.Max(1, u.Items * u.Count));
        Message = u.Message ?? "";
        Phase = u.Phase switch
        {
            "done" => RunPhase.Done,
            "gave_up" => RunPhase.GaveUp,
            "cancelled" => RunPhase.Cancelled,
            "error" => RunPhase.Failed,
            "paused" or "cooling" => RunPhase.Cooling,
            _ => RunPhase.Running,
        };
    }

    public void Apply(StepProgress p)
    {
        if (!IsActive || p.Id != RunId && RunId != 0)
            return;
        (StepFraction, Step, Steps) = (Math.Clamp(p.Fraction, 0, 1), p.Step, p.Steps);
    }
}
