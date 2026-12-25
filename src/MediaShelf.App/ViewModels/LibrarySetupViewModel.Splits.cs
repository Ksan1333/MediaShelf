using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- さらに分ける（2026-12-25 ユーザー「基準をユーザーが選んで自動で分割できるように各メディア対応してほしい」「すべていれよう」） ----
public sealed partial class LibrarySetupViewModel
{
    /// <summary>これより短く終わりそうなら、聞かずに読む（秒）。長いものは、時間を書いたボタンを出す。</summary>
    private const double SoonEnough = 60;

    /// <summary>この基準で分けられる作品がこれより少ない種類には、その基準を出さない（割合）。</summary>
    private const double LeastFit = 0.2;

    private static readonly TimeSpan SplitEvery = TimeSpan.FromSeconds(3);

    private readonly Dictionary<(string Kind, SplitBy By), SetupSplitRow> _splitRows = [];
    private readonly Dictionary<string, SetupSortRow> _splitKindRows = new(StringComparer.Ordinal);

    /// <summary>読もうとして読めなかった作品（何度も勝手に読まない）。</summary>
    private readonly Dictionary<(string Kind, SplitBy By), HashSet<string>> _failed = [];

    /// <summary>よく出てくる言葉とタグ（基準を選んだときに 1 度だけ探す）。</summary>
    private readonly Dictionary<(string Kind, SplitBy By), IReadOnlyList<string>> _offers = [];

    /// <summary>読んでいる基準（頼んだときの印）と、使う人が止めた基準。</summary>
    private readonly Dictionary<(string Kind, SplitBy By), object> _asked = [];
    private readonly HashSet<(string Kind, SplitBy By)> _stopped = [];

    /// <summary>作品を読まずに分かる分を、もう入れたものと、今入れているもの。</summary>
    private readonly HashSet<Trait> _filled = [], _filling = [];

    /// <summary>全部を見る画面で、種類の中を絞っているもの。</summary>
    private readonly Dictionary<SplitBy, string> _narrowed = [];

    private Divided? _divided;
    private Sorted? _loaded;
    private string? _splitKind;
    private (string Kind, SplitBy By, string Part)? _part;
    private bool _hasFixed;

    /// <summary>次に分け終わったら、カードも作り直す・読んでいない分を調べる。</summary>
    private bool _toShow, _toPrepare;
    private long _dividedAt;
    private TimeSpan _divideTook;
    private IReadOnlyList<HashSet<BundleItem>> _narrowedTo = [];

    /// <summary>種類の中を基準で分けた結果。</summary>
    /// <param name="Kept">分けたあとの種類 → 作品。</param>
    /// <param name="Cards">種類 → まとまりの枚数。</param>
    /// <param name="PartCards">種類の中に残ったもの → まとまりの枚数。</param>
    private sealed record Divided(KindSplitter Splitter, IReadOnlyDictionary<string, List<BundleItem>> Kept, IReadOnlyDictionary<string, int> Cards,
        IReadOnlyDictionary<(string Kind, SplitBy By, string Part), int> PartCards);

    /// <summary>作品を読む所がないとき（材料なし）。</summary>
    private sealed class NoSource : ISplitSource
    {
        public string? Trait(WorkSummary work, Trait trait) => null;

        public SeenState Seen(WorkSummary work) => SeenState.New;
    }

    public bool IsSplits => Step == LibrarySetupStep.Splits;

    /// <summary>左に種類、右に基準を出す（分かれたものの中を見ている間は、カードを広く出す）。</summary>
    public bool ShowsSplits => IsSplits && _part is null;

    [ObservableProperty]
    public partial IReadOnlyList<SetupSortRow> SplitKinds { get; private set; } = [];

    [ObservableProperty]
    public partial string SplitTitle { get; private set; } = "";

    [ObservableProperty]
    public partial string SplitCount { get; private set; } = "";

    /// <summary>選べる基準（おすすめ・すぐ分かる・ファイルを読む・AI が見る）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SetupWayGroup> SplitChoices { get; private set; } = [];

    public ObservableCollection<SetupSplitRow> SplitRows { get; } = [];

    public bool HasNoSplits => SplitRows.Count == 0;

    /// <summary>全部を見る画面で、種類の中を絞る札（「エロかどうか：すべて・R18 120・一般 12」）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SetupWayGroup> PartFilters { get; private set; } = [];

    /// <summary>裏で読んでいる作業（テスト・画面書き出し用）。</summary>
    internal Task Reading { get; private set; } = Task.CompletedTask;

