using MediaShelf.App.ViewModels;
using MediaShelf.Core.Jobs;

namespace MediaShelf.App.Diagnostics;

/// <summary>裏の作業の列の見本（架空の作業。--dialog jobs で全部の一覧、jobs-closed で動いている分、jobs-small で 1 行、jobs-moved で左上へ動かしたもの、jobs-ended で全部終わった列）。</summary>
internal static class DemoJobs
{
    public static void Pose(ShellViewModel shell, JobPanelSize size)
    {
        var queue = shell.Jobs.Queue;
        var (disk, other) = (JobResource.Disk(901, false, "ディスク D:（HDD）"), JobResource.Disk(902, true, "ディスク F:（SSD）"));
        Func<JobTurns, Task> Work(JobResource uses, double percent, string detail, double? file = null) => async turns =>
        {
            turns.Report(percent, detail, file, many: true);
            await turns.RunAsync([uses, JobResource.HeavyCpu], cancel => Task.Delay(Timeout.Infinite, cancel));
        };
        void Wait(Func<bool> ready) => SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(5));

        var tags = queue.AddOnce("AI のタグを付ける", JobPriority.Started, Work(disk, 62, "412 / 660 件"));
        Wait(() => tags.Resources.Count > 0);
        var activity = shell.BeginActivity("AI でタグを付けています… 412 / 660", shell.CancelAiTaggingCommand);
        activity.Show(62, null, many: true);
        activity.Job = tags;
        var video = queue.AddOnce("容量を減らす変換", JobPriority.Started, Work(JobResource.Disk(903, true, "ディスク E:（SSD）"), 30, "3 / 8 件・架空の旅.mp4", 41));
        Wait(() => video.Resources.Count > 0);
        var convert = shell.BeginActivity("容量を減らす変換…", shell.ToggleShrinkCommand);
        convert.Show(30, 41, many: true);
        (convert.Detail, convert.Job) = ("3 / 8 件・架空の旅.mp4", video);
        var same = queue.AddOnce("見本の作業（同じディスク）", JobPriority.Started, Work(disk, 0, "12,880 件"));
        var done = queue.AddOnce("見本の作業（終わり）", JobPriority.Started, _ => Task.CompletedTask);
        Wait(() => same.State == JobState.Waiting && done.IsEnded);
        queue.SetConditions(new() { Gaming = true });
        queue.AddOnce("登録した作品に AI のタグを付ける", JobPriority.New, Work(other, 18, "24 / 130 件"));
        shell.Jobs.Resize(size);
        shell.Jobs.Update();
    }

    /// <summary>開いている間に、列の作業が全部なくなったところ（列に乗らない作業が、まだ動いている）。</summary>
    public static void PoseEnded(ShellViewModel shell)
    {
        var job = shell.Jobs.Queue.AddOnce("重複ファイル 12 件をごみ箱へ移す", JobPriority.Started, _ => Task.CompletedTask);
        SpinWait.SpinUntil(() => job.IsEnded, TimeSpan.FromSeconds(5));
        shell.BeginActivity("「架空のゲーム」を展開中…").Percent = 40;
        shell.Jobs.Resize(JobPanelSize.Large);
        shell.Jobs.Update();
    }
}
