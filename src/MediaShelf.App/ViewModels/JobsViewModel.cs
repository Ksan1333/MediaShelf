using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Jobs;

namespace MediaShelf.App.ViewModels;

/// <summary>「裏の作業」の大きさ（2026-12-23 ユーザー希望「最大表示、最低限表示、最小表示に分けたい」）。</summary>
public enum JobPanelSize
{
    /// <summary>「裏の作業 動いている 2・45%」の 1 行だけ。</summary>
    Small,
    /// <summary>動いている作業と、その進み具合。</summary>
    Normal,
    /// <summary>待っている・休んでいる・終わったものも、全部の一覧。</summary>
    Large,
}

/// <summary>「裏の作業」の大きさと場所（X・Y は、空いている場所の中の割合。1・1 が右下）。settings.json の JobPanel。</summary>
public sealed record JobPanelLook(JobPanelSize Size = JobPanelSize.Normal, double X = 1, double Y = 1);

/// <summary>右下のパネルの「裏の作業」（docs/design/features/background-jobs.md）。列そのものは <see cref="JobQueue"/>。窓を分けても 1 つ。</summary>
public sealed partial class JobsViewModel : ObservableObject
{
    private SynchronizationContext? _screen = SynchronizationContext.Current;
    private readonly Lock _updating = new();
    private int _asked;

    /// <summary>画面を直す間隔（ミリ秒）。小さいファイルを続けて読む作業は、1 秒に何千回も順番をもらう。</summary>
    private const int UpdateInterval = 100;

    private long _updatedAt = long.MinValue / 2;

    public JobsViewModel(JobQueue queue)
    {
        Queue = queue;
        Sections = [Running, Waiting, Resting, Ended];
        queue.Changed += Ask;
    }

    public JobQueue Queue { get; }

    public JobSection Running { get; } = new("動いている");
    public JobSection Waiting { get; } = new("待っている");
    public JobSection Resting { get; } = new("休んでいる");
    public JobSection Ended { get; } = new("終わった");

    public IReadOnlyList<JobSection> Sections { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen), nameof(IsSmall))]
    [NotifyCanExecuteChangedFor(nameof(ShrinkCommand), nameof(GrowCommand))]
    public partial JobPanelSize Size { get; private set; } = JobPanelSize.Normal;

    /// <summary>全部の一覧を開いている。</summary>
    public bool IsOpen => Size == JobPanelSize.Large;

    /// <summary>1 行だけにしている。</summary>
    public bool IsSmall => Size == JobPanelSize.Small;

    /// <summary>置いた場所（空いている場所の中の割合）。</summary>
    [ObservableProperty]
    public partial double X { get; set; } = 1;

    [ObservableProperty]
    public partial double Y { get; set; } = 1;

    /// <summary>大きさか場所を変えた（設定に書く）。</summary>
    internal event Action? LookChanged;

    internal JobPanelLook Look => new(Size, X, Y);

    /// <summary>前の大きさと場所に戻す。</summary>
    internal void Restore(JobPanelLook? look)
    {
        if (look is null)
            return;
        (Size, X, Y) = (Enum.IsDefined(look.Size) ? look.Size : JobPanelSize.Normal, Part(look.X), Part(look.Y));
        static double Part(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;
    }

    /// <summary>「－」: 1 段小さくする。</summary>
    [RelayCommand(CanExecute = nameof(CanShrink))]
    private void Shrink() => Resize(Size - 1);

    private bool CanShrink => Size > JobPanelSize.Small;

    /// <summary>「□」: 1 段大きくする。</summary>
    [RelayCommand(CanExecute = nameof(CanGrow))]
    private void Grow() => Resize(Size + 1);

    private bool CanGrow => Size < JobPanelSize.Large;

    internal void Resize(JobPanelSize size)
    {
        Size = size;
        LookChanged?.Invoke();
    }

    /// <summary>つかんで動かし終えた。</summary>
    internal void KeepPlace() => LookChanged?.Invoke();

    /// <summary>終わっていない作業がある（パネルを出す）。</summary>
    public bool HasWork => Running.Rows.Count + Waiting.Rows.Count + Resting.Rows.Count > 0;

    public bool IsRestingAll => Queue.IsRestingAll;

    /// <summary>並び・状態が変わったあと（画面のスレッドで呼ぶ）。</summary>
    internal event Action? Updated;

    /// <summary>「1 時間」（hour）・「今日はずっと」（today）・「再開するまで」。</summary>
    [RelayCommand]
    private void RestAll(string? length) => Queue.RestAll(length switch
    {
        "hour" => TimeSpan.FromHours(1),
        "today" => DateTime.Today.AddDays(1) - DateTime.Now,
        _ => TimeSpan.MaxValue,
    });

    [RelayCommand]
    private void ResumeAll() => Queue.ResumeAll();

    /// <summary>画面のスレッドの外で作ったときに、出す画面が決まってから教える。</summary>
    internal void ShowOn(SynchronizationContext screen) => _screen = screen;

    /// <summary>たくさん変わっても、画面を直すのは 1 回にまとめる。</summary>
    private void Ask()
    {
        if (Interlocked.Exchange(ref _asked, 1) != 0)
            return;
        if (_screen is not { } screen)
        {
            Update();
            return;
        }
        var wait = Volatile.Read(ref _updatedAt) + UpdateInterval - Environment.TickCount64;
        if (wait <= 0)
            Post();
        else
            _ = Task.Delay(TimeSpan.FromMilliseconds(wait)).ContinueWith(_ => Post(), TaskScheduler.Default);
        void Post() => screen.Post(_ => Update(), null);
    }

    internal void Update()
    {
        using var one = _updating.EnterScope(); // 画面のない所（テスト）では、別々のスレッドから来る
        Volatile.Write(ref _updatedAt, Environment.TickCount64);
        Interlocked.Exchange(ref _asked, 0);
        var jobs = Queue.Jobs;
        Running.Show(this, jobs.Where(j => j.State == JobState.Running));
        Waiting.Show(this, jobs.Where(j => j.State == JobState.Waiting));
        Resting.Show(this, jobs.Where(j => j.State == JobState.Resting));
        Ended.Show(this, jobs.Where(j => j.IsEnded).OrderByDescending(j => j.UpdatedUtc));
        OnPropertyChanged(nameof(HasWork));
        OnPropertyChanged(nameof(IsRestingAll));
        Updated?.Invoke();
    }
}

