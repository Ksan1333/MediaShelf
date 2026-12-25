using MediaShelf.Core.Model;

namespace MediaShelf.Core.Bundles;

/// <summary>大きいカードの分け方。</summary>
public enum BundleSpan
{
    /// <summary>1 枚のまま。</summary>
    Whole,
    Years,
    Months,
}

/// <summary>カードのそろえ方（使う人が決めたこと）。</summary>
public sealed record BundleShape
{
    /// <summary>大きいカードを年や月で分け、少ない月を年にまとめる。</summary>
    public bool EvensSizes { get; init; } = true;

    /// <summary>別々のフォルダーにある同じ人を、1 枚にまとめる。</summary>
    public bool JoinsPeople { get; init; } = true;

    /// <summary>分ける前のカードの Key → 選んだ分け方。</summary>
    public IReadOnlyDictionary<string, BundleSpan> Spans { get; init; } = new Dictionary<string, BundleSpan>();

    /// <summary>まとめない人（<see cref="NameRules.PersonKey"/>）。</summary>
    public IReadOnlyCollection<string> Apart { get; init; } = [];

    /// <summary>これより多いカードを分ける。</summary>
    public int Most { get; init; } = 1000;

    /// <summary>日付で分けたものがこれより少なければ、ほかとまとめる。</summary>
    public int Least { get; init; } = 10;

    /// <summary>まとめないなら、1 件でも 1 つにする。</summary>
    internal int LeastNow => EvensSizes ? Least : 1;
}

/// <summary><see cref="BundleShape.Most"/> より多かったカード 1 枚。</summary>
/// <param name="Whole">分ける前。</param>
/// <param name="Span">使う人が選んだ分け方（null はおまかせ）。</param>
/// <param name="Cards">できた枚数（1 なら分けていない）。</param>
public sealed record LargeBundle(Bundle Whole, BundleSpan? Span, int Cards);

/// <summary>2 枚以上に分かれていた人 1 人。</summary>
/// <param name="Key"><see cref="NameRules.PersonKey"/>。</param>
public sealed record SharedPerson(string Key, string Name, IReadOnlyList<BundleFolder> Places, int Items, bool IsJoined);

/// <summary>
/// 分けたあとのカードをそろえる（2026-12-25 ユーザー「4つとも全部いれよう」）。同じ人を 1 枚にし、大きすぎるものを日付で分け、
/// 同じ題名が並ぶものにはフォルダーの名前を添える。
/// </summary>
internal static class BundleShaper
{
    /// <summary>画像と動画がこの割合より多いカードだけ、聞かずに日付で分ける（本や音声は、ファイルの日付に意味がないことが多い）。</summary>
    private const double Dated = .8;

    /// <param name="isKept">使う人が「1 つにまとめる」を選んだまとまりか。</param>
    public static BundlePlan Shape(IReadOnlyList<Bundle> bundles, IReadOnlyList<FolderQuestion> questions, BundleShape shape, Func<Bundle, bool> isKept)
    {
        var (joined, shared) = Join(bundles, shape);
        var (sized, large) = Resize(joined, shape, isKept);
        var named = Distinguish(sized);
        var counts = new Dictionary<BundleFolder, int>();
        foreach (var bundle in named)
            foreach (var folder in bundle.Places.SelectMany(Upwards).Distinct())
                counts[folder] = counts.GetValueOrDefault(folder) + 1;
        return new(named, [.. questions.Select(q => q with { Bundles = counts.GetValueOrDefault(q.Folder) })]) { Large = large, Shared = shared };
    }

    private static IEnumerable<BundleFolder> Upwards(BundleFolder folder)
    {
        for (var at = folder; at is not null; at = at.Parent)
            yield return at;
    }

    // ---- 同じ人 ----

    private static (List<Bundle>, IReadOnlyList<SharedPerson>) Join(IReadOnlyList<Bundle> bundles, BundleShape shape)
    {
        var same = bundles.Where(b => b.Person is not null).GroupBy(b => NameRules.PersonKey(b.Person!)).Where(g => g.Skip(1).Any()).ToDictionary(g => g.Key, g => g.OrderByDescending(b => b.Items.Count).ToList());
        var (found, shared, met) = (new List<Bundle>(), new List<SharedPerson>(), new HashSet<string>(StringComparer.Ordinal));
        foreach (var bundle in bundles)
        {
            var key = bundle.Person is { } person ? NameRules.PersonKey(person) : "";
            if (!same.TryGetValue(key, out var all))
            {
                found.Add(bundle);
                continue;
            }
            var joins = shape.JoinsPeople && !shape.Apart.Contains(key);
            if (met.Add(key)) // まとめたものは、はじめの 1 枚の所に置く
            {
                List<BundleFolder> places = [.. all.SelectMany(b => b.Places).Distinct()];
                shared.Add(new(key, all[0].Title, places, all.Sum(b => b.Items.Count), joins));
                if (joins)
                    found.Add(all[0] with { Key = "person:" + key, Period = null, Items = [.. all.SelectMany(b => b.Items)], Places = places });
            }
            if (!joins)
                found.Add(bundle);
        }
        return (found, [.. shared.OrderByDescending(s => s.Items)]);
    }

