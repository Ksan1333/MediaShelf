using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using MediaShelf.App.Services;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

// 裏の作業の列（docs/design/features/background-jobs.md）。列は窓を分けても 1 つで、最初の窓が持つ。
public partial class ShellViewModel
{
    /// <summary>裏の作業の列と、右下のパネルの「裏の作業」。</summary>
    public JobsViewModel Jobs { get; private set; }

    private JobStoreWriter? _jobStore;

    /// <summary>右下のパネルを出すか（今までの作業か、列の作業がある）。</summary>
    public bool HasActivityPanel => Running.HasItems || Jobs.HasWork;

    /// <summary>今の PC の使われ方を列に伝える（App が 2 秒ごとに呼ぶ。作業がない間は調べない）。</summary>
    internal void UpdateJobConditions(bool hidden)
    {
        UpdateIdleWatch(UserIdle.Time() >= JobQueue.AwayAfter, DateTime.UtcNow);
        UpdateContentIndex(DateTime.UtcNow);
        DiskRests?.Invoke(Jobs.Queue.IsRestingAll || (Group?.Shells ?? [this]).Any(s => s.IsWatchingVideo));
        CloseLocksWhenAway(UserIdle.Time());
        _jobsHidden = hidden;
        TellJobConditions();
    }

    private bool _jobsHidden;

    /// <summary>「裏で HDD を読まないで」を、ほかのプロセス（スマホから見るサーバー）に伝える（<see cref="Services.DiskRest"/>。App が入れる）。</summary>
    internal Action<bool>? DiskRests { get; set; }

    /// <summary>今すぐ列に伝える（動画を流し始めた・止めたときは、2 秒ごとの番を待たない）。</summary>
    private void TellJobConditions()
    {
        var shells = Group?.Shells ?? [this];
        Jobs.Queue.SetConditions(new JobConditions
        {
            Viewing = shells.Any(s => s.IsViewerFull || s.IsPlayingVideo),
            Playing = shells.Any(s => s.IsWatchingVideo || s.Viewer?.DisplayedPages.Any(p => p.IsVideo) == true),
            Gaming = shells.Any(s => s.IsGameRunning),
            FullScreen = PcUse.IsFullScreen(),
            OnBattery = PcUse.IsOnBattery(),
            PhoneBusy = IsPhoneBusy,
            Hidden = shells[0]._jobsHidden,
            // 1 分ごとの粗さで十分（細かい値を渡すと、毎回並べ直すことになる）
            Idle = UserIdle.Time() >= JobQueue.AwayAfter ? JobQueue.AwayAfter : TimeSpan.Zero,
        });
        if (Jobs.HasWork)
            Jobs.Queue.Refresh();
    }

    /// <summary>列を見る。分けた窓は、最初の窓の列（shared）を使う。</summary>
    [MemberNotNull(nameof(Jobs))]
    private void WatchJobs(JobsViewModel? shared = null)
    {
        if (Jobs is null)
            Jobs = new(new JobQueue(_jobStore = new(() => _library.Jobs)));
        if (shared is null)
            Running.PropertyChanged += (_, _) => OnPropertyChanged(nameof(HasActivityPanel));
        else
            Jobs.Updated -= OnJobsUpdated;
        Jobs = shared ?? Jobs;
        Jobs.Updated += OnJobsUpdated;
        var queue = Jobs.Queue;
        _library?.ScanTurn = path => queue.Borrow(JobDisks.For(path));
    }

    private const string AiTagJobs = "ai-tags";

    /// <summary>前に閉じたときに途中だった作業を、続きから始める（ライブラリを読み終えてから 1 回だけ）。</summary>
    internal async Task ResumeJobsAsync()
    {
        await Task.Run(Jobs.Queue.Restore);
        await Task.WhenAll(ResumeAiTagsAsync(), ResumeDuplicatesAsync(), ResumeWatchAsync(), LoadSpeechMarksAsync());
        StartContentIndex(DateTime.UtcNow);
        CheckAwayDisks(starting: true);
    }

    private async Task ResumeAiTagsAsync()
    {
        var left = Jobs.Queue.TakeUnfinished(AiTagJobs);
        if (left.Count == 0 || !IsFeatureOn(Feature.AiTags))
            return;
        var ids = left.SelectMany(j => ReadAiTagMark(j.Mark)).ToHashSet(StringComparer.Ordinal);
        // 付け終えた作品は、付ける前に飛ばす（NotYetAnalyzed）
        var works = _allWorks.Where(w => ids.Contains(w.Id)).ToList();
        if (works.Count > 0)
            await RunAiTaggingAsync(works, automatic: left.All(j => j.Priority != JobPriority.Started));
    }

    private static string[] ReadAiTagMark(string? mark)
    {
        try
        {
            return mark is null ? [] : JsonSerializer.Deserialize<string[]>(mark) ?? [];
        }
        catch (JsonException)
        {
            return []; // 壊れた印で、ほかの作業の続きまで止めない
        }
    }

    private void OnJobsUpdated()
    {
        // 今までのパネルの欄にも、休んでいる・待っている理由を出す
        foreach (var activity in Running.Items)
            if (activity.Job is { } job)
                activity.Waiting = job.Reason;
        OnPropertyChanged(nameof(HasActivityPanel));
    }
}
