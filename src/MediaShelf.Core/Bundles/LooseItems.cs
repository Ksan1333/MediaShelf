using System.Globalization;
using System.Text.RegularExpressions;
using MediaShelf.Core.Model;

namespace MediaShelf.Core.Bundles;

/// <summary>フォルダーに分けていない作品の分け方。</summary>
public enum LooseMode
{
    /// <summary>名前と日付から。続き番号・作者・投稿の番号でまとめ、残りは月ごと。</summary>
    Names,

    /// <summary>1 つずつ。</summary>
    Each,

    /// <summary>種類ごと。</summary>
    Kinds,

    /// <summary>月ごと。</summary>
    Months,
}

/// <param name="Person">名前から分かった作者。</param>
internal sealed record LooseGroup(string Title, BundleOrigin Origin, string? Person, IReadOnlyList<BundleItem> Items);

/// <summary>フォルダーに分けていない作品を、ファイルの名前と日付だけで分ける。</summary>
internal static partial class LooseItems
{
    /// <summary>名前からまとまらなかった作品が、これより多ければ月ごとにする（少なければ 1 つずつ）。</summary>
    private const int EachLimit = 30;

    /// <summary>1 か月がこれより多ければ、日ごとに分ける。</summary>
    private const int MonthLimit = 300;

    public static IEnumerable<LooseGroup> Split(IReadOnlyList<BundleItem> items, LooseMode mode) => mode switch
    {
        LooseMode.Each => items.Select(One),
        LooseMode.Kinds => items.GroupBy(i => i.Kind).OrderByDescending(g => g.Count()).Select(g => new LooseGroup(KindName(g.Key), BundleOrigin.Kind, null, [.. g])),
        LooseMode.Months => ByMonth(items, byKind: false),
        _ => ByName(items),
    };

    private static LooseGroup One(BundleItem item) => new(item.Name, BundleOrigin.Single, null, [item]);

    private static List<LooseGroup> ByName(IReadOnlyList<BundleItem> items)
    {
        var found = new List<LooseGroup>();
        var rest = new List<BundleItem>();
        // 撮った日のある写真は、名前が連番でも月ごとが自然
        foreach (var group in items.Select(i => (Item: i, Key: i.Kind == MediaKind.Image && i.IsShot ? default : KeyOf(i)))
            .GroupBy(x => (x.Key.Origin, Title: x.Key.Title?.ToLowerInvariant())))
        {
            var members = group.Select(x => x.Item).ToList();
            if (group.First().Key.Title is not { } title || members.Count < (members[0].Kind == MediaKind.Image ? 3 : 2))
                rest.AddRange(members);
            else
                found.Add(new(title, group.Key.Origin, group.Key.Origin == BundleOrigin.Person ? title : null, members));
        }
        var pictures = rest.Where(i => i.Kind == MediaKind.Image).ToList();
        var others = rest.Where(i => i.Kind != MediaKind.Image).ToList();
        found.AddRange(others.Count <= EachLimit ? others.Select(One) : ByMonth(others, byKind: true));
        found.AddRange(pictures.Count <= 2 ? pictures.Select(One) : ByMonth(pictures, byKind: true));
        return found;
    }

    private readonly record struct Key(BundleOrigin Origin, string? Title);

    /// <summary>名前から分かるまとまり（大文字と小文字は区別しない）。</summary>
    private static Key KeyOf(BundleItem item)
    {
        var name = FolderNames.Fold(item.Name.Trim());
        if (NameRules.PeopleOf(name) is [var person, ..] && DojinPattern().Match(name) is { Success: true } m)
            return new(BundleOrigin.Person, SpacePattern().Replace(item.Name.Trim().Substring(m.Groups[1].Index, m.Groups[1].Length).Trim(), " "));
        if (item.Kind == MediaKind.Video && LabelPattern().Match(name) is { Success: true } label)
            return new(BundleOrigin.Series, label.Groups[1].Value.ToUpperInvariant());
        if (item.Kind is MediaKind.Image or MediaKind.Manga && PixivPattern().Match(name) is { Success: true } post)
            return new(BundleOrigin.Post, post.Groups[1].Value);
        var plain = DatePattern().Match(name) is { Success: true, Index: 0 } date ? name[date.Length..].Trim(' ', '_', '-') : name;
        if (plain.Length < 2 || CameraPattern().IsMatch(plain))
            return default;
        for (var i = 0; i < 3; i++)
        {
            var next = TailPattern().Replace(plain, "").Trim(' ', '_', '-', '　');
            if (next == plain || next.Length < 2)
                break;
            plain = next;
        }
        return new(BundleOrigin.Series, plain);
    }

