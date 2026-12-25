using MediaShelf.Core.Model;

namespace MediaShelf.Core.Bundles;

/// <summary>まとまりが何から決まったか。</summary>
public enum BundleOrigin
{
    /// <summary>名前だけでは分からない 1 つ。</summary>
    Single,

    /// <summary>フォルダー。</summary>
    Folder,

    /// <summary>続き番号など、そろった名前。</summary>
    Series,

    /// <summary>作った人・出ている人の名前。</summary>
    Person,

    /// <summary>投稿の番号。</summary>
    Post,

    /// <summary>種類。</summary>
    Kind,

    /// <summary>月か日。</summary>
    Month,
}

/// <summary>一覧で 1 枚のカードになる作品の集まり。</summary>
/// <param name="Key">覚えるときの名前（重ならない）。</param>
/// <param name="Place">作品の入っているフォルダー。分けていない作品のまとまりなら、その作品が入っているフォルダー。</param>
/// <param name="Person">作った人・出ている人（分かっていれば）。</param>
/// <param name="Meaning">フォルダーの名前の意味。</param>
/// <param name="Period">上の年のフォルダー（「2024」の中のできごとなら「2024」）。</param>
public sealed record Bundle(string Key, string Title, BundleOrigin Origin, NameMeaning Meaning, string? Person, string? Period, BundleFolder Place,
    IReadOnlyList<BundleItem> Items)
{
    /// <summary>作品の入っているフォルダー全部（同じ人をまとめたときは 2 つ以上）。</summary>
    public IReadOnlyList<BundleFolder> Places { get => field ?? [Place]; init; }

    /// <summary>大きいカードを分けたものなら、分ける前の Key。</summary>
    public string? Whole { get; init; }
}

/// <summary>フォルダーのどの深さを 1 枚のカードにするか。</summary>
public enum FolderDepth
{
    /// <summary>このフォルダーで 1 つ。</summary>
    One,

    /// <summary>すぐ下のフォルダーごと。</summary>
    Children,

    /// <summary>その中のフォルダーごと。</summary>
    Grandchildren,
}

/// <summary>使う人が決めた分け方（null は決めていない）。</summary>
public sealed record FolderChoice(FolderDepth? Depth = null, LooseMode? Loose = null);

/// <summary>画面で聞くフォルダー 1 つ。</summary>
/// <param name="Depth">今の分け方（下のフォルダーで分け方がそろっていなければ null）。</param>
/// <param name="Depths">選べる分け方（1 つだけなら聞かない）。</param>
/// <param name="Loose">フォルダーに分けていない作品の今の分け方（なければ null）。</param>
/// <param name="IsUnsure">形だけでは決められなかった。</param>
/// <param name="Bundles">このフォルダーから下にできたまとまりの数。</param>
public sealed record FolderQuestion(BundleFolder Folder, FolderDepth? Depth, IReadOnlyList<FolderDepth> Depths, LooseMode? Loose, IReadOnlyList<LooseMode> Looses,
    bool IsUnsure, bool IsChosen, int Bundles);

/// <summary>付け方の決まりがないフォルダーが並ぶ所（「漫画」の中の 48 フォルダーは何の名前か）。「@@商業」のように記号を付けて分けたものは、記号ごとに別の所とする。</summary>
/// <param name="Symbol">頭の記号（なければ空）。</param>
public sealed record PlainPlace(BundleFolder Folder, string Symbol, NameMeaning Guess, IReadOnlyList<BundleFolder> Folders, int Works)
{
    public string Key => BundleChoices.PlaceKey(Folder, Symbol);
}

public sealed record BundlePlan(IReadOnlyList<Bundle> Bundles, IReadOnlyList<FolderQuestion> Questions)
{
    /// <summary>多すぎて、分けたか、分けるか選べるカード（多い順）。</summary>
    public IReadOnlyList<LargeBundle> Large { get; init; } = [];

    /// <summary>2 枚以上に分かれていた人（多い順）。</summary>
    public IReadOnlyList<SharedPerson> Shared { get; init; } = [];
}

/// <summary>使う人が決めたこと。</summary>
/// <param name="Meanings">フォルダー 1 つ（<see cref="FolderKey"/>）・名前の付け方（<see cref="NameRule.Key"/>）・並ぶ所（<see cref="PlaceKey"/>）の意味。1 つずつ選んだものが勝つ。</param>
/// <param name="Folders">フォルダーのパス → 分け方。</param>
public sealed record BundleChoices(IReadOnlyDictionary<string, NameMeaning> Meanings, IReadOnlyDictionary<string, FolderChoice> Folders)
{
    public static BundleChoices None { get; } = new(new Dictionary<string, NameMeaning>(), new Dictionary<string, FolderChoice>());

