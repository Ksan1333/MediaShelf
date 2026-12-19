using System.Globalization;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;
using MediaShelf.Recovery;
using MediaShelf.Recovery.Found;
using MediaShelf.Recovery.Ntfs;
using MediaShelf.Recovery.Salvage;

namespace MediaShelf.App.ViewModels;

/// <summary>一覧を並べる列。</summary>
public enum RecoveryFoundSort
{
    /// <summary>見つけた順。</summary>
    Found,
    Name,
    Date,
    Size,
    State,
}

/// <summary>調べるところ 1 つ（パーティション。読めないものは Tree が null で、形で探すときだけ使う）。</summary>
internal sealed class RecoveryTarget(int number, string title, ISalvageDisk disk, int partition, SalvageTree? tree)
{
    public int Number => number;
    public string Title => title;
    public ISalvageDisk Disk => disk;
    public int Partition => partition;
    public SalvageTree? Tree => tree;

    /// <summary>消したファイルを調べた分（「形で探す」でも、同じものを二度出さないために使う）。</summary>
    public DeletedScan Deleted { get; } = new();
}

/// <summary>見つけたもの 1 行。</summary>
public sealed partial class RecoveryFoundRow : ObservableObject
{
    internal RecoveryFoundRow(RecoveryTarget target, FoundFile file) => (Target, File) = (target, file);

    internal RecoveryTarget Target { get; }
    public FoundFile File { get; }
    public string Name => File.Name;
    public string Folder => File.Kind is SalvageKind.CarvedFree or SalvageKind.CarvedAll ? "" : File.Folder.Length > 0 ? File.Folder : "（一番上）";
    public string SizeText => File.Size > 0 || !File.IsFolder ? WorkRow.FormatSize(File.Size) : "";
    public DateTime Date => File.Kind == SalvageKind.Live ? File.DeletedUtc ?? default : File.ModifiedUtc;
    public string DateText => Format(Date);
    public string Glyph => File.IsFolder ? "\uE8B7" : Category switch { FileCategory.Image => "\uEB9F", FileCategory.Video => "\uE714", FileCategory.Audio => "\uE8D6", _ => "\uE8A5" };
    public FileCategory Category => FileClassifier.Classify(Name);

    public string StateText => File.State switch
    {
        FoundState.Good => "良い",
        FoundState.Partial => File.Kind == SalvageKind.Deleted ? "一部上書き" : "途中まで",
        _ => "中身なし",
    };

    /// <summary>中身がなければ、選べない。</summary>
    public bool CanCheck => File.State != FoundState.Lost;

    public string ToolTip => string.Join('\n', new[]
    {
        File.Path, File.Note,
        File.DeletedUtc is { } deleted ? $"消した日時: {Format(deleted)}" : "",
        File.ModifiedUtc.Year >= 1980 ? $"更新日時: {Format(File.ModifiedUtc)}" : "",
        File.State switch
        {
            FoundState.Partial when File.Kind == SalvageKind.Deleted => "中身の一部が、ほかのファイルに上書きされています。取り出すと、名前に .partial が付きます",
            FoundState.Partial => "終わりまでたどれませんでした。途中までのファイルです",
            FoundState.Lost => "中身の場所が分からないか、全部上書きされています",
            _ => "",
        },
    }.Where(t => t.Length > 0));

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    private static string Format(DateTime utc) => utc.Year < 1980 ? "" : utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>
/// データの救出の「ごみ箱」「消したファイル」「形で探す」の中。調べて見つけたものを一覧にし、選んだものを「取り出す」と同じ書き方で別のディスクへ写す。
/// 開いたディスクごとに 1 つずつ作り、閉じるまで結果を残す。
/// </summary>
public sealed partial class RecoveryFoundViewModel : ObservableObject
{
    private const int PreviewHeight = 260;
    private const long PreviewLimit = 64L << 20;
    private static readonly string[] Kinds = ["すべて", "画像", "動画", "音声", "書庫・PDF", "ほか"];
    private readonly IReadOnlyList<RecoveryTarget> _targets;
    private readonly string _disk;
    private readonly RecoveryHost _host;
    private readonly Func<string> _whyNotNow;
    private readonly List<RecoveryFoundRow> _all = [];
    private readonly Dictionary<RecoveryTarget, CarveSearch> _carving = [];
    private CancellationTokenSource? _search, _refresh, _preview;
    private bool _done, _descending;
    private RecoveryFoundSort _sort;

