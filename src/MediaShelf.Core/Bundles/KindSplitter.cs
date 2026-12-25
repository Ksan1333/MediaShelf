using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Core.Bundles;

/// <summary>分かれたもの 1 つ。</summary>
public sealed record SplitShare(string Part, IReadOnlyList<BundleItem> Items);

/// <summary>種類 1 つを、基準 1 つで分けた結果。</summary>
/// <param name="Unread">まだ読んでいない（元の種類に残す）。</param>
/// <param name="Outside">この基準では分けられない中身の数（ページ数で分けるときの動画など）。</param>
public sealed record SplitOutcome(SplitRule Rule, int Edge, IReadOnlyList<SplitShare> Shares, IReadOnlyList<BundleItem> Unread, int Outside);

/// <summary>分けるときに使う材料。</summary>
/// <param name="PersonOf">作った人・出ている人（分からなければ null）。</param>
/// <param name="Fixes">作品の ID → 使う人が直したもの。</param>
public sealed record SplitContext(ISplitSource Source, Func<BundleItem, string?> PersonOf, IReadOnlyDictionary<string, IReadOnlyDictionary<SplitBy, string>> Fixes, DateTime Today);

/// <summary>
/// フォルダーで決めた種類（<see cref="KindSorter"/>）を、使う人が選んだ基準でさらに分ける。基準は並べた順に使い、分かれたものは
/// 別の種類へ入れるか、元の種類の中に残す（中で絞れる）。別の種類へ入ったものには、続けてその種類の基準を使う。
/// </summary>
public sealed class KindSplitter
{
    /// <summary>即売会や原作のように値の多いものは、数の多い順にここまで出し、残りは「そのほか」にする。</summary>
    public const int MostParts = 20;

