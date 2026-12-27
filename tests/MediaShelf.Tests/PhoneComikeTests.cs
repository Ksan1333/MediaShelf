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
        Assert.Equal(["公式カタログ", "コミケラボ", "pixiv", "X", "お品書き（X）", "DLsite"], circle.Links.Select(l => l.Name).Except(["FANZA"]));
        Assert.Equal(one.Circle.Works.Select(w => w.Url), circle.Works.Select(w => w.Url));
        Assert.Null(phone.Circle(Event, 1));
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
        Assert.Equal("40000", phone.SavePlan(Event, "budget:1", "40000")!["budget:1"]);
        Assert.Equal("40000", phone.Board(Event).Plan["budget:1"]);
        Assert.Equal("", phone.SavePlan(Event, "items", "")!["items"]); // 持ち物を全部消したら、空のまま（はじめの一覧に戻さない）
        Assert.Null(phone.SavePlan(Event, "budget:1", "たくさん"));
        Assert.Equal(ComikeMark.None, phone.Save(Event, circle.Id, new(ComikeMark.None, null, "") { SeenBuys = "新刊 1000" })!.Mark);
        Assert.Null(Saved());

        // 外したあとに届いたメモは、○ で入れ直して残す。空のメモでは入れない
        Assert.Equal(ComikeMark.None, phone.Save(Event, circle.Id, new(null, "", null))!.Mark);
        Assert.Equal((ComikeMark.Want, "あとから届いた"), (phone.Save(Event, circle.Id, new(null, "あとから届いた", null))!.Mark, Saved()!.Memo));
        Assert.Null(phone.Save(Event, 1, new(ComikeMark.Want, null, null)));
        Assert.Equal(marked.Count + 1, store.GetComikeFavorites(Event).Count);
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

    /// <summary>PC に入れたお品書き・新刊・サンプルがスマホに届く。「R18 を出さない」なら、R-18 のサークルの中身の絵は渡さない。</summary>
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
            (before.Shots.Count, before.News.Count, before.Samples.Count));
        Assert.Equal(files.PicturesOf(ComikePictureKind.Sample, plain.Id)[1], phone.ShotFile(Event, plain.Id, ComikeShotKind.Sample, int.Parse(before.Samples[1].Split('-')[0])));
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

    [Fact]
    public void BeforeCollectIsSetUp_NothingIsShownAndNothingIsCreated()
    {
        Directory.CreateDirectory(Data);
        using var phone = new PhoneComike(Data);
        Assert.Empty(phone.Events());
        Assert.False(File.Exists(Path.Combine(Data, CollectImport.FileName)));
    }
}
