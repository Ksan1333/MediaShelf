using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>「はじめの準備」が窓から借りるもの。</summary>
/// <param name="Read">登録していないフォルダーの中を読む（登録はしない。裏で呼ぶ）。</param>
/// <param name="Open">作品を開く（右は、前後へ送る並び）。</param>
/// <param name="Kinds">今のメディア（種類）と、その対象フォルダー。</param>
/// <param name="Reader">「さらに分ける」ために、作品を裏で読む所。</param>
public sealed record LibrarySetupHost(IDialogService Dialogs, Func<IReadOnlyList<RootStatus>> Roots, Func<IReadOnlyList<WorkSummary>> Works,
    Func<WorkSummary, WorkRow> CoverOf, Func<WorkSummary, IReadOnlyList<WorkSummary>, string, Task> Open,
    Func<string, IProgress<int>, CancellationToken, IReadOnlyList<WorkSummary>> Read, Action<string> Say, string? SavePath,
    Func<(IReadOnlyList<BundleKind> Kinds, IReadOnlyList<KindPlace> Places)>? Kinds = null, ISplitReader? Reader = null);

/// <summary>
/// 「はじめの準備（試し）」（2026-12-25 ユーザー決定「今はテスト用にツールにウィザードを入れて、そこで試せる形に」）。
/// 入れるフォルダー → 出さないフォルダー → 名前の付け方 → 種類 → さらに分ける → できあがり。作品をまとまりに分けて見せるだけで、
/// ファイルもライブラリの DB も変えない。決めたことは library-setup.json に残す。
/// </summary>
public sealed partial class LibrarySetupViewModel : ObservableObject
{
    /// <summary>名前の意味（画面に並べる順）。</summary>
    internal static readonly IReadOnlyList<(NameMeaning Meaning, string Label, string What)> Meanings =
    [
        (NameMeaning.Person, "作った人・出ている人", "人の名前として、1 つのまとまりにします"),
        (NameMeaning.Work, "作品名", "作品の名前として、1 つのまとまりにします"),
        (NameMeaning.Tag, "そのほかの分類", "フォルダーはカードにせず、中を並べます"),
        (NameMeaning.None, "決めない", "名前はそのまま出し、分け方はフォルダーの形から決めます"),
    ];

    private const string AutoLabel = "おまかせ";

    private readonly LibrarySetupHost _host;
    private readonly Dictionary<string, IReadOnlyList<WorkSummary>> _read = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SetupQuestionRow> _questionRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unsure = new(StringComparer.OrdinalIgnoreCase);
    private readonly SetupMoreRow _large, _shared, _more;
    private CancellationTokenSource _reading = new();
    private LibrarySetupChoices _choices = new();
    private IReadOnlyList<WorkSummary>? _works;
    private Sorted? _sorted;
    private BundlePlanner? _planner;
    private BundlePlan? _plan;
    private KindSorter? _kinds;
    private Looking? _looking;
    private Bundle? _inside;
    private int _round;

    public LibrarySetupViewModel(LibrarySetupHost host)
    {
        _host = host;
        (_large, _shared, _more) = (NewMore(), NewMore(), NewMore());
        if (host.Reader is { } reader)
            reader.Changed += OnReading;

        SetupMoreRow NewMore() => new(row =>
        {
            row.IsOpen = !row.IsOpen;
            ShowQuestions();
        });
    }

    /// <summary>フォルダーを読み、出さないものを除き、名前の付け方を見つけた所まで（分け方を変えても使い回す）。</summary>
    private sealed record Sorted(IReadOnlyList<string> Sources, IReadOnlyList<BundleItem> Items, IReadOnlyList<SkipSuggestion> Skips, IReadOnlyList<(string Path, int Count)> OwnSkips,
        IReadOnlyList<BundleFolder> Tree, NameRules Rules, IReadOnlyList<PlainPlace> Places);

    /// <summary>右に出すカードを絞っているもの（フォルダー 1 つ・大きいカード 1 枚・人 1 人）。</summary>
    /// <param name="Key"><see cref="SetupQuestionRow.Path"/> と同じ。</param>
    private sealed record Looking(string Key, string Title, Func<Bundle, bool> Holds);

    // ---- 段 ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading), nameof(Lead), nameof(CanGoBack), nameof(ShowsParts), nameof(ShowsCards), nameof(ShowsSorting), nameof(IsKinds), nameof(IsSplits), nameof(ShowsSplits), nameof(SortRows), nameof(IsResult), nameof(NextLabel), nameof(FootNote))]
    public partial LibrarySetupStep Step { get; private set; } = LibrarySetupStep.Folders;

    public IReadOnlyList<SetupStepRow> Steps { get; private set => SetProperty(ref field, value); } = [];

    public string Heading => Step switch
    {
        LibrarySetupStep.Folders => "作品の入っているフォルダーを選んでください",
        LibrarySetupStep.Skips => "出さないフォルダーを選んでください",
        LibrarySetupStep.Names => $"名前の付け方が {Names.Count:N0} 個見つかりました。何の名前ですか？",
        LibrarySetupStep.Kinds => "どのフォルダーが、どの種類ですか？",
        LibrarySetupStep.Splits => "種類の中を、もっと細かく分けますか？",
        LibrarySetupStep.Check => "この分け方でいいですか？",
        _ => "できあがり",
    };

    public string Lead => Step switch
    {
        LibrarySetupStep.Folders => "フォルダーに分けていなくてもかまいません。ファイルは動かさず、あとから足すことも外すこともできます。",
        LibrarySetupStep.Skips => "作品ではなさそうなものに、先に印を付けました。印を付けたフォルダーは出しません。ファイルは消えません。",
        LibrarySetupStep.Names => "合っていそうなものは先に選んであります。ジャンルやキャラは「そのほかの分類」です。右で 1 つずつ変えられます。",
        LibrarySetupStep.Kinds => "今のメディアの設定とフォルダーの名前から、先に選んであります。ここで選んでも、メディアの設定は変わりません。",
        LibrarySetupStep.Splits => "分けなくてもかまいません。選んだ基準で自動で分け、違うものは「中を見る」で 1 つずつ直せます。ファイルは動かしません。",
        LibrarySetupStep.Check => "フォルダーの形と、ファイルの名前・日付から決めました。左を変えると、右がすぐ変わります。このまま進んでもかまいません。",
        _ => "試しの画面です。ライブラリの一覧もファイルも、今までのままです。",
    };

    public bool CanGoBack => Step > LibrarySetupStep.Folders;

    public bool IsResult => Step == LibrarySetupStep.Result;

    public bool ShowsParts => Step == LibrarySetupStep.Check;

    public bool ShowsCards => Step >= LibrarySetupStep.Check || _part is not null;

