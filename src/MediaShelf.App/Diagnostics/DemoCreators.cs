using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 作者別（棚）と作者のページの見本（2026-12-16）: 架空の作者と、その作品・アカウント・アイコン。外へは取りに行かない。
/// 絵は番号から決まる色の丸と山だけ（<see cref="DemoComike.Picture"/>）。
/// </summary>
internal static class DemoCreators
{
    private const string Shelf = "作者の棚", Found = "未登録の作者", Filtered = "作者の絞り込み", Searching = "作者の検索",
        Page = "作者のページ", Media = "作者のページのメディア", List = "作者のページのリスト", Cards = "作者のページのカード";

    /// <summary>見本の様子（--page 作者別 と一緒に --settings-tab に渡す。作者のページは、--open で作者の名前も選べる）。</summary>
    public static IReadOnlyList<string> Scenes { get; } = [Shelf, Found, Filtered, Searching, Page, Media, List, Cards, Recent];

    /// <summary>最近届いた順（右端に日付の列）。</summary>
    private const string Recent = "最近届いた順";

    /// <summary>作者のページの見本で、はじめに開く人。</summary>
    public const string Main = "架空作家G";

    /// <summary>プロフィールのサイトが、ほかの人に登録してある人（作者のページの「同じ人ですか？」の見本）。</summary>
    private const string Twin = "架空作家K";

    /// <param name="Pictures">絵の枚数。</param>
    /// <param name="Comics">漫画の冊数。</param>
    /// <param name="Sites">アカウントのあるサイト（pixiv は p、X は x、Pawchive は w、ほかは URL のアカウント）。</param>
    private sealed record Person(string Name, int Pictures, int Comics, string Sites, string Tags = "", bool IsFavorite = false, bool IsAdult = false, string? Memo = null, bool HasAvatar = true);

    private static readonly Person[] People =
    [
        new(Main, 57, 6, "wpx123", "オリジナル 厚塗り C109 C109_1日目", true, true, "pixiv は落書き中心。Pawchive は月初にまとめて投稿。新刊のお知らせは X で、即売会の前に出る。"),
        new("架空作家A", 12, 3, "px", "オリジナル 水彩", true),
        new("架空作家B", 7, 0, "px1", "風景 水彩"),
        new("架空サークルC", 2, 5, "x1", "漫画 C109 C109_2日目", true, true),
        new("架空作家D", 5, 0, "p", "メカ"),
        new("架空の長い名前のサークルE 制作委員会", 3, 4, "x12", "漫画 C109 C109_1日目", false, true),
        new("架空作家F", 9, 0, "wpx", "オリジナル 厚塗り", HasAvatar: false),
        new("架空作家H", 4, 1, "px", "ファンアート", false, true),
        new("架空作家I", 1, 0, "x", "ドット絵"),
        new("架空サークルJ", 0, 3, "p1", "漫画", HasAvatar: false),
        new("架空作家L", 6, 0, "px", "風景 C109 C109_2日目"),
        new("架空作家M", 3, 0, "px3", "オリジナル", true),
        new("架空作家N", 2, 2, "w", "線画", false, true),
        new("架空作家O", 8, 0, "px", "厚塗り ファンアート"),
        new("架空サークルP", 1, 2, "x2", "漫画 C109 C109_1日目", false, true),
        new("架空作家Q", 4, 0, "p", "動物"),
        new("架空作家R", 5, 0, "wx", "オリジナル 3DCG", HasAvatar: false),
        new("架空作家S", 2, 0, "px", "ファンアート"),
        new("架空作家T", 3, 1, "p12", "漫画", false, true),
        // 登録しただけの人
        new("架空作家K", 0, 0, "x", "読み切り", HasAvatar: false),
        new("架空サークルU", 0, 0, "x1", "C109 C109_2日目", false, true),
        new("架空作家V", 0, 0, "px", "風景"),
        new("架空作家W", 0, 0, "p", "C109 C109_1日目", true),
        new("架空作家X", 0, 0, "wp", "3DCG", HasAvatar: false),
        new("架空作家Y", 0, 0, "", "音楽", HasAvatar: false),
        new("架空サークルZ", 0, 0, "x12", "C109 C109_1日目", false, true),
    ];

    /// <summary>登録していない人（名前・作品の数・保存した回数）。</summary>
    private static readonly (string Name, int Pictures, int Saved)[] Strangers =
        [("架空の投稿者", 5, 7), ("架空の絵師い", 4, 5), ("架空の絵師ろ", 3, 4), ("架空の絵師は", 3, 3), ("架空サークルに", 2, 1), ("架空の絵師ほ", 1, 0)];

    private static readonly (int Width, int Height)[] Shapes = [(420, 560), (560, 420), (480, 480), (400, 640), (640, 360), (420, 594), (600, 400)];