    private IReadOnlyList<SplitRule> RulesOf(string kind) => _choices.Splits.GetValueOrDefault(kind) ?? [];

    private string KindOf(BundleItem item) => _divided?.Splitter.KindOf(item) ?? "";

    // ---- 計算 ----

    /// <summary>基準か直したものを変えたとき: 種類の中を分け直す。</summary>
    /// <param name="quietly">読んだ分を足すだけ（ボタンを止めず、見ているカードも変えない）。</param>
    private Task DivideAsync(bool quietly = false)
    {
        var round = ++_round;
        return Working = RunAsync();

        async Task RunAsync()
        {
            if (_sorted is not { } sorted || _plan is not { } plan || _kinds is not { } sorter)
                return;
            if (!quietly)
                (IsBusy, BusyText, _toShow, _toPrepare) = (true, "分けています…", true, true);
            var divided = await DivideAsync(sorted, plan, sorter);
            if (round != _round)
                return;
            _divided = divided;
            ShowFilters();
            ShowSplits();
            if (_toShow || Step >= LibrarySetupStep.Check && !IsReadingNow)
                ShowCards(quietly: !_toShow);
            (_toShow, IsBusy) = (false, false);
            if (_toPrepare)
                await PrepareAsync();
        }
    }

    /// <summary>分ける（裏で）。覚えていることは、作品の一覧が変わるたびに 1 度だけ出してくる。</summary>
    private async Task<Divided> DivideAsync(Sorted sorted, BundlePlan plan, KindSorter sorter)
    {
        var rules = _choices.Splits.Where(s => s.Value.Count > 0 && sorter.Find(s.Key) is not null).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
        if (rules.Count > 0 && _host.Reader is { } reader && !ReferenceEquals(_loaded, sorted))
        {
            _loaded = sorted;
            _filled.Clear();
            var works = await Task.Run(() => sorted.Items.Select(i => i.Tag).OfType<WorkSummary>().ToList());
            await reader.LoadAsync(works);
        }
        var (fixes, source) = (_choices.Fixes, (ISplitSource?)_host.Reader ?? new NoSource());
        var wordless = rules.SelectMany(r => r.Value.Where(x => Splits.HasWords(x.By)).Select(x => (Kind: r.Key, x.By))).Where(k => !_offers.ContainsKey(k)).ToList();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (divided, offers) = await Task.Run(() =>
        {
            var people = new Lazy<Dictionary<BundleItem, string>>(() => PeopleOf(plan));
            var splitter = new KindSplitter(sorted.Tree.SelectMany(t => t.AllItems()), sorter, rules, new SplitContext(source, i => people.Value.GetValueOrDefault(i), fixes, DateTime.Today));
            var kept = plan.Bundles.SelectMany(b => b.Items).GroupBy(splitter.KindOf).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var cards = plan.Bundles.SelectMany(b => b.Items.Select(splitter.KindOf).Distinct()).CountBy(k => k).ToDictionary();
            return (new Divided(splitter, kept, cards, rules.Count == 0 ? new Dictionary<(string, SplitBy, string), int>() : PartCardsOf(plan, splitter, rules)),
                wordless.Select(k => (k, Words: OffersOf(splitter.Entered(k.Kind), k.By))).ToList());
        });
        foreach (var (key, words) in offers)
            _offers[key] = words;
        (_dividedAt, _divideTook) = (Environment.TickCount64, clock.Elapsed);
        return divided;
    }

    /// <summary>人のまとまりに入っている作品 → その人。</summary>
    private static Dictionary<BundleItem, string> PeopleOf(BundlePlan plan)
    {
        var people = new Dictionary<BundleItem, string>(ReferenceEqualityComparer.Instance);
        foreach (var bundle in plan.Bundles)
        {
            var person = bundle.Person ?? (bundle.Meaning == NameMeaning.Person || bundle.Origin == BundleOrigin.Person ? bundle.Title : null);
            if (person is not null)
                foreach (var item in bundle.Items)
                    people[item] = person;
        }
        return people;
    }

