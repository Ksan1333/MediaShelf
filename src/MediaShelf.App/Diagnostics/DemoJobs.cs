using MediaShelf.App.ViewModels;
using MediaShelf.Core.Jobs;

namespace MediaShelf.App.Diagnostics;

/// <summary>裏の作業の列の見本（架空の作業。--dialog jobs で開いた列、jobs-closed で閉じた列、jobs-ended で全部終わった列）。</summary>
internal static class DemoJobs
{
    public static void Pose(ShellViewModel shell, bool open)
    {
        var queue = shell.Jobs.Queue;
        var (disk, other) = (JobResource.Disk(901, false, "ディスク D:（HDD）"), JobResource.Disk(902, true, "ディスク F:（SSD）"));
        Func<JobTurns, Task> Work(JobResource uses, double percent, string detail) => async turns =>
        {
            turns.Report(percent, detail);
            await turns.RunAsync([uses, JobResource.HeavyCpu], cancel => Task.Delay(Timeout.Infinite, cancel));
        };
        void Wait(Func<bool> ready) => SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(5));

        var tags = queue.AddOnce("AI のタグを付ける", JobPriority.Started, Work(disk, 62, "412 / 660 件"));
        Wait(() => tags.Resources.Count > 0);
        var activity = shell.BeginActivity("AI でタグを付けています… 412 / 660", shell.CancelAiTaggingCommand);
        (activity.Percent, activity.Job) = (62, tags);
        var same = queue.AddOnce("見本の作業（同じディスク）", JobPriority.Started, Work(disk, 0, "12,880 件"));
        var done = queue.AddOnce("見本の作業（終わり）", JobPriority.Started, _ => Task.CompletedTask);
        Wait(() => same.State == JobState.Waiting && done.IsEnded);
        queue.SetConditions(new() { Gaming = true });
        queue.AddOnce("登録した作品に AI のタグを付ける", JobPriority.New, Work(other, 18, "24 / 130 件"));
        shell.Jobs.IsOpen = open;
        shell.Jobs.Update();
    }

    /// <summary>開いている間に、列の作業が全部なくなったところ（列に乗らない作業が、まだ動いている）。</summary>
    public static void PoseEnded(ShellViewModel shell)
    {
        var job = shell.Jobs.Queue.AddOnce("重複ファイル 12 件をごみ箱へ移す", JobPriority.Started, _ => Task.CompletedTask);
        SpinWait.SpinUntil(() => job.IsEnded, TimeSpan.FromSeconds(5));
        shell.BeginActivity("「架空のゲーム」を展開中…").Percent = 40;
        shell.Jobs.IsOpen = true;
        shell.Jobs.Update();
    }
}
