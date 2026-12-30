using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Views;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>サイトの巡回の決まり（2026-12-16）: 見終わったサイトを飛ばして次へ送り、巡り終わったら届いたものへ。</summary>
public sealed class SiteRouteTests
{
    private static readonly string[] Sites = [Sources.Rule34Video, Sources.Hitomi, Sources.Pawchive, Sources.X, Sources.Pixiv];

    private readonly Dictionary<string, string?> _settings = [];
    private DateTimeOffset _now = new(2026, 12, 16, 21, 0, 0, TimeSpan.FromHours(9));

    private SiteRoute Route() => new(_settings.GetValueOrDefault, (key, value) => _settings[key] = value, Sites, () => _now);

    [Fact]
    public void Next_WalksTheRoute_AndEnds()
    {
        var route = Route();
        Assert.Equal([Sources.Rule34Video, Sources.Hitomi, Sources.Pawchive], route.Order);
        Assert.Equal(Sources.Hitomi, route.Next(Sources.Rule34Video));
        route.SetDone(Sources.Rule34Video, true);
        Assert.Equal(Sources.Pawchive, route.Next(Sources.Hitomi));
        route.SetDone(Sources.Hitomi, true);
        Assert.Null(route.Next(Sources.Pawchive)); // 巡り終わり → 届いたものへ
    }

    /// <summary>途中のサイトから始めても、まだ見ていないサイトへ戻る。</summary>
    [Fact]
    public void Next_ReturnsToSitesNotSeenYet()
    {
        var route = Route();
        Assert.Equal(Sources.Pawchive, route.Next(Sources.Hitomi));
        route.SetDone(Sources.Hitomi, true);
        Assert.Equal(Sources.Rule34Video, route.Next(Sources.Pawchive));
        route.SetDone(Sources.Pawchive, true);
        Assert.Null(route.Next(Sources.Rule34Video));
        Assert.Equal(Sources.Rule34Video, route.First);
    }

    /// <summary>全部見終わった晩に、もう 1 周するとき: 並びの次へ進み、最後のサイトで終わる（同じ所を回り続けない）。</summary>
    [Fact]
    public void Next_WalksAgain_WhenEverythingIsDone()
    {
        var route = Route();
        foreach (var site in route.Order)
            route.SetDone(site, true);
        Assert.Equal(Sources.Hitomi, route.Next(Sources.Rule34Video));
        Assert.Equal(Sources.Pawchive, route.Next(Sources.Hitomi));
        Assert.Null(route.Next(Sources.Pawchive));
        Assert.Equal(Sources.Rule34Video, route.First);
    }

    [Fact]
    public void Done_IsRemembered_UntilTheNextDay()
    {
        Route().SetDone(Sources.Rule34Video, true);
        Assert.True(Route().IsDone(Sources.Rule34Video)); // 起動し直しても
        _now += TimeSpan.FromHours(5);
        Assert.True(Route().IsDone(Sources.Rule34Video));
        _now += TimeSpan.FromHours(2);
        Assert.False(Route().IsDone(Sources.Rule34Video));
        Route().SetDone(Sources.Hitomi, true);
        Assert.DoesNotContain(Sources.Rule34Video, _settings[SettingKeys.RouteDone]); // 古い印は残さない
        Route().SetDone(Sources.Hitomi, false);
        Assert.Null(_settings[SettingKeys.RouteDone]);
    }

    [Fact]
    public void Include_AddsAndRemovesSites()
    {
        var route = Route();
        route.Include(Sources.Pixiv, true);
        route.Include(Sources.Hitomi, false);
        Assert.Equal([Sources.Rule34Video, Sources.Pawchive, Sources.Pixiv], Route().Order);
        Assert.Null(route.Next(Sources.Hitomi)); // 巡回に入っていないサイト
        foreach (var site in Route().Order)
            route.Include(site, false);
        Assert.Empty(Route().Order); // 空にもできる（次に開いたとき、既定に戻らない）
        Assert.Null(Route().First);
    }

    /// <summary>設定が壊れていても・知らないサイトが入っていても読める。</summary>
    [Fact]
    public void BrokenSettings_AreIgnored()
    {
        _settings[SettingKeys.RouteOrder] = "hitomi,,nosuch,hitomi,rule34video";
        _settings[SettingKeys.RouteDone] = "hitomi=abc,rule34video,=5,pawchive=99999999999999999";
        var route = Route();
        Assert.Equal([Sources.Hitomi, Sources.Rule34Video], route.Order);
        Assert.False(route.IsDone(Sources.Hitomi) || route.IsDone(Sources.Rule34Video) || route.IsDone(Sources.Pawchive));
    }

    // ───────────── 帯に出す値・URL の欄 ─────────────