/// <summary>「動いている」などの 1 段。</summary>
public sealed class JobSection(string title) : ObservableObject
{
    public string Title { get; } = title;

    public ObservableCollection<JobRow> Rows { get; } = [];

    public bool HasRows => Rows.Count > 0;

    internal void Show(JobsViewModel owner, IEnumerable<BackgroundJob> jobs)
    {
        // 行は作り直さない（押そうとしているボタンが、進み具合のたびに入れ替わらないように）
        var wanted = jobs.ToList();
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = i;
            while (at < Rows.Count && !ReferenceEquals(Rows[at].Job, wanted[i]))
                at++;
            if (at == Rows.Count)
                Rows.Insert(i, new(owner, wanted[i]));
            else if (at != i)
                Rows.Move(at, i);
            Rows[i].Refresh();
        }
        while (Rows.Count > wanted.Count)
            Rows.RemoveAt(Rows.Count - 1);
        OnPropertyChanged(nameof(HasRows));
    }
}

/// <summary>作業 1 つの行。</summary>
public sealed partial class JobRow(JobsViewModel owner, BackgroundJob job) : ObservableObject
{
    public BackgroundJob Job { get; } = job;

    public string Name => Job.Name;

    /// <summary>「ディスク D:（HDD）・CPU・押して始めた」。</summary>
    public string Uses => string.Join("・", Job.Resources.Select(r => r.Label).Append(Job.Priority switch
    {
        JobPriority.Started => "押して始めた",
        JobPriority.New => "新しく入ったもの",
        _ => "定期",
    }));

    public double Percent => Job.Percent ?? 0;

    public bool HasPercent => !Job.IsEnded && Job.Percent is not null;

    public double? FilePercent => Job.FilePercent;

    public bool IsMany => Job.IsMany;

    /// <summary>進み具合と、待っている・休んでいる・止まった理由。</summary>
    public string Detail => string.Join("・", new[]
    {
        Job.Detail, Job.Reason ?? "", Job.State == JobState.Stopped ? "止めました" : "", Job.Skipped > 0 ? $"読めないファイル {Job.Skipped:N0} 件は飛ばしました" : "",
    }.Where(t => t.Length > 0));

    public bool HasDetail => Detail.Length > 0;

    public bool CanStop => !Job.IsEnded;

    public bool CanRest => Job.State == JobState.Running;

    public bool CanMoveFirst => Job.State == JobState.Waiting;

    /// <summary>自分で休ませたものだけ（ビューアなどで休んでいるものは、閉じると自分で続ける）。</summary>
    public bool CanResume => Job.State == JobState.Resting && Job.IsPausedByOwner;

    [RelayCommand]
    private void Rest() => owner.Queue.Rest(Job);

    [RelayCommand]
    private void Resume() => owner.Queue.Resume(Job);

    [RelayCommand]
    private void Stop() => owner.Queue.Stop(Job);

    [RelayCommand]
    private void MoveFirst() => owner.Queue.MoveFirst(Job);

    internal void Refresh() => OnPropertyChanged(string.Empty);
}