    /// <summary>ライブラリに、見本の作者のフォルダーを足す（同じ名前の人の前の見本は、そのまま）。</summary>
    public static void AddFolders(string root)
    {
        foreach (var (person, who) in People.Select((p, i) => (p, i)))
        {
            for (var i = 0; i < person.Pictures; i++)
                SavePicture(Path.Combine(root, "60_picture", "作者^" + person.Name, $"架空の絵 {i + 1:00}.jpg"), who * 97 + i * 31, Shapes[(who * 3 + i) % Shapes.Length]);
            for (var i = 0; i < person.Comics; i++)
                DemoLibrary.AddComic(root, $@"30_manga\作者^{person.Name}\架空の本 {i + 1}.zip", seed: 200 + who * 10 + i);
            // 届いた日を、人ごとにずらす（最近届いた順の、右端の日付の列のため）
            foreach (var folder in (string[])["60_picture", "30_manga"])
                if (Path.Combine(root, folder, "作者^" + person.Name) is var own && Directory.Exists(own))
                    foreach (var file in Directory.GetFiles(own))
                        File.SetLastWriteTime(file, DateTime.Now.AddDays(-(who * 5 % 37)));
        }
        foreach (var (stranger, who) in Strangers.Select((s, i) => (s, i)))
        {
            for (var i = 0; i < stranger.Pictures; i++)
                SavePicture(StrangerPath(root, stranger.Name, i), 5000 + who * 61 + i * 31, Shapes[(who + i) % Shapes.Length]);
        }
    }

    /// <summary>見本のフォルダーをメディアにする（作者の作品は、メディアの名前で「画像 57・漫画 6」と数える）。</summary>
    public static void NameMedia(LibraryService library, string rootId)
    {
        foreach (var (key, name, folder) in ((string, string, string)[])[(BuiltinMedia.Image, "画像", "60_picture"), (BuiltinMedia.Document, "漫画", "30_manga"),
            (BuiltinMedia.Video, "動画", "20_anime"), (BuiltinMedia.Fan, "ファンサイト", "65_fan")])
        {
            var media = library.GetMediaDefinitions().Single(m => m.BuiltinKey == key);
            library.SaveMediaDefinition(media.Id, name, media.Icon, media.OpenAs, media.Extensions, [new MediaFolder(rootId, folder)], media.Grouping);
        }
    }

    private static string StrangerPath(string root, string name, int i) => Path.Combine(root, "60_picture", "@tmp", name, $"架空の下描き {i + 1}.jpg");

    private static void SavePicture(string path, int seed, (int Width, int Height) size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
        encoder.Frames.Add(BitmapFrame.Create(DemoComike.Picture(seed * 47 + 11, size.Width, size.Height, null)));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    /// <summary>集めるの記録（作者の登録・保存の記録）と、作者とサイトのアイコンを入れる。</summary>
    /// <param name="root">見本のライブラリ。</param>
    /// <param name="folder">集めるのフォルダー（collect）。</param>
    public static void Write(Store store, string root, string folder)
    {
        var icons = new SiteIcons(Path.Combine(folder, "icons"));
        foreach (var (person, who) in People.Select((p, i) => (p, i)))
        {
            List<AccountRef> accounts = [.. person.Sites.Select(site => CreatorAccounts.Parse(AccountUrl(site, who))!)];
            foreach (var account in accounts)
                SaveIcon(icons, account);
            var id = store.SaveCreator(null, new CreatorDraft(person.Name, person.Memo, person.IsFavorite,
                person.Tags.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Replace('_', ' ')).ToList(), accounts, person.IsAdult));
            store.MarkCreatorLinksChecked(id); // サイトを調べに行かない
            store.MarkCreatorAvatarChecked(id);
            if (person.HasAvatar)
                SavePicture(Path.Combine(folder, "creators", $"{id}.img"), 9000 + who * 53, (256, 256));
            if (accounts.FirstOrDefault(a => a.Source == Sources.Pixiv) is { } pixiv)
                Record(store, pixiv, who, Math.Min(3, person.Pictures), i => Path.Combine(root, "60_picture", "作者^" + person.Name, $"架空の絵 {i + 1:00}.jpg"));
        }
        // プロフィールの pixiv が、ほかの人に登録してある（同じ人かもしれない）
        store.NoteElsewhere(store.FindCreatorByAccount(Sources.X, $"fic_artist_{Array.FindIndex(People, p => p.Name == Twin)}")!.Value.Id,
            [CreatorAccounts.Parse(AccountUrl('p', Array.FindIndex(People, p => p.Name == "架空作家A")))!]);
        foreach (var (stranger, who) in Strangers.Select((s, i) => (s, i)))
            Record(store, CreatorAccounts.Parse(AccountUrl('p', 500 + who))!, 500 + who, stranger.Saved, i => StrangerPath(root, stranger.Name, Math.Min(i, stranger.Pictures - 1)));
    }