    public BundleShape Shape { get; init; } = new();

    public static string FolderKey(string path) => "folder:" + path;

    public static string PlaceKey(BundleFolder folder, string symbol = "") => "place:" + folder.Path + (symbol.Length > 0 ? "|" + symbol : "");
}

/// <summary>
/// 作品をまとまりに分ける。名前の付け方を決め打ちにせず、フォルダーの形（隣のフォルダーと似ているか・中がフォルダーか作品か）で決め、
/// 分けていない作品はファイルの名前と日付でまとめる。決めきれない所は <see cref="FolderQuestion.IsUnsure"/> にして画面で聞く。
/// ファイルは動かさない。
/// </summary>
public sealed class BundlePlanner
{
    private static readonly BundleShape Unmerged = new() { EvensSizes = false };

    private readonly IReadOnlyList<BundleFolder> _roots;
    private readonly NameRules _rules;
    private readonly BundleChoices _choices;
    private readonly HashSet<string> _headings;
    private readonly Dictionary<BundleFolder, bool> _shelves = [];
    private readonly Dictionary<BundleFolder, bool> _looks = [];
    private readonly Dictionary<BundleFolder, double> _alike = [];
    private readonly Dictionary<BundleFolder, (NameReading? Reading, NameMeaning Meaning)> _meanings = [];

    public BundlePlanner(IReadOnlyList<BundleFolder> roots, NameRules rules, BundleChoices choices)
    {
        (_roots, _rules, _choices) = (roots, rules, choices);
        // 3 つ以上の別のフォルダーの中に同じ名前であるもの（fan・mp3・2022 など）は、カードではなく中の見出し
        _headings = roots.SelectMany(r => r.Below()).Where(f => _rules.Read(f.Name) is null).GroupBy(f => FolderNames.Normalize(f.Name).ToLowerInvariant())
            .Where(g => g.Select(f => f.Parent).Distinct().Skip(2).Any()).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
    }

    public BundlePlan Plan()
    {
        var bundles = new List<Bundle>();
        var questions = new List<FolderQuestion>();
        foreach (var root in _roots.Where(r => r.Total > 0))
            Visit(root, Below.Auto, bundles, questions);
        return BundleShaper.Shape(bundles, questions, _choices.Shape,
            b => b.Origin == BundleOrigin.Folder && b.Places.Count == 1 && _choices.Folders.GetValueOrDefault(b.Place.Path)?.Depth == FolderDepth.One);
    }

    /// <summary>
    /// 付け方の決まりがないフォルダーが 5 つ以上並ぶ所（作品の多い順）。写真の年や月、種類の名前は数えない。
    /// 記号を付けたものは、その記号のものが 1 つだけでも別に聞く（作者の名前の中に「@@商業」が 1 つだけあるときなど）。
    /// </summary>
    public IReadOnlyList<PlainPlace> PlainPlaces(IReadOnlySet<string> people)
    {
        var found = new List<PlainPlace>();
        foreach (var folder in _roots.SelectMany(r => r.Below().Prepend(r)))
        {
            var bare = folder.Folders.Values.Where(f => _rules.Read(f.Name) is null && IsReal(f) && !FolderNames.IsGeneric(f.Name) && !FolderNames.IsEvent(f.Name)
                && !(f.Name.Length > 0 && char.IsAsciiDigit(f.Name[0]))).ToList();
            if (bare.Count == 0 || !IsShelf(folder) || bare.SelectMany(f => f.AllItems()).Take(200).Count(i => i.IsShot) * 2 > Math.Min(200, bare.Sum(f => f.Total)))
                continue;
            foreach (var group in bare.GroupBy(f => NameRules.SymbolOf(f.Name)))
            {
                var same = group.ToList();
                if (same.Count < (group.Key.Length > 0 && folder.Folders.Count >= 5 ? 1 : 5))
                    continue;
                var hits = same.Count(f => people.Contains(NameRules.PersonKey(f.Name)));
                found.Add(new(folder, group.Key, hits * 10 >= same.Count * 3 ? NameMeaning.Person : same.All(f => KindWords.Of(f.Name) is not null) ? NameMeaning.Tag : NameMeaning.None,
                    same, same.Sum(f => f.Total)));
            }
        }
        return [.. found.OrderByDescending(p => p.Works)];
    }

    /// <summary>上のフォルダーの分け方から決まっていること。</summary>
    private enum Below
    {
        Auto,
        One,
        ShelfOfOnes,
    }