    /// <summary>「星の駅 03」→「星の駅」（番号で終わらない名前・カメラの連番は null）。</summary>
    internal static string? NumberedStem(string name)
    {
        var plain = FolderNames.Fold(name.Trim());
        var stem = TailPattern().Replace(plain, "").Trim(' ', '_', '-', '　');
        return stem == plain || stem.Length < 2 || CameraPattern().IsMatch(plain) ? null : stem;
    }

    private static IEnumerable<LooseGroup> ByMonth(IReadOnlyList<BundleItem> items, bool byKind) =>
        items.GroupBy(i => (Kind: byKind ? i.Kind : (MediaKind?)null, i.Date.Year, i.Date.Month)).OrderByDescending(g => (g.Key.Year, g.Key.Month))
            .SelectMany(g =>
            {
                var what = byKind ? $"の{KindName(g.Key.Kind!.Value)}" : "";
                var month = g.ToList();
                return month.Count <= MonthLimit
                    ? [new LooseGroup(string.Create(CultureInfo.InvariantCulture, $"{g.Key.Year}年{g.Key.Month}月{what}"), BundleOrigin.Month, null, month)]
                    : month.GroupBy(i => i.Date.Day).OrderByDescending(d => d.Key)
                        .Select(d => new LooseGroup(string.Create(CultureInfo.InvariantCulture, $"{g.Key.Year}年{g.Key.Month}月{d.Key}日{what}"), BundleOrigin.Month, null, [.. d]));
            });

    public static string KindName(MediaKind kind) => kind switch
    {
        MediaKind.Video => "動画",
        MediaKind.Audio => "音声",
        MediaKind.Manga => "本",
        MediaKind.Game => "ゲーム",
        MediaKind.Image => "画像",
        _ => "そのほか",
    };

    [GeneratedRegex(@"^(?:\([^)]*\)\s*)?\[([^\[\]]{2,60})\]\s*\S")]
    private static partial Regex DojinPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();

    [GeneratedRegex(@"^([A-Za-z]{2,6})-0*\d{2,5}(?:\D|$)")]
    private static partial Regex LabelPattern();

    [GeneratedRegex(@"(?<!\d)(\d{7,10})_p\d+")]
    private static partial Regex PixivPattern();

    [GeneratedRegex(@"(?<!\d)(?:20[0-3]\d|19[89]\d)[-_.年]?(?:0[1-9]|1[0-2])[-_.月]?(?:0[1-9]|[12]\d|3[01])(?!\d)")]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"^(?:img|dsc[fn]?|dscn|pxl|mvimg|vid|video|p\d|photo|image|screenshot|screen|スクリーンショット|キャプチャ|無題|untitled|download|line|received|fb_img|mov|burst|c\d|pict|sam|cimg|\d+$|[0-9a-f\-]{16,}$)", RegexOptions.IgnoreCase)]
    private static partial Regex CameraPattern();

    [GeneratedRegex(@"[\s_\-#(（\[]*(?:第?\s*\d{1,4}\s*[巻話部枚]?|vol\.?\s*\d+|ep\.?\s*\d+|s\d+e\d+|p\d+|前編|後編|上|下)[)）\]]*$", RegexOptions.IgnoreCase)]
    private static partial Regex TailPattern();
}