    // ---- 大きさ ----

    private static (List<Bundle>, IReadOnlyList<LargeBundle>) Resize(List<Bundle> bundles, BundleShape shape, Func<Bundle, bool> isKept)
    {
        var (found, large) = (new List<Bundle>(), new List<LargeBundle>());
        foreach (var whole in bundles)
        {
            if (whole.Items.Count <= shape.Most)
            {
                found.Add(whole);
                continue;
            }
            var span = shape.Spans.TryGetValue(whole.Key, out var chosen) ? chosen : (BundleSpan?)null;
            IReadOnlyList<DateGroup> parts = span switch
            {
                BundleSpan.Years => DateGroups.Split(whole.Items, DateUnit.Year, DateUnit.Year, shape.Most, shape.Least),
                BundleSpan.Months => DateGroups.Split(whole.Items, DateUnit.Month, DateUnit.Month, shape.Most, shape.Least),
                null when shape.EvensSizes && !isKept(whole) && whole.Items.Count(i => i.Kind is MediaKind.Image or MediaKind.Video) >= whole.Items.Count * Dated =>
                    DateGroups.Split(whole.Items, DateUnit.Year, DateUnit.Month, shape.Most, shape.Least), // 日ごとまで分けると、1 人が 100 枚を超える
                _ => [],
            };
            if (parts.Count > 1)
                found.AddRange(parts.Select(p => whole with { Key = $"{whole.Key}|{p.Label}", Title = $"{p.Label}（{whole.Title}）", Items = p.Items, Whole = whole.Key }));
            else
                found.Add(whole);
            large.Add(new(whole, span, Math.Max(1, parts.Count)));
        }
        return (found, [.. large.OrderByDescending(l => l.Whole.Items.Count)]);
    }

    // ---- 題名 ----

    /// <summary>月のカードが 2 か所以上にあれば、どれにもフォルダーの名前を添える。ほかの同じ題名にも、違いの分かるフォルダーの名前を添える。</summary>
    private static List<Bundle> Distinguish(List<Bundle> bundles)
    {
        var named = new Dictionary<Bundle, string>(ReferenceEqualityComparer.Instance);
        Name([.. bundles.Where(b => b.Origin == BundleOrigin.Month && b.Whole is null)]);
        foreach (var same in bundles.Where(b => !named.ContainsKey(b)).GroupBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase).Where(g => g.Skip(1).Any()))
            Name([.. same]);
        return [.. bundles.Select(b => named.TryGetValue(b, out var name) ? b with { Title = $"{b.Title}（{name}）" } : b)];

        static BundleFolder PlaceOf(Bundle bundle) => bundle.Origin == BundleOrigin.Folder ? bundle.Place.Parent ?? bundle.Place : bundle.Place;

        void Name(List<Bundle> same)
        {
            var names = NamesOf([.. same.Select(PlaceOf).Distinct()]);
            if (names.Count > 1)
                foreach (var bundle in same)
                    named[bundle] = names[PlaceOf(bundle)];
        }
    }

    /// <summary>フォルダー → 名前（同じ名前があれば、違いが分かるまで上のフォルダーも付ける）。</summary>
    private static Dictionary<BundleFolder, string> NamesOf(IReadOnlyList<BundleFolder> folders)
    {
        var names = folders.ToDictionary(f => f, f => (f.Name, Up: f.Parent));
        while (names.GroupBy(n => n.Value.Name, StringComparer.CurrentCultureIgnoreCase).Where(g => g.Skip(1).Any()).SelectMany(g => g).Where(n => n.Value.Up is not null).ToList() is { Count: > 0 } same)
            foreach (var (folder, (name, up)) in same)
                names[folder] = ($"{up!.Name} › {name}", up.Parent);
        // 「D:\写真」と「E:\写真」のように、入れたフォルダーの名前まで同じ
        var alike = names.GroupBy(n => n.Value.Name, StringComparer.CurrentCultureIgnoreCase).Where(g => g.Skip(1).Any()).SelectMany(g => g.Select(n => n.Key)).ToHashSet();
        return names.ToDictionary(n => n.Key, n => alike.Contains(n.Key) ? n.Key.Path : n.Value.Name);
    }
}
