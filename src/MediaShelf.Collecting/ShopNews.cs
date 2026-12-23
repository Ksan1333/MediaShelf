using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaShelf.Collecting;

/// <summary>前に読んだ店のページと、そこにあった品の番号。</summary>
public sealed record ShopCheck(string Page, DateTimeOffset CheckedAt, IReadOnlyList<string> Known);

/// <summary>見つけた新しい品。</summary>
/// <param name="Account">作者に登録した URL（作者の名前は、出すときに今の登録から引く）。</param>
/// <param name="IsSeen">一覧で見た。</param>
/// <param name="File">保存した絵のファイル名（フォルダーは shop-pictures）。</param>
public sealed record ShopNewsItem(ShopItem Item, string Account, DateTimeOffset FoundAt, bool IsSeen = false, string? File = null);

/// <summary>
/// 作者の新作（2026-12-23）。はじめて読んだページの品は「もうあったもの」として覚えるだけにし、次からあとに増えた品を新しいとみなす。
/// データのフォルダーの shop-news.json に覚える。
/// </summary>
public sealed class ShopNewsStore
{
    /// <summary>1 つのページを読む間隔。</summary>
    public static readonly TimeSpan Every = TimeSpan.FromHours(24);

    /// <summary>見つけた品を出しておく長さ。</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(60);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ShopCheck> _checks = new(StringComparer.Ordinal);
    private List<ShopNewsItem> _items = [];
    private bool _loaded;

    public ShopNewsStore(string path)
    {
        _path = path;
        Load();
    }

    private sealed record FileShape(List<ShopCheck>? Pages, List<ShopNewsItem>? Items);

    /// <summary>ほかのプログラムがつかんでいて読めなければ、次にもう一度読む（読めないうちは書かない）。</summary>
    private void Load()
    {
        if (_loaded || !KeptText.TryRead(_path, out var text))
            return;
        _loaded = true;
        if (text is null)
            return;
        try
        {
            var read = JsonSerializer.Deserialize<FileShape>(text, Json);
            foreach (var check in read?.Pages ?? [])
                if (check is { Page: not null, Known: not null })
                    _checks.TryAdd(check.Page, check);
            _items = [.. (read?.Items ?? []).Where(i => i is { Item: { Id: not null, Title: not null, Url: not null }, Account: not null })];
        }
        catch (JsonException)
        {
            KeptText.KeepBroken(_path); // 控えを残して、はじめから覚え直す
        }
    }

    /// <summary>読むころか。</summary>
    public bool IsDue(string page, DateTimeOffset now)
    {
        lock (_gate) return !_checks.TryGetValue(page, out var check) || now - check.CheckedAt >= Every || check.CheckedAt > now;
    }

    /// <summary>見つけた品（新しく見つけた順）。</summary>
    public IReadOnlyList<ShopNewsItem> Items(DateTimeOffset now)
    {
        lock (_gate) return [.. _items.Where(i => now - i.FoundAt < Keep)];
    }

    /// <summary>読んだページの品を覚え、前になかった品を返す。</summary>
    public IReadOnlyList<ShopNewsItem> Put(ShopPage page, string account, IReadOnlyList<ShopItem> items, DateTimeOffset now)
    {
        lock (_gate)
        {
            Load();
            var before = _checks.GetValueOrDefault(page.Key)?.Known;
            var fresh = Fresh(before, items).Where(i => !_items.Exists(k => (k.Item.Shop, k.Item.Id) == (i.Shop, i.Id)))
                .Select(i => new ShopNewsItem(i, account, now)).ToList();
            _checks[page.Key] = new(page.Key, now, [.. (before ?? []).Union(items.Select(i => i.Id))]);
            _items = [.. fresh, .. _items.Where(i => now - i.FoundAt < Keep)];
            Save();
            return fresh;
        }
    }

    /// <summary>
    /// 前になかった品。はじめて読んだとき（前は 1 つも読めず、いきなりたくさん並んだときも）は、もうあった品とみなして空。
    /// 知っている品より番号の小さいものは、売り切れの戻りなどで 1 ページ目に出てきた古い品なので、新しいとみなさない。
    /// </summary>
    internal static IEnumerable<ShopItem> Fresh(IReadOnlyList<string>? known, IReadOnlyList<ShopItem> items)
    {
        if (known is null || (known.Count == 0 && items.Count > 3))
            return [];
        var ids = known.ToHashSet(StringComparer.Ordinal);
        var oldest = known.Select(NumberOf).GroupBy(n => n.Group).ToDictionary(g => g.Key, g => g.Min(n => n.Number), StringComparer.Ordinal);
        return items.Where(i => !ids.Contains(i.Id) && (NumberOf(i.Id) is var (group, number) && (!oldest.TryGetValue(group, out var least) || number > least)));
    }

    /// <summary>番号の種類と大きさ（「RJ01757755」→ RJ・1757755、とらのあなの 12 桁は、頭の 5 桁が品の種類）。</summary>
    private static (string Group, long Number) NumberOf(string id)
    {
        var digits = id.TrimStart([.. "ABCDEFGHIJKLMNOPQRSTUVWXYZ"]);
        var head = id[..^digits.Length] + (digits.Length == 12 ? digits[..5] : "");
        return (head, long.TryParse(digits, out var number) ? number : 0);
    }

    /// <summary>絵を保存した。</summary>
    public void SetFile(ShopItem item, string file) => Change(i => i.Item == item ? i with { File = file } : i);

    /// <summary>一覧で見た。</summary>
    public void MarkSeen(IReadOnlyCollection<ShopNewsItem> items)
    {
        var ids = items.Select(i => (i.Item.Shop, i.Item.Id)).ToHashSet();
        Change(i => !i.IsSeen && ids.Contains((i.Item.Shop, i.Item.Id)) ? i with { IsSeen = true } : i);
    }

    private void Change(Func<ShopNewsItem, ShopNewsItem> change)
    {
        lock (_gate)
        {
            Load();
            var changed = _items.ConvertAll(i => change(i));
            if (changed.SequenceEqual(_items))
                return;
            _items = changed;
            Save();
        }
    }

    private void Save()
    {
        if (!_loaded)
            return; // まだ読めない。書くと前の記録を消してしまう
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new FileShape([.. _checks.Values], _items), Json));
        File.Move(temp, _path, overwrite: true);
    }
}
