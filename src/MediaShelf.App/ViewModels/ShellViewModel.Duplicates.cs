using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>重複の組の 1 ファイル（カード）。チェックすると「ごみ箱へ移す」に入る。</summary>
public sealed partial class DuplicateFileRow : ObservableObject
{
    private readonly Func<DuplicateFileRow, bool, bool> _canCheck;
    private readonly Action _checkedChanged;
    private readonly Action<DuplicateFileRow> _requestThumbnail;
    private bool _thumbnailRequested;

    public DuplicateFileRow(DuplicateFile file, DuplicateGroupRow group, Func<DuplicateFileRow, bool, bool> canCheck, Action checkedChanged,
        Action<DuplicateFileRow> requestThumbnail)
    {
        File = file;
        _checkedChanged = checkedChanged;
        Group = group;
        _canCheck = canCheck;
        _requestThumbnail = requestThumbnail;
        var directory = Path.GetDirectoryName(file.RelativePath) ?? "";
        FolderText = directory.Length == 0 ? file.BaseName : file.BaseName + "\\" + directory;
        FolderKey = (Path.GetDirectoryName(file.FullPath) ?? "").ToUpperInvariant();
        DateText = long.TryParse(file.Stamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            ? new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture)
            : "";
        Category = FileClassifier.Classify(Name);
    }

    public DuplicateFile File { get; }

    public DuplicateGroupRow Group { get; }

    public string Name => Path.GetFileName(File.FullPath);

    /// <summary>探したフォルダーの名前から見たフォルダー（「03.5_X\100ANDRO」）。</summary>
    public string FolderText { get; }

    /// <summary>同じフォルダーかを見る鍵（「このフォルダーの重複をすべて選ぶ」）。</summary>
    public string FolderKey { get; }

    public string DateText { get; }

    public FileCategory Category { get; }

    public bool IsKept => File.IsKept;

    /// <summary>サムネイルが作れないときの文字（種類）。</summary>
    public string KindText => Category switch
    {
        FileCategory.Image => "画像",
        FileCategory.Video => "動画",
        FileCategory.Audio => "音声",
        FileCategory.Archive => "ZIP",
        FileCategory.Pdf => "PDF",
        _ => Path.GetExtension(Name).TrimStart('.').ToUpperInvariant(),
    };

    private bool _isChecked;

    /// <summary>ごみ箱へ移すものに選んだか。組の全部・保管フォルダーのファイルは選べない（選ぼうとしても戻す）。</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (value == _isChecked)
                return;
            if (!_canCheck(this, value))
            {
                OnPropertyChanged(); // チェックボックスを元に戻す
                return;
            }
            _isChecked = value;
            OnPropertyChanged();
            _checkedChanged();
        }
    }

    /// <summary>まとめて選ぶ・外すとき（確かめは呼ぶ側で済ませる）。</summary>
    internal void SetChecked(bool value)
    {
        if (value == _isChecked)
            return;
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    private BitmapSource? _thumbnail;

    /// <summary>初めて読まれたときに作り始める（今のページのカードだけ）。</summary>
    public BitmapSource? Thumbnail
    {
        get
        {
            if (!_thumbnailRequested)
            {
                _thumbnailRequested = true;
                _requestThumbnail(this);
            }
            return _thumbnail;
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    internal void SetThumbnail(BitmapSource? image)
    {
        _thumbnail = image;
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnail));
    }
}

/// <summary>重複の画面の種類の絞り込みの 1 つ。</summary>
/// <summary>探すフォルダーのチップ。Text は画面に出す表記（画面書き出しでは架空のドライブに差し替える）。</summary>
public sealed record DuplicateFolderChip(string Path, string Text);

public sealed record DuplicateKindOption(string Label, bool IsSelected, int Count)
{
    public string Text => $"{Label} {Count:N0}";
}

/// <summary>中身がまったく同じファイルの組（1 段）。</summary>
public sealed class DuplicateGroupRow
{
    public DuplicateGroupRow(DuplicateSet set) => Set = set;

    public DuplicateSet Set { get; }

    public ObservableCollection<DuplicateFileRow> Files { get; } = [];

