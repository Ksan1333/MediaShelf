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
public sealed record LibrarySetupHost(IDialogService Dialogs, Func<IReadOnlyList<RootStatus>> Roots, Func<IReadOnlyList<WorkSummary>> Works,
    Func<WorkSummary, WorkRow> CoverOf, Func<WorkSummary, IReadOnlyList<WorkSummary>, string, Task> Open,
    Func<string, IProgress<int>, CancellationToken, IReadOnlyList<WorkSummary>> Read, Action<string> Say, string? SavePath);

/// <summary>
/// 「はじめの準備（試し）」（2026-12-25 ユーザー決定「今はテスト用にツールにウィザードを入れて、そこで試せる形に」）。
/// 入れるフォルダー → 出さないフォルダー → 名前の付け方 → できあがり。作品をまとまりに分けて見せるだけで、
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
    private readonly SetupMoreRow _more;
    private CancellationTokenSource _reading = new();
    private LibrarySetupChoices _choices = new();
    private IReadOnlyList<WorkSummary>? _works;
    private Sorted? _sorted;
    private BundlePlan? _plan;
    private BundleFolder? _looking;
    private Bundle? _inside;
    private int _round;

    public LibrarySetupViewModel(LibrarySetupHost host)
    {
        _host = host;
        _more = new SetupMoreRow(new RelayCommand(() =>
        {
            _more!.IsOpen = !_more.IsOpen;
            ShowQuestions();
        }));
    }

    /// <summary>フォルダーを読み、出さないものを除き、名前の付け方を見つけた所まで（分け方を変えても使い回す）。</summary>
    private sealed record Sorted(IReadOnlyList<string> Sources, IReadOnlyList<BundleItem> Items, IReadOnlyList<SkipSuggestion> Skips, IReadOnlyList<(string Path, int Count)> OwnSkips,
        IReadOnlyList<BundleFolder> Tree, NameRules Rules, IReadOnlyList<PlainPlace> Places);

    // ---- 段 ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading), nameof(Lead), nameof(CanGoBack), nameof(ShowsParts), nameof(ShowsCards), nameof(IsResult), nameof(NextLabel), nameof(FootNote))]
    public partial LibrarySetupStep Step { get; private set; } = LibrarySetupStep.Folders;

    public IReadOnlyList<SetupStepRow> Steps { get; private set => SetProperty(ref field, value); } = [];

    public string Heading => Step switch
    {
        LibrarySetupStep.Folders => "作品の入っているフォルダーを選んでください",
        LibrarySetupStep.Skips => "出さないフォルダーを選んでください",
        LibrarySetupStep.Names => $"名前の付け方が {Names.Count:N0} 個見つかりました。何の名前ですか？",
        LibrarySetupStep.Check => "この分け方でいいですか？",
        _ => "できあがり",
    };

    public string Lead => Step switch
    {
        LibrarySetupStep.Folders => "フォルダーに分けていなくてもかまいません。ファイルは動かさず、あとから足すことも外すこともできます。",
        LibrarySetupStep.Skips => "作品ではなさそうなものに、先に印を付けました。印を付けたフォルダーは出しません。ファイルは消えません。",
        LibrarySetupStep.Names => "合っていそうなものは、先に選んであります。ジャンルやキャラの名前は「そのほかの分類」です。分からなければ「決めない」のままでかまいません。",
        LibrarySetupStep.Check => "フォルダーの形と、ファイルの名前・日付から決めました。左を変えると、右がすぐ変わります。このまま進んでもかまいません。",
        _ => "試しの画面です。ライブラリの一覧もファイルも、今までのままです。",
    };

    public bool CanGoBack => Step > LibrarySetupStep.Folders;

    public bool IsResult => Step == LibrarySetupStep.Result;

    public bool ShowsParts => Step == LibrarySetupStep.Check;

    public bool ShowsCards => Step >= LibrarySetupStep.Check;

    public string NextLabel => Step == LibrarySetupStep.Check ? "この形で見る" : "次へ";

    public string FootNote => Step switch
    {
        LibrarySetupStep.Folders => Folders.Count == 0 ? "フォルダーを 1 つ以上選んでください" : $"{Folders.Count:N0} か所を入れます",
        LibrarySetupStep.Skips => Skips.Count(s => s.IsOn) is > 0 and var n ? $"{n:N0} か所を出しません" : "全部を出します",
        LibrarySetupStep.Names => Names.Count(n => n.IsUnsure) is > 0 and var n ? $"{n:N0} 個は、決めないまま進みます" : "",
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
    [NotifyPropertyChangedFor(nameof(Heading))]
    public partial IReadOnlyList<SetupNameRow> Names { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<SetupReading> Readings { get; private set; } = [];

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
        (_works, _sorted, _plan, _looking, _inside) = (null, null, null, null, null);
        (Skips, Names, Readings) = ([], [], []);
        Parts.Clear();
        _questionRows.Clear();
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
    private void Next() => GoTo(Step == LibrarySetupStep.Skips && Names.Count == 0 ? LibrarySetupStep.Check : Step + 1);

    [RelayCommand]
    private void Back() => GoTo(Step == LibrarySetupStep.Check && Names.Count == 0 ? LibrarySetupStep.Skips : Step - 1);

    internal void GoTo(LibrarySetupStep step)
    {
        Step = step;
        SearchText = "";
        (_looking, _inside) = (null, null);
        RaiseSteps();
        NextCommand.NotifyCanExecuteChanged();
        ShowQuestions();
        ShowCards();
        Save(_choices with { Step = step });
    }

    /// <summary>選んだことを全部忘れて、1 段目から。</summary>
    [RelayCommand]
    private async Task RestartAsync()
    {
        if (!_host.Dialogs.Confirm("最初からやり直しますか？", "ここで選んだフォルダー・名前の意味・分け方を忘れます。作品のファイルと、ライブラリの一覧は変わりません。", [], "やり直す"))
            return;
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
        var meanings = sorted.Places.Where(p => p.Guess != NameMeaning.None).ToDictionary(p => BundleChoices.PlaceKey(p.Folder), p => p.Guess);
        foreach (var (key, meaning) in _choices.Meanings)
            meanings[key] = meaning;
        var choices = new BundleChoices(meanings, new Dictionary<string, FolderChoice>(_choices.Parts, StringComparer.OrdinalIgnoreCase));
        var plan = await Task.Run(() => new BundlePlanner(sorted.Tree, sorted.Rules, choices).Plan());
        if (round != _round)
            return;
        _plan = plan;
        // 分け直しても、見ているフォルダーと開いているまとまりはそのまま
        _looking = _looking is { } look ? plan.Questions.FirstOrDefault(q => q.Folder.Path == look.Path)?.Folder : null;
        _inside = _inside is { } inside ? plan.Bundles.FirstOrDefault(b => b.Key == inside.Key) : null;
        ShowQuestions();
        ShowCards();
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

    private void ShowNames()
    {
        var sorted = _sorted!;
        var rows = sorted.Rules.Rules.Select(r => new SetupNameRow(r.Key, r.Label, $"{r.Folders:N0} フォルダー・{r.Works:N0} 件", string.Join("、", r.Examples), r.Why, r.Guess,
                [.. r.Values.Take(6)], r.Examples, OnMeaningChosen))
            .Concat(sorted.Places.Select(p => new SetupNameRow(BundleChoices.PlaceKey(p.Folder), $"「{p.Folder.Name}」の中のフォルダー", $"{p.Folders:N0} フォルダー・{p.Works:N0} 件",
                string.Join("、", p.Examples), p.Guess == NameMeaning.Person ? "作者として知っている名前が多くありました。" : "印がないので、名前からは決められませんでした。", p.Guess, p.Examples, p.Examples, OnMeaningChosen)))
            .ToList();
        if (!rows.Select(r => (r.Key, r.Count)).SequenceEqual(Names.Select(n => (n.Key, n.Count))))
            Names = rows;
        foreach (var row in Names)
            row.Show(_choices.Meanings.TryGetValue(row.Key, out var chosen) ? chosen : row.Guess, _choices.Meanings.ContainsKey(row.Key));
        if (Step == LibrarySetupStep.Names && Names.Count == 0)
            Step = LibrarySetupStep.Check;
        ShowReadings();
        RaiseSteps();
    }

    private void OnMeaningChosen(SetupNameRow row, NameMeaning meaning)
    {
        row.Show(meaning, isChosen: true);
        Save(_choices with { Meanings = new Dictionary<string, NameMeaning>(_choices.Meanings) { [row.Key] = meaning } });
        ShowReadings();
        _ = PlanAsync();
    }

    private void ShowReadings()
    {
        Readings = [.. Meanings.Select(m => new SetupReading(m.Label, m.What,
            [.. Names.Where(n => n.Meaning == m.Meaning).SelectMany(n => (m.Meaning == NameMeaning.None ? n.Raw : n.Names).Take(3)).Distinct().Take(12)])).Where(r => r.Names.Count > 0)];
        OnPropertyChanged(nameof(FootNote));
    }

    private void ShowQuestions()
    {
        var questions = _plan?.Questions ?? [];
        foreach (var question in questions.Where(q => q.IsUnsure))
            _unsure.Add(question.Folder.Path);
        var ordered = questions.OrderByDescending(q => q.Folder.Total).ToList();
        var first = ordered.Where(q => _unsure.Contains(q.Folder.Path)).Select(RowOf).ToList(); // 選んだあとも、押した行は上に残す
        var rest = ordered.Where(q => !_unsure.Contains(q.Folder.Path)).ToList();
        _more.Text = first.Count > 0 ? $"ほかの {rest.Count:N0} か所" : $"{rest.Count:N0} か所の分け方";
        List<SetupPartRow> rows = [.. first];
        if (rest.Count > 0)
            rows.Add(_more);
        if (_more.IsOpen)
            rows.AddRange(rest.Select(RowOf));
        Sync(Parts, rows);
        OnPropertyChanged(nameof(FootNote));
        OnPropertyChanged(nameof(HasNoParts));

        SetupQuestionRow RowOf(FolderQuestion question)
        {
            if (!_questionRows.TryGetValue(question.Folder.Path, out var row))
                _questionRows[question.Folder.Path] = row = new SetupQuestionRow(question.Folder.Path, PlaceOf(question.Folder), new RelayCommand(() => LookAt(question.Folder.Path)));
            Fill(row, question);
            return row;
        }
    }

    public bool HasNoParts => Parts.Count == 0 && !IsBusy;

    /// <summary>「作品 › 漫画」（入れたフォルダーからの道筋）。</summary>
    private static string PlaceOf(BundleFolder folder) => folder.Parent is { } up ? PlaceOf(up) + " › " + folder.Name : folder.Name;

    private void Fill(SetupQuestionRow row, FolderQuestion question)
    {
        var folder = question.Folder;
        var chosen = _choices.Parts.GetValueOrDefault(folder.Path);
        (row.IsUnsure, row.Badge) = (question.IsUnsure, question.IsUnsure ? "迷いました" : question.IsChosen ? "自分で選びました" : "");
        row.Count = $"カード {question.Bundles:N0} 枚";
        row.IsLooking = _looking?.Path == folder.Path;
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

        static SetupWay Way(string label, bool selected, Action choose) => new(label, null, choose) { IsSelected = selected };
    }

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
        Save(_choices with { Parts = parts });
        (_looking, _inside) = (folder, null);
        _ = PlanAsync();
    }

    private void LookAt(string path)
    {
        _looking = _looking?.Path == path ? null : _plan?.Questions.FirstOrDefault(q => q.Folder.Path == path)?.Folder;
        _inside = null;
        foreach (var row in _questionRows.Values)
            row.IsLooking = _looking?.Path == row.Path;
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

    partial void OnSearchTextChanged(string value) => ShowCards();

    private void ShowCards()
    {
        IsNarrowed = _looking is not null || _inside is not null;
        if (_plan is not { } plan || !ShowsCards)
        {
            (Cards, CardsTitle, CardsCount) = ([], "", "");
            return;
        }
        var words = SearchText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (_inside is { } inside)
        {
            Cards = [.. inside.Items.Where(i => Matches(i.Name)).Select(CardOf)];
            (CardsTitle, CardsCount) = (inside.Title, SetupCard.CountOf(inside.Items));
            return;
        }
        var bundles = _looking is { } look ? plan.Bundles.Where(b => IsInside(b.Place.Path, look.Path)) : plan.Bundles;
        Cards = [.. bundles.Where(b => Matches($"{b.Title} {b.Person} {b.Period}")).Select(CardOf)];
        (CardsTitle, CardsCount) = (_looking is { } at ? $"「{at.Name}」の中" : IsResult ? "全部" : "できあがり", $"まとまり {Cards.Count:N0} 枚");

        bool Matches(string text) => words.All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase));
    }

    private SetupCard CardOf(Bundle bundle)
    {
        return new SetupCard(bundle.Title, Note, $"{bundle.Title}\n{bundle.Place.Path}", () => CoversOf(bundle.Items), bundle, null);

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

    private SetupCard CardOf(BundleItem item) => new(item.Name, () => item.Date.ToString("yyyy/M/d", System.Globalization.CultureInfo.InvariantCulture), item.Name, () => CoversOf([item]), null, item);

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
            await _host.Open(work, [.. (_inside?.Items ?? card.Bundle?.Items ?? []).Select(i => i.Tag).OfType<WorkSummary>()], _inside?.Title ?? card.Title);
    }

    /// <summary>まとまりの中 → フォルダー 1 つの分 → 全部。</summary>
    [RelayCommand]
    private void Widen()
    {
        if (_inside is not null)
            _inside = null;
        else if (_looking is { } look)
            LookAt(look.Path);
        SearchText = "";
        ShowCards();
    }

    /// <summary>画面書き出し・テスト用: 迷わなかった所も開いておく。</summary>
    internal void OpenRest()
    {
        if (!_more.IsOpen)
            _more.Toggle.Execute(null);
    }
}
