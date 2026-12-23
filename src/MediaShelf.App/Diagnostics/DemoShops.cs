using MediaShelf.App.Collect;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.App.Diagnostics;

/// <summary>作者の新作と「店を探す」の見本（2026-12-23）。作者・サークル・品はすべて架空で、店へは聞かない。</summary>
internal static class DemoShops
{
    private static readonly (string Shop, string Author, string Title, string? Price, int Days, bool Seen)[] Samples =
    [
        (Shops.Booth, "架空の絵描き", "星空の測量士 設定画集", "2,400 円", 0, false),
        (Shops.Dlsite, "架空の声の人", "雨の図書室 〜静かな午後の読み聞かせ〜", "1,100 円", 0, false),
        (Shops.Toranoana, "架空の絵描き", "架空の海の合同誌", "1,309 円", 1, false),
        (Shops.Melonbooks, "架空の漫画家", "となりの喫茶店 総集編 2", "1,760 円", 3, true),
        (Shops.Booth, "架空の漫画家", "喫茶店のアクリルスタンド", null, 9, true),
    ];

    public static IReadOnlyList<ShopNewsCard> News() => [.. Samples.Select((s, i) => new ShopNewsCard(
        new(new(s.Shop, $"{i + 1}", s.Title, "https://example.com/", null, s.Price), "https://example.com/" + s.Author, DateTimeOffset.Now.Date.AddHours(9).AddDays(-s.Days), s.Seen),
        s.Author, i == 4 ? null : DemoComike.Picture(700 + i * 37, 320, 420, null)))];

    /// <summary>「まとめられる音声作品」（作品・サークルはすべて架空）。</summary>
    public static Task Albums(SnapshotDialogs dialogs)
    {
        (string Title, string Maker, int Tracks, bool Picked)[] albums =
        [
            ("【バイノーラル】架空の海の子守歌～波の音と眠る夜～", "架空サークル", 6, true), ("架空の耳かき屋さん", "架空の音工房", 4, true),
            ("星空の測量士 ボイスドラマ 第一巻", "架空サークル", 9, false), ("雨の日の架空喫茶店", "雨音の架空堂", 5, true),
        ];
        dialogs.PickAlbums([.. albums.Select((a, i) => new AlbumChoice("r", $@"音声\{a.Title.Split('～')[0].Replace("【バイノーラル】", "")}", a.Tracks,
            new(a.Title, a.Title, DateTimeOffset.Now, DlsiteInfoState.Sure, new($"RJ0100000{i}", a.Title, "home", null, a.Maker, $"RJ0100000{i}", 0, null))) { IsPicked = a.Picked })]);
        return Task.CompletedTask;
    }

    /// <summary>「店を探す」: 名前の同じサークル・登録済みのもの・見つからない店・読めなかった店を 1 つずつ。</summary>
    public static async Task FindAsync(SnapshotDialogs dialogs)
    {
        var finder = new ShopFindViewModel("架空の絵描き", ["架空の絵描き"], adult: false, (_, _, found, _) =>
        {
            found(new(Shops.Booth, [new(Shops.Booth, "架空の絵描き", "https://a.example.com/", "星空の測量士 設定画集", 12, true), new(Shops.Booth, "架空の雑貨店", "https://b.example.com/", "星空の便せん", 2, false)], false));
            found(new(Shops.Dlsite, [], false));
            found(new(Shops.Melonbooks, [new(Shops.Melonbooks, "架空の工房", "https://c.example.com/", "架空の海の合同誌", 5, true)], false));
            found(new(Shops.Toranoana, [], true));
            return Task.CompletedTask;
        }, circle => circle.Shop == Shops.Melonbooks ? "登録済み" : null, _ => { }, _ => { });
        finder.SearchCommand.Execute(null);
        await finder.Searching;
        finder.Groups[0].Choices[0].IsPicked = true;
        dialogs.FindShops(finder);
    }
}