    /// <summary>左でまとめて選び、右で 1 つずつ変える段（名前の付け方・種類）。</summary>
    public bool ShowsSorting => Step is LibrarySetupStep.Names or LibrarySetupStep.Kinds;

    public bool IsKinds => Step == LibrarySetupStep.Kinds;

    public IReadOnlyList<SetupSortRow> SortRows => Step == LibrarySetupStep.Kinds ? KindRows : Names;

    public string NextLabel => Step == LibrarySetupStep.Check ? "この形で見る" : "次へ";

    public string FootNote => Step switch
    {
        LibrarySetupStep.Folders => Folders.Count == 0 ? "フォルダーを 1 つ以上選んでください" : $"{Folders.Count:N0} か所を入れます",
        LibrarySetupStep.Skips => Skips.Count(s => s.IsOn) is > 0 and var n ? $"{n:N0} か所を出しません" : "全部を出します",
        LibrarySetupStep.Names => Names.Count(n => n.IsUnsure) is > 0 and var n ? $"迷ったものが {n:N0} 個あります。決めないまま進んでもかまいません" : "",
        _ when _host.Reader?.Progress is { } reading => $"裏で見ています… {reading.Done:N0} / {reading.Total:N0} 件。このまま進んでもかまいません",
        LibrarySetupStep.Check => _unsure.Count(p => _questionRows.TryGetValue(p, out var row) && row.IsUnsure) is > 0 and var n ? $"迷った所が {n:N0} か所あります。今の選び方のまま進めます" : "",
        _ => "",
    };

    /// <summary>読んでいるか、分けている。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string BusyText { get; private set; } = "";

    /// <summary>今動いている計算（テスト・画面書き出し用）。</summary>
    internal Task Working { get; private set; } = Task.CompletedTask;

    internal Task Saving { get; private set; } = Task.CompletedTask;