    /// <summary>ページから来る値は信用しない（型が違う・大きすぎる・足りない）。</summary>
    [Fact]
    public void PageState_FromThePage_IsChecked()
    {
        static PageBarState Parse(string json) => PageBarState.Parse(JsonDocument.Parse(json).RootElement);
        Assert.Equal(new PageBarState(SitePageKind.List, 24, 18, 6, 2), Parse("""{"type":"bar","kind":"list","shown":24,"fresh":18,"seen":6,"item":"","percent":-1,"bulk":"","next":2}"""));
        Assert.Equal(new PageBarState(SitePageKind.Item, Bulk: "架空の作者", Item: SiteItemState.Busy, Percent: 62), Parse("""{"kind":"item","item":"busy","percent":62,"bulk":" 架空の作者 "}"""));
        Assert.Equal(new PageBarState(SitePageKind.List, 3, 3, 3, 0, "", SiteItemState.None, 100), Parse("""{"kind":"list","shown":3,"fresh":99,"seen":7,"next":-5,"percent":5000,"bulk":12,"item":"what"}"""));
        Assert.Equal(new PageBarState(SitePageKind.None), Parse("""{"kind":7,"shown":"x","next":1.5}"""));
        Assert.Equal([new("week", "https://pawchive.pw/posts/popular?period=week")], Parse("""{"kind":"list","offers":[["week","https://pawchive.pw/posts/popular?period=week"],["","x"],["day"],7,["a",1]]}""").Offers);
        Assert.Equal(new PageBarState(SitePageKind.List), Parse("""{"kind":"list","offers":"x"}"""));
        Assert.Equal(40, Parse($$"""{"kind":"item","bulk":"{{new string('あ', 200)}}"}""").Bulk.Length);
    }

    [Theory]
    [InlineData("https://example.com/watch/1", "https://example.com/watch/1")]
    [InlineData("example.com/watch/1", "https://example.com/watch/1")]
    [InlineData("hitomi.la", "https://hitomi.la/")]
    [InlineData("x.com", "https://x.com/")]
    [InlineData("example.moe/a?b=c#d", "https://example.moe/a?b=c#d")]
    [InlineData("架空の言葉", null)]
    [InlineData("two words", null)]
    [InlineData("vol.2", null)]
    [InlineData("a.b", null)]
    [InlineData("fate/架空", null)]
    [InlineData("ftp://example.com/", null)]
    [InlineData("javascript://example.com/%0aalert(1)", null)]
    public void AddressBox_TellsUrlsFromWords(string typed, string? url) => Assert.Equal(url, CollectView.AsUrl(typed));