    private static void Record(Store store, AccountRef account, int who, int count, Func<int, string> path)
    {
        if (count == 0)
            return;
        string Id(int i) => (90_000_000 + who * 100 + i).ToString();
        store.RecordItemAccounts(account.Source, Enumerable.Range(0, count).Select(i => (Id(i), account.AccountId, (string?)$"架空の作品 {i + 1}", (string?)$"https://www.pixiv.net/artworks/{Id(i)}", (string?)null)).ToList());
        for (var i = 0; i < count; i++)
            store.RecordSaved(account.Source, Id(i), null, $"架空の作品 {i + 1}", path(i));
    }

    private static string AccountUrl(char site, int who) => site switch
    {
        'p' => $"https://www.pixiv.net/users/{10000001 + who}",
        'x' => $"https://x.com/fic_artist_{who}",
        'w' => $"https://pawchive.pw/fanbox/user/{20000002 + who}",
        _ => $"https://example{site}.invalid/fic-{who}",
    };

    /// <summary>サイトのアイコンの代わりに、番号の色の四角を置く（本物のアイコンを取りに行かない）。</summary>
    private static void SaveIcon(SiteIcons icons, AccountRef account)
    {
        var key = CreatorAccounts.IconKey(account);
        if (icons.Load(key) is not null)
            return;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var hue = key.Sum(c => c) * 37 % 360;
            dc.DrawRoundedRectangle(new ImageBrush(DemoComike.Picture(hue, 48, 48, null)), null, new System.Windows.Rect(2, 2, 44, 44), 12, 12);
            dc.DrawEllipse(Brushes.White, null, new System.Windows.Point(24, 24), 9, 9);
        }
        var bitmap = new RenderTargetBitmap(48, 48, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream();
        encoder.Save(png);
        icons.Save(key, png.ToArray());
    }

    /// <summary>見本の様子にする（作者別を開いて、画面を作ったあと）。</summary>
    /// <param name="name">--open の作者。</param>
    /// <summary>出る即売会の札・絞り込みの見本（コミケと、もう 1 つの架空の催し）。</summary>
    private static void ShowEvents(ShellViewModel shell, CreatorDesk desk)
    {
        ComikeEvent[] events = [Comike.Event(ComikePage.DefaultEvent), DemoComike.Other];
        ComikeCircle Circle(int i, ComikeEvent e) => e.IsComike ? new(i, i % 2 + 1, "east7", $"東K{i + 10}a", "架空サークル", "", "") : new(i, 1, ComikeEvent.Whole.Key, $"B{i + 10}b", "架空サークル", "", "");
        var people = desk.Book.People.Where(p => p.IsRegistered).ToList();
        var main = people.FindIndex(p => p.Name == Main);
        shell.PutEvents(new(events, [.. events.SelectMany((e, n) => people.Select((p, i) => (p, i)).Where(x => x.i == main || x.i % (n * 3 + 2) == 1)
            .Select(x => new EventLink(e.Id, x.p.Data!.Id, Circle(x.i, e), EventMatchKind.Account, DateTimeOffset.Now)))], new Dictionary<string, int>()));
    }

    public static async Task PoseAsync(ShellViewModel shell, string? scene, string? name)
    {
        var desk = shell.Creators ?? throw new InvalidOperationException("作者の一覧がありません");
        await desk.LoadAsync();
        ShowEvents(shell, desk);
        switch (scene)
        {
            case Found:
                desk.SetFilter(new CreatorFilter(CreatorScope.Unregistered));
                break;
            case Recent:
                desk.SetFilter(new CreatorFilter(Sort: CreatorSort.RecentlySaved));
                break;
            case Filtered:
                desk.SetFilter(new CreatorFilter(CreatorScope.WithWorks, Tag: "漫画", Age: CreatorAge.Adult, Review: CreatorReviewFilter.FewAccounts));
                break;
            case Searching:
                desk.SetFilter(new CreatorFilter(Text: name ?? "絵師"));
                break;
            case Page or Media or List or Cards:
                shell.OpenAuthorByName(name ?? Main);
                if (scene == Media)
                    shell.ShowAuthorMedia(shell.AuthorPage?.Media.LastOrDefault()?.Label);
                if (scene == List)
                    shell.ShowListCommand.Execute(null);
                if (scene == Cards)
                    shell.ShowGridCommand.Execute(null);
                break;
        }
        shell.LoadThumbnailsNow([.. shell.Works, .. desk.Book.People.Concat(desk.Book.Unregistered).SelectMany(p => p.Covers)]);
    }
}