    internal RecoveryFoundViewModel(RecoveryStep step, string disk, bool isSolidState, IReadOnlyList<RecoveryTarget> targets, RecoveryHost host, Func<string> whyNotNow)
    {
        (Step, _disk, _targets, _host, _whyNotNow) = (step, disk, targets, host, whyNotNow);
        (_sort, _descending) = (step == RecoveryStep.Carved ? RecoveryFoundSort.Found : RecoveryFoundSort.Date, step != RecoveryStep.Carved);
        Explanation = step switch
        {
            RecoveryStep.Recycle => "ごみ箱に残っているものです（このディスクを使っていた全員の分）。元の場所へ戻すのではなく、別のディスクへ写します。",
            RecoveryStep.Deleted => "ごみ箱を空にしたものも含む、消したファイルです。上書きされたものは戻りません。「良い」は、中身の場所がまだほかに使われていない、という見込みです。",
            _ => "ファイルの先頭の形を手がかりに、画像・動画・音声・zip・PDF などを探します。名前・フォルダー・日時は戻らず、ばらばらに置かれていたものは途中までになります。",
        } + (isSolidState && step != RecoveryStep.Recycle ? " SSD は消した中身をすぐに捨てるので、ほとんど戻りません。" : "");
    }

    public RecoveryStep Step { get; }
    public string Title => RecoveryViewModel.TitleOf(Step);
    public string Explanation { get; }
    public string DateHeader => Step == RecoveryStep.Recycle ? "消した日時" : "更新日時";

    /// <summary>形で探したものには日時がない。</summary>
    public bool HasDates => Step != RecoveryStep.Carved;

    internal event Action? SelectionChanged;

    /// <summary>調べ始めた・終わった。</summary>
    internal event Action? SearchingChanged;

    // ---- 調べる ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartLabel), nameof(CanChooseArea))]
    public partial bool IsSearching { get; private set; }

    [ObservableProperty]
    public partial string ProgressText { get; private set; } = "";

    [ObservableProperty]
    public partial double Percent { get; private set; }

    /// <summary>終わったあとの知らせ・読めなかった理由。</summary>
    [ObservableProperty]
    public partial string Message { get; private set; } = "";

    public bool IsCarving => Step == RecoveryStep.Carved;

    /// <summary>途中でやめた所があるか。</summary>
    private bool CanResume => !_done && (Step == RecoveryStep.Deleted ? _targets.Any(t => t.Deleted.Next > 0) : _carving.Count > 0);

    public string StartLabel => IsSearching ? "中止" : _done ? "もう一度調べる" : CanResume ? "続きから調べる" : "調べる";

    /// <summary>空いている場所だけでなく、全部を探す（読めないパーティションは、いつも全部）。</summary>
    [ObservableProperty]
    public partial bool SearchesEverything { get; set; }

    public bool CanChooseArea => IsCarving && !IsSearching && _targets.Any(t => t.Tree is not null);

    partial void OnSearchesEverythingChanged(bool value) => Reset();

    private void Reset()
    {
        _done = false;
        _carving.Clear();
        _all.Clear();
        (Rows, SummaryText, Message, SelectedRow) = ([], "", "", null);
        OnPropertyChanged(nameof(StartLabel));
        SelectionChanged?.Invoke();
    }

    /// <summary>初めて開いたとき。形で探すのは何時間もかかるので、押すまで始めない。</summary>
    internal Task OpenAsync() => IsCarving || _done || IsSearching || CanResume ? Task.CompletedTask : SearchAsync();

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task StartOrStop()
    {
        if (!IsSearching)
            return SearchAsync();
        _search?.Cancel();
        return Task.CompletedTask;
    }

    internal void Stop()
    {
        _search?.Cancel();
        _refresh?.Cancel();
        _preview?.Cancel();
    }