    [Fact]
    public void LongFolders_AreShortened()
    {
        Assert.Equal(@"D:\保存", CollectView.Shorten(@"D:\保存"));
        Assert.Equal(@"D:\…\サイト\動画", CollectView.Shorten(@"D:\とても長い名前のフォルダー\その中の長い名前のフォルダー\さらにその中\サイト\動画\"));
    }

    // ───────────── 1 段に並べる帯（FitRow） ─────────────

    /// <summary>幅が足りないときは、段階を上げて省く。それでも入らなければ、右のまとまりを下の段へ回す。</summary>
    [Fact]
    public void FitRow_DropsInOrder_ThenStacks() => UiThread.Run(() =>
    {
        static Border Box(double width, int from = 0, int until = int.MaxValue, bool end = false)
        {
            var box = new Border { Width = width, Height = 40 };
            FitRow.SetFrom(box, from);
            FitRow.SetUntil(box, until);
            FitRow.SetIsEnd(box, end);
            return box;
        }
        var (left, label, others, menu, hint, go) = (Box(200), Box(60, until: 2), Box(150, until: 3), Box(34, from: 3), Box(80, until: 1, end: true), Box(120, end: true));
        var row = new FitRow { Children = { left, label, others, menu, hint, go } };
        (int, bool) At(double width)
        {
            UiThread.Layout(row, width, 100);
            return (row.Level, row.IsStacked);
        }
        Assert.Equal((0, false), At(624)); // 200+60+150 + 14 + 80+120
        Assert.Equal((1, false), At(623)); // 右の字を省く
        Assert.Equal((2, false), At(543));
        Assert.Equal((3, false), At(483)); // 左の 150 を、34 のボタン 1 つに
        Assert.True(row.Shows(menu) && !row.Shows(others) && menu.IsEnabled && !others.IsEnabled); // 省いたものには Tab でも移らない
        Assert.Equal((200.0, 234.0), (menu.TranslatePoint(default, row).X, menu.TranslatePoint(new Point(34, 0), row).X));
        Assert.Equal(483 - 120, go.TranslatePoint(default, row).X);
        Assert.Equal((3, false), At(368)); // 200+34 + 14 + 120
        Assert.Equal((2, true), At(367)); // どの段階でも 1 段に入らない → 2 段。それぞれの段に入る分だけ省く
        Assert.Equal((0.0, 48.0), (left.TranslatePoint(default, row).Y, go.TranslatePoint(default, row).Y));
        Assert.Equal((3, true), At(349));
        Assert.Equal((0, false), At(2000)); // 広がったら戻る
        return Task.CompletedTask;
    });

    // ───────────── 保存の取りやめ ─────────────

    /// <summary>待っている保存は、取りやめると一覧からも記録からも消える。「キャンセル」としては残さない（残すのは、ダウンロードの画面のキャンセルだけ）。</summary>
    [Fact]
    public void Withdraw_LeavesNothingBehind() => UiThread.Run(() =>
    {
        using var temp = new TempDirectory();
        var store = new Store(temp.Combine("collect.db"));
        var downloads = new DownloadService(store, Dispatcher.CurrentDispatcher, new ThumbnailCache(temp.Combine("thumbs")), temp.Path); // ブラウザを渡していないので、始まらない
        var changed = new List<string>();
        downloads.Changed += (_, id) => changed.Add(id);
        EnqueueResult Add(string id) => downloads.Enqueue(Sources.Hitomi, id, Sources.CanonicalUrl(Sources.Hitomi, id), "架空の作品 " + id);

        Assert.Equal(EnqueueResult.Added, Add("1"));
        Assert.Equal(EnqueueResult.Added, Add("2"));
        var job = downloads.Find(Sources.Hitomi, "1")!;
        Assert.True(downloads.Withdraw(job));
        Assert.Null(downloads.Find(Sources.Hitomi, "1"));
        Assert.Equal(["2"], store.GetQueued().Select(q => q.ExternalId));
        Assert.Equal("1", changed[^1]); // ページのボタンを戻すための知らせ
        Assert.False(downloads.Withdraw(job)); // もう終わっている

        Assert.Equal(EnqueueResult.Added, Add("1")); // 取りやめたあとで、また保存できる
        downloads.Cancel(downloads.Find(Sources.Hitomi, "2")!);
        Assert.Equal(DownloadState.Canceled, downloads.Find(Sources.Hitomi, "2")!.State);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    });

    /// <summary>保存中のものは、止まったときに消える。止まる前にまた「保存」を押したら、消さずに最初からやり直す。</summary>
    [Fact]
    public void Withdraw_WhileSaving_WaitsForTheStop() => UiThread.Run(() =>
    {
        using var temp = new TempDirectory();
        var store = new Store(temp.Combine("collect.db"));
        var downloads = new DownloadService(store, Dispatcher.CurrentDispatcher, new ThumbnailCache(temp.Combine("thumbs")), temp.Path);
        string url = Sources.CanonicalUrl(Sources.Hitomi, "1");
        downloads.Enqueue(Sources.Hitomi, "1", url, "架空の作品");
        var job = downloads.Find(Sources.Hitomi, "1")!;
        job.State = DownloadState.Downloading;
        Assert.True(downloads.Withdraw(job));
        Assert.True(job.Cancellation.IsCancellationRequested);
        Assert.Same(job, downloads.Find(Sources.Hitomi, "1")); // まだ止まっていない
        Assert.False(downloads.Withdraw(job));

        Assert.Equal(EnqueueResult.Added, downloads.Enqueue(Sources.Hitomi, "1", url, "架空の作品"));
        Assert.Equal((false, true), (job.Withdrawn, job.PauseRequested)); // 止まったら、待機中に戻して最初から（一時停止と同じ道）
        Assert.Single(store.GetQueued());
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    });

    /// <summary>1 日は朝 6 時から（日付が変わったあとに届いたものも、その晩の分）。</summary>
    [Fact]
    public void DownloadDays_TurnAtSixInTheMorning()
    {
        static DateOnly Day(int day, int hour, int minute) => DownloadDay.Of(new DateTimeOffset(new DateTime(2026, 12, day, hour, minute, 0, DateTimeKind.Local)));
        Assert.Equal(new DateOnly(2026, 12, 15), Day(15, 21, 0));
        Assert.Equal(new DateOnly(2026, 12, 15), Day(16, 5, 59));
        Assert.Equal(new DateOnly(2026, 12, 16), Day(16, 6, 0));
    }

    /// <summary>画面の部品を作るもの。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen
    {
        /// <summary>帯: あまり使わないサイトは「ほかのサイト」の中。狭くなると、名前を省き、巡回しないサイトも中へ移す。今いるサイトは、どちらでも外に出す。</summary>
        [Fact]
        public void RouteBar_PutsRareSitesInTheMenu() => UiThread.Run(() =>
        {
            static RouteStop Stop(string name) => new(name, name.ToLowerInvariant());
            var bar = new RouteBar();
            string[] Menu(double width, string current)
            {
                bar.Show(new RouteBarView { Route = [Stop("Hitomi")], Others = [Stop("Pixiv")], Create = [Stop("Civitai")], Rare = [Stop("X"), Stop("Dlsite")], Current = current, IsBrowser = true });
                UiThread.Layout(bar, width, 100);
                return [.. bar.InMenu().Select(s => s.Name)];
            }
            Assert.Equal(["X", "Dlsite"], Menu(1600, "Hitomi"));
            Assert.Equal(["X"], Menu(1600, "Dlsite"));
            Assert.Equal(["Pixiv", "Civitai", "X", "Dlsite"], Menu(330, "Hitomi"));
            Assert.Equal(["Pixiv", "X", "Dlsite"], Menu(330, "Civitai"));
            return Task.CompletedTask;
        });
    }
}