    private static Dictionary<(string, SplitBy, string), int> PartCardsOf(BundlePlan plan, KindSplitter splitter, Dictionary<string, IReadOnlyList<SplitRule>> rules)
    {
        var bundleOf = new Dictionary<BundleItem, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < plan.Bundles.Count; i++)
            foreach (var item in plan.Bundles[i].Items)
                bundleOf[item] = i;
        var cards = new Dictionary<(string, SplitBy, string), int>();
        foreach (var kind in rules.Keys)
            foreach (var outcome in splitter.Of(kind))
                foreach (var share in outcome.Shares)
                    cards[(kind, outcome.Rule.By, share.Part)] = share.Items.Where(i => splitter.KindOf(i) == kind && bundleOf.ContainsKey(i)).Select(i => bundleOf[i]).Distinct().Count();
        return cards;
    }

    private bool IsReadingNow => _host.Reader?.Progress is not null;

    // ---- 出す ----

    private void ShowSplits()
    {
        if (!IsSplits || _divided is not { } divided || _kinds is not { } sorter)
        {
            (SplitKinds, SplitChoices, SplitTitle, SplitCount) = ([], [], "", "");
            SplitRows.Clear();
            return;
        }
        var kinds = sorter.Kinds.Where(k => divided.Splitter.Entered(k.Key).Count > 0).ToList();
        if (_splitKind is null || kinds.All(k => k.Key != _splitKind))
            _splitKind = (kinds.FirstOrDefault(k => RulesOf(k.Key).Count > 0) ?? kinds.FirstOrDefault())?.Key;
        List<SetupSortRow> rows = [.. kinds.Select(k => _splitKindRows.TryGetValue(k.Key, out var row) && row.Title == k.Name ? row : _splitKindRows[k.Key] = NewRow(k))];
        if (!rows.SequenceEqual(SplitKinds))
            SplitKinds = rows;
        foreach (var row in SplitKinds)
        {
            var (kept, entered, rules) = (divided.Kept.GetValueOrDefault(row.Key) ?? [], divided.Splitter.Entered(row.Key), RulesOf(row.Key));
            row.IsLooking = row.Key == _splitKind;
            row.Count = SetupCard.CountOf(kept);
            var moved = entered.Count - kept.Count;
            row.Why = rules.Count == 0 ? "分けていません" : "分け方：" + string.Join("・", rules.Select(r => Splits.Of(r.By).Label)) + (moved > 0 ? $"。{moved:N0} 件は、ほかの種類へ入れます" : "");
        }
        ShowSplitRows(divided, sorter);

        SetupSortRow NewRow(BundleKind kind) => new(kind.Key, kind.Name, "", SetupLineRow.FilesOf(Spread(divided.Splitter.Entered(kind.Key), 3)), WaysOfOwn(kind.Key),
            () => CoversOf(_divided?.Splitter.Entered(kind.Key) ?? []), () => [], LookAtKind);
    }

    /// <summary>初めから終わりまでの、離れた所から（同じフォルダーのものばかりにしない）。</summary>
    private static IEnumerable<BundleItem> Spread(IReadOnlyList<BundleItem> items, int count) =>
        items.Count <= count ? items : Enumerable.Range(0, count).Select(i => items[(int)((long)items.Count * i / count)]);

    private void LookAtKind(SetupSortRow row)
    {
        _splitKind = row.Key;
        ShowSplits();
        Working = PrepareAsync();
    }

    private void ShowSplitRows(Divided divided, KindSorter sorter)
    {
        if (_splitKind is not { } key || sorter.Find(key) is not { } kind)
        {
            (SplitChoices, SplitTitle, SplitCount) = ([], "", "");
            SplitRows.Clear();
            return;
        }
        var (entered, rules) = (divided.Splitter.Entered(key), RulesOf(key));
        (SplitTitle, SplitCount) = ($"「{kind.Name}」を何で分けますか？", SetupCard.CountOf(entered));

        // 基準の札（並びが同じなら、選んだ印だけを変える）
        var counts = entered.CountBy(i => i.Kind).ToList();
        var offered = Splits.All.Where(a => rules.Any(r => r.By == a.By) || _host.Reader?.Offers(a.By) != false && IsUseful(a)).ToList();
        var first = Splits.Recommended(divided.Splitter.MostOf(key)).Where(by => offered.Any(a => a.By == by)).ToList();
        var groups = new (string Label, SplitCost? Cost)[] { ("おすすめ", null), ("すぐ分かる", SplitCost.Known), ("ファイルを読む", SplitCost.Read), ("AI が見る", SplitCost.Ai) }
            .Select(g => (g.Label, Abouts: g.Cost is null ? first.Select(Splits.Of).ToList() : offered.Where(a => a.Cost == g.Cost && !first.Contains(a.By)).ToList()))
            .Where(g => g.Abouts.Count > 0).ToList();
        if (!groups.SelectMany(g => g.Abouts.Select(a => (g.Label, a.Label))).SequenceEqual(SplitChoices.SelectMany(g => g.Ways.Select(w => (g.Label, w.Label)))))
            SplitChoices = [.. groups.Select(g => new SetupWayGroup(g.Label, [.. g.Abouts.Select(a => new SetupWay(a.Label, a.Help, () => ToggleSplit(a.By)))]))];
        foreach (var way in SplitChoices.SelectMany(g => g.Ways))
            way.IsSelected = rules.Any(r => Splits.Of(r.By).Label == way.Label);

        var rows = new List<SetupSplitRow>();
        foreach (var outcome in divided.Splitter.Of(key))
        {
            if (!_splitRows.TryGetValue((key, outcome.Rule.By), out var row))
                _splitRows[(key, outcome.Rule.By)] = row = new(this, key, Splits.Of(outcome.Rule.By));
            Fill(row, outcome, kind, sorter);
            rows.Add(row);
        }
        Sync(SplitRows, rows);
        OnPropertyChanged(nameof(HasNoSplits));
        ShowReading();

        bool IsUseful(SplitAbout about) => counts.Where(c => about.Fits(c.Key)).Sum(c => c.Value) >= Math.Max(1, entered.Count * LeastFit) && about.By switch
        {
            SplitBy.Tags => entered.Any(i => i.Tag is WorkSummary { Tags.Count: > 0 }),
            SplitBy.ShotYear or SplitBy.Burst => entered.Any(i => i.IsShot),
            _ => true,
        };
    }

    private void Fill(SetupSplitRow row, SplitOutcome outcome, BundleKind kind, KindSorter sorter)
    {
        row.ShowEdge(outcome.Edge);
        if (row.HasWords && !row.Words.Select(w => w.Label).SequenceEqual(outcome.Rule.Words))
            row.Words = [.. outcome.Rule.Words.Select(w => new SetupWay(w, "押すと外します", () => ChangeSplit(row, r => r with { Words = [.. r.Words.Where(x => x != w)] })))];
        if (row.HasWords && row.Suggestions.Count == 0 && _offers.TryGetValue((kind.Key, row.By), out var offers))
            row.Suggestions = [.. offers.Select(w => new SetupWay(w, null, () => ToggleSplitWord(row, w)))];
        foreach (var offer in row.Suggestions)
            offer.IsSelected = outcome.Rule.Words.Contains(offer.Label, StringComparer.CurrentCultureIgnoreCase);
        (row.Unread, row.UnreadKinds, row.UnreadText) = (outcome.Unread, [.. outcome.Unread.CountBy(i => i.Kind)], SetupCard.CountOf(outcome.Unread));
        row.Outside = outcome.Outside > 0 ? $"ほかの {outcome.Outside:N0} 件は、この基準では分けられないので、「{kind.Name}」のままにします" : "";
        var shares = new List<SetupShareRow>();
        foreach (var share in outcome.Shares)
        {
            var one = row.Shares.FirstOrDefault(s => s.Part == share.Part) ?? new SetupShareRow(share.Part, s => GoalsOf(row, s), s => LookInside(row, s));
            var goal = outcome.Rule.Goes.TryGetValue(share.Part, out var to) && to != kind.Key ? sorter.Find(to) : null;
            (one.Label, one.Count, one.Files) = (Splits.LabelOf(row.By, share.Part, outcome.Edge), SetupCard.CountOf(share.Items), SetupLineRow.FilesOf(Spread(share.Items, 3)));
            (one.Chosen, one.IsMoved) = (goal is null ? $"「{kind.Name}」のまま" : $"「{goal.Name}」へ入れる", goal is not null);
            if (one.Covers.Count < Math.Min(4, share.Items.Count) || !share.Items.Contains(one.Items.FirstOrDefault()!, ReferenceEqualityComparer.Instance))
                one.Covers = CoversOf(share.Items);
            one.Items = share.Items;
            shares.Add(one);
        }
        Sync(row.Shares, shares);
    }

    /// <summary>分かれたものの入れ先。</summary>
    private IReadOnlyList<SetupWay> GoalsOf(SetupSplitRow row, SetupShareRow share)
    {
        if (_kinds is not { } sorter || sorter.Find(row.Kind) is not { } kind)
            return [];
        var now = RulesOf(row.Kind).FirstOrDefault(r => r.By == row.By)?.Goes.GetValueOrDefault(share.Part) ?? kind.Key;
        return [new SetupWay($"「{kind.Name}」のまま", "種類は変えず、最後の画面で絞り込めるようにします", () => Send(null)) { IsSelected = now == kind.Key },
            .. sorter.Kinds.Where(k => k != kind && share.Items.Any(i => k.Holds(i.Kind))).Select(k => new SetupWay($"「{k.Name}」へ入れる", null, () => Send(k.Key)) { IsSelected = now == k.Key }),
            new SetupWay("新しい種類を作る…", "名前を付けて、そこへ入れます", () =>
            {
                if (AddKind() is { } added)
                    Send(added, isNew: true);
            })];

        void Send(string? to, bool isNew = false) => ChangeSplit(row, r =>
        {
            var goes = new Dictionary<string, string>(r.Goes);
            if (to is null)
                goes.Remove(share.Part);
            else
                goes[share.Part] = to;
            return r with { Goes = goes };
        }, isNew);
    }

    // ---- 選ぶ ----

    /// <summary>基準を足す・やめる。</summary>
    internal void ToggleSplit(SplitBy by)
    {
        if (_splitKind is not { } key || _kinds is not { } sorter || sorter.Find(key) is not { } kind)
            return;
        var rules = RulesOf(key);
        var isOn = rules.Any(r => r.By == by);
        SaveRules(key, isOn ? [.. rules.Where(r => r.By != by)] : [.. rules, new SplitRule(by) { Goes = Splits.Suggest(by, kind, sorter.Kinds) }]);
        _stopped.Remove((key, by));
        if (isOn)
            Unask(key, by);
        _ = DivideAsync();
    }

    /// <summary>やめた基準のために、裏で読み続けない。</summary>
    private void Unask(string kind, SplitBy by)
    {
        if (!_asked.Remove((kind, by)))
            return;
        if (_asked.Count == 0)
            StopReading();
        else if (Splits.Of(by).Needs is { } trait && _splitRows.TryGetValue((kind, by), out var row))
            _host.Reader?.Drop([.. row.Unread.Select(i => i.Tag).OfType<WorkSummary>().Select(w => (w, trait))]);
    }

    private void ChangeSplit(SetupSplitRow row, Func<SplitRule, SplitRule> change, bool hasNewKind = false)
    {
        SaveRules(row.Kind, [.. RulesOf(row.Kind).Select(r => r.By == row.By ? change(r) : r)]);
        _ = hasNewKind ? PlanAsync() : DivideAsync();
    }

    private void SaveRules(string kind, IReadOnlyList<SplitRule> rules)
    {
        var splits = new Dictionary<string, IReadOnlyList<SplitRule>>(_choices.Splits);
        if (rules.Count > 0)
            splits[kind] = rules;
        else
            splits.Remove(kind);
        Save(_choices with { Splits = splits });
    }

    internal void SetSplitEdge(SetupSplitRow row, int edge) => ChangeSplit(row, r => r with { Edge = edge });

    internal void AddSplitWord(SetupSplitRow row, string word) => ChangeSplit(row, r => r.Words.Contains(word, StringComparer.CurrentCultureIgnoreCase) ? r : r with { Words = [.. r.Words, word] });

    private void ToggleSplitWord(SetupSplitRow row, string word)
    {
        if (row.Suggestions.First(w => w.Label == word).IsSelected)
            ChangeSplit(row, r => r with { Words = [.. r.Words.Where(w => !w.Equals(word, StringComparison.CurrentCultureIgnoreCase))] });
        else
            AddSplitWord(row, word);
    }

    /// <summary>種類の中の名前によくある言葉か、よく付いているタグ。</summary>
    private static IReadOnlyList<string> OffersOf(IReadOnlyList<BundleItem> items, SplitBy by)
    {
        const int Most = 10;
        return by == SplitBy.Words ? SplitNames.CommonWords(items.Select(i => i.Name), Most)
            : [.. items.Select(i => i.Tag).OfType<WorkSummary>().SelectMany(w => w.Tags).CountBy(t => t).OrderByDescending(t => t.Value).ThenBy(t => t.Key, StringComparer.Ordinal).Take(Most).Select(t => t.Key)];
    }

    // ---- 読む ----

    /// <summary>読まずに分かる分を入れ、すぐ終わる分は聞かずに読み始める。</summary>
    private async Task PrepareAsync()
    {
        _toPrepare = false;
        if (!IsSplits || _splitKind is not { } key || _host.Reader is not { } reader || _divided is null || _sorted is not { } sorted)
            return;
        var missing = SplitRows.Where(r => r.Unread.Count > 0).Select(r => r.About.Needs).OfType<Trait>().Distinct().Where(t => !_filled.Contains(t)).ToList();
        if (missing.Count > 0)
        {
            var works = await Task.Run(() => sorted.Items.Select(i => i.Tag).OfType<WorkSummary>().ToList());
            foreach (var trait in missing.Where(t => !_filled.Contains(t)))
            {
                Trait[] both = trait is Trait.Photo or Trait.Subject ? [Trait.Photo, Trait.Subject] : [trait]; // この 2 つは 1 度に入る
                _filled.UnionWith(both);
                _filling.UnionWith(both);
                ShowReading();
                await reader.FillAsync(trait, works);
                _filling.ExceptWith(both);
            }
            while (IsBusy)
                await Working; // 選び直している途中なら、それが終わってから
            if (!ReferenceEquals(sorted, _sorted))
                return; // 作品の一覧が変わった: 分け直したほうで、もう一度調べる
            _toPrepare = true;
            await DivideAsync(quietly: true);
            return;
        }
        foreach (var row in SplitRows.Where(r => r.Kind == key && r.About.Needs is { } t && !_filling.Contains(t) && !_asked.ContainsKey((r.Kind, r.By)) && !_stopped.Contains((r.Kind, r.By))).ToList())
            if (Fresh(row) is { Count: > 0, Seconds: <= SoonEnough } && reader.BlockOf(row.About.Needs!.Value) is null)
                ReadSplit(row);
        ShowReading();
    }

    /// <summary>まだ見ていないものの数と、見るのにかかる見込み（読めなかったものは除く）。</summary>
    private (int Count, double Seconds) Fresh(SetupSplitRow row)
    {
        if (row.About.Needs is not { } trait || _host.Reader is not { } reader)
            return (0, 0);
        var failed = _failed.TryGetValue((row.Kind, row.By), out var ids) ? row.Unread.Where(i => i.Tag is WorkSummary w && ids.Contains(w.Id)).CountBy(i => i.Kind).ToDictionary() : [];
        var fresh = row.UnreadKinds.Select(k => (k.Key, Count: k.Value - failed.GetValueOrDefault(k.Key))).ToList();
        return (fresh.Sum(k => k.Count), fresh.Sum(k => k.Count * reader.SecondsOf(trait, k.Key)));
    }

    /// <summary>「残りを見る」。</summary>
    internal void ReadSplit(SetupSplitRow row)
    {
        if (_host.Reader is { } reader && row.About.Needs is { } trait && row.Unread.Count > 0)
            Reading = ReadAsync(reader, row, trait);
    }

    private async Task ReadAsync(ISplitReader reader, SetupSplitRow row, Trait trait)
    {
        var (key, works, mark) = ((row.Kind, row.By), row.Unread.Select(i => i.Tag).OfType<WorkSummary>().ToList(), new object());
        _asked[key] = mark;
        _stopped.Remove(key);
        _failed.Remove(key);
        row.FirstUnread = row.Unread.Count;
        var reading = reader.ReadAsync([.. works.Select(w => (w, trait))]);
        ShowReading();
        var isDone = await reading;
        if (_asked.GetValueOrDefault(key) != mark)
            return; // 途中でやめた
        _asked.Remove(key);
        if (!isDone)
            _stopped.Add(key);
        else if (works.Where(w => reader.Trait(w, trait) is null).Select(w => w.Id).ToHashSet(StringComparer.Ordinal) is { Count: > 0 } left)
            _failed[key] = left;
        while (IsBusy)
            await Working; // 選び直している途中なら、それが終わってから
        await DivideAsync(quietly: true);
    }

    internal void StopReading() => _host.Reader?.Stop();

    /// <summary>読んでいる間、ときどき呼ばれる。</summary>
    private void OnReading()
    {
        ShowReading();
        OnPropertyChanged(nameof(FootNote));
        var gap = Math.Max(SplitEvery.TotalMilliseconds, _divideTook.TotalMilliseconds * 10);
        if (IsReadingNow && ShowsSplits && !IsBusy && Environment.TickCount64 - _dividedAt > gap)
            _ = DivideAsync(quietly: true);
    }

    /// <summary>「まだ見ていないものが 1,204 冊あります」と、見るボタンか進み具合。</summary>
    private void ShowReading()
    {
        var reader = _host.Reader;
        foreach (var row in SplitRows)
        {
            var (status, label, fix, action, isReading) = ("", "", "", (System.Windows.Input.ICommand?)null, false);
            if (row.Unread.Count > 0 && row.About.Needs is { } trait && reader is not null)
            {
                var count = row.UnreadText;
                if (_asked.ContainsKey((row.Kind, row.By)))
                {
                    isReading = true;
                    row.FirstUnread = Math.Max(row.FirstUnread, row.Unread.Count);
                    status = reader.Progress switch
                    {
                        null => $"始めています… あと {count}",
                        { Rest: { } rest } => $"あと {count}・{rest}",
                        var progress => $"{(row.About.Cost == SplitCost.Ai ? "AI が見ています" : "ファイルを読んでいます")}… あと {count}・残り {TimeText(progress.SecondsLeft)}",
                    };
                    row.Percent = 100.0 * (row.FirstUnread - row.Unread.Count) / row.FirstUnread;
                }
                else if (_filling.Contains(trait))
                {
                    status = "前に見た結果を探しています…";
                }
                else if (reader.BlockOf(trait) is { } block)
                {
                    (status, fix, action) = ($"まだ見ていないもの：{count}。{block.Text}", block.ActionLabel ?? "", block.Action);
                }
                else
                {
                    var fresh = Fresh(row);
                    (status, label) = fresh.Count == 0
                        ? ($"読めなかったもの：{count}（使っている途中か、ディスクがつながっていません）", "もう一度見る")
                        : ($"まだ見ていないもの：{count}", $"残りを見る（{TimeText(fresh.Seconds)}）");
                }
            }
            (row.Status, row.ReadLabel, row.FixLabel, row.FixAction, row.IsReading) = (status, label, fix, action, isReading);
        }
    }

    /// <summary>見込みの時間（「1 分ほど」「およそ 25 分」「およそ 3 時間 20 分」）。</summary>
    internal static string TimeText(double seconds)
    {
        if (seconds < 75)
            return "1 分ほど";
        if (seconds < 3600)
            return $"およそ {Math.Ceiling(seconds / 60):0} 分";
        var tens = (int)Math.Round(seconds / 600);
        return $"およそ {tens / 6} 時間" + (tens % 6 > 0 && tens < 60 ? $" {tens % 6 * 10} 分" : "");
    }

    // ---- 分かれたものの中を見て、1 つずつ直す ----

    private void LookInside(SetupSplitRow row, SetupShareRow share)
    {
        (_part, _hasFixed) = ((row.Kind, row.By, share.Part), false);
        SearchText = "";
        RaisePart();
        ShowCards();
    }

    private void RaisePart()
    {
        OnPropertyChanged(nameof(ShowsSplits));
        OnPropertyChanged(nameof(ShowsCards));
    }

    /// <summary>中から戻る。直したものがあれば、分け直す。</summary>
    private void LeavePart()
    {
        if (_part is null)
            return;
        _part = null;
        RaisePart();
        if (_hasFixed)
            _ = DivideAsync();
        _hasFixed = false;
    }

    private SplitShare? ShareOf((string Kind, SplitBy By, string Part) part) => _divided?.Splitter.Of(part.Kind).FirstOrDefault(o => o.Rule.By == part.By)?.Shares.FirstOrDefault(s => s.Part == part.Part);

    private int EdgeOf((string Kind, SplitBy By, string Part) part) => _divided?.Splitter.Of(part.Kind).FirstOrDefault(o => o.Rule.By == part.By)?.Edge ?? 0;

    private SetupCard FixableCardOf(BundleItem item, (string Kind, SplitBy By, string Part) part, int edge)
    {
        var card = CardOf(item);
        if (item.Tag is not WorkSummary work)
            return card;
        SetupFix? fix = null;
        card.Fix = fix = new SetupFix(() => FixesOf(fix!, work, part, edge));
        Fill(fix, work, part, edge);
        return card;
    }

    private void Fill(SetupFix fix, WorkSummary work, (string Kind, SplitBy By, string Part) part, int edge)
    {
        var own = _choices.Fixes.GetValueOrDefault(work.Id)?.GetValueOrDefault(part.By);
        (fix.Label, fix.IsOwn) = (Splits.LabelOf(part.By, own ?? part.Part, edge), own is not null);
    }

    /// <summary>直す先: この基準で分かれるもの全部と、直したものを「おまかせ」に戻すもの。</summary>
    private IReadOnlyList<SetupWay> FixesOf(SetupFix fix, WorkSummary work, (string Kind, SplitBy By, string Part) part, int edge)
    {
        var outcome = _divided?.Splitter.Of(part.Kind).FirstOrDefault(o => o.Rule.By == part.By);
        IEnumerable<string> fixedParts = Splits.HasWords(part.By) ? [.. outcome?.Rule.Words ?? [], SplitParts.No] : Splits.PartsOf(part.By);
        var now = _choices.Fixes.GetValueOrDefault(work.Id)?.GetValueOrDefault(part.By);
        return [.. fixedParts.Union(outcome?.Shares.Select(s => s.Part) ?? []).Where(p => p is not (SplitParts.Others or SplitParts.Unknown))
                .Select(p => new SetupWay(Splits.LabelOf(part.By, p, edge), null, () => Put(p)) { IsSelected = p == (now ?? part.Part) }),
            .. now is not null ? [new SetupWay(AutoLabel, "自動で分けた結果に戻します", () => Put(null))] : Array.Empty<SetupWay>()];

        void Put(string? to)
        {
            var fixes = new Dictionary<string, IReadOnlyDictionary<SplitBy, string>>(_choices.Fixes);
            var mine = new Dictionary<SplitBy, string>(fixes.GetValueOrDefault(work.Id) ?? new Dictionary<SplitBy, string>());
            if (to is null)
                mine.Remove(part.By);
            else
                mine[part.By] = to;
            if (mine.Count > 0)
                fixes[work.Id] = mine;
            else
                fixes.Remove(work.Id);
            Save(_choices with { Fixes = fixes });
            _hasFixed = true;
            Fill(fix, work, part, edge); // カードは、戻るまで動かさない
        }
    }

    // ---- 全部を見る画面で、種類の中を絞る ----

    private void ShowPartFilters()
    {
        if (OnlyNew || ShownKind is not { } kind || _divided is not { } divided)
        {
            (PartFilters, _narrowedTo) = ([], []);
            return;
        }
        var (groups, sets) = (new List<SetupWayGroup>(), new List<HashSet<BundleItem>>());
        foreach (var outcome in divided.Splitter.Of(kind))
        {
            var by = outcome.Rule.By;
            var shares = outcome.Shares.Where(s => divided.PartCards.GetValueOrDefault((kind, by, s.Part)) > 0).ToList();
            if (shares.Count < 2)
                continue; // 絞っても変わらない
            var chosen = shares.FirstOrDefault(s => s.Part == _narrowed.GetValueOrDefault(by));
            if (chosen is not null)
                sets.Add(new(chosen.Items, ReferenceEqualityComparer.Instance));
            groups.Add(new(Splits.Of(by).Label, [new SetupWay("すべて", null, () => NarrowPart(by, null)) { IsSelected = chosen is null },
                .. shares.Select(s => new SetupWay($"{Splits.LabelOf(by, s.Part, outcome.Edge)} {divided.PartCards[(kind, by, s.Part)]:N0}", null, () => NarrowPart(by, s.Part)) { IsSelected = s == chosen })]));
        }
        (PartFilters, _narrowedTo) = (groups, sets);
    }

    private void NarrowPart(SplitBy by, string? part)
    {
        _inside = null;
        if (part is null)
            _narrowed.Remove(by);
        else
            _narrowed[by] = part;
        ShowPartFilters();
        ShowCards();
    }

    /// <summary>種類に入る作品が変わったかもしれない: 例のファイルと、よく出てくる言葉を探し直す。</summary>
    private void ForgetKindSamples()
    {
        _splitKindRows.Clear();
        _offers.Clear();
        foreach (var row in _splitRows.Values)
            row.Suggestions = [];
    }

    /// <summary>作品の一覧を隠したか、やり直すとき。</summary>
    private void ForgetSplits()
    {
        (_divided, _loaded, _splitKind, _part, _narrowedTo) = (null, null, null, null, []);
        (SplitKinds, SplitChoices, PartFilters, SplitTitle, SplitCount) = ([], [], [], "", "");
        ForgetKindSamples();
        SplitRows.Clear();
        _splitRows.Clear();
        _narrowed.Clear();
        _filled.Clear();
        _failed.Clear();
        _stopped.Clear();
        RaisePart();
        OnPropertyChanged(nameof(HasNoSplits));
    }
}