    internal async Task SearchAsync()
    {
        if (IsSearching)
            return;
        if (_whyNotNow() is { Length: > 0 } why)
        {
            _host.Say(why);
            return;
        }
        if (_done || Step == RecoveryStep.Recycle)
            Reset();
        using var stop = _search = new CancellationTokenSource();
        (IsSearching, Message, ProgressText, Percent) = (true, "", "読んでいます…", 0);
        SearchingChanged?.Invoke();
        var activity = _host.Begin(IsCarving ? $"「{_disk}」を形で探しています" : $"「{_disk}」の{Title}を調べています", new RelayCommand(() => _search?.Cancel()));
        var problems = new List<string>();
        try
        {
            foreach (var target in _targets)
            {
                try
                {
                    await (Step switch
                    {
                        RecoveryStep.Recycle => ReadRecycleBinAsync(target, stop.Token),
                        RecoveryStep.Deleted => ReadDeletedAsync(target, activity, stop.Token),
                        _ => CarveAsync(target, activity, stop.Token),
                    });
                }
                catch (SalvageReadException ex)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    problems.Add($"{target.Title}: {ex.Message}");
                }
            }
            _done = true;
            if (_all.Count == 0)
                problems.Add(Step switch { RecoveryStep.Recycle => "ごみ箱は空です", RecoveryStep.Deleted => "消したファイルは残っていません", _ => "見つかりませんでした" });
            else
                _host.Say($"「{_disk}」を調べ終わりました（{Title}: {_all.Count:N0} 件）");
        }
        catch (OperationCanceledException)
        {
            problems.Add(Step == RecoveryStep.Recycle ? "途中でやめました" : "途中でやめました。「続きから調べる」で再開できます");
        }
        catch (SalvageSourceLostException ex)
        {
            problems.Add(ex.Message);
        }
        finally
        {
            _search = null;
            _host.End(activity);
            (IsSearching, ProgressText, Percent, Message) = (false, "", 0, string.Join('\n', problems));
            SearchingChanged?.Invoke();
        }
        await RefreshAsync();
    }

    private async Task ReadRecycleBinAsync(RecoveryTarget target, CancellationToken ct)
    {
        if (target.Tree is not { } tree)
            return;
        var progress = new ThrottledProgress<int>(n =>
        {
            if (IsSearching)
                ProgressText = $"読んでいます…（{n:N0} 件）";
        });
        _all.AddRange((await Task.Run(() => RecycleScan.ReadAsync(tree, ((IProgress<int>)progress).Report, ct), ct)).Select(f => new RecoveryFoundRow(target, f)));
    }

    private async Task ReadDeletedAsync(RecoveryTarget target, StatusActivity activity, CancellationToken ct)
    {
        if (target.Tree is null || _all.Exists(r => r.Target == target)) // 続きから：読み終わったパーティションは飛ばす
            return;
        await ScanDeletedAsync(target, activity, ct);
        var found = await Task.Run(target.Deleted.Build, ct);
        _all.AddRange(found.Select(f => new RecoveryFoundRow(target, f)));
    }

    private async Task ScanDeletedAsync(RecoveryTarget target, StatusActivity activity, CancellationToken ct)
    {
        var scan = target.Deleted;
        while (!scan.IsDone)
        {
            await Task.Run(() => scan.StepAsync(target.Disk, target.Partition, ct), ct);
            Show(activity, target, scan.Next, scan.Total, $"消したファイル {scan.Count:N0} 件", "");
        }
    }

    private async Task CarveAsync(RecoveryTarget target, StatusActivity activity, CancellationToken ct)
    {
        var everything = SearchesEverything || target.Tree is null;
        if (!_carving.TryGetValue(target, out var search))
        {
            IReadOnlySet<long> known = new HashSet<long>();
            if (!everything)
            {
                await ScanDeletedAsync(target, activity, ct); // 名前の分かっているものを、名前なしでもう一度出さないように
                known = target.Deleted.GoodStarts();
            }
            _carving[target] = search = new(target.Disk, target.Partition, everything, known);
        }
        var (clock, from, shown) = (System.Diagnostics.Stopwatch.StartNew(), search.Next, -1000L);
        while (!search.IsDone)
        {
            var found = await Task.Run(() => search.StepAsync(ct), ct);
            _all.AddRange(found.Select(f => new RecoveryFoundRow(target, f)));
            var left = clock.Elapsed.TotalSeconds >= 10 && search.Next > from
                ? $"・残り {ShellViewModel.FormatRemaining(clock.Elapsed * ((double)(search.Total - search.Next) / (search.Next - from)))}" : "";
            Show(activity, target, search.Next, search.Total, $"{_all.Count:N0} 件見つかりました", $"・{WorkRow.FormatSize(search.Next)} / {WorkRow.FormatSize(search.Total)}{left}");
            if (found.Count > 0 && clock.ElapsedMilliseconds - shown >= 1000)
            {
                shown = clock.ElapsedMilliseconds;
                _ = RefreshAsync();
            }
        }
    }

