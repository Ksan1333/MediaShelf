using MediaShelf.Core.Jobs;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

// 裏の作業の列（docs/design/features/background-jobs.md）。列は窓を分けても 1 つで、最初の窓が持つ。
public partial class ShellViewModel
{
    /// <summary>裏の作業の列と、右下のパネルの「裏の作業」。</summary>
    public JobsViewModel Jobs { get; private set; } = new(new JobQueue());

    /// <summary>右下のパネルを出すか（今までの作業か、列の作業がある）。</summary>
    public bool HasActivityPanel => Running.HasItems || Jobs.HasWork;

    /// <summary>今の PC の使われ方を列に伝える（App が 2 秒ごとに呼ぶ。作業がない間は調べない）。</summary>
    internal void UpdateJobConditions(bool hidden)
    {
        if (!Jobs.HasWork)
            return;
        var shells = Group?.Shells ?? [this];
        Jobs.Queue.SetConditions(new JobConditions
        {
            Viewing = shells.Any(s => s.IsViewerFull || s.IsVideoFull),
            Gaming = shells.Any(s => s.IsGameRunning),
            FullScreen = PcUse.IsFullScreen(),
            OnBattery = PcUse.IsOnBattery(),
            PhoneBusy = IsPhoneBusy,
            Hidden = hidden,
            // 1 分ごとの粗さで十分（細かい値を渡すと、毎回並べ直すことになる）
            Idle = UserIdle.Time() >= JobQueue.AwayAfter ? JobQueue.AwayAfter : TimeSpan.Zero,
        });
        Jobs.Queue.Refresh();
    }

    /// <summary>列を見る。分けた窓は、最初の窓の列（shared）を使う。</summary>
    private void WatchJobs(JobsViewModel? shared = null)
    {
        if (shared is null)
            Running.PropertyChanged += (_, _) => OnPropertyChanged(nameof(HasActivityPanel));
        else
            Jobs.Updated -= OnJobsUpdated;
        Jobs = shared ?? Jobs;
        Jobs.Updated += OnJobsUpdated;
    }

    private void OnJobsUpdated()
    {
        // 今までのパネルの欄にも、休んでいる・待っている理由を出す
        foreach (var activity in Running.Items)
            if (activity.Job is { } job)
                activity.Detail = job.Reason ?? "";
        OnPropertyChanged(nameof(HasActivityPanel));
    }
}