    private readonly KindSorter _sorter;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<SplitRule>> _rules;
    private readonly SplitContext _context;
    private readonly IReadOnlyList<BundleItem> _items;
    private readonly Dictionary<BundleItem, string> _moved = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<BundleItem>> _entered = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Kind, int Rule), Tally> _tallies = [];
    private readonly Dictionary<string, MediaKind> _most;
    private readonly Lazy<HashSet<BundleItem>> _series, _burst;

    private sealed class Tally
    {
        public Dictionary<string, List<BundleItem>> Parts { get; } = new(StringComparer.Ordinal);

        public List<BundleItem> Unread { get; } = [];

        public int Outside { get; set; }

        /// <summary>そのまま出す値（少ない値のない基準なら null）。</summary>
        public HashSet<string>? Top { get; init; }
    }

    /// <param name="rules">種類の Key → 使う順の基準。</param>
    public KindSplitter(IEnumerable<BundleItem> items, KindSorter sorter, IReadOnlyDictionary<string, IReadOnlyList<SplitRule>> rules, SplitContext context)
    {
        (_items, _sorter, _rules, _context) = ([.. items], sorter, rules, context);
        _series = new(() => Numbered(_items));
        _burst = new(() => [.. _items.Where(i => i.Kind == MediaKind.Image && i.IsShot).GroupBy(i => (i.Source, Folder: string.Join('\\', i.Folder), i.Date)).Where(g => g.Skip(1).Any()).SelectMany(g => g)]);
        _most = _items.GroupBy(sorter.KindOf).ToDictionary(g => g.Key, g => g.CountBy(i => i.Kind).MaxBy(c => c.Value).Key, StringComparer.Ordinal);
        foreach (var (kind, list) in rules)
            for (var i = 0; i < list.Count; i++)
                _tallies[(kind, i)] = new() { Top = list[i].By is SplitBy.Event or SplitBy.Origin ? TopOf(kind, list[i]) : null };
        foreach (var item in _items)
            Settle(item);
    }

    /// <summary>分けたあとの種類。</summary>
    public string KindOf(BundleItem item) => _moved.GetValueOrDefault(item) ?? _sorter.KindOf(item);

    /// <summary>この種類に入った作品（ここから別の種類へ分かれたものも）。</summary>
    public IReadOnlyList<BundleItem> Entered(string kind) => _entered.GetValueOrDefault(kind) ?? [];

    /// <summary>この種類でいちばん多い中身。</summary>
    public MediaKind MostOf(string kind) => _most.TryGetValue(kind, out var most) ? most : Entered(kind).Count > 0 ? Entered(kind).CountBy(i => i.Kind).MaxBy(c => c.Value).Key : MediaKind.Mixed;

    /// <summary>この種類を分けた結果（基準の順）。</summary>
    public IReadOnlyList<SplitOutcome> Of(string kind)
    {
        if (!_rules.TryGetValue(kind, out var rules))
            return [];
        return [.. rules.Select((rule, i) =>
        {
            var tally = _tallies[(kind, i)];
            List<string> order = [.. Splits.HasWords(rule.By) ? rule.Words : Splits.PartsOf(rule.By)];
            // 決まった並び → 年は新しい順・ほかは多い順 → そのほか → 印のないもの → 分からないもの
            var shares = tally.Parts.OrderBy(p => p.Key switch
                {
                    SplitParts.Unknown => 4,
                    SplitParts.No when order.Count == 0 || Splits.HasWords(rule.By) => 3,
                    SplitParts.Others => 2,
                    _ => 1,
                })
                .ThenBy(p => order.IndexOf(p.Key) is var at and >= 0 ? at : int.MaxValue)
                .ThenByDescending(p => rule.By == SplitBy.ShotYear && int.TryParse(p.Key, out var year) ? year : p.Value.Count)
                .ThenBy(p => p.Key, StringComparer.Ordinal);
            return new SplitOutcome(rule, EdgeOf(kind, rule), [.. shares.Select(p => new SplitShare(p.Key, p.Value))], tally.Unread, tally.Outside);
        })];
    }

    private int EdgeOf(string kind, SplitRule rule) => Splits.EdgeOf(rule, _most.GetValueOrDefault(kind, MediaKind.Mixed));

    private void Settle(BundleItem item)
    {
        var first = _sorter.KindOf(item);
        var kind = first;
        List<string>? passed = null;
        while (true)
        {
            (_entered.TryGetValue(kind, out var list) ? list : _entered[kind] = []).Add(item);
            if (!_rules.TryGetValue(kind, out var rules) || rules.Count == 0)
                break;
            var next = Pass(item, kind, rules);
            if (next is null)
                break;
            (passed ??= []).Add(kind);
            kind = next;
            if (passed.Contains(kind))
                break; // 「A の一般は B、B の一般は A」のように、ひと回りした
        }
        if (kind != first)
            _moved[item] = kind;
    }

    /// <returns>別の種類へ入れるなら、その種類。</returns>
    private string? Pass(BundleItem item, string kind, IReadOnlyList<SplitRule> rules)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            var (rule, tally) = (rules[i], _tallies[(kind, i)]);
            if (!Splits.Of(rule.By).Fits(item.Kind))
            {
                tally.Outside++;
                continue;
            }
            if (PartOf(item, rule, EdgeOf(kind, rule)) is not { } part)
            {
                tally.Unread.Add(item);
                continue;
            }
            if (tally.Top is { } top && part is not (SplitParts.No or SplitParts.Unknown) && !top.Contains(part))
                part = SplitParts.Others;
            (tally.Parts.TryGetValue(part, out var list) ? list : tally.Parts[part] = []).Add(item);
            if (rule.Goes.TryGetValue(part, out var to) && to != kind && _sorter.Find(to)?.Holds(item.Kind) == true)
                return to;
        }
        return null;
    }

    /// <summary>この種類へ来るかもしれない作品で、数の多い値。</summary>
    private HashSet<string> TopOf(string kind, SplitRule rule)
    {
        var from = new HashSet<string>(StringComparer.Ordinal) { kind };
        while (_rules.Where(r => !from.Contains(r.Key) && r.Value.Any(x => x.Goes.Values.Any(from.Contains))).Select(r => r.Key).ToList() is { Count: > 0 } more)
            from.UnionWith(more);
        return [.. _items.Where(i => from.Contains(_sorter.KindOf(i)) && Splits.Of(rule.By).Fits(i.Kind)).Select(i => PartOf(i, rule, 0)).OfType<string>()
            .Where(p => p is not (SplitParts.No or SplitParts.Unknown)).CountBy(p => p).OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(MostParts).Select(p => p.Key)];
    }

    /// <returns>まだ読んでいなければ null。</returns>
    private string? PartOf(BundleItem item, SplitRule rule, int edge)
    {
        if (item.Tag is not WorkSummary work)
            return SplitParts.Unknown;
        if (_context.Fixes.TryGetValue(work.Id, out var fixes) && fixes.TryGetValue(rule.By, out var chosen) && (!Splits.HasWords(rule.By) || chosen == SplitParts.No || rule.Words.Contains(chosen)))
            return chosen; // 外した言葉に直したものは、使わない
        string? Read(Trait trait) => _context.Source.Trait(work, trait);
        switch (rule.By)
        {
            case SplitBy.Age:
                return AgeOf(item, work);
            case SplitBy.Pages:
                return SplitNames.HasDoujinMark(item.Name) ? SplitParts.Short
                    : Read(Trait.Pages) is not { } pages ? null
                    : int.TryParse(pages, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count >= edge ? SplitParts.Long : SplitParts.Short : SplitParts.Unknown;
            case SplitBy.Words:
                return rule.Words.FirstOrDefault(w => Has(item, w)) ?? SplitParts.No;
            case SplitBy.Tags:
                return rule.Words.FirstOrDefault(w => work.Tags.Any(t => TagNames.Key(t) == TagNames.Key(w))) ?? SplitParts.No;
            case SplitBy.Seen:
                return _context.Source.Seen(work) switch { SeenState.New => SplitParts.New, SeenState.Started => SplitParts.Started, _ => SplitParts.Finished };
            case SplitBy.Favorite:
                return YesNo(work.IsFavorite);
            case SplitBy.Added:
                return work.CreatedAt == default ? SplitParts.Unknown : work.CreatedAt.ToLocalTime() is var at && at.Year == _context.Today.Year
                    ? at.Month == _context.Today.Month ? SplitParts.Month : SplitParts.Year : SplitParts.Old;
            case SplitBy.Author:
                return YesNo(_context.PersonOf(item) is not null || work.FirstFact(NameFields.Author) is not null || work.FirstFact(NameFields.Circle) is not null || NameRules.PeopleOf(item.Name).Count > 0);
            case SplitBy.Event:
                return SplitNames.EventOf(item.Name) ?? SplitParts.No;
            case SplitBy.Series:
                return YesNo(work.FirstFact(NameFields.Volume) is not null || work.FirstFact(NameFields.Episode) is not null || _series.Value.Contains(item));
            case SplitBy.Shop:
                return ShopOf(item, work) ?? SplitParts.No;
            case SplitBy.Edition:
                return YesNo(work.Facts.Any(f => f.Field == NameFields.Edition && f.Value == "trial"));
            case SplitBy.ShotYear:
                return item.IsShot ? item.Date.Year.ToString(CultureInfo.InvariantCulture) : SplitParts.Unknown;
            case SplitBy.Burst:
                return YesNo(_burst.Value.Contains(item));
            case SplitBy.FileSize:
                return work.SizeBytes >= edge * 1024L * 1024 ? SplitParts.Long : SplitParts.Short;
            case SplitBy.Shape:
                return SizeOf(Read(Trait.Size)) is { } shape ? shape.Width > shape.Height * 1.08 ? SplitParts.Wide : shape.Height > shape.Width * 1.08 ? SplitParts.Tall : SplitParts.Square : Read(Trait.Size);
            case SplitBy.Quality:
                return SizeOf(Read(Trait.Size)) is { } size ? QualityOf(Math.Max(size.Width, size.Height), Math.Min(size.Width, size.Height)) : ResolutionOf(work) ?? Read(Trait.Size);
            case SplitBy.Origin:
                return OriginOf(item, work);
            case SplitBy.Language when SplitNames.IsForeign(item.Name):
                return SplitParts.Foreign;
            case SplitBy.Motion when work.Extension is "jpg" or "jpeg" or "heic" or "heif" or "bmp" or "tif" or "tiff":
                return SplitParts.No;
            default:
                return Splits.Of(rule.By).Needs is { } trait ? Read(trait) : SplitParts.Unknown;
        }
    }

    private static string YesNo(bool value) => value ? SplitParts.Yes : SplitParts.No;

    /// <summary>自分で決めた区分 → 売り場の区分 → 中まで見た結果 → 表紙だけを見た AI の結果 → フォルダーの既定。</summary>
    private string? AgeOf(BundleItem item, WorkSummary work)
    {
        if (work.AgeRatingIsManual && work.AgeRating != AgeRating.Unrated)
            return work.AgeRating.ToString();
        if (work.SiteAgeRating is { } site and not AgeRating.Unrated)
            return site.ToString();
        var read = _context.Source.Trait(work, Trait.Age);
        if (read is not (null or SplitParts.Unknown))
            return read;
        // 本や動画の表紙が一般でも、中は違うことがある（中を見るまでは「まだ」）
        if (work.AiAgeRating is { } ai and not AgeRating.Unrated && (ai == AgeRating.R18 || read is not null || item.Kind == MediaKind.Image && item.Unit == WorkUnit.File))
            return ai.ToString();
        return work.Policy.AgeRating != AgeRating.Unrated ? work.Policy.AgeRating.ToString() : read;
    }

    private static bool Has(BundleItem item, string word)
    {
        var text = FolderNames.Normalize(word);
        return text.Length > 0 && item.Folder.Append(item.Name).Any(n => FolderNames.Normalize(n).Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>作品の番号 → 名前 → 近いフォルダーの順。</summary>
    private static string? ShopOf(BundleItem item, WorkSummary work)
    {
        foreach (var fact in work.Facts.Where(f => f.Field == NameFields.ExternalId))
            if (fact.Value.StartsWith("dlsite:", StringComparison.Ordinal) || fact.Value.StartsWith("niconico:", StringComparison.Ordinal))
                return SplitNames.ShopOf(fact.Value[..fact.Value.IndexOf(':', StringComparison.Ordinal)]);
        return item.Folder.Append(item.Name).Reverse().Select(SplitNames.ShopOf).FirstOrDefault(s => s is not null);
    }

    private string? OriginOf(BundleItem item, WorkSummary work)
    {
        if (item.Kind == MediaKind.Manga && SplitNames.OriginOf(item.Name) is { } named)
            return named;
        if (work.Facts.Concat(work.Tags.Select(t => new NameFact(NameFields.Tag, t, ""))).FirstOrDefault(f => f.Field == NameFields.Tag && f.Value.StartsWith("原作:", StringComparison.Ordinal)) is { } tag)
            return SplitNames.Tidy(tag.Value[3..]) ?? SplitParts.No;
        if (work.HasAiTags && work.Tags.Select(SplitNames.OriginOfTag).OfType<string>().CountBy(o => o).OrderByDescending(o => o.Value).ThenBy(o => o.Key, StringComparer.Ordinal).FirstOrDefault().Key is { } origin)
            return origin;
        return _context.Source.Trait(work, Trait.Origin) is { Length: 0 } ? SplitParts.No : _context.Source.Trait(work, Trait.Origin);
    }

    private static (int Width, int Height)? SizeOf(string? value) =>
        value?.Split('x') is [var w, var h] && int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var width) && int.TryParse(h, NumberStyles.None, CultureInfo.InvariantCulture, out var height)
            && width > 0 && height > 0 ? (width, height) : null;

    private static string QualityOf(int longer, int shorter) => longer >= 3800 || shorter >= 2100 ? SplitParts.Uhd : longer >= 1900 || shorter >= 1060 ? SplitParts.FullHd : SplitParts.Small;

    /// <summary>名前に書いてある画質（「1080p」「4K」）。</summary>
    private static string? ResolutionOf(WorkSummary work) => work.FirstFact(NameFields.Resolution) is not { } text ? null
        : text.Contains('k', StringComparison.OrdinalIgnoreCase) ? SplitParts.Uhd
        : int.TryParse(new string([.. text.TakeWhile(char.IsAsciiDigit)]), NumberStyles.None, CultureInfo.InvariantCulture, out var lines) ? QualityOf(0, lines) : null;

    /// <summary>番号を除いた名前が、同じフォルダーの別の作品と同じもの。</summary>
    private static HashSet<BundleItem> Numbered(IReadOnlyList<BundleItem> items) =>
        [.. items.Where(i => i.Kind is MediaKind.Manga or MediaKind.Video).Select(i => (Item: i, Stem: LooseItems.NumberedStem(i.Name))).Where(x => x.Stem is not null)
            .GroupBy(x => (x.Item.Source, Folder: string.Join('\\', x.Item.Folder), x.Item.Kind, Stem: x.Stem!.ToLowerInvariant())).Where(g => g.Skip(1).Any()).SelectMany(g => g.Select(x => x.Item))];
}