    private void Show(StatusActivity activity, RecoveryTarget target, long done, long total, string found, string detail)
    {
        if (!IsSearching)
            return;
        Percent = total == 0 ? 100 : done * 100.0 / total;
        ProgressText = $"{(_targets.Count > 1 ? $"{target.Title}: " : "")}{found}{detail}";
        (activity.Detail, activity.Percent) = (ProgressText, Percent);
    }

    // ---- 一覧 ----

    [ObservableProperty]
    public partial IReadOnlyList<RecoveryFoundRow> Rows { get; private set; } = [];

    /// <summary>「1,234 件のうち 200 件」など。</summary>
    [ObservableProperty]
    public partial string SummaryText { get; private set; } = "";

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    /// <summary>中身のないものも出す。</summary>
    [ObservableProperty]
    public partial bool ShowsLost { get; set; }

    public bool CanShowLost => Step == RecoveryStep.Deleted;

    public IReadOnlyList<string> KindChoices => Kinds;

    /// <summary>出す種類。</summary>
    [ObservableProperty]
    public partial string Kind { get; set; } = Kinds[0];

    partial void OnKindChanged(string value) => _ = RefreshAsync();

    partial void OnSearchTextChanged(string value) => _ = RefreshAsync(200);

    partial void OnShowsLostChanged(bool value) => _ = RefreshAsync();

    /// <summary>列の見出しを押した（同じ列なら逆順）。</summary>
    internal Task SortByAsync(RecoveryFoundSort sort)
    {
        (_sort, _descending) = (sort, sort == _sort ? !_descending : sort is RecoveryFoundSort.Date or RecoveryFoundSort.Size);
        return RefreshAsync();
    }

    /// <summary>絞り込みと並べ替えを裏でし直す（続けて変えたら、前のはやめる）。</summary>
    internal async Task RefreshAsync(int delay = 0)
    {
        _refresh?.Cancel();
        var refresh = _refresh = new CancellationTokenSource();
        var (all, text, kind, lost, sort, descending) = (_all.ToArray(), SearchText.Trim(), Kind, ShowsLost, _sort, _descending);
        try
        {
            if (delay > 0)
                await Task.Delay(delay, refresh.Token);
            var rows = await Task.Run(() =>
            {
                var shown = all.Where(r => (lost || r.CanCheck) && IsKind(r, kind)
                    && (text.Length == 0 || r.File.Path.Contains(text, StringComparison.CurrentCultureIgnoreCase)));
                return sort switch
                {
                    RecoveryFoundSort.Name => Order(shown, r => r.Name, StringComparer.CurrentCultureIgnoreCase),
                    RecoveryFoundSort.Date => Order(shown, r => r.Date, null),
                    RecoveryFoundSort.Size => Order(shown, r => r.File.Size, null),
                    RecoveryFoundSort.State => Order(shown, r => r.File.State, null),
                    _ => [.. shown],
                };
            }, refresh.Token);
            if (refresh.IsCancellationRequested)
                return;
            Rows = rows;
            var hidden = all.Count(r => !r.CanCheck);
            SummaryText = all.Length == 0 ? "" : (rows.Length == all.Length ? $"{all.Length:N0} 件" : $"{all.Length:N0} 件のうち {rows.Length:N0} 件")
                + (hidden > 0 && !lost ? $"（中身のない {hidden:N0} 件は出していません）" : "");
        }
        catch (OperationCanceledException)
        {
        }

        RecoveryFoundRow[] Order<T>(IEnumerable<RecoveryFoundRow> rows, Func<RecoveryFoundRow, T> key, IComparer<T>? comparer) =>
            descending ? [.. rows.OrderByDescending(key, comparer)] : [.. rows.OrderBy(key, comparer)];
    }

