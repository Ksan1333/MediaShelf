using MediaShelf.App.ViewModels;
using MediaShelf.Core.Jobs;

namespace MediaShelf.Tests;

/// <summary>右下のパネルの「裏の作業」（docs/design/features/background-jobs.md）。</summary>
public sealed class JobsViewModelTests
{
    private static async Task Until(Func<bool> ready)
    {
        for (var i = 0; i < 500 && !ready(); i++)
            await Task.Delay(10);
        Assert.True(ready());
    }

    [Fact]
    public async Task Rows_MoveBetweenSections_AndButtonsFollowTheState()
    {
        await using var queue = new JobQueue();
        var jobs = new JobsViewModel(queue);
        Assert.False(jobs.HasWork);
        var go = new SemaphoreSlim(0);
        var disk = JobResource.Disk(900, false, "ディスク X:（HDD）");
        async Task Work(JobTurns turns)
        {
            for (var i = 0; i < 2; i++)
                await turns.RunAsync([disk], go.WaitAsync);
        }
        var first = queue.AddOnce("先の作業", JobPriority.New, Work);
        await Until(() => first.Resources.Count == 1);
        var second = queue.AddOnce("次の作業", JobPriority.New, Work);
        await Until(() => second.State == JobState.Waiting);
        jobs.Update();
        var (running, waiting) = (Assert.Single(jobs.Running.Rows), Assert.Single(jobs.Waiting.Rows));
        Assert.Equal("ディスク X:（HDD）・新しく入ったもの", running.Uses);
        Assert.Equal((true, false), (running.CanRest, running.CanMoveFirst));
        Assert.True(waiting.CanMoveFirst);
        Assert.Contains("ディスク X:（HDD）を使っている作業のあと", waiting.Detail, StringComparison.Ordinal);

        waiting.StopCommand.Execute(null);
        running.RestCommand.Execute(null);
        go.Release();
        await Until(() => first.State == JobState.Resting);
        await second.Completion;
        jobs.Update();
        Assert.True(Assert.Single(jobs.Resting.Rows).CanResume);
        Assert.Equal("止めました", Assert.Single(jobs.Ended.Rows).Detail);

        jobs.Resting.Rows[0].ResumeCommand.Execute(null);
        go.Release();
        await first.Completion;
        jobs.Update();
        Assert.False(jobs.HasWork);
        Assert.Equal(JobState.Done, first.State);
    }

    /// <summary>「－」「□」で 1 段ずつ、1 行 ⇔ 動いている分 ⇔ 全部の一覧（2026-12-23 ユーザー希望）。端では押せない。</summary>
    [Fact]
    public async Task Size_ChangesOneStepAtATime()
    {
        await using var queue = new JobQueue();
        var jobs = new JobsViewModel(queue);
        var kept = 0;
        jobs.LookChanged += () => kept++;
        Assert.Equal((JobPanelSize.Normal, false, false), (jobs.Size, jobs.IsOpen, jobs.IsSmall));
        jobs.GrowCommand.Execute(null);
        Assert.True(jobs.IsOpen);
        Assert.Equal((false, true), (jobs.GrowCommand.CanExecute(null), jobs.ShrinkCommand.CanExecute(null)));
        jobs.ShrinkCommand.Execute(null);
        jobs.ShrinkCommand.Execute(null);
        Assert.True(jobs.IsSmall);
        Assert.Equal((true, false), (jobs.GrowCommand.CanExecute(null), jobs.ShrinkCommand.CanExecute(null)));
        Assert.Equal(3, kept);

        jobs.Restore(new(JobPanelSize.Large, 3, double.NaN)); // 壊れた値は、画面の中に収める
        Assert.Equal(new JobPanelLook(JobPanelSize.Large, 1, 1), jobs.Look);
    }

    [Fact]
    public async Task Viewing_RestsNewWork_ButNotWhatTheOwnerStarted()
    {
        await using var queue = new JobQueue();
        queue.SetConditions(new() { Viewing = true });
        var rested = queue.AddOnce("自動の作業", JobPriority.New, _ => Task.CompletedTask);
        var started = queue.AddOnce("押した作業", JobPriority.Started, _ => Task.CompletedTask);
        await started.Completion;
        Assert.Equal((JobState.Resting, JobState.Done), (rested.State, started.State));
        queue.SetConditions(new());
        await rested.Completion;
        Assert.Equal(JobState.Done, rested.State);
    }

    [Fact]
    public async Task JobFailed_StopsAtOnce_WithTheReason()
    {
        await using var queue = new JobQueue();
        var tries = 0;
        var job = queue.AddOnce("読めない作業", JobPriority.Started, _ =>
        {
            tries++;
            throw new JobFailedException("モデルを読めません");
        });
        await job.Completion;
        Assert.Equal((1, JobState.Failed, "モデルを読めません"), (tries, job.State, job.Reason));
    }
}