    public ObservableCollection<SetupFolderRow> Folders { get; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<SetupSkipRow> Skips { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading), nameof(SortRows))]
    public partial IReadOnlyList<SetupSortRow> Names { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortRows))]
    public partial IReadOnlyList<SetupSortRow> KindRows { get; private set; } = [];

    public ObservableCollection<SetupPartRow> Parts { get; } = [];

    // ---- 始まり ----

    private Task? _opening;

    /// <summary>画面を開いたとき。初めてなら、残した選び方を読む。ライブラリが変わっていれば数え直す。</summary>
    public async Task ShowAsync()
    {
        await (_opening ??= OpenAsync());
        if (ReferenceEquals(_works, _host.Works()))
        {
            await Working;
            ShowSplits(); // 設定で AI を切ったか、モデルを入れたかもしれない
            return;
        }
        // 前は登録したフォルダーから選んだままで、ライブラリをまだ読んでいなかったとき
        if (_choices.Folders is null && Folders.Count == 0)
            foreach (var path in OnlineRoots())
                Folders.Add(new SetupFolderRow(path));
        await SortAsync();
    }

    private async Task OpenAsync()
    {
        _choices = await Task.Run(() => LibrarySetupChoices.Load(_host.SavePath));
        foreach (var path in _choices.Folders ?? [])
            Folders.Add(new SetupFolderRow(path));
        Step = _choices.Folders is { Count: 0 } ? LibrarySetupStep.Folders : _choices.Step;
        RaiseSteps();
    }

    /// <summary>作品を隠した（コレクションに鍵をかけた）とき: 前の並びを消す。次に出すときに読み直す。</summary>
    internal void Forget()
    {
        if (_works is null)
            return;
        _round++;
        _reading.Cancel();
        (_works, _sorted, _planner, _plan, _kinds, _looking, _inside) = (null, null, null, null, null, null, null);
        (Skips, Names, KindRows, Lines, KindFilters) = ([], [], [], [], []);
        ForgetSplits();
        (_sorting, _nameRows, _spots, _shownKinds, LinesTitle, LinesCount) = (null, new Dictionary<string, (NameMeaning, string, IReadOnlyList<BundleFolder>)>(), new Dictionary<string, KindSpot>(), (null, ""), "", "");
        Parts.Clear();
        _questionRows.Clear();
        ShowGrowth();
        ShowCards();
    }

    private IReadOnlyList<string> OnlineRoots() => WithoutInner(_host.Roots().Select(r => r.CurrentPath).OfType<string>());

    /// <summary>ほかのフォルダーの中にあるものを除く（同じ作品を二重に出さない）。</summary>
    private static List<string> WithoutInner(IEnumerable<string> paths)
    {
        var all = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return [.. all.Where(p => !all.Any(q => q != p && IsInside(p, q)))];
    }

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase) || string.Equals(path.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    // ---- 1 段目: 入れるフォルダー ----

    [RelayCommand]
    private Task AddFoldersAsync() => AddAsync(_host.Dialogs.PickFolders("作品の入っているフォルダーを選んでください"));

    internal async Task AddAsync(IReadOnlyList<string> picked)
    {
        var added = picked.Where(p => !Folders.Any(f => IsInside(p, f.Path))).ToList();
        if (picked.Count > 0 && added.Count == 0)
            _host.Say("そのフォルダーは、もう入っています");
        if (added.Count == 0)
            return;
        var kept = WithoutInner(Folders.Select(f => f.Path).Concat(added));
        foreach (var inner in Folders.Where(f => !kept.Contains(f.Path)).ToList())
            Folders.Remove(inner);
        foreach (var path in kept.Where(p => Folders.All(f => f.Path != p)))
            Folders.Add(new SetupFolderRow(path));
        await FoldersChangedAsync();
    }

    [RelayCommand]
    private Task RemoveFolderAsync(SetupFolderRow row)
    {
        Folders.Remove(row);
        return FoldersChangedAsync();
    }

    private Task FoldersChangedAsync()
    {
        Save(_choices with { Folders = [.. Folders.Select(f => f.Path)] });
        OnPropertyChanged(nameof(FootNote));
        NextCommand.NotifyCanExecuteChanged();
        return SortAsync();
    }

    // ---- 2 段目: 出さないフォルダー ----

    [RelayCommand]
    private Task AddSkipsAsync() => SkipAsync(_host.Dialogs.PickFolders("出さないフォルダーを選んでください"));

    internal async Task SkipAsync(IReadOnlyList<string> picked)
    {
        var inside = picked.Where(p => Folders.Any(f => IsInside(p, f.Path) && !string.Equals(p, f.Path, StringComparison.OrdinalIgnoreCase))).ToList();
        if (inside.Count < picked.Count)
            _host.Say("入れるフォルダーの中のフォルダーだけを選べます");
        if (inside.Count == 0)
            return;
        Save(_choices with
        {
            Skipped = [.. _choices.Skipped.Union(inside, StringComparer.OrdinalIgnoreCase)],
            Shown = [.. _choices.Shown.Except(inside, StringComparer.OrdinalIgnoreCase)],
        });
        await SortAsync();
    }

    private void OnSkipChanged(SetupSkipRow row)
    {
        Save(row.IsOn
            ? _choices with { Skipped = [.. _choices.Skipped.Union([row.Path], StringComparer.OrdinalIgnoreCase)], Shown = [.. _choices.Shown.Except([row.Path], StringComparer.OrdinalIgnoreCase)] }
            : _choices with { Shown = [.. _choices.Shown.Union([row.Path], StringComparer.OrdinalIgnoreCase)], Skipped = [.. _choices.Skipped.Except([row.Path], StringComparer.OrdinalIgnoreCase)] });
        OnPropertyChanged(nameof(FootNote));
        _ = SortAsync();
    }

    // ---- 段を進める・戻る ----

    private bool CanGoNext => !IsBusy && Folders.Count > 0 && Step < LibrarySetupStep.Result;

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next() => GoTo(Step == LibrarySetupStep.Skips && Names.Count == 0 ? LibrarySetupStep.Kinds : Step + 1);

    [RelayCommand]
    private void Back() => GoTo(Step == LibrarySetupStep.Kinds && Names.Count == 0 ? LibrarySetupStep.Skips : Step - 1);

    internal void GoTo(LibrarySetupStep step)
    {
        Step = step;
        SearchText = "";
        (_looking, _inside, OnlyNew) = (null, null, false);
        var hadFixed = _part is not null && _hasFixed;
        (_part, _hasFixed) = (null, false);
        RaisePart();
        RaiseSteps();
        NextCommand.NotifyCanExecuteChanged();
        ShowLines();
        ShowSplits();
        ShowQuestions();
        ShowGrowth();
        ShowFilters();
        ShowCards();
        Save(_choices with { Step = step });
        if (hadFixed)
            _ = DivideAsync();
        else if (step == LibrarySetupStep.Splits && !IsBusy)
            Working = PrepareAsync();
    }

    /// <summary>選んだことを全部忘れて、1 段目から。</summary>
    [RelayCommand]
    private async Task RestartAsync()
    {
        if (!_host.Dialogs.Confirm("最初からやり直しますか？", "ここで選んだフォルダー・名前の意味・種類・分け方・直したものを忘れます。作品のファイルと、ライブラリの一覧は変わりません。", [], "やり直す"))
            return;
        StopReading();
        ForgetSplits();
        _questionRows.Clear();
        _unsure.Clear();
        _read.Clear(); // 登録していないフォルダーも読み直す
        Folders.Clear();
        foreach (var path in OnlineRoots())
            Folders.Add(new SetupFolderRow(path));
        _choices = new();
        GoTo(LibrarySetupStep.Folders);
        await SortAsync();
    }

    private void RaiseSteps()
    {
        var shown = new List<(LibrarySetupStep Step, string Label)>
        {
            (LibrarySetupStep.Folders, "入れるフォルダー"),
            (LibrarySetupStep.Skips, "出さないフォルダー"),
            (LibrarySetupStep.Names, "名前の付け方"),
            (LibrarySetupStep.Kinds, "種類"),
            (LibrarySetupStep.Splits, "さらに分ける"),
            (LibrarySetupStep.Check, "できあがり"),
        };
        if (_sorted is not null && Names.Count == 0)
            shown.RemoveAt(2); // 見つからなければ、この段は出さない
        Steps = [.. shown.Select((s, i) => new SetupStepRow(i + 1, s.Label, s.Step == Step || Step == LibrarySetupStep.Result && s.Step == LibrarySetupStep.Check, s.Step <= Step))];
    }

    private void Save(LibrarySetupChoices choices)
    {
        _choices = choices;
        if (_host.SavePath is not { } path)
            return;
        Saving = Saving.ContinueWith(_ =>
        {
            try
            {
                choices.Save(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }, TaskScheduler.Default);
    }

    // ---- 計算（どれも裏で） ----

    /// <summary>フォルダーの中を読み、出さないものを除き、名前の付け方を探してから分ける。</summary>
    private Task SortAsync() => Working = SortCoreAsync();

    private async Task SortCoreAsync()
    {
        var round = ++_round;
        _reading.Cancel();
        _reading = new CancellationTokenSource();
        var token = _reading.Token;
        (IsBusy, BusyText) = (true, "読み込み中…");
        var (works, roots, choices) = (_works = _host.Works(), _host.Roots(), _choices);
        var folders = Folders.ToList();
        try
        {
            var found = new List<IReadOnlyList<WorkSummary>>();
            foreach (var folder in folders)
            {
                if (RootOf(folder.Path, roots) is null && !_read.ContainsKey(folder.Path))
                {
                    folder.IsReading = true;
                    var progress = new Progress<int>(n =>
                    {
                        if (folder.IsReading)
                            folder.Note = $"読み込み中… {n:N0} ファイル";
                    });
                    var read = await Task.Run(() => _host.Read(folder.Path, progress, token), token);
                    folder.IsReading = false;
                    if (round != _round)
                        return;
                    if (read.Count > 0)
                        _read[folder.Path] = read;
                }
                found.Add(_read.GetValueOrDefault(folder.Path) ?? []);
            }
            var paths = folders.Select(f => f.Path).ToList();
            var (sorted, notes) = await Task.Run(() => Sort(paths, found, works, roots, choices), token);
            if (round != _round)
                return;
            _sorted = sorted;
            for (var i = 0; i < folders.Count; i++)
                folders[i].Note = notes[i];
            ShowSkips();
            ShowNames();
            await PlanCoreAsync(round);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            foreach (var folder in folders)
                folder.IsReading = false;
            if (round == _round)
                IsBusy = false;
        }
    }

    private static RootStatus? RootOf(string path, IReadOnlyList<RootStatus> roots) => roots.FirstOrDefault(r => r.CurrentPath is { } root && IsInside(path, root));

    private static (Sorted, IReadOnlyList<string>) Sort(IReadOnlyList<string> sources, List<IReadOnlyList<WorkSummary>> read, IReadOnlyList<WorkSummary> works,
        IReadOnlyList<RootStatus> roots, LibrarySetupChoices choices)
    {
        var items = new List<BundleItem>();
        var notes = new List<string>();
        for (var i = 0; i < sources.Count; i++)
        {
            var first = items.Count;
            var root = RootOf(sources[i], roots);
            if (root is not null)
            {
                var prefix = sources[i].TrimEnd('\\').Length > root.CurrentPath!.TrimEnd('\\').Length ? sources[i][(root.CurrentPath.TrimEnd('\\').Length + 1)..].TrimEnd('\\') + '\\' : "";
                foreach (var work in works)
                    if (work.RootId == root.Root.Id && work.Availability == Availability.Online && work.SourcePath.Replace('/', '\\') is var path && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        items.Add(ItemOf(i, path[prefix.Length..], work));
            }
            else
            {
                foreach (var work in read[i])
                    items.Add(ItemOf(i, work.SourcePath[(sources[i].TrimEnd('\\').Length + 1)..], work));
            }
            var mine = items.Skip(first).ToList();
            notes.Add(root is null && mine.Count == 0 && !Directory.Exists(sources[i]) ? "今は見つかりません（ディスクがつながっていないかもしれません）" : (mine.Count == 0 ? "作品が見つかりません" : SetupCard.CountOf(mine)) + (root is null ? "（ライブラリには登録していません。試すだけなら、このままで大丈夫です）" : ""));
        }

        var all = BundleTree.Build(sources, items);
        var skips = SkipSuggestions.Find(all);
        var suggested = skips.Select(s => s.Folder.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = choices.Skipped.Where(p => !suggested.Contains(p)).Select(p => (p, FolderAt(all, p)?.Total ?? 0)).ToList();
        var hidden = choices.Skipped.Concat(skips.Where(s => s.IsSure).Select(s => s.Folder.Path)).Except(choices.Shown, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tree = hidden.Count == 0 ? all : BundleTree.Build(sources, items, hidden);
        // 「[作者] 題名」のように、2 つ以上のファイルの名前に出てくる作者
        var people = tree.SelectMany(t => t.AllItems()).SelectMany(i => NameRules.PeopleOf(i.Name)).GroupBy(NameRules.PersonKey).Where(g => g.Skip(1).Any()).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        var rules = NameRules.Find(tree, people);
        return (new Sorted(sources, items, skips, own, tree, rules, new BundlePlanner(tree, rules, BundleChoices.None).PlainPlaces(people)), notes);
    }

    private static BundleFolder? FolderAt(IEnumerable<BundleFolder> folders, string path)
    {
        foreach (var folder in folders)
        {
            if (string.Equals(folder.Path.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return folder;
            if (IsInside(path, folder.Path))
                return FolderAt(folder.Folders.Values, path);
        }
        return null;
    }

    private static BundleItem ItemOf(int source, string path, WorkSummary work)
    {
        var parts = path.Split('\\');
        var shot = work.FirstFact(NameFields.ShotAt) is { } text && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) && at.Year > 1995
            ? at : (DateTime?)null;
        return new BundleItem(source, parts[..^1], work.Unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(parts[^1]) : parts[^1], work.Kind, work.Unit,
            shot ?? (work.ModifiedAt ?? work.UpdatedAt).ToLocalTime(), shot is not null, work.SizeBytes, work);
    }

    /// <summary>名前の意味か分け方を変えたとき: 分け直すだけ。</summary>
    private Task PlanAsync()
    {
        var round = ++_round;
        return Working = RunAsync();

        async Task RunAsync()
        {
            IsBusy = true;
            BusyText = "分けています…";
            await PlanCoreAsync(round);
            if (round == _round)
                IsBusy = false;
        }
    }

    private async Task PlanCoreAsync(int round)
    {
        if (_sorted is not { } sorted)
            return;
        var meanings = sorted.Places.Where(p => p.Guess != NameMeaning.None).ToDictionary(p => p.Key, p => p.Guess);
        foreach (var (key, meaning) in _choices.Meanings)
            meanings[key] = meaning;
        var choices = new BundleChoices(meanings, new Dictionary<string, FolderChoice>(_choices.Parts, StringComparer.OrdinalIgnoreCase))
        {
            Shape = new() { EvensSizes = _choices.EvensSizes, JoinsPeople = _choices.JoinsPeople, Spans = _choices.Spans, Apart = _choices.Apart },
        };
        var (kinds, places) = _host.Kinds?.Invoke() ?? ([], []);
        IReadOnlyList<BundleKind> all = [.. kinds, .. _choices.AddedKinds.Select(id => new BundleKind(AddedKey(id), AddedName(id), null))];
        var kindChoices = _choices.Kinds;
        var (planner, plan, sorter, spots) = await Task.Run(() =>
        {
            var planner = new BundlePlanner(sorted.Tree, sorted.Rules, choices);
            var plan = planner.Plan();
            var sorter = new KindSorter(sorted.Tree, all, places, kindChoices);
            return (planner, plan, sorter,
                sorter.Spots().Select(s => (Spot: s, Counts: s.Folders.SelectMany(f => f.AllItems()).CountBy(sorter.KindOf).OrderByDescending(c => c.Value).ToList())).ToList());
        });
        if (round != _round)
            return;
        ForgetKindSamples();
        var divided = await DivideAsync(sorted, plan, sorter);
        if (round != _round)
            return;
        (_planner, _plan, _kinds, _divided) = (planner, plan, sorter, divided);
        // 分け直しても、見ているフォルダーと開いているまとまりはそのまま
        _looking = _looking is { } look && (plan.Questions.Any(q => q.Folder.Path == look.Key) || plan.Large.Any(l => LookOf(l).Key == look.Key) || plan.Shared.Any(s => LookOf(s).Key == look.Key)) ? look : null;
        _inside = _inside is { } inside ? plan.Bundles.FirstOrDefault(b => b.Key == inside.Key) : null;
        ShowMeanings();
        ShowKinds([.. spots.Select(s => s.Spot)], s => spots.First(x => x.Spot == s).Counts, sorted);
        ShowOwnKinds();
        ShowGrowth();
        ShowFilters();
        if (_sorting is null || !SortRows.Contains(_sorting))
            ShowLines();
        else
            foreach (var line in Lines)
                Fill(line);
        ShowSplits();
        ShowQuestions();
        ShowCards();
        (_toShow, IsBusy) = (false, false); // 読んでいない分を調べる間は、もう選べる
        if (IsSplits)
            await PrepareAsync();
    }

    // ---- 出す ----

    private void ShowSkips()
    {
        var sorted = _sorted!;
        var rows = sorted.Skips.Select(s => (s.Folder.Path, s.Why, s.Folder.Total, IsOn: _choices.Skipped.Contains(s.Folder.Path, StringComparer.OrdinalIgnoreCase)
                || s.IsSure && !_choices.Shown.Contains(s.Folder.Path, StringComparer.OrdinalIgnoreCase)))
            .Concat(sorted.OwnSkips.Select(o => (o.Path, "自分で選びました", o.Count, true))).ToList();
        // 印を付け外ししただけなら、行を作り直さない（押した所から目を離させない）
        if (!rows.Select(r => r.Item1).SequenceEqual(Skips.Select(s => s.Path)))
            Skips = [.. rows.Select(r => new SetupSkipRow(r.Item1, r.Item2, $"{r.Item3:N0} 件", r.Item4, OnSkipChanged))];
        OnPropertyChanged(nameof(FootNote));
    }

    // ---- 名前の付け方・種類（左でまとめて、右で 1 つずつ） ----

    private SetupSortRow? _sorting;
    private IReadOnlyDictionary<string, (NameMeaning Guess, string Why, IReadOnlyList<BundleFolder> Folders)> _nameRows = new Dictionary<string, (NameMeaning, string, IReadOnlyList<BundleFolder>)>();
    private IReadOnlyDictionary<string, KindSpot> _spots = new Dictionary<string, KindSpot>();

    /// <summary>右に並べるフォルダー。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SetupLineRow> Lines { get; private set; } = [];

    [ObservableProperty]
    public partial string LinesTitle { get; private set; } = "";

    [ObservableProperty]
    public partial string LinesCount { get; private set; } = "";

    private void ShowNames()
    {
        var sorted = _sorted!;
        var rows = sorted.Rules.Rules.Select(r => (r.Key, Title: r.Label, r.Folders, r.Works, r.Guess, r.Why))
            .Concat(sorted.Places.Select(p => (p.Key, Title: TitleOf(p), p.Folders, p.Works, p.Guess, Why: p.Guess switch
            {
                NameMeaning.Person => "作者として知っている名前が多くありました。",
                NameMeaning.Tag => "種類の言葉から考えました。",
                _ => "決まった付け方がないので、名前からは決められませんでした。",
            }))).ToList();
        _nameRows = rows.ToDictionary(r => r.Key, r => (r.Guess, r.Why, r.Folders), StringComparer.Ordinal);
        Names = [.. rows.Select(r => RowOf(r.Key, r.Title, $"{r.Folders.Count:N0} フォルダー・{r.Works:N0} 件", r.Folders,
            [.. Meanings.Select(m => new SetupWay(m.Label, m.What, () => Mean(r.Key, m.Meaning)))], () => [.. r.Folders.Select(MeaningLine)]))];
        if (Step == LibrarySetupStep.Names && Names.Count == 0)
            Step = LibrarySetupStep.Kinds;
        RaiseSteps();

        static string TitleOf(PlainPlace place) => place.Folders.Count == 1 ? $"「{place.Folders[0].Name}」"
            : place.Symbol.Length > 0 ? $"「{place.Folder.Name}」の中の、「{place.Symbol}」の付いたフォルダー" : $"「{place.Folder.Name}」の中のフォルダー";
    }

    private SetupSortRow RowOf(string key, string title, string count, IReadOnlyList<BundleFolder> folders, IReadOnlyList<SetupWay> ways, Func<IReadOnlyList<SetupLineRow>> lines) =>
        new(key, title, count, SetupLineRow.FilesOf(folders.Take(3).SelectMany(f => f.AllItems().Take(folders.Count > 1 ? 1 : 4))), ways,
            () => folders.Count == 1 ? CoversOf(folders[0]) : [.. folders.Take(4).SelectMany(f => f.AllItems().Take(1)).Select(i => i.Tag).OfType<WorkSummary>().Select(_host.CoverOf)], lines, Look);

    private SetupLineRow MeaningLine(BundleFolder folder)
    {
        var line = new SetupLineRow(folder, _planner?.MeaningOf(folder).Reading?.Value, CoversOf,
            line => [.. Meanings.Select(m => new SetupWay(m.Label, m.What, () => Mean(BundleChoices.FolderKey(folder.Path), m.Meaning)) { IsSelected = LabelOf(_planner!.MeaningOf(folder).Meaning) == m.Label }),
                .. line.IsOwn ? [new SetupWay(AutoLabel, "まとめて選んだものに合わせます", () => Mean(BundleChoices.FolderKey(folder.Path), null))] : Array.Empty<SetupWay>()]);
        Fill(line);
        return line;
    }

    private static string LabelOf(NameMeaning meaning) => Meanings.First(m => m.Meaning == meaning).Label;

    /// <summary>付け方・所か、フォルダー 1 つの意味を選ぶ（null はまとめて選んだものに戻す）。</summary>
    private void Mean(string key, NameMeaning? meaning)
    {
        var meanings = new Dictionary<string, NameMeaning>(_choices.Meanings);
        if (meaning is { } chosen)
            meanings[key] = chosen;
        else
            meanings.Remove(key);
        Save(_choices with { Meanings = meanings });
        ShowMeanings();
        _ = PlanAsync();
    }

    /// <summary>選んである意味を、左の札と右の行に出す。</summary>
    private void ShowMeanings()
    {
        foreach (var row in Names)
        {
            var (guess, why, folders) = _nameRows[row.Key];
            var isChosen = _choices.Meanings.TryGetValue(row.Key, out var chosen);
            for (var i = 0; i < Meanings.Count; i++)
                row.Ways[i].IsSelected = Meanings[i].Meaning == (isChosen ? chosen : guess);
            var own = folders.Count(f => _choices.Meanings.ContainsKey(BundleChoices.FolderKey(f.Path)));
            row.IsUnsure = guess == NameMeaning.None && !isChosen && own < folders.Count;
            row.Why = (isChosen ? "自分で選びました。" : why) + (own > 0 && folders.Count > 1 ? $"{own:N0} 個は、別に選んであります。" : "");
        }
        if (Step == LibrarySetupStep.Names)
            foreach (var line in Lines)
                Fill(line);
        OnPropertyChanged(nameof(FootNote));
    }

    // ---- 種類 ----

    private const string ContentsLabel = "中身で決める";

    private void ShowKinds(IReadOnlyList<KindSpot> spots, Func<KindSpot, IReadOnlyList<KeyValuePair<string, int>>> countsOf, Sorted sorted)
    {
        var sorter = _kinds!;
        _spots = spots.ToDictionary(s => s.Key, StringComparer.Ordinal);
        // 選んだだけなら、行を作り直さない（押した所から目を離させない）
        var shape = string.Join('\n', spots.Select(s => $"{s.Key} {string.Join('|', s.Kinds.Select(k => k.Key))} {s.Folders.Count}"));
        if (!ReferenceEquals(_shownKinds.Of, sorted) || _shownKinds.Shape != shape)
        {
            _shownKinds = (sorted, shape);
            KindRows = [.. spots.Select(s => RowOf(s.Key, TitleOf(s), $"{s.Folders.Sum(f => f.Total):N0} 件", s.Folders,
                [new SetupWay(ContentsLabel, "動画は「動画」、画像は「画像」のように、1 つずつ中身で分けます", () => PutIn(s.Key, KindSorter.ByContents)),
                    .. s.Kinds.Select(k => new SetupWay(k.Name, null, () => PutIn(s.Key, k.Key)))],
                () => [.. (s.Word is null ? s.Folders[0].Folders.Values.OrderBy(f => f.Name, NaturalStringComparer.Instance) : s.Folders.AsEnumerable()).Select(KindLine)]))];
        }
        foreach (var row in KindRows)
        {
            var spot = _spots[row.Key];
            row.Ways[0].IsSelected = spot.Kind is null;
            for (var i = 0; i < spot.Kinds.Count; i++)
                row.Ways[i + 1].IsSelected = spot.Kinds[i] == spot.Kind;
            var counts = countsOf(spot);
            row.Why = spot.Reason switch
            {
                KindReason.Media => "今のメディアの設定です。",
                KindReason.Word => "フォルダーの名前から考えました。",
                KindReason.Chosen => "自分で選びました。",
                _ => "",
            } + "分け方：" + string.Join("・", counts.Take(4).Select(c => $"{sorter.Find(c.Key)?.Name} {c.Value:N0}")) + (counts.Count > 4 ? " など" : "");
        }

        string TitleOf(KindSpot spot) => spot.Word is null ? PlaceOf(spot.Folders[0])
            : string.Join("", spot.Folders.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).Select(n => $"「{n}」")) + (spot.Folders.Count > 1 ? $"という名前のフォルダー（{spot.Folders.Count:N0} 個）" : "");
    }

    private (Sorted? Of, string Shape) _shownKinds = (null, "");

    private SetupLineRow KindLine(BundleFolder folder)
    {
        var line = new SetupLineRow(folder, null, CoversOf, line =>
        {
            var key = KindSorter.FolderKey(folder.Path);
            var (kind, _) = _kinds!.Of(folder);
            return [new SetupWay(ContentsLabel, null, () => PutIn(key, KindSorter.ByContents)) { IsSelected = kind is null },
                .. _kinds.KindsFor([folder]).Select(k => new SetupWay(k.Name, null, () => PutIn(key, k.Key)) { IsSelected = k == kind }),
                .. line.IsOwn ? [new SetupWay(AutoLabel, "まとめて選んだものに合わせます", () => PutIn(key, null))] : Array.Empty<SetupWay>()];
        });
        Fill(line);
        return line;
    }

    /// <summary>種類を選ぶ（null はまとめて選んだものに戻す）。</summary>
    private void PutIn(string key, string? kind)
    {
        var kinds = new Dictionary<string, string>(_choices.Kinds);
        if (kind is not null)
            kinds[key] = kind;
        else
            kinds.Remove(key);
        Save(_choices with { Kinds = kinds });
        _ = PlanAsync();
    }

    // ---- 右の行 ----

    private void Fill(SetupLineRow line)
    {
        if (Step == LibrarySetupStep.Kinds)
        {
            if (_kinds is { } kinds)
                (line.Chosen, line.IsOwn) = (kinds.Of(line.Folder).Kind?.Name ?? ContentsLabel, _choices.Kinds.ContainsKey(KindSorter.FolderKey(line.Folder.Path)));
            return;
        }
        var isOwn = _choices.Meanings.TryGetValue(BundleChoices.FolderKey(line.Folder.Path), out var own);
        (line.Chosen, line.IsOwn) = (LabelOf(isOwn ? own : _planner?.MeaningOf(line.Folder).Meaning ?? NameMeaning.None), isOwn);
    }

    private void Look(SetupSortRow row)
    {
        _sorting = row;
        SearchText = "";
        ShowLines();
    }

    /// <summary>左で選んだ札（なければ迷った札か 1 枚目）のフォルダーを、右に出す。</summary>
    private void ShowLines()
    {
        if (!ShowsSorting)
        {
            Lines = [];
            return;
        }
        if (_sorting is null || !SortRows.Contains(_sorting))
            _sorting = SortRows.FirstOrDefault(r => r.Key == _sorting?.Key) ?? SortRows.FirstOrDefault(r => r.IsUnsure) ?? SortRows.FirstOrDefault();
        foreach (var row in SortRows)
            row.IsLooking = ReferenceEquals(row, _sorting);
        var words = Words;
        Lines = _sorting is null ? [] : [.. _sorting.Lines.Where(l => words.All(w => l.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase)))];
        foreach (var line in Lines)
            Fill(line);
        LinesTitle = _sorting is null ? "" : IsKinds && _spots.GetValueOrDefault(_sorting.Key) is { Word: null } ? $"{_sorting.Title} の中のフォルダー" : _sorting.Title;
        LinesCount = Lines.Count == 0 ? words.Length > 0 ? "見つかりません" : "フォルダーはありません" : $"{Lines.Count:N0} 個";
    }

    private string[] Words => SearchText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>フォルダーの中から、絵にする作品（初めの方から、離れた 4 つ）。</summary>
    private IReadOnlyList<WorkRow> CoversOf(BundleFolder folder) => CoversOf([.. folder.AllItems().Take(40)]);

    // ---- 分け方 ----

    private void ShowQuestions()
    {
        var questions = _plan?.Questions ?? [];
        foreach (var question in questions.Where(q => q.IsUnsure))
            _unsure.Add(question.Folder.Path);
        var ordered = questions.OrderByDescending(IsNewPlace).ThenByDescending(q => q.Folder.Total).ToList();
        var first = ordered.Where(q => _unsure.Contains(q.Folder.Path)).Select(RowOf).ToList(); // 選んだあとも、押した行は上に残す
        var rest = ordered.Where(q => !_unsure.Contains(q.Folder.Path)).ToList();
        _more.Text = first.Count > 0 ? $"ほかの {rest.Count:N0} か所" : $"{rest.Count:N0} か所の分け方";
        List<SetupPartRow> rows = [.. ShapeRows(), .. first, .. LargeRows(), .. SharedRows()];
        if (rest.Count > 0)
            rows.Add(_more);
        if (_more.IsOpen)
            rows.AddRange(rest.Select(RowOf));
        Sync(Parts, rows);
        foreach (var hidden in _questionRows.Where(r => !rows.Contains(r.Value)).Select(r => r.Key).ToList())
            _questionRows.Remove(hidden);
        OnPropertyChanged(nameof(FootNote));

        SetupQuestionRow RowOf(FolderQuestion question)
        {
            var row = RowFor(LookOf(question.Folder), PlaceOf(question.Folder));
            Fill(row, question);
            return row;
        }
    }

    /// <summary>左の 1 行（出ていなければ作る）。</summary>
    private SetupQuestionRow RowFor(Looking look, string title)
    {
        if (!_questionRows.TryGetValue(look.Key, out var row) || row.Title != title)
            _questionRows[look.Key] = row = new SetupQuestionRow(look.Key, title, new RelayCommand(() => LookAt(look)));
        row.IsLooking = _looking?.Key == look.Key;
        return row;
    }

    private static Looking LookOf(BundleFolder folder)
    {
        var path = folder.Path; // 行は残るので、前の作品の一覧をつかんだままにしない
        return new(path, $"「{folder.Name}」の中", b => b.Places.Any(p => IsInside(p.Path, path)));
    }

    /// <summary>「作品 › 漫画」（入れたフォルダーからの道筋）。</summary>
    private static string PlaceOf(BundleFolder folder) => folder.Parent is { } up ? PlaceOf(up) + " › " + folder.Name : folder.Name;

    private void Fill(SetupQuestionRow row, FolderQuestion question)
    {
        var folder = question.Folder;
        var chosen = _choices.Parts.GetValueOrDefault(folder.Path);
        (row.IsUnsure, row.Badge) = (question.IsUnsure, question.IsUnsure ? "迷いました" : question.IsChosen ? OwnBadge : "");
        row.Count = $"カード {question.Bundles:N0} 枚";
        var names = string.Join("・", folder.Folders.Values.OrderBy(f => f.Name, NaturalStringComparer.Instance).Take(2).Select(f => $"「{f.Name}」"));
        var inside = folder.Folders.Count > 0 ? $"{names}{(folder.Folders.Count > 2 ? "など" : "と")} {folder.Folders.Count:N0} 個のフォルダー" : "";
        if (folder.Folders.Count is 1 or 2)
            inside = $"{names}のフォルダー";
        var loose = folder.Items.Count > 0 ? $"じかに入っている{SetupCard.CountOf(folder.Items)}" : "";
        row.Note = folder.Folders.Count == 0
            ? $"{SetupCard.CountOf(folder.Items)}が、じかに入っています。{(question.IsUnsure ? "1 つの作品か、別々の作品の集まりかが分かりません。" : "")}"
            : (inside.Length > 0 && loose.Length > 0 ? $"{inside}と、{loose}" : inside + loose) + "があります。" + (chosen?.Depth is null && folder.Folders.Count > 0 && question.Depth is { } auto ? $"おまかせでは「{LabelOf(auto)}」になりました。" : "");

        if (folder.Folders.Count == 0)
        {
            // 中にフォルダーがない: 1 つにまとめるか、作品をどう分けるか
            row.Ways = [Way(LabelOf(FolderDepth.One), question.Depth == FolderDepth.One, () => Choose(folder, new(FolderDepth.One))),
                .. question.Looses.Select(m => Way(LabelOf(m), question.Depth != FolderDepth.One && question.Loose == m, () => Choose(folder, new(FolderDepth.Children, m))))];
            (row.LooseWays, row.HasLoose) = ([], false);
            return;
        }
        row.Ways = [Way(AutoLabel, chosen?.Depth is null, () => Choose(folder, new(null, chosen?.Loose))),
            .. question.Depths.Select(d => Way(LabelOf(d), chosen?.Depth == d, () => Choose(folder, new(d, chosen?.Loose))))];
        row.HasLoose = question.Loose is not null;
        row.LooseWays = question.Loose is null ? [] : [.. question.Looses.Select(m => Way(LabelOf(m), question.Loose == m, () => Choose(folder, new(chosen?.Depth, m))))];
    }

    private static SetupWay Way(string label, bool selected, Action choose) => new(label, null, choose) { IsSelected = selected };

    private static string LabelOf(FolderDepth depth) => depth switch
    {
        FolderDepth.One => "1 つにまとめる",
        FolderDepth.Children => "中のフォルダーごと",
        _ => "その中のフォルダーごと",
    };

    private static string LabelOf(LooseMode mode) => mode switch
    {
        LooseMode.Each => "1 つずつ",
        LooseMode.Kinds => "種類ごと",
        LooseMode.Months => "月ごと",
        _ => "名前と日付で",
    };

    /// <summary>分け方を選ぶ。右は、変えたフォルダーの分だけにする（どう変わったかを見せる）。</summary>
    private void Choose(BundleFolder folder, FolderChoice choice)
    {
        var parts = new Dictionary<string, FolderChoice>(_choices.Parts, StringComparer.OrdinalIgnoreCase);
        if (choice == new FolderChoice())
            parts.Remove(folder.Path);
        else
            parts[folder.Path] = choice;
        Chose(_choices with { Parts = parts }, LookOf(folder));
    }

    /// <summary>左の行で選んだことを残し、分け直す。右は、変えた所の分だけにする。</summary>
    private void Chose(LibrarySetupChoices choices, Looking? look)
    {
        Save(choices);
        (_looking, _inside) = (look, null);
        _ = PlanAsync();
    }

    /// <summary>右を、この行の分だけにする。もう一度押すと、全部に戻す。</summary>
    private void LookAt(Looking look)
    {
        (_looking, _inside) = (_looking?.Key == look.Key ? null : look, null);
        foreach (var row in _questionRows.Values)
            row.IsLooking = _looking?.Key == row.Path;
        ShowCards();
    }

    /// <summary>並びが変わった所だけを差し替える（スクロールの位置を保つ）。</summary>
    private static void Sync<T>(ObservableCollection<T> shown, IReadOnlyList<T> rows) where T : class
    {
        for (var i = shown.Count - 1; i >= 0; i--)
            if (!rows.Contains(shown[i]))
                shown.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < shown.Count && ReferenceEquals(shown[i], rows[i]))
                continue;
            var at = shown.IndexOf(rows[i]);
            if (at >= 0)
                shown.Move(at, i);
            else
                shown.Insert(i, rows[i]);
        }
    }

    // ---- できあがり ----

    [ObservableProperty]
    public partial IReadOnlyList<SetupCard> Cards { get; private set; } = [];

    [ObservableProperty]
    public partial string CardsTitle { get; private set; } = "";

    [ObservableProperty]
    public partial string CardsCount { get; private set; } = "";

    /// <summary>フォルダー 1 つか、まとまり 1 つの中を見ている（「全部に戻る」を出す）。</summary>
    [ObservableProperty]
    public partial bool IsNarrowed { get; private set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    partial void OnSearchTextChanged(string value)
    {
        if (ShowsSorting)
            ShowLines();
        else
            ShowCards();
    }

    /// <summary>「すべて・漫画・同人誌…」（作品のある種類だけ。数はまとまりの枚数）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SetupWay> KindFilters { get; private set; } = [];

    private string? ShownKind => IsResult && _choices.ShownKind is { } kind && _divided?.Cards.ContainsKey(kind) == true ? kind : null;

    private void ShowFilters()
    {
        var (cards, count) = OnlyNew ? NewCards() : (_divided?.Cards ?? new Dictionary<string, int>(), _plan?.Bundles.Count ?? 0);
        var shown = _choices.ShownKind is { } last && _divided?.Cards.ContainsKey(last) == true ? last : null;
        if (shown is not null && !cards.ContainsKey(shown))
            cards = new Dictionary<string, int>(cards) { [shown] = 0 }; // 選んである札は、0 でも消さない
        KindFilters = [new SetupWay($"すべて {count:N0}", null, () => Narrow(null)) { IsSelected = shown is null },
            .. (_kinds?.Kinds ?? []).Where(k => cards.ContainsKey(k.Key)).Select(k => new SetupWay($"{k.Name} {cards[k.Key]:N0}", null, () => Narrow(k.Key)) { IsSelected = shown == k.Key })];
        ShowPartFilters();
    }

    private void Narrow(string? kind)
    {
        Save(_choices with { ShownKind = kind });
        _inside = null;
        _narrowed.Clear();
        ShowFilters();
        ShowCards();
    }

    /// <summary>選んだ種類（と、その中で絞ったもの・増えた分）の作品だけのまとまり（1 つもなければ null）。</summary>
    private Bundle? InKind(Bundle bundle)
    {
        var kind = ShownKind;
        if (kind is null && !OnlyNew)
            return bundle;
        List<BundleItem> items = [.. bundle.Items.Where(i => (kind is null || KindOf(i) == kind && _narrowedTo.All(s => s.Contains(i))) && (!OnlyNew || IsNew(i)))];
        return items.Count == 0 ? null : items.Count == bundle.Items.Count ? bundle : bundle with { Items = items };
    }

    /// <param name="quietly">裏で読みながらの分け直し: 並びが同じなら、カードを作り直さない（スクロールの位置を保つ）。</param>
    private void ShowCards(bool quietly = false)
    {
        IsNarrowed = _looking is not null || _inside is not null || _part is not null;
        var (cards, title, count) = _plan is { } plan && ShowsCards ? CardsOf(plan) : ([], "", "");
        if (!quietly || cards.Count != Cards.Count || !cards.Zip(Cards).All(p => p.First.IsSame(p.Second)))
            Cards = cards;
        (CardsTitle, CardsCount) = (title, count);
    }

    private (IReadOnlyList<SetupCard> Cards, string Title, string Count) CardsOf(BundlePlan plan)
    {
        var words = Words;
        if (_part is { } part)
        {
            var (items, edge) = (ShareOf(part)?.Items ?? [], EdgeOf(part));
            return ([.. items.Where(i => Matches(i.Name)).Select(i => FixableCardOf(i, part, edge))],
                $"{Splits.Of(part.By).Label}：{Splits.LabelOf(part.By, part.Part, edge)}", $"{SetupCard.CountOf(items)}。違うものは、カードの下の札で直せます");
        }
        if (_inside is { } whole && InKind(whole) is { } inside)
            return ([.. inside.Items.Where(i => Matches(i.Name)).Select(CardOf)], inside.Title, SetupCard.CountOf(inside.Items));
        var bundles = _looking is { } look ? plan.Bundles.Where(look.Holds) : plan.Bundles;
        List<SetupCard> cards = [.. bundles.Where(b => Matches($"{b.Title} {b.Person} {b.Period}")).Select(b => (Whole: b, Shown: InKind(b))).Where(b => b.Shown is not null).Select(b => CardOf(b.Shown!, BadgeOf(b.Whole, b.Shown!)))];
        var name = ShownKind is { } kind ? _kinds?.Find(kind)?.Name ?? "" : IsResult ? "全部" : "できあがり";
        return (cards, _looking is { } at ? at.Title : !OnlyNew ? name : ShownKind is null ? "増えた分" : $"{name}（増えた分）", $"まとまり {cards.Count:N0} 枚");

        bool Matches(string text) => words.All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase));
    }

    private SetupCard CardOf(Bundle bundle, string badge)
    {
        return new SetupCard(bundle.Title, Note, $"{bundle.Title}\n{string.Join('\n', bundle.Places.Select(p => p.Path))}", () => CoversOf(bundle.Items), bundle, null) { Badge = badge };

        string Note()
        {
            var parts = new List<string>();
            if (bundle.Meaning == NameMeaning.Person || bundle.Origin == BundleOrigin.Person)
                parts.Add("人");
            else if (bundle.Meaning == NameMeaning.Work)
                parts.Add("作品");
            if (bundle.Period is { } period && !bundle.Title.StartsWith(period, StringComparison.Ordinal))
                parts.Add(period);
            parts.Add(SetupCard.CountOf(bundle.Items));
            return string.Join("・", parts);
        }
    }

    private SetupCard CardOf(BundleItem item) => new(item.Name, () => item.Date.ToString("yyyy/M/d", System.Globalization.CultureInfo.InvariantCulture), item.Name, () => CoversOf([item]), null, item) { Badge = IsNew(item) ? NewLabel : "" };

    /// <summary>絵にする作品（はじめ・なか・終わりから 4 つ。同じ絵が並ばないように、離れた所から取る）。</summary>
    private IReadOnlyList<WorkRow> CoversOf(IReadOnlyList<BundleItem> items) =>
        [.. (items.Count <= 4 ? items : [items[0], items[items.Count / 4], items[items.Count / 2], items[items.Count * 3 / 4]]).Select(i => i.Tag).OfType<WorkSummary>().Select(_host.CoverOf)];

    /// <summary>まとまりを押すと中の作品、作品を押すとビューアや再生で開く。1 つだけのまとまりは、そのまま開く。</summary>
    [RelayCommand]
    private async Task OpenCardAsync(SetupCard? card)
    {
        if (card is null)
            return;
        if (card.Bundle is { Items.Count: > 1 } bundle)
        {
            _inside = bundle;
            SearchText = "";
            ShowCards();
            return;
        }
        if ((card.Item ?? card.Bundle?.Items[0])?.Tag is WorkSummary work)
            await _host.Open(work, [.. (_part is not null ? Cards.Select(c => c.Item!) : _inside?.Items ?? card.Bundle?.Items ?? []).Select(i => i.Tag).OfType<WorkSummary>()], _part is not null ? CardsTitle : _inside?.Title ?? card.Title);
    }

    /// <summary>まとまりの中 → フォルダー 1 つの分 → 全部。</summary>
    [RelayCommand]
    private void Widen()
    {
        if (_part is not null)
            LeavePart();
        else if (_inside is not null)
            _inside = null;
        else if (_looking is { } look)
            LookAt(look);
        SearchText = "";
        ShowCards();
    }

    /// <summary>画面書き出し・テスト用: 迷わなかった所も開いておく。</summary>
    internal void OpenRest()
    {
        foreach (var more in new[] { _large, _shared, _more }.Where(m => !m.IsOpen))
            more.Toggle.Execute(null);
    }
}