    /// <returns>このフォルダーが 1 つのまとまりになったか。</returns>
    private bool Visit(BundleFolder folder, Below below, List<Bundle> bundles, List<FolderQuestion> questions)
    {
        var choice = _choices.Folders.GetValueOrDefault(folder.Path);
        var shelf = choice?.Depth switch
        {
            FolderDepth.One => false,
            not null => true,
            null when below == Below.One => false,
            null when below == Below.ShelfOfOnes => true,
            _ => IsShelf(folder),
        };
        var (first, asked) = (bundles.Count, questions.Count);
        if (!shelf)
        {
            bundles.Add(BundleOf(folder));
            if (choice is not null || below == Below.Auto && IsUnsureAsOne(folder))
                questions.Add(new(folder, FolderDepth.One, DepthsOf(folder), null, folder.Items.Count >= 2 ? LoosesOf(folder) : [], choice is null, choice is not null, 1));
            return true;
        }

        var inner = choice?.Depth switch
        {
            FolderDepth.Children => Below.One,
            FolderDepth.Grandchildren => Below.ShelfOfOnes,
            _ => below == Below.ShelfOfOnes ? Below.One : Below.Auto,
        };
        var ones = 0;
        foreach (var child in folder.Folders.Values.OrderBy(f => f.Name, NaturalStringComparer.Instance))
        {
            if (Visit(child, inner, bundles, questions))
                ones++;
        }
        var mode = folder.Items.Count == 0 ? (LooseMode?)null : choice?.Loose ?? LooseMode.Names;
        if (mode is { } loose)
        {
            var keys = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var group in LooseItems.Split(folder.Items, loose, _choices.Shape))
            {
                var key = $"{folder.Path}|{group.Origin}|{group.Title}";
                var same = keys[key] = keys.GetValueOrDefault(key) + 1;
                bundles.Add(new(same == 1 ? key : $"{key}|{same}", group.Title, group.Origin, NameMeaning.None, group.Person, null, folder, group.Items));
            }
        }