    private static bool IsKind(RecoveryFoundRow row, string kind) => kind == Kinds[0] || kind == (row.File.IsFolder ? "ほか" : row.Category switch
    {
        FileCategory.Image => "画像",
        FileCategory.Video => "動画",
        FileCategory.Audio => "音声",
        FileCategory.Archive or FileCategory.Pdf => "書庫・PDF",
        _ => "ほか",
    });

    // ---- 選ぶ ----

    internal void Toggle(RecoveryFoundRow? row)
    {
        if (row is not { CanCheck: true })
            return;
        row.IsChecked = !row.IsChecked;
        SelectionChanged?.Invoke();
    }

    /// <summary>いま一覧に出ているものを全部選ぶ（絞り込んだ分だけ）。</summary>
    [RelayCommand]
    internal void CheckShown()
    {
        foreach (var row in Rows)
            row.IsChecked = row.CanCheck;
        SelectionChanged?.Invoke();
    }

    [RelayCommand]
    internal void ClearChecks()
    {
        foreach (var row in _all)
            row.IsChecked = false;
        SelectionChanged?.Invoke();
    }

    internal bool HasChecks => _all.Exists(r => r.IsChecked);

    internal int TargetCount => _targets.Count;

    /// <summary>選んだものを、調べたところごとに。</summary>
    internal IReadOnlyList<(int Number, string Title, ISalvageFiles Files)> Chosen() =>
        [.. _targets.Select(t => (t, Files: _all.Where(r => r.IsChecked && r.Target == t).Select(r => r.File).ToList())).Where(x => x.Files.Count > 0)
            .Select(x => (x.t.Number, x.t.Title, (ISalvageFiles)new FoundFiles(x.t.Disk, x.t.Partition, x.Files, x.t.Tree)))];

    // ---- 取り出す前に見る ----

    [ObservableProperty]
    public partial RecoveryFoundRow? SelectedRow { get; set; }

    [ObservableProperty]
    public partial BitmapSource? Preview { get; private set; }

    /// <summary>絵の代わりに出す文。</summary>
    [ObservableProperty]
    public partial string PreviewText { get; private set; } = "画像を選ぶと、取り出す前にここで見られます";

    internal Task Previewing { get; private set; } = Task.CompletedTask;

    partial void OnSelectedRowChanged(RecoveryFoundRow? value) => Previewing = PreviewAsync(value);

    private async Task PreviewAsync(RecoveryFoundRow? row)
    {
        _preview?.Cancel();
        var preview = _preview = new CancellationTokenSource();
        Preview = null;
        if (row is null || row.File.IsFolder || row.Category != FileCategory.Image)
        {
            PreviewText = row is null ? "画像を選ぶと、取り出す前にここで見られます" : "ここで見られるのは画像だけです";
            return;
        }
        if (!row.CanCheck || row.File.Size > PreviewLimit)
        {
            PreviewText = row.CanCheck ? "大きすぎるので、取り出してから見てください" : "中身が残っていません";
            return;
        }
        PreviewText = "読んでいます…";
        try
        {
            await Task.Delay(150, preview.Token); // 矢印キーで続けて動かしている間は読まない
            var picture = await Task.Run(async () =>
            {
                var files = new FoundFiles(row.Target.Disk, row.Target.Partition, [row.File], row.Target.Tree);
                using var bytes = new System.IO.MemoryStream();
                await foreach (var file in files.FilesAsync(null, preview.Token))
                {
                    ReadResult read;
                    do
                    {
                        read = await files.ReadAsync(file, bytes.Length, ReadArgs.MaxCount, preview.Token);
                        bytes.Write(read.Data);
                    }
                    while (read.Data.Length > 0 && bytes.Length < Math.Min(read.Size, PreviewLimit));
                }
                return ArrivalPictures.Decode(bytes.ToArray(), PreviewHeight);
            }, preview.Token);
            if (preview.IsCancellationRequested)
                return;
            Preview = picture;
            PreviewText = picture is not null ? "" : row.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || row.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || row.Name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
                ? "描けません（壊れている見込み）" : "この形式か中身は、ここでは描けません";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is SalvageReadException or SalvageSourceLostException)
        {
            if (!preview.IsCancellationRequested)
                PreviewText = ex.Message;
        }
    }
}