    /// <summary>
    /// 組の見本（最初のファイル）。中身が同じなのでサムネイルは組に 1 つだけ出す
    /// （2026-11-10 ユーザー指摘「重複ファイルは一つの要素で幅を取りすぎ」: ファイルごとのカードをやめ、1 行ずつにした）。
    /// </summary>
    public DuplicateFileRow? Cover => Files.Count == 0 ? null : Files[0];

    public string HeaderText =>
        $"{Files.Count:N0} 件 ・ 1 件 {MoveExecutor.FormatBytes(Set.Size)} ・ 1 件だけ残すと {MoveExecutor.FormatBytes(Set.Size * (Files.Count - 1))} 空く";

    /// <summary>絞り込みの種類（組のファイルは中身が同じなので、最初のファイルで決める）。</summary>
    public string KindLabel => Files.Count == 0 ? "そのほか" : ShellViewModel.DuplicateKindOf(Files[0].Category);
}

/// <summary>
/// 重複ファイルの画面（v1.12.0。2026-11-10 ユーザー希望「重複ファイルがないか探して一覧に出す機能が欲しい。作ってもらった html みたいな UI で、
/// その UI 上で削除することができるようにしたい」）。組ごとにカードを横に並べ、チェックしたものを確認のあとでごみ箱へ移す。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>1 ページに出す組の数（サムネイルを作るのは今のページだけ）。</summary>
    public const int DuplicatePageSize = 30;

    public static readonly IReadOnlyList<string> DuplicateKinds = ["すべて", "画像", "動画", "音声", "そのほか"];

    public bool IsDuplicatesPage => SelectedNav?.IsDuplicates == true;

    private DuplicateScan? _duplicateScan;
    private readonly List<DuplicateGroupRow> _duplicateRows = [];
    private List<DuplicateGroupRow> _duplicateShown = [];
    private int _duplicatePage;
    private CancellationTokenSource? _duplicateCancel;

    /// <summary>
    /// 重複を探すフォルダー（2026-11-10 ユーザー希望「任意のフォルダだけを選んで探すようにしてほしい」）。
    /// ライブラリに登録していないフォルダーでもよい。設定に覚える。
    /// </summary>
    private readonly List<string> _duplicateFolders = [];

    /// <summary>探すフォルダー（画面のチップ）。</summary>
    public IReadOnlyList<DuplicateFolderChip> DuplicateFolders =>
        [.. _duplicateFolders.Select(f => new DuplicateFolderChip(f, DuplicateFolderDisplay?.Invoke(f) ?? f))];

    /// <summary>画面書き出し用: チップの表記を差し替える（利用者のフォルダー名を画像に写さない）。</summary>
    internal Func<string, string>? DuplicateFolderDisplay { get; set; }

    public bool HasDuplicateFolders => _duplicateFolders.Count > 0;

    public bool CanFindDuplicates => _duplicateFolders.Count > 0 && CanChangeDuplicateFolders;

    /// <summary>探している・移している間はフォルダーを変えられない。</summary>
    public bool CanChangeDuplicateFolders => !IsFindingDuplicates && !IsRecyclingDuplicates;

    [RelayCommand]
    private void AddDuplicateFolder()
    {
        if (IsFindingDuplicates || IsRecyclingDuplicates || _dialogs.PickFolder("重複を探すフォルダー") is not { } path)
            return;
        AddDuplicateFolderPath(path);
    }

    /// <summary>探すフォルダーを足す（テスト・画面書き出し用にも使う）。同じフォルダーは足さない。</summary>
    public void AddDuplicateFolderPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (_duplicateFolders.Any(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)))
            return;
        _duplicateFolders.Add(full);
        OnDuplicateFoldersChanged();
    }

    [RelayCommand]
    private void RemoveDuplicateFolder(string? path)
    {
        if (path is null || IsFindingDuplicates || IsRecyclingDuplicates)
            return;
        if (_duplicateFolders.RemoveAll(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) > 0)
            OnDuplicateFoldersChanged();
    }

    /// <summary>フォルダーを変えたら前の結果は消す（別の範囲の結果を残すと紛らわしいので）。</summary>
    private void OnDuplicateFoldersChanged()
    {
        _duplicateScan = null;
        _duplicateRows.Clear();
        _duplicatePage = 0;
        OnPropertyChanged(nameof(DuplicateFolders));
        OnPropertyChanged(nameof(HasDuplicateFolders));
        ShowDuplicates();
        SaveSettings();
    }

    /// <summary>今のページの組。</summary>
    public ObservableCollection<DuplicateGroupRow> DuplicateGroups { get; } = [];

    [ObservableProperty]
    public partial bool IsFindingDuplicates { get; private set; }

    [ObservableProperty]
    public partial string DuplicateProgressText { get; private set; } = "";

    [ObservableProperty]
    public partial double DuplicateProgressPercent { get; private set; }

    [ObservableProperty]
    public partial bool IsDuplicateProgressIndeterminate { get; private set; }

    [ObservableProperty]
    public partial string DuplicateProgressCurrent { get; private set; } = "";

    /// <summary>進み具合の 2 行目（件数・大きさ・残り時間）。</summary>
    [ObservableProperty]
    public partial string DuplicateProgressDetail { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsRecyclingDuplicates { get; private set; }

    [ObservableProperty]
    public partial string DuplicateKind { get; set; } = "すべて";

    partial void OnDuplicateKindChanged(string value)
    {
        _duplicatePage = 0;
        ShowDuplicates();
    }

    /// <summary>種類の絞り込みのボタン（数つき。0 組の種類は出さない。「すべて」は常に出す）。</summary>
    public IReadOnlyList<DuplicateKindOption> DuplicateKindOptions => DuplicateKinds
        .Select(k => new DuplicateKindOption(k, k == DuplicateKind, k == "すべて" ? _duplicateRows.Count : _duplicateRows.Count(g => g.KindLabel == k)))
        .Where(o => o.Label == "すべて" || o.Count > 0 || o.IsSelected)
        .ToList();

    [RelayCommand]
    private void SetDuplicateKind(string? kind)
    {
        if (kind is not null && DuplicateKinds.Contains(kind))
            DuplicateKind = kind;
    }

    public bool HasDuplicateResult => _duplicateScan is not null;

    public bool HasDuplicateGroups => _duplicateShown.Count > 0;

    /// <summary>探したが、今の絞り込みでは 1 組もない。</summary>
    public bool IsDuplicateEmpty => _duplicateScan is not null && !IsFindingDuplicates && _duplicateShown.Count == 0;

    public string DuplicateFindButtonText => _duplicateScan is null ? "重複を探す" : "探し直す";

    /// <summary>上のカードの見出し。</summary>
    public string DuplicateTitle
    {
        get
        {
            if (IsFindingDuplicates)
                return "重複を探しています…";
            if (_duplicateScan is not { } scan)
                return "重複ファイルを探す";
            if (scan.Cancelled)
                return "探すのを中止しました";
            if (_duplicateRows.Count == 0)
                return "重複はありません";
            var files = _duplicateRows.Sum(g => g.Files.Count);
            return $"重複 {_duplicateRows.Count:N0} 組（{files:N0} 件）";
        }
    }

    /// <summary>上のカードの説明。</summary>
    public string DuplicateDetail
    {
        get
        {
            if (IsFindingDuplicates)
                return "大きさが同じファイルだけを読み比べます。中止しても、読んだ分は覚えておき次は続きから探します。";
            if (_duplicateScan is not { } scan)
                return _duplicateFolders.Count == 0
                    ? "「＋ フォルダーを足す…」で探すフォルダーを選んでください。2 つ以上選ぶと、フォルダーをまたいだ重複も探します。ファイルは読むだけで、探すときは何も変えません。"
                    : "選んだフォルダーの中から、中身がまったく同じファイルを探します。ファイルは読むだけで、探すときは何も変えません。";
            if (scan.Cancelled)
                return "読んだ分は覚えたので、次は続きから探します。";
            var parts = new List<string>();
            if (_duplicateRows.Count > 0)
                parts.Add($"1 件ずつ残すと {MoveExecutor.FormatBytes(_duplicateRows.Sum(g => g.Set.Size * (g.Files.Count - 1)))} 空きます。ごみ箱へ移すものをチェックしてください（右クリックでまとめて選べます）");
            else
                parts.Add($"ファイル {scan.Files:N0} 件を比べ、中身が同じものはありませんでした");
            if (scan.Unreadable.Count > 0)
                parts.Add($"読めなかったファイル {scan.Unreadable.Count:N0} 件は比べていません");
            if (scan.MissingFolders.Count > 0)
                parts.Add($"見つからないフォルダー {scan.MissingFolders.Count:N0} 件は探していません（{scan.MissingFolders[0]}）");
            return string.Join("。", parts) + "。";
        }
    }

    public string DuplicatePageText
    {
        get
        {
            var pages = Math.Max(1, (int)Math.Ceiling(_duplicateShown.Count / (double)DuplicatePageSize));
            return $"{_duplicatePage + 1} / {pages} ページ（{_duplicateShown.Count:N0} 組）";
        }
    }

    public bool CanPrevDuplicatePage => _duplicatePage > 0;

    public bool CanNextDuplicatePage => (_duplicatePage + 1) * DuplicatePageSize < _duplicateShown.Count;

    private IEnumerable<DuplicateFileRow> CheckedDuplicates => _duplicateRows.SelectMany(g => g.Files).Where(f => f.IsChecked);

    public bool HasDuplicateSelection => CheckedDuplicates.Any();

    public string DuplicateSelectionText
    {
        get
        {
            var selected = CheckedDuplicates.ToList();
            return selected.Count == 0
                ? "ごみ箱へ移すファイルを選んでください"
                : $"選んだ {selected.Count:N0} 件（{MoveExecutor.FormatBytes(selected.Sum(f => f.File.Size))}）";
        }
    }

    public string DuplicateRecycleButtonText
    {
        get
        {
            var count = CheckedDuplicates.Count();
            return count == 0 ? "ごみ箱へ移す…" : $"{count:N0} 件をごみ箱へ移す…";
        }
    }

    internal static string DuplicateKindOf(FileCategory category) => category switch
    {
        FileCategory.Image => "画像",
        FileCategory.Video => "動画",
        FileCategory.Audio => "音声",
        _ => "そのほか",
    };

    [RelayCommand]
    private async Task FindDuplicatesAsync()
    {
        if (IsFindingDuplicates || IsRecyclingDuplicates)
            return;
        if (_duplicateFolders.Count == 0)
        {
            StatusText = "探すフォルダーを足してください";
            return;
        }
        var folders = _duplicateFolders.ToList();
        var cancel = new CancellationTokenSource();
        _duplicateCancel = cancel;
        IsFindingDuplicates = true;
        IsDuplicateProgressIndeterminate = true;
        DuplicateProgressText = $"手順 1 / {DuplicateProgress.Steps}　ファイルを数える";
        DuplicateProgressDetail = "";
        DuplicateProgressCurrent = "";
        _duplicateStepStart = null;
        DuplicateProgressPercent = 0;
        RaiseDuplicateState();
        var activity = BeginActivity("重複を探しています…", CancelDuplicatesCommand);
        try
        {
            var progress = new ThrottledProgress<DuplicateProgress>(p =>
            {
                ShowDuplicateProgress(p);
                // 右下のパネル: 手順・割合・件数と残り時間（重複の画面と同じ内容）
                activity.Text = $"重複を探しています（手順 {p.Step} / {DuplicateProgress.Steps} {p.Phase}）";
                activity.Percent = p.TotalFiles == 0 ? null : Percent(p);
                activity.Detail = DuplicateProgressDetail;
            });
            var scan = await Task.Run(() => _library.FindDuplicates(folders, progress, cancel.Token));
            ApplyDuplicateScan(scan);
            StatusText = scan.Cancelled ? "重複を探すのを中止しました（次は続きから探します）" : DuplicateTitle;
        }
        finally
        {
            EndActivity(activity);
            IsFindingDuplicates = false;
            _duplicateCancel = null;
            cancel.Dispose();
            RaiseDuplicateState();
        }
    }

    /// <summary>テスト・画面書き出し用: その場で探す。</summary>
    public void FindDuplicates()
    {
        ApplyDuplicateScan(_library.FindDuplicates(_duplicateFolders));
        RaiseDuplicateState();
    }

    [RelayCommand]
    private void CancelDuplicates() => _duplicateCancel?.Cancel();

    private static double Percent(DuplicateProgress p) =>
        p.TotalBytes > 0 ? 100.0 * p.DoneBytes / p.TotalBytes : p.TotalFiles > 0 ? 100.0 * p.DoneFiles / p.TotalFiles : 0;

    /// <summary>今の手順を始めた時刻と、そのときの量（残り時間の見込みに使う）。</summary>
    private (int Step, DateTime At, double Done)? _duplicateStepStart;

    /// <summary>
    /// 進み具合を出す（2026-11-10 ユーザー指摘「進捗率が分からないの不便」）。
    /// 手順の番号（1 / 3 …）と、その手順の割合を数字で出し、読む手順では残り時間の見込みも出す。数える手順は全体の数が分からないので数だけ。
    /// </summary>
    private void ShowDuplicateProgress(DuplicateProgress p) => ShowDuplicateProgress(p, DateTime.UtcNow);

    public void ShowDuplicateProgress(DuplicateProgress p, DateTime now)
    {
        var step = p.Step > 0 ? $"手順 {p.Step} / {DuplicateProgress.Steps}　" : "";
        if (p.TotalFiles == 0)
        {
            IsDuplicateProgressIndeterminate = true;
            DuplicateProgressPercent = 0;
            DuplicateProgressText = $"{step}{p.Phase}";
            DuplicateProgressDetail = p.DoneFiles > 0 ? $"{p.DoneFiles:N0} 件見つけました（数え終わるまで割合は出せません）" : "";
            DuplicateProgressCurrent = p.Current;
            return;
        }
        var percent = Percent(p);
        IsDuplicateProgressIndeterminate = false;
        DuplicateProgressPercent = percent;
        DuplicateProgressText = $"{step}{p.Phase}　{Math.Floor(percent):0}%";
        var parts = new List<string> { $"{p.DoneFiles:N0} / {p.TotalFiles:N0} 件" };
        if (p.TotalBytes > 0)
            parts.Add($"{MoveExecutor.FormatBytes(p.DoneBytes)} / {MoveExecutor.FormatBytes(p.TotalBytes)}");
        if (RemainingText(p, percent, now) is { } remaining)
            parts.Add(remaining);
        DuplicateProgressDetail = string.Join("  ・  ", parts);
        DuplicateProgressCurrent = p.Current;
    }

    /// <summary>画面書き出し用: 探している途中の画面（架空の進み具合。2 回出して残り時間まで出す）。</summary>
    public void ShowFindingForSnapshot()
    {
        IsFindingDuplicates = true;
        RaiseDuplicateState();
        var t0 = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
        ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 1_200, 4_800, 150L << 20, 600L << 20, @"E:\架空の写真\2024\IMG_0001.jpg", 2), t0);
        ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 2_400, 4_800, 300L << 20, 600L << 20, @"E:\架空の写真\2024\IMG_2400.jpg", 2), t0.AddMinutes(3));
    }

    /// <summary>残り時間の見込み（その手順を始めてから 3 秒たち、少しでも進んでから）。</summary>
    private string? RemainingText(DuplicateProgress p, double percent, DateTime now)
    {
        if (_duplicateStepStart is not { } start || start.Step != p.Step)
        {
            _duplicateStepStart = (p.Step, now, percent);
            return null;
        }
        var elapsed = now - start.At;
        var progressed = percent - start.Done;
        if (elapsed < TimeSpan.FromSeconds(3) || progressed <= 0)
            return "残り時間を計っています";
        var left = TimeSpan.FromSeconds(elapsed.TotalSeconds * (100 - percent) / progressed);
        return "残り " + FormatRemaining(left);
    }

    public static string FormatRemaining(TimeSpan left) => left.TotalSeconds switch
    {
        < 60 => "1 分以内",
        < 3600 => $"約 {Math.Ceiling(left.TotalMinutes):0} 分",
        _ => $"約 {(int)left.TotalHours} 時間 {left.Minutes} 分",
    };

    private void ApplyDuplicateScan(DuplicateScan scan)
    {
        _duplicateScan = scan;
        _duplicateRows.Clear();
        foreach (var set in scan.Sets)
        {
            var group = new DuplicateGroupRow(set);
            foreach (var file in set.Files)
                group.Files.Add(new DuplicateFileRow(file, group, CanCheckDuplicate, RaiseDuplicateSelection, RequestDuplicateThumbnail));
            _duplicateRows.Add(group);
        }
        _duplicatePage = 0;
        ShowDuplicates();
    }

    /// <summary>絞り込みとページを今の組に当てはめる。</summary>
    private void ShowDuplicates()
    {
        _duplicateShown = DuplicateKind == "すべて" ? [.. _duplicateRows] : [.. _duplicateRows.Where(g => g.KindLabel == DuplicateKind)];
        var pages = Math.Max(1, (int)Math.Ceiling(_duplicateShown.Count / (double)DuplicatePageSize));
        _duplicatePage = Math.Clamp(_duplicatePage, 0, pages - 1);
        DuplicateGroups.Clear();
        foreach (var group in _duplicateShown.Skip(_duplicatePage * DuplicatePageSize).Take(DuplicatePageSize))
            DuplicateGroups.Add(group);
        RaiseDuplicateState();
    }

    private void RaiseDuplicateState()
    {
        OnPropertyChanged(nameof(HasDuplicateResult));
        OnPropertyChanged(nameof(HasDuplicateGroups));
        OnPropertyChanged(nameof(IsDuplicateEmpty));
        OnPropertyChanged(nameof(DuplicateFindButtonText));
        OnPropertyChanged(nameof(DuplicateTitle));
        OnPropertyChanged(nameof(DuplicateDetail));
        OnPropertyChanged(nameof(DuplicatePageText));
        OnPropertyChanged(nameof(CanPrevDuplicatePage));
        OnPropertyChanged(nameof(CanNextDuplicatePage));
        OnPropertyChanged(nameof(DuplicateKindOptions));
        OnPropertyChanged(nameof(CanFindDuplicates));
        OnPropertyChanged(nameof(CanChangeDuplicateFolders));
        RaiseDuplicateSelection();
    }

    private void RaiseDuplicateSelection()
    {
        OnPropertyChanged(nameof(HasDuplicateSelection));
        OnPropertyChanged(nameof(DuplicateSelectionText));
        OnPropertyChanged(nameof(DuplicateRecycleButtonText));
    }

    /// <summary>チェックを付けてよいか。保管フォルダーのファイルと、組の最後の 1 件は選べない。</summary>
    private bool CanCheckDuplicate(DuplicateFileRow row, bool value)
    {
        if (value && row.IsKept)
        {
            StatusText = "保管フォルダーのファイルはごみ箱へ移しません";
            return false;
        }
        if (value && row.Group.Files.All(f => f == row || f.IsChecked))
        {
            StatusText = "組の全部は選べません。1 件は残してください";
            return false;
        }
        return true;
    }

    [RelayCommand]
    private void PrevDuplicatePage()
    {
        if (!CanPrevDuplicatePage)
            return;
        _duplicatePage--;
        ShowDuplicates();
    }

    [RelayCommand]
    private void NextDuplicatePage()
    {
        if (!CanNextDuplicatePage)
            return;
        _duplicatePage++;
        ShowDuplicates();
    }

    /// <summary>右クリック「これだけ残す」: 組のほかのファイルを選ぶ（保管フォルダーのものは選ばない）。</summary>
    [RelayCommand]
    private void KeepOnlyDuplicate(DuplicateFileRow? row)
    {
        if (row is null)
            return;
        foreach (var file in row.Group.Files)
            file.SetChecked(file != row && !file.IsKept);
        RaiseDuplicateSelection();
    }

    /// <summary>
    /// 右クリック「このフォルダーの重複をすべて選ぶ」: すべての組から、このフォルダーにあるファイルを選ぶ。
    /// 組のファイルが全部このフォルダーにあるときは、その組は選ばない（どれを残すか決められないため）。
    /// </summary>
    [RelayCommand]
    private void SelectDuplicateFolder(DuplicateFileRow? row)
    {
        if (row is null)
            return;
        int selected = 0, skipped = 0;
        foreach (var group in _duplicateRows)
        {
            var inFolder = group.Files.Where(f => f.FolderKey == row.FolderKey && !f.IsKept).ToList();
            if (inFolder.Count == 0)
                continue;
            if (group.Files.All(f => inFolder.Contains(f) || f.IsChecked))
            {
                skipped++;
                continue;
            }
            foreach (var file in inFolder.Where(f => !f.IsChecked))
            {
                file.SetChecked(true);
                selected++;
            }
        }
        StatusText = $"「{row.FolderText}」の重複を {selected:N0} 件選びました"
            + (skipped > 0 ? $"（組のファイルが全部このフォルダーにある {skipped:N0} 組は選んでいません）" : "");
        RaiseDuplicateSelection();
    }

    /// <summary>右クリック「このフォルダーの選択を外す」。</summary>
    [RelayCommand]
    private void UnselectDuplicateFolder(DuplicateFileRow? row)
    {
        if (row is null)
            return;
        foreach (var file in _duplicateRows.SelectMany(g => g.Files).Where(f => f.FolderKey == row.FolderKey))
            file.SetChecked(false);
        RaiseDuplicateSelection();
    }

    [RelayCommand]
    private void ClearDuplicateSelection()
    {
        foreach (var file in _duplicateRows.SelectMany(g => g.Files))
            file.SetChecked(false);
        RaiseDuplicateSelection();
    }

    /// <summary>
    /// 重複の行を押したとき（チェックボックスの外。2026-11-10 ユーザー希望「どこをタップしても選択されるようにしたい」）。
    /// 1 回目でチェックを切り替え、ダブルクリックの 2 回目は切り替えを戻して開く（開くだけでチェックが変わらないように）。
    /// </summary>
    public void ClickDuplicateRow(DuplicateFileRow row, int clickCount)
    {
        if (clickCount == 1)
            row.IsChecked = !row.IsChecked;
        else if (clickCount == 2)
        {
            row.IsChecked = !row.IsChecked;
            OpenDuplicateFile(row);
        }
    }

    [RelayCommand]
    private void OpenDuplicateFile(DuplicateFileRow? row)
    {
        if (row is null)
            return;
        StatusText = _opener.Open(row.File.FullPath) switch
        {
            OpenResult.Opened => $"「{row.Name}」を開きました",
            OpenResult.NotFound => $"見つかりません: {row.File.FullPath}",
            _ => $"開けませんでした: {row.File.FullPath}",
        };
    }

    [RelayCommand]
    private void RevealDuplicateFile(DuplicateFileRow? row)
    {
        if (row is null)
            return;
        StatusText = _opener.Reveal(row.File.FullPath) switch
        {
            OpenResult.Opened => $"「{row.Name}」の場所を開きました",
            OpenResult.NotFound => $"見つかりません: {row.File.FullPath}",
            _ => $"場所を開けませんでした: {row.File.FullPath}",
        };
    }

    /// <summary>「N 件をごみ箱へ移す…」: 確認のあとで、残すファイルと読み比べてから 1 件ずつごみ箱へ移す。</summary>
    [RelayCommand]
    private async Task RecycleDuplicatesAsync()
    {
        if (IsFindingDuplicates || IsRecyclingDuplicates)
            return;
        var removals = _duplicateRows
            .SelectMany(g => g.Files.Where(f => f.IsChecked && !f.IsKept)
                .Select(f => new DuplicateRemoval(f.File, g.Files.Where(k => !k.IsChecked).Select(k => k.File).ToList())))
            .Where(r => r.Keep.Count > 0)
            .ToList();
        if (removals.Count == 0)
        {
            StatusText = "ごみ箱へ移すファイルを選んでください";
            return;
        }
        var details = removals.Take(40).Select(r => $"－ {r.File.FullPath}").ToList();
        if (removals.Count > 40)
            details.Add($"ほか {removals.Count - 40:N0} 件");
        if (!_dialogs.Confirm("重複ファイルをごみ箱へ移す",
                $"選んだ {removals.Count:N0} 件（{MoveExecutor.FormatBytes(removals.Sum(r => r.File.Size))}）を、それぞれのドライブのごみ箱へ移します。"
                + "移す直前に残すファイルと中身を読み比べ、同じと確かめられたものだけを移します。ごみ箱から戻せます。",
                details, "ごみ箱へ移す"))
            return;

        IsRecyclingDuplicates = true;
        var activity = BeginActivity("重複ファイルをごみ箱へ移しています…");
        DuplicateRecycleResult result;
        try
        {
            var progress = new ThrottledProgress<(int Done, int Total, string Current)>(p =>
            {
                activity.Text = $"重複ファイルをごみ箱へ移しています（{p.Done:N0} / {p.Total:N0} 件）";
                activity.Detail = p.Current;
                activity.Percent = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
            });
            result = await Task.Run(() => _library.RecycleDuplicates(removals, progress));
        }
        finally
        {
            EndActivity(activity);
            IsRecyclingDuplicates = false;
        }
        ApplyRecycleResult(result);
        if (result.Recycled.Count > 0)
            await ReloadAsync(); // 作品の一覧からも除く（ファイルが減った作品も読み直す）
    }

    private void ApplyRecycleResult(DuplicateRecycleResult result)
    {
        var gone = result.Recycled.Select(f => f.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in _duplicateRows.ToList())
        {
            foreach (var file in group.Files.Where(f => gone.Contains(f.File.FullPath)).ToList())
                group.Files.Remove(file);
            if (group.Files.Count < 2)
            {
                foreach (var file in group.Files)
                    file.SetChecked(false);
                _duplicateRows.Remove(group);
            }
        }
        ShowDuplicates();
        var text = $"ごみ箱へ移しました: {result.Recycled.Count:N0} 件（{MoveExecutor.FormatBytes(result.Recycled.Sum(f => f.Size))}）";
        if (result.Failed.Count > 0)
            text += $"。移さなかったもの {result.Failed.Count:N0} 件（{result.Failed[0].Reason}: {result.Failed[0].File.FullPath}）";
        if (result.Cancelled)
            text += "。途中でやめました";
        if (result.DatabaseError is { } error)
            text += "。" + error;
        StatusText = text;
    }


    private void RequestDuplicateThumbnail(DuplicateFileRow row)
    {
        if (_thumbnails is null)
            return;
        _ = LoadDuplicateThumbnailAsync(row);
    }

    private async Task LoadDuplicateThumbnailAsync(DuplicateFileRow row)
    {
        await _thumbnailGate.WaitAsync();
        try
        {
            var image = await Task.Run(() => _thumbnails!.LoadFile(row.File.FullPath, row.File.Stamp));
            row.SetThumbnail(image);
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    /// <summary>画面書き出し用: 今のページのサムネイルをその場で作る。</summary>
    public void LoadDuplicateThumbnails()
    {
        if (_thumbnails is null)
            return;
        foreach (var file in DuplicateGroups.Select(g => g.Cover).OfType<DuplicateFileRow>())
            file.SetThumbnail(_thumbnails.LoadFile(file.File.FullPath, file.File.Stamp));
    }
}

/// <summary>進み具合を、UI スレッドへ 0.1 秒に 1 回だけ渡す（ファイルごとに渡すと画面が詰まる）。終わったときの表示は呼ぶ側で整える。</summary>
internal sealed class ThrottledProgress<T>(Action<T> report) : IProgress<T>
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly System.Windows.Threading.Dispatcher? _dispatcher = System.Windows.Application.Current?.Dispatcher;
    private TimeSpan _last = TimeSpan.MinValue;

    public void Report(T value)
    {
        var now = _clock.Elapsed;
        if (_last != TimeSpan.MinValue && now - _last < Interval)
            return;
        _last = now;
        if (_dispatcher is null || _dispatcher.CheckAccess())
            report(value);
        else
            _dispatcher.BeginInvoke(() => report(value));
    }
}