        // すぐ下のフォルダーがみな「その中のフォルダーごと」なら、1 つずつ聞かずにここで 1 回だけ聞く
        var children = folder.Folders.Values.ToList();
        var under = questions.Skip(asked).ToList();
        var together = children.Count >= 2 && ones == 0 && under.Count == children.Count
            && under.All(q => q is { Depth: FolderDepth.Children, IsChosen: false, IsUnsure: false, Loose: null } && q.Folder.Parent == folder);
        if (together)
            questions.RemoveRange(asked, under.Count);
        FolderDepth? depth = together ? FolderDepth.Grandchildren : ones == children.Count && children.Count > 0 ? FolderDepth.Children : null;
        if (together || ones > 0 || mode is not null)
        {
            questions.Insert(asked, new(folder, choice?.Depth ?? depth, DepthsOf(folder), mode, mode is null ? [] : LoosesOf(folder), false, choice is not null, bundles.Count - first));
        }
        return false;
    }

    private static List<FolderDepth> DepthsOf(BundleFolder folder)
    {
        var depths = new List<FolderDepth> { FolderDepth.One };
        if (folder.Folders.Count > 0)
            depths.Add(FolderDepth.Children);
        if (folder.Folders.Values.Sum(f => f.Folders.Count) >= 2)
            depths.Add(FolderDepth.Grandchildren);
        return depths;
    }

    private static List<LooseMode> LoosesOf(BundleFolder folder)
    {
        var modes = new List<LooseMode> { LooseMode.Names, LooseMode.Each };
        if (folder.Items.Select(i => i.Kind).Distinct().Skip(1).Any())
            modes.Add(LooseMode.Kinds);
        modes.Add(LooseMode.Months);
        return modes;
    }

    private Bundle BundleOf(BundleFolder folder)
    {
        var (reading, meaning) = MeaningOf(folder);
        var title = meaning == NameMeaning.None ? folder.Name : reading?.Title ?? folder.Name;
        var period = folder.Parent is { Parent: not null } up && FolderNames.IsPeriod(up.Name) ? up.Name : null;
        return new(folder.Path, FolderNames.IsPeriod(folder.Name) && period is not null ? $"{period} {folder.Name}" : title, BundleOrigin.Folder, meaning,
            meaning == NameMeaning.Person ? reading?.Value ?? folder.Name : null, period, folder, [.. folder.AllItems()]);
    }

    /// <summary>このフォルダーの名前の読み方と意味。</summary>
    public (NameReading? Reading, NameMeaning Meaning) MeaningOf(BundleFolder folder)
    {
        if (!_meanings.TryGetValue(folder, out var found))
            _meanings[folder] = found = Find(folder);
        return found;
    }

    private (NameReading?, NameMeaning) Find(BundleFolder folder)
    {
        var reading = folder.Parent is null ? null : _rules.Read(folder.Name);
        if (_choices.Meanings.TryGetValue(BundleChoices.FolderKey(folder.Path), out var own))
            return (reading, own);
        if (reading is not null)
            return (reading, _choices.Meanings.TryGetValue(reading.Rule, out var chosen) ? chosen : _rules.Rules.First(r => r.Key == reading.Rule).Guess);
        if (folder.Parent is not { } up || !IsReal(folder) || FolderNames.IsGeneric(folder.Name))
            return (null, NameMeaning.None);
        // 「商業」「fantia」は、作者の名前に混ざっていても分類
        var (symbol, isKind) = (NameRules.SymbolOf(folder.Name), KindWords.Of(folder.Name) is not null);
        return (null, isKind && symbol.Length == 0 ? NameMeaning.Tag
            : _choices.Meanings.TryGetValue(BundleChoices.PlaceKey(up, symbol), out var place) ? place : isKind ? NameMeaning.Tag : NameMeaning.None);
    }

    /// <summary>中のフォルダー（か作品）を 1 枚ずつ並べる入れ物か。false なら、このフォルダーで 1 枚。</summary>
    private bool IsShelf(BundleFolder folder)
    {
        if (!_shelves.TryGetValue(folder, out var shelf))
            _shelves[folder] = shelf = Decide(folder);
        return shelf;
    }

    private bool Decide(BundleFolder folder)
    {
        if (folder.Parent is not { } up)
            return true;
        if (FolderNames.IsEvent(folder.Name))
            return false;
        switch (MeaningOf(folder).Meaning)
        {
            case NameMeaning.Person or NameMeaning.Work:
                return false;
            case NameMeaning.Tag:
                return true;
        }
        if (FolderNames.IsGeneric(folder.Name))
            return true;
        // 「作者^」のような同じ印のフォルダーが並ぶ（「[○○] 題名」は、1 人の作品が並ぶだけのこともあるので見ない）
        if (folder.Folders.Values.Select(f => _rules.Read(f.Name)?.Rule).Where(r => r is not null && !r.Contains('*') && r[0] is not ('[' or '【' or '(')).GroupBy(r => r).Any(g => g.Count() >= NameRules.Least))
            return true;
        if (folder.Depth > 4)
            return false;
        var periods = folder.Folders.Values.Count(f => FolderNames.IsPeriod(f.Name) || FolderNames.IsEvent(f.Name));
        if (FolderNames.IsPeriod(folder.Name) && periods >= 2)
            return true;
        var beside = up.Folders.Values.Count(f => !FolderNames.IsGeneric(f.Name));
        if (beside < 5 && periods >= 3 && folder.Items.Count * 5 <= folder.Total)
            return true;
        return LooksLikeShelf(folder) && (beside < 3 || AlikeRate(up) >= .5);
    }

    /// <summary>中が、見出しでない名前のフォルダー 3 つ以上でほとんど占められているか。</summary>
    private bool LooksLikeShelf(BundleFolder folder)
    {
        if (!_looks.TryGetValue(folder, out var looks))
        {
            var real = folder.Folders.Values.Where(IsReal).ToList();
            _looks[folder] = looks = real.Count >= 3 && real.Sum(f => f.Total) * 10 >= folder.Total * 6;
        }
        return looks;
    }

    /// <summary>並んでいるフォルダーのうち、入れ物の形をしているものの割合（隣と違う形なら、入れ物ではなく 1 人・1 作品とみる）。</summary>
    private double AlikeRate(BundleFolder up)
    {
        if (!_alike.TryGetValue(up, out var rate))
        {
            var beside = up.Folders.Values.Where(f => !FolderNames.IsGeneric(f.Name)).ToList();
            _alike[up] = rate = beside.Count == 0 ? 0 : beside.Count(LooksLikeShelf) / (double)beside.Count;
        }
        return rate;
    }

    private bool IsReal(BundleFolder folder) => !_headings.Contains(FolderNames.Normalize(folder.Name).ToLowerInvariant()) && !FolderNames.IsPeriod(folder.Name);

    /// <summary>
    /// 1 つにまとめたが、別々の作品の入れ物かもしれない: 動画や本がじかに 3 つ以上あり、名前がそろっておらず、似た形のフォルダーも隣にない。
    /// </summary>
    private bool IsUnsureAsOne(BundleFolder folder)
    {
        if (folder.Items.Count < 3 || folder.Items.Count * 2 < folder.Total || folder.Items.Count(i => i.Kind != MediaKind.Image) * 2 < folder.Items.Count
            || MeaningOf(folder).Meaning != NameMeaning.None || FolderNames.IsPeriod(folder.Name) || FolderNames.IsEvent(folder.Name))
            return false;
        var beside = folder.Parent!.Folders.Values.Count(f => f != folder && f.Folders.Count == 0 && f.Items.Count >= 3);
        return beside < 4 && LooseItems.Split(folder.Items, LooseMode.Names, Unmerged).Count() * 10 >= folder.Items.Count * 6;
    }
}
