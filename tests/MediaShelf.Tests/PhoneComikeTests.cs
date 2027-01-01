using System.IO;
using System.Text.Json.Nodes;
using MediaShelf.App.Collect;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Remote;
using MediaShelf.Collecting;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.Tests;

/// <summary>
/// スマホから見るサーバーに渡すコミケモード（2026-12-16 ユーザー希望「MediaShelfGOでもコミケモードを使いたい」）。
/// PC のコミケモードと同じ表を読み書きすることを確かめる。サークル・配置図・絵は架空で、外へはつながない。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class PhoneComikeTests : IDisposable
{
    const string Event = ComikePage.DefaultEvent;

    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Data => _temp.Combine("data");

    private ComikeFiles Files => new(Path.Combine(CollectView.CollectFolder(Data), "comike"), Event);

    private Store OpenStore(bool favorites = true)
    {
        Directory.CreateDirectory(Data);
        var store = new Store(Path.Combine(Data, CollectImport.FileName));
        CollectImport.MarkOwned(store);
        DemoComike.Write(store, CollectView.CollectFolder(Data), favorites);
        return store;
    }

    /// <summary>PC で入れた会場の地図の絵は、投稿の日時と URL を付けて渡す。</summary>
    [Fact]
    public void Board_HasTheVenuePictures() => UiThread.Run(() =>
    {
        OpenStore();
        using var phone = new PhoneComike(Data);
        Assert.Empty(phone.Board(Event).Venue);
        const string post = "https://x.com/fic_guide/status/2200000000000000000";
        Files.SetSource(ComikeCuts.SaveVenue(Files, DemoComike.Picture(3, 300, 200, null)), post);
        var venue = Assert.Single(phone.Board(Event).Venue);
        Assert.Equal((post, PostLink.Find(post)[0].PostedAt!.Value), (venue.Url, venue.At));
        Assert.StartsWith("1-", venue.Shot, StringComparison.Ordinal);
        Assert.EndsWith("1.jpg", phone.VenueFile(Event, 1), StringComparison.Ordinal);
        Assert.Null(phone.VenueFile(Event, 2));
        return Task.CompletedTask;
    });

    [Fact]
    public void Board_HasTheSameCirclesAsThePcPage() => UiThread.Run(() =>
    {
        var store = OpenStore();
        using var phone = new PhoneComike(Data);
        Assert.Equal([Event], phone.Events().Select(e => e.Id));
        var board = phone.Board(Event);
        var favorites = store.GetComikeFavorites(Event);
        var all = Files.LoadCircles();

        Assert.Equal([new DateOnly(2026, 12, 29), new DateOnly(2026, 12, 30), new DateOnly(2026, 12, 31)], board.Days.Select(d => d.Date!.Value));
        Assert.Equal([.. Comike.Halls.Select(h => (h.Key, true)), ("company", false)], board.Halls.Select(h => (h.Id, h.HasMap)));
        Assert.Equal(all.Count, board.AllCount);
        Assert.NotNull(board.DataVersion);
        Assert.Equal(favorites.Select(f => (f.Circle.Id, (int)f.Priority, f.Memo)), board.Circles.Where(c => c.Mark != ComikeMark.None).Select(c => (c.Id, (int)c.Mark, c.Memo)));
        var attending = ComikeCreators.Attending(store.GetCreators(), all).Select(a => a.Circle.Id).ToHashSet();
        Assert.Equal(attending.Order(), board.Circles.Where(c => c.Creator is not null).Select(c => c.Id).Order());
        Assert.Equal(favorites.Where(f => Files.HasCut(f.Circle.Id)).Select(f => f.Circle.Id).Order(), board.Circles.Where(c => c.Cut is not null).Select(c => c.Id).Order());
        Assert.Equal(all.Count, phone.Rows(Event).Count);

        var one = favorites.First(f => f.Circle is { Works.Count: > 0, Pixiv: not null, Dlsite: not null });
        var circle = phone.Circle(Event, one.Circle.Id)!;
        Assert.Equal(["pixiv", "X", "DLsite", "お品書き（X）", "公式カタログ"], circle.Links.Select(l => l.Name).Except(["FANZA"]));
        Assert.Equal(one.Circle.Works.Select(w => w.Url), circle.Works.Select(w => w.Url));
        Assert.Null(phone.Circle(Event, 1));
        return Task.CompletedTask;
    });

    /// <summary>スマホの「＋ 追加で買った」は、お気に入りでない人だけに付く。PC で先に ◎ を付けていれば、その印のまま、買えたことだけを入れる（2026-12-31）。</summary>
    [Fact]
    public void Save_KeepsTheMarkOfThePc_WhenThePhoneSaysExtra() => UiThread.Run(() =>
    {
        var store = OpenStore();
        using var phone = new PhoneComike(Data);
        var marked = store.GetComikeFavorites(Event).Select(f => f.Circle.Id).ToHashSet();
        var circle = Files.LoadCircles().First(c => !marked.Contains(c.Id));
        ComikeFavorite Saved() => store.GetComikeFavorite(Event, circle.Id)!;
        Assert.Equal(ComikeMark.Extra, phone.Save(Event, circle.Id, new(ComikeMark.Extra, null, null) { Buys = "✓ 買えた 800円", SeenBuys = "" })!.Mark);
        Assert.Equal((ComikePriority.Extra, "✓ 買えた 800円"), (Saved().Priority, Saved().Buys));

        var must = store.GetComikeFavorites(Event).First(f => f.Priority == ComikePriority.Must && string.IsNullOrEmpty(f.Buys)).Circle.Id;
        Assert.Equal(ComikeMark.Must, phone.Save(Event, must, new(ComikeMark.Extra, null, null) { Buys = "✓ 買えた", SeenBuys = "" })!.Mark);
        Assert.Equal((ComikePriority.Must, "✓ 買えた"), (store.GetComikeFavorite(Event, must)!.Priority, store.GetComikeFavorite(Event, must)!.Buys));
        return Task.CompletedTask;
    });

    [Fact]
    public void Save_WritesWhatThePcPageReads() => UiThread.Run(() =>
    {
        var store = OpenStore();
        using var phone = new PhoneComike(Data);
        var marked = store.GetComikeFavorites(Event).Select(f => f.Circle.Id).ToHashSet();
        // 作者別に登録してある人の、お気に入りでないサークル
        var (creator, circle) = ComikeCreators.Attending(store.GetCreators(), Files.LoadCircles()).FirstOrDefault(a => !marked.Contains(a.Circle.Id));
        circle ??= Files.LoadCircles().First(c => !marked.Contains(c.Id));
        ComikeFavorite? Saved() => store.GetComikeFavorite(Event, circle.Id);

        Assert.Equal(ComikeMark.Must, phone.Save(Event, circle.Id, new(ComikeMark.Must, null, null))!.Mark);
        Assert.Equal((ComikePriority.Must, creator?.Id), (Saved()!.Priority, Saved()!.CreatorId));
        Assert.Equal("架空のメモ", phone.Save(Event, circle.Id, new(null, " 架空のメモ ", null))!.Memo);
        Assert.Equal(("架空のメモ", ComikePriority.Must), (Saved()!.Memo!, Saved()!.Priority));
        phone.Save(Event, circle.Id, new(ComikeMark.Maybe, null, null));
        Assert.Equal(("架空のメモ", ComikePriority.Maybe), (Saved()!.Memo!, Saved()!.Priority));

        // PC であとから書いたメモを、端末が知らずに消さない
        Assert.Equal(ComikeMark.Maybe, phone.Save(Event, circle.Id, new(ComikeMark.None, null, "前のメモ"))!.Mark);
        Assert.NotNull(Saved());
        Assert.Equal(ComikeMark.None, phone.Save(Event, circle.Id, new(ComikeMark.None, null, "架空のメモ"))!.Mark);
        Assert.Null(Saved());

        // 買うものと「回った」も同じ。PC で書き換えた買うものを、端末が知らずに消さない
        Assert.Equal((ComikeMark.Want, "新刊 1000", true), phone.Save(Event, circle.Id, new(null, null, null) { Buys = " 新刊 1000 ", Visited = true }) is { } c ? (c.Mark, c.Buys, c.Visited is not null) : default);
        Assert.Equal(("新刊 1000", true), (Saved()!.Buys, Saved()!.VisitedAt is not null));
        // 端末で書いている間に PC で足した分は、行ごとに合わせる。見ていた文を送らない前の版なら、届いた文のまま
        store.SetComikeBuys(Event, circle.Id, "新刊 1000\n既刊 500");
        Assert.Equal("✓ 新刊 1000\n既刊 500", phone.Save(Event, circle.Id, new(null, null, null) { Buys = "✓ 新刊 1000", SeenBuys = "新刊 1000" })!.Buys);
        Assert.Equal("新刊 1000", phone.Save(Event, circle.Id, new(null, null, null) { Buys = "新刊 1000" })!.Buys);
        Assert.Equal(ComikeMark.Want, phone.Save(Event, circle.Id, new(ComikeMark.None, null, "") { SeenBuys = "" })!.Mark);
        Assert.Null(phone.Save(Event, circle.Id, new(null, null, null) { Visited = false })!.Visited);
        // つながらない間に押した分は、押したときの時刻で入る
        var at = new DateTimeOffset(2026, 12, 29, 11, 5, 0, TimeSpan.FromHours(9));
        Assert.Equal(at, phone.Save(Event, circle.Id, new(null, null, null) { Visited = true, VisitedAt = at })!.Visited);
        phone.Save(Event, circle.Id, new(null, null, null) { Visited = false });
        Assert.Equal("0", phone.SavePlan(Event, "must", "0")!["must"]);
        Assert.Equal("0", phone.Board(Event).Plan["must"]);
        Assert.Empty(phone.SavePlan(Event, "must", "")!);
        Assert.Null(phone.SavePlan(Event, "budget:1", "40000")); // なくした「準備」
        Assert.Equal(ComikeMark.None, phone.Save(Event, circle.Id, new(ComikeMark.None, null, "") { SeenBuys = "新刊 1000" })!.Mark);
        Assert.Null(Saved());

        // 外したあとに届いたメモは、○ で入れ直して残す。空のメモでは入れない
        Assert.Equal(ComikeMark.None, phone.Save(Event, circle.Id, new(null, "", null))!.Mark);
        Assert.Equal((ComikeMark.Want, "あとから届いた"), (phone.Save(Event, circle.Id, new(null, "あとから届いた", null))!.Mark, Saved()!.Memo));
        Assert.Null(phone.Save(Event, 1, new(ComikeMark.Want, null, null)));
        Assert.Equal(marked.Count + 1, store.GetComikeFavorites(Event).Count);
        return Task.CompletedTask;
    });

    /// <summary>スマホで入れた X・pixiv の URL と絵が、PC の「登録」と同じ所に入る（2026-12-29 ユーザー希望「スマホでも登録できるようにしたい」）。</summary>
    [Fact]
    public void LinksAndPicturesFromThePhone_GoWhereThePcPutsThem() => UiThread.Run(() =>
    {
        var store = OpenStore();
        using var phone = new PhoneComike(Data);
        var version = phone.Board(Event).DataVersion;
        var favorite = store.GetComikeFavorites(Event)[0].Circle;
        var marked = store.GetComikeFavorites(Event).Select(f => f.Circle.Id).ToHashSet();
        var other = Files.LoadCircles().First(c => !marked.Contains(c.Id));

        var now = phone.Save(Event, favorite.Id, new(null, null, null) { Links = "https://x.com/fic_phone?s=21 https://www.pixiv.net/users/424242 https://x.com/a/status/2000000091" })!;
        Assert.Equal("fic_phone", now.X);
        Assert.Contains(now.Links, l => l is { Site: "x", Url: "https://x.com/fic_phone" });
        Assert.Contains(now.Links, l => l is { Site: "pixiv", Url: "https://www.pixiv.net/users/424242" });
        Assert.Equal("https://x.com/a/status/2000000091", now.Menus[^1]);
        Assert.Equal(("fic_phone", "424242"), (store.GetComikeFavorite(Event, favorite.Id)!.Circle.X, store.GetComikeFavorite(Event, favorite.Id)!.Circle.Pixiv));
        Assert.True(Files.ReadPosts()[favorite.Id]["https://x.com/a/status/2000000091"]);

        // アカウントだけなら、お気に入りにはしない。一覧の版は変えない（変えると、スマホが会場で一覧と配置図を開けなくなる）
        Assert.Equal((ComikeMark.None, "fic_other"), phone.Save(Event, other.Id, new(null, null, null) { Links = "https://x.com/fic_other" }) is { } o ? (o.Mark, o.X) : default);
        Assert.Equal("fic_other", Files.LoadCircles().First(c => c.Id == other.Id).X);
        Assert.Equal(version, phone.Board(Event).DataVersion);
        Assert.Equal("fic_other", phone.Save(Event, other.Id, new(null, null, null) { Links = "https://example.com/" })!.X);

        // 絵：お気に入りでなければ ○ になる。返事が届かずに送り直された分は、2 枚にしない
        var picture = File.ReadAllBytes(DrawJpeg());
        var before = Files.PicturesOf(ComikePictureKind.Menu, other.Id).Count;
        var added = phone.AddPicture(Event, other.Id, ComikeShotKind.Menu, "one", picture)!;
        Assert.Equal((ComikeMark.Want, before + 1), (added.Mark, added.Shots.Count));
        Assert.Equal(before + 1, phone.AddPicture(Event, other.Id, ComikeShotKind.Menu, "one", picture)!.Shots.Count);
        Assert.Equal(before + 2, phone.AddPicture(Event, other.Id, ComikeShotKind.Menu, "two", picture)!.Shots.Count);
        Assert.NotNull(phone.AddPicture(Event, other.Id, null, "cut", picture)!.Cut);
        // 前の版のスマホがためていた「サンプル」は、前の置き場所に入れる（端末が、送ったあとの絵の道を正しく作れるように）。PC では新刊に続ける
        var (seen, late) = (phone.Circle(Event, other.Id)!, phone.AddPicture(Event, other.Id, ComikeShotKind.Sample, "late", picture)!);
        Assert.Equal((seen.News.Count, seen.Samples.Count + 1), (late.News.Count, late.Samples.Count));
        Assert.EndsWith(Path.Combine("samples", $"{other.Id}-{late.Samples[^1].Split('-')[0]}.jpg"), Files.PicturesOf(ComikePictureKind.New, other.Id)[^1]);
        Assert.True(Files.HasCut(other.Id));
        Assert.Throws<InvalidDataException>(() => phone.AddPicture(Event, other.Id, ComikeShotKind.New, "bad", [1, 2, 3]));
        Assert.Null(phone.AddPicture(Event, 1, ComikeShotKind.New, "none", picture));
        return Task.CompletedTask;

        string DrawJpeg()
        {
            var path = _temp.Combine("phone.jpg");
            var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(300, 400, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, new byte[300 * 400 * 4], 300 * 4)));
            using var stream = File.Create(path);
            encoder.Save(stream);
            return path;
        }
    });

    /// <summary>お気に入りに入れたあとで一覧に作品が足されたら、足されたほうを出す。作者別の人には、手元の作品を聞くキーを付ける（2026-12-29）。</summary>
    [Fact]
    public void Circles_AreShownAsTheListIsNow() => UiThread.Run(() =>
    {
        var store = OpenStore();
        var (creator, circle) = ComikeCreators.Attending(store.GetCreators(), Files.LoadCircles()).First(a => a.Circle.Works.Count > 0);
        store.SaveComikeFavorites(Event, [(circle with { Works = [] }, ComikePriority.Want)]);
        using var phone = new PhoneComike(Data);

        foreach (var shown in new[] { phone.Circle(Event, circle.Id)!, phone.Board(Event).Circles.Single(c => c.Id == circle.Id) })
        {
            Assert.Equal(circle.Works.Select(w => w.Url), shown.Works.Select(w => w.Url));
            Assert.Equal((creator.Name, MediaShelf.Core.Catalog.AuthorFolders.Key(creator.Name)), (shown.Creator, shown.CreatorKey));
        }
        return Task.CompletedTask;
    });

    /// <summary>作者のアイコンと、同じ人のほかの日も、PC の画面と同じものを渡す（2026-12-30 ユーザー希望）。</summary>
    [Fact]
    public void Circles_HaveTheFaceAndTheOtherDays() => UiThread.Run(() =>
    {
        var store = OpenStore();
        using var phone = new PhoneComike(Data);
        var (creator, circle) = ComikeCreators.Attending(store.GetCreators(), Files.LoadCircles())[0];
        var file = Path.Combine(CollectView.CollectFolder(Data), CollectImport.AvatarFolder, $"{creator.Id}.img");
        Assert.Equal((null, null), (phone.Circle(Event, circle.Id)!.Face, phone.FaceFile(creator.Id))); // まだ取っていない
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, [1, 2, 3]);
        var face = phone.Circle(Event, circle.Id)!.Face!;
        Assert.StartsWith($"{creator.Id}-", face);
        Assert.Equal((face, file), (phone.Board(Event).Circles.Single(c => c.Id == circle.Id).Face, phone.FaceFile(creator.Id)));
        File.SetLastWriteTimeUtc(file, new(2026, 12, 1));
        Assert.NotEqual(face, phone.Circle(Event, circle.Id)!.Face); // 取り直したら、端末も読み直す

        var people = new ComikeSamePeople(Files.LoadCircles());
        var twice = people.Circles.First(c => people.OthersOf(c).Any(o => o.Day != c.Day));
        Assert.Equal(people.OthersOf(twice).Select(o => (o.Id, o.Day, o.Place)), phone.Circle(Event, twice.Id)!.Others.Select(o => (o.Id, o.Day, o.Place)));
        // スマホで外した場所は、PC の「ほかの日の場所を足す」でもう勧めない。入れ直したら忘れる
        bool Declined() => ComikePlan.IdsOf(store.GetComikePlan(Event).GetValueOrDefault(ComikePlan.Declined)).Contains(twice.Id);
        phone.Save(Event, twice.Id, new(ComikeMark.Want, null, null));
        phone.Save(Event, twice.Id, new(ComikeMark.None, null, "") { SeenBuys = "" });
        Assert.True(Declined());
        phone.Save(Event, twice.Id, new(ComikeMark.Want, null, null));
        Assert.False(Declined());
        return Task.CompletedTask;
    });

    /// <summary>前に誤って結び付いた作者（2 つ目の X だけが同じ、別の人）は、スマホにも出さない（2026-12-30 ユーザー指摘）。</summary>
    [Fact]
    public void ACircleOfSomeoneElse_IsNotShownAsTheAuthor() => UiThread.Run(() =>
    {
        var store = OpenStore();
        using var phone = new PhoneComike(Data);
        var circle = Files.LoadCircles().First(c => c.X is not null && ComikeCreators.Find(store.GetCreators(), c) is null);
        var id = store.SaveCreator(null, new("架空の一人", null, false, [], [CreatorAccounts.Parse("https://x.com/fic_main")!, CreatorAccounts.Parse($"https://x.com/{circle.X}")!], false));
        store.SaveComikeFavorites(Event, [(circle, ComikePriority.Want)]);
        store.SetComikeCreator(Event, circle.Id, id);
        Assert.Equal((null, null), (phone.Circle(Event, circle.Id)!.Creator, phone.Board(Event).Circles.Single(c => c.Id == circle.Id).Creator));
        return Task.CompletedTask;
    });

    /// <summary>PC で「この人ではない」としたサークルに印を付けても、その作者に結び付け直さない。</summary>
    [Fact]
    public void Save_DoesNotLinkAPersonMarkedAsWrong() => UiThread.Run(() =>
    {
        var store = OpenStore();
        using var phone = new PhoneComike(Data);
        var (creator, circle) = ComikeCreators.Attending(store.GetCreators(), Files.LoadCircles())[0];
        store.DeleteComikeFavorite(Event, circle.Id);
        store.SaveEventLinks(Event, EventMatcher.Match(store.GetCreators(), [circle]), _ => []);
        store.RejectEventLink(store.GetEventLinks().Single(l => l.CreatorId == creator.Id), []);

        phone.Save(Event, circle.Id, new(ComikeMark.Must, null, null));

        Assert.Null(store.GetComikeFavorite(Event, circle.Id)!.CreatorId);
        Assert.Null(phone.Circle(Event, circle.Id)!.Creator);
        return Task.CompletedTask;
    });

    [Fact]
    public void Map_KeepsEveryDesk() => UiThread.Run(() =>
    {
        OpenStore(favorites: false);
        using var phone = new PhoneComike(Data);
        Assert.Equal([Event], phone.Events().Select(e => e.Id)); // お気に入りがなくても、一覧があれば見られる
        var map = Files.LoadMap("west12")!;
        var json = phone.Map(Event, "west12")!;
        Assert.Equal(map.Desks.Count, json["desks"]!.AsArray().Count);
        var (desk, row) = (map.Desks[30], json["desks"]![30]!.AsArray());
        Assert.Equal([desk.Rect.X, desk.Rect.Y, desk.Rect.Width, desk.Rect.Height], row.Take(4).Select(v => (double)v!));
        Assert.Equal((desk.Block, desk.Number, desk.Stacked, desk.Reversed, desk.Wall, desk.OffDays),
            ((string)row[4]!, (int)row[5]!, (int)row[6]! == 1, (int)row[7]! == 1, (int)row[8]! == 1, (string)row[9]!));
        Assert.Equal((map.View.Width, map.DeskSize), ((double)json["view"]![2]!, (double)json["desk"]!));
        Assert.Equal((map.Labels.Count, map.Buildings.Count, map.Lines.Count, map.Toilets.Count),
            (json["labels"]!.AsArray().Count, json["buildings"]!.AsArray().Count, json["lines"]!.AsArray().Count, json["toilets"]!.AsArray().Count));
        Assert.NotNull(JsonNode.Parse(json.ToJsonString()));
        Assert.Null(phone.Map(Event, @"..\data\map-west12"));
        return Task.CompletedTask;
    });

    [Fact]
    public void WorkPictures_ComeFromThePcFirst_AndR18IsHiddenWhenAsked() => UiThread.Run(async () =>
    {
        OpenStore();
        using var phone = new PhoneComike(Data);
        var adult = Files.LoadCircles().First(c => c.Works.Any(w => w.Adult));
        var work = adult.Works.First(w => w.Adult);
        var key = ComikeBoardWork.KeyOf(work.Url);
        Directory.CreateDirectory(Files.ThumbFolder);
        var saved = Path.Combine(Files.ThumbFolder, $"{work.Site}-{ComikeThumbnails.IdOf(work)}.img");
        File.WriteAllBytes(saved, [1, 2, 3]);

        Assert.Equal(saved, await phone.WorkImageAsync(Event, adult.Id, key, default));
        Assert.True(phone.Circle(Event, adult.Id)!.Works.Single(w => w.Key == key).Saved);
        Assert.Null(await phone.WorkImageAsync(Event, adult.Id, "ffffffffff", default));
        phone.HideR18 = () => true;
        Assert.DoesNotContain(phone.Circle(Event, adult.Id)!.Works, w => w.Adult);
        Assert.Null(await phone.WorkImageAsync(Event, adult.Id, key, default));
    });

    /// <summary>PC に入れたお品書きと新刊（前に「サンプル」として入れた分は、置き場所ごとに分けて）がスマホに届く。「R18 を出さない」なら、R-18 のサークルの中身の絵は渡さない。</summary>
    [Fact]
    public void PicturesOnThePc_ReachThePhone() => UiThread.Run(() =>
    {
        OpenStore();
        using var phone = new PhoneComike(Data);
        var (files, circles) = (Files, Files.LoadCircles());
        var (adult, plain) = (circles.First(c => c.Adult), circles.First(c => !c.Adult));
        foreach (var circle in new[] { adult, plain })
            foreach (var kind in new[] { ComikePictureKind.Menu, ComikePictureKind.New, ComikePictureKind.Sample, ComikePictureKind.Sample })
            {
                Directory.CreateDirectory(files.FolderOf(kind));
                File.WriteAllBytes(files.NextPicturePath(kind, circle.Id), [1, 2, 3]);
            }

        var before = phone.Circle(Event, plain.Id)!;
        Assert.Equal((files.PicturesOf(ComikePictureKind.Menu, plain.Id).Count, files.PicturesOf(ComikePictureKind.New, plain.Id).Count, files.PicturesOf(ComikePictureKind.Sample, plain.Id).Count),
            (before.Shots.Count, before.News.Count + before.Samples.Count, before.Samples.Count));
        string FileOf(ComikeShotKind kind, string shot) => phone.ShotFile(Event, plain.Id, kind, int.Parse(shot.Split('-')[0]))!;
        Assert.Equal(files.PicturesOf(ComikePictureKind.New, plain.Id), [.. before.News.Select(s => FileOf(ComikeShotKind.New, s)), .. before.Samples.Select(s => FileOf(ComikeShotKind.Sample, s))]);
        Assert.Null(phone.ShotFile(Event, plain.Id, ComikeShotKind.New, 99));
        Assert.All(before.Works, w => Assert.Equal(Comike.IsShop(w.Site), w.Shop));

        phone.HideR18 = () => true;
        var hidden = phone.Circle(Event, adult.Id)!;
        Assert.Empty(hidden.News);
        Assert.Empty(hidden.Samples);
        Assert.NotEmpty(hidden.Shots);
        Assert.Null(phone.ShotFile(Event, adult.Id, ComikeShotKind.New, 1));
        Assert.NotNull(phone.ShotFile(Event, adult.Id, ComikeShotKind.Menu, int.Parse(hidden.Shots[0].Split('-')[0])));
        Assert.Equal(before.News, phone.Circle(Event, plain.Id)!.News);
        return Task.CompletedTask;
    });

    /// <summary>端末で回を選んでいないとき：近いイベントが自動で増えても、終わったばかりのお気に入りのある回から始める。</summary>
    [Fact]
    public void TheEventThatJustEnded_StaysFirst() => UiThread.Run(() =>
    {
        var store = OpenStore(favorites: false);
        DemoComike.WriteOther(store, CollectView.CollectFolder(Data));
        var today = DateOnly.FromDateTime(DateTime.Today);
        var ended = new ComikeFiles(Path.Combine(CollectView.CollectFolder(Data), "comike"), DemoComike.OtherEvent);
        ended.SaveInfo(ended.Info with { Days = [today.AddDays(-3)] });
        using var phone = new PhoneComike(Data);
        Assert.Equal(DemoComike.OtherEvent, Assert.Single(phone.Events(), e => e.IsFirst).Id);
        return Task.CompletedTask;
    });

    [Fact]
    public void BeforeCollectIsSetUp_NothingIsShownAndNothingIsCreated()
    {
        Directory.CreateDirectory(Data);
        using var phone = new PhoneComike(Data);
        Assert.Empty(phone.Events());
        Assert.False(File.Exists(Path.Combine(Data, CollectImport.FileName)));
    }
}
