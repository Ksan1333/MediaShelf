using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Platform;
using MediaShelf.Recovery;
using MediaShelf.Recovery.Cloning;

namespace MediaShelf.App.ViewModels;

/// <summary>複製の今の様子。</summary>
public enum CloneStage
{
    None,
    Running,
    /// <summary>「休む」を押した（続きから写せる）。</summary>
    Resting,
    Finished,
    /// <summary>ディスクが外れた・書き出し先がいっぱいになったなどで止まった。</summary>
    Failed,
}

// ---- 複製する（.img に写す。docs/design/data-recovery.md の R1） ----
public sealed partial class RecoveryViewModel
{
    private const int MapCells = 120;

    private CancellationTokenSource? _cloning;
    private string? _cloneImage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloning), nameof(HasClone), nameof(CanCloseDisk), nameof(CloneRestLabel), nameof(CanRestClone), nameof(CanOpenClone))]
    public partial CloneStage CloneStage { get; private set; }

    public bool IsCloning => CloneStage == CloneStage.Running;

    public bool HasClone => CloneStage != CloneStage.None;

    [ObservableProperty]
    public partial string CloneTitle { get; private set; } = "";

    [ObservableProperty]
    public partial string CloneDetail { get; private set; } = "";

    /// <summary>ディスクの先頭から終わりまでを、同じ幅の枠に分けた様子。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<CloneState> CloneCells { get; private set; } = [];

    public string CloneRestLabel => IsCloning ? "休む" : "続ける";

    public bool CanRestClone => CloneStage is CloneStage.Running or CloneStage.Resting or CloneStage.Failed;

    public bool CanOpenClone => CloneStage == CloneStage.Finished;

    private bool CanClone => IsOpened && _disk is not null && !IsCloning;

    private string CloneNote =>
        IsCloning ? "複製しています" : !IsOpened ? "先にディスクを開いてください" : _disk is null ? "これはもう複製です" : "先に別のディスクへ丸ごと写す";

    /// <summary>今の複製が終わるまで（テスト・描画用）。</summary>
    internal Task Cloning { get; private set; } = Task.CompletedTask;

    private Task StartCloneAsync()
    {
        if (IsExporting || IsSearching)
        {
            host.Say(IsExporting ? "取り出している間は複製できません" : "調べている間は複製できません");
            return Task.CompletedTask;
        }
        return host.Dialogs.PickFolder("複製（.img）を置くフォルダーを選ぶ（救出するディスクとは別のディスク）") is { } folder ? CloneToAsync(folder) : Task.CompletedTask;
    }

    internal async Task CloneToAsync(string folder)
    {
        if (!CanClone || _opened is not { } opened || _disk is not { } disk)
            return;
        var parent = Path.GetFileName(folder.TrimEnd('\\')) == "救出" ? folder : Path.Combine(folder, "救出");
        var (refused, image, started, free) = await Task.Run(() =>
        {
            var image = CloneImageIn(parent, SalvageName(disk), opened.Length);
            return (RecoverySafety.RefuseDestination([disk.Number], gateway.DisksOf(folder)), image, File.Exists(image), gateway.FreeSpace(folder));
        });
        // 続きから写すときは、場所をもう取ってある
        if (refused is null && free is { } left && left < opened.Length && !started)
            refused = $"書き出し先の空きが {WorkRow.FormatSize(opened.Length - left)} 足りません（複製には、ディスクと同じ {WorkRow.FormatSize(opened.Length)} が要ります）";
        if (refused is not null)
        {
            host.Say(refused);
            return;
        }
        _cloneImage = image;
        Cloning = RunCloneAsync(); // 終わるまで待たない（待つと、その間カードと「休む」が押せない）
    }

    private static string SalvageName(PhysicalDisk disk) => MediaShelf.Recovery.Salvage.SalvageNames.Safe(disk.Model.Length > 0 ? disk.Model : $"ディスク {disk.Number}");

    /// <summary>「救出\ディスクの名前.img」。同じ大きさの途中の複製があれば、それを続ける。関係のない同じ名前のファイルがあれば、番号を付ける。</summary>
    internal static string CloneImageIn(string parent, string name, long length, int from = 1)
    {
        for (var i = from; ; i++)
        {
            var image = Path.Combine(parent, i == 1 ? name + ".img" : $"{name}_{i}.img");
            if (!File.Exists(image) || (new FileInfo(image).Length == length && CloneMap.Load(DiskCloner.MapPathOf(image), length) is not null))
                return image;
        }
    }

    private async Task RunCloneAsync()
    {
        if (_opened is not { } opened || _disk is not { } disk || _source is not { } source || _administrator is not { } session || _cloneImage is null)
            return;
        using var stop = _cloning = new CancellationTokenSource();
        var title = _shown.Title;
        CloneStage = CloneStage.Running;
        (CloneTitle, CloneDetail) = ("複製を始めています…", $"書き出し先 {_cloneImage}");
        RaiseOpened();
        var activity = host.Begin($"「{title}」を複製しています", new RelayCommand(StopClone));
        var name = SalvageName(disk);
        DiskCloner? cloner = null;
        try
        {
            // 選んだあとにディスクをつなぎ替えて番号が変わっていないか、読む側でも確かめる
            if (await session.RefuseDestinationAsync(source, Path.GetPathRoot(_cloneImage)!, stop.Token) is { } refused)
                throw new IOException(refused);
            var result = await Task.Run(() =>
            {
                using var awake = new StayAwake();
                using var raw = session.RawOf(opened);
                Directory.CreateDirectory(Path.GetDirectoryName(_cloneImage)!);
                var number = 1;
                while (true)
                {
                    cloner = new DiskCloner(raw, _cloneImage!);
                    try
                    {
                        return cloner.Run(new(), new CloneWatch(cloner, Show), stop.Token);
                    }
                    catch (OtherDiskException)
                    {
                        // 同じ型番の別のディスクの複製だった: 混ぜずに、別の名前で写す
                        _cloneImage = CloneImageIn(Path.GetDirectoryName(_cloneImage)!, name, opened.Length, ++number);
                    }
                }
            });
            CloneStage = CloneStage.Finished;
            CloneTitle = "複製しました";
            CloneDetail = $"{WorkRow.FormatSize(result.Done)} を {_cloneImage} に写しました" + (result.Unreadable > 0 ? $"。読めなかった {WorkRow.FormatSize(result.Unreadable)} は 0 で埋めてあります" : "");
            host.Say($"「{title}」を複製しました");
        }
        catch (OperationCanceledException)
        {
            if (CloneStage == CloneStage.Running)
                CloneStage = CloneStage.None; // 止めた
            else
                CloneTitle = "休んでいます";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RecoveryHelperException)
        {
            CloneStage = CloneStage.Failed;
            (CloneTitle, CloneDetail) = ("複製が途中で止まりました", $"{ex.Message}。写した分は残っていて、続きから写せます");
            host.Say($"「{title}」の複製が止まりました: {ex.Message}");
        }
        finally
        {
            _cloning = null;
            if (cloner?.Map is { } map)
                CloneCells = map.Cells(MapCells);
            host.End(activity);
            RaiseOpened();
        }

        void Show(CloneReport r)
        {
            if (!IsCloning || stop.IsCancellationRequested)
                return;
            var percent = r.Progress.Total == 0 ? 100 : (r.Progress.Done + r.Progress.Unreadable) * 100.0 / r.Progress.Total;
            CloneCells = r.Cells;
            CloneTitle = $"{(r.Progress.Pass == 1 ? "複製しています" : "読めなかった所を読み直しています")}　{Math.Floor(percent):0}%";
            CloneDetail = $"{WorkRow.FormatSize(r.Progress.Done)} / {WorkRow.FormatSize(r.Progress.Total)}{r.Pace}{(r.Progress.Unreadable > 0 ? $"・読めない {WorkRow.FormatSize(r.Progress.Unreadable)}" : "")}・書き出し先 {_cloneImage}";
            activity.Text = $"「{title}」を複製しています（{Math.Floor(percent):0}%）";
            activity.Detail = CloneDetail;
            activity.Percent = percent;
        }
    }

    /// <summary>「休む」と「続ける」。休むとディスクを読むのをやめ、続けると残りから写す。</summary>
    [RelayCommand]
    internal async Task RestCloneAsync()
    {
        if (IsCloning)
        {
            CloneStage = CloneStage.Resting;
            CloneTitle = "きりのよい所まで写しています…";
            _cloning?.Cancel();
            await Cloning;
        }
        else if (CanRestClone)
        {
            await Cloning; // 休む前の分を書き終えてから
            Cloning = RunCloneAsync();
        }
    }

    /// <summary>止める（写した分と地図は残り、次に同じ場所を選ぶと続きから写す）。</summary>
    [RelayCommand]
    internal void StopClone()
    {
        if (_cloning is { } cloning)
        {
            cloning.Cancel();
            if (CloneStage == CloneStage.Resting)
                CloneStage = CloneStage.None;
            host.Say("複製を止めました。次に同じフォルダーを選ぶと、続きから写します");
        }
        else
        {
            CloneStage = CloneStage.None;
        }
    }

    /// <summary>写し終えた複製を開く（元のディスクは閉じて、複製のほうから取り出す）。</summary>
    [RelayCommand]
    internal async Task OpenCloneAsync()
    {
        if (CanOpenClone && _cloneImage is { } image)
            await OpenImageAsync(image);
    }

    /// <summary>画面の見本（--render-snapshot）。写している途中の形を置く。</summary>
    internal void PoseClone(CloneMap map, string image)
    {
        (CloneStage, CloneCells) = (CloneStage.Running, map.Cells(MapCells));
        var (done, unreadable) = (map.BytesOf(CloneState.Done), map.BytesOf(CloneState.Skipped) + map.BytesOf(CloneState.Bad));
        CloneTitle = $"複製しています　{(done + unreadable) * 100 / map.Length}%";
        CloneDetail = $"{WorkRow.FormatSize(done)} / {WorkRow.FormatSize(map.Length)}・112 MB/秒・残り 約 26 分・読めない {WorkRow.FormatSize(unreadable)}・書き出し先 {image}";
        RaiseOpened();
    }

    private void ForgetClone()
    {
        _cloning?.Cancel();
        (CloneStage, CloneCells) = (CloneStage.None, []);
    }

    /// <summary>写している間の知らせ 1 回分。</summary>
    private sealed record CloneReport(CloneProgress Progress, IReadOnlyList<CloneState> Cells, string Pace);

    /// <summary>地図は写すスレッドが書き替えるので、同じスレッドで、0.5 秒ごとに写しを取ってから画面へ渡す。</summary>
    private sealed class CloneWatch(DiskCloner cloner, Action<CloneReport> show) : IProgress<CloneProgress>
    {
        private readonly ThrottledProgress<CloneReport> _show = new(show);
        private readonly Queue<(TimeSpan At, long Done)> _recent = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TimeSpan _next;

        public void Report(CloneProgress value)
        {
            var now = _clock.Elapsed;
            if (now < _next)
                return;
            _next = now + TimeSpan.FromMilliseconds(500);
            _recent.Enqueue((now, value.Done));
            while (_recent.Count > 2 && now - _recent.Peek().At > TimeSpan.FromSeconds(20))
                _recent.Dequeue();
            var (at, done) = _recent.Peek();
            var pace = "";
            if (value.Pass == 1 && (now - at).TotalSeconds >= 3 && value.Done > done)
            {
                var speed = (value.Done - done) / (now - at).TotalSeconds;
                pace = $"・{WorkRow.FormatSize((long)speed)}/秒・残り {ShellViewModel.FormatRemaining(TimeSpan.FromSeconds((value.Total - value.Done - value.Unreadable) / speed))}";
            }
            _show.Report(new(value, cloner.Map!.Cells(MapCells), pace));
        }
    }
}
