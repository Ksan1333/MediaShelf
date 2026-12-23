using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// コミケモードの画面（2026-12-15 ユーザー希望「できればコミケモードが欲しいんだ。ツールあたりに。そして、配置図とそのサークルの場所を書き込んだり、
/// そのサークルの作品（pixivやX）を閲覧出来たり、Dlsite等の作品もみたい」）。サークル・配置図・絵は架空で、外へはつながない。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class ComikePageTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class Opened
    {
        public required ComikePage Page { get; init; }
        public required ShellViewModel Shell { get; init; }
        public required Store Store { get; init; }
        public required ComikeFiles Files { get; init; }
        public List<string> Status { get; } = [];
        public List<string> Artists { get; } = [];

        public T Find<T>(string name) where T : class => (T)Page.FindName(name);

        public void Layout(double width = 1200, double height = 800) => UiThread.Layout(Page, width, height);

        /// <summary>日・ホールのタブの数。</summary>
        public int[] Counts(string tabs) => [.. Find<ListBox>(tabs).Items.Cast<ComikeTab>().Select(t => t.Count)];

        public ComikeEntry EntryOf(string place, int day = 1) =>
            Page.Shown.Single(e => e.Circle.Place == place && e.Circle.Day == day);

        public void Scope(string name)
        {
            Find<RadioButton>(name).IsChecked = true;
            Layout();
        }
    }

    private async Task<Opened> OpenAsync(bool data = true, bool favorites = true)
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(folder, "collect.db"));
        if (data)
            DemoComike.Write(store, folder, favorites);
        var database = new CatalogDatabase(_temp.Combine("library.db"));
        database.Migrate();
        var shell = new ShellViewModel(new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())), new NullOpener(), new Dialogs());
        var status = new List<string>();
        var artists = new List<string>();
        var page = new ComikePage(shell, store, Path.Combine(folder, "comike"), status.Add, () => Task.FromResult<Microsoft.Web.WebView2.Core.CoreWebView2Environment?>(null),
            _ => { }, artists.Add, DemoComike.Thumbnails);
        var opened = new Opened { Page = page, Shell = shell, Store = store, Files = new ComikeFiles(Path.Combine(folder, "comike"), ComikePage.DefaultEvent) };
        await page.ReloadAsync();
        opened.Layout();
        Assert.Empty(status);
        page.Tag = (status, artists);
        return opened;
    }

    private static (List<string> Status, List<string> Artists) Said(Opened o) => ((List<string>, List<string>))o.Page.Tag;

    [Fact]
    public void Favorites_AreSplitByDayAndHall_AndFilteredBySearchAndMark() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var all = o.Store.GetComikeFavorites("C109");
        int Of(int day, string? hall = null) => all.Count(f => f.Circle.Day == day && (hall is null || f.Circle.Hall == hall));

        Assert.Equal([all.Count, Of(1), Of(2), Of(3)], o.Counts("DayTabs")); // いちばん左は「すべての日」
        Assert.Equal([Of(1), Of(1, "east123"), Of(1, "east7"), Of(1, "west12"), Of(1, "south12")], o.Counts("HallTabs"));
        Assert.Equal(Of(1), o.Page.Shown.Count);
        Assert.Same(o.Page.Shown[0], o.Page.Selected); // 初めて開いたときは最初のサークルを出す
        Assert.Equal($"C109　お気に入り {all.Count:N0}・カット {Directory.GetFiles(o.Files.CutFolder).Length:N0}", o.Shell.ComikeCountText);

        o.Find<ListBox>("DayTabs").SelectedIndex = 2;
        o.Find<ListBox>("HallTabs").SelectedIndex = 3;
        Assert.Equal(Of(2, "west12"), o.Page.Shown.Count);
        Assert.All(o.Page.Shown, e => Assert.Equal((2, "west12"), (e.Circle.Day, e.Circle.Hall)));

        var must = o.Find<System.Windows.Controls.Primitives.ToggleButton>("OnlyMust");
        must.IsChecked = true;
        must.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(all.Count(f => f is { Priority: ComikePriority.Must, Circle: { Day: 2, Hall: "west12" } }), o.Page.Shown.Count);
        Assert.NotEmpty(o.Page.Shown);
        must.IsChecked = false;
        must.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        // 探すと、ほかの日の数も見つかった数になる（全角でも探せる）
        var target = all.First(f => f.Circle is { Day: 3, Hall: "east7" }).Circle;
        o.Page.SearchBox.Text = target.Place.Replace('0', '０');
        for (var i = 0; i < 50 && o.Counts("DayTabs")[1] == Of(1); i++)
            await Task.Delay(50);
        Assert.Equal(all.Count(f => f.Circle.Place == target.Place && f.Circle.Day == 3), o.Counts("DayTabs")[3]);
        Assert.Empty(o.Page.Shown);
        Assert.Equal(Visibility.Visible, o.Find<StackPanel>("EmptyPane").Visibility);
        Assert.Equal("見つかりません", o.Find<TextBlock>("EmptyTitle").Text);
    });

    [Fact]
    public void Mark_AddsAndRemovesTheFavorite_AndKeepsTheMemo() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Scope("ShowEverything");
        var entry = o.Page.Shown.First(e => !e.IsFavorite && !e.IsKnown);
        var before = o.Store.GetComikeFavorites("C109").Count;
        o.Page.Select(entry);
        Assert.Equal(Visibility.Collapsed, o.Find<StackPanel>("MemoPane").Visibility); // メモはお気に入りに付ける

        o.Page.SetPriority(entry, ComikePriority.Must);
        Assert.Equal(ComikePriority.Must, o.Store.GetComikeFavorites("C109").Single(f => f.Circle.Id == entry.Circle.Id).Priority);
        Assert.Equal("◎", entry.Mark);
        Assert.Equal($"お気に入り {before + 1:N0}", o.Find<RadioButton>("ShowFavorites").Content);

        o.Find<TextBox>("MemoBox").Text = "架空の新刊 500 円";
        o.Page.Select(o.Page.Shown.First(e => e != entry)); // ほかを選ぶとしまう
        Assert.Equal("架空の新刊 500 円", o.Store.GetComikeFavorites("C109").Single(f => f.Circle.Id == entry.Circle.Id).Memo);
        o.Page.SetPriority(entry, ComikePriority.Maybe); // 印を変えてもメモは残る
        Assert.Equal(("架空の新刊 500 円", ComikePriority.Maybe), o.Store.GetComikeFavorites("C109").Where(f => f.Circle.Id == entry.Circle.Id).Select(f => (f.Memo, f.Priority)).Single());

        var plain = o.Page.Shown.First(e => e.IsFavorite && string.IsNullOrEmpty(e.Memo));
        o.Page.SetPriority(plain, null);
        Assert.DoesNotContain(o.Store.GetComikeFavorites("C109"), f => f.Circle.Id == plain.Circle.Id);
        Assert.False(plain.IsFavorite);
    });

    [Fact]
    public void AllDays_ListsEveryDay_AndTheMapPicksOneDayUntilYouComeBack() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var all = o.Store.GetComikeFavorites("C109");
        var days = o.Find<ListBox>("DayTabs");
        ComikeTab Picked() => (ComikeTab)days.SelectedItem;

        days.SelectedIndex = 0;
        o.Layout();
        Assert.Equal((all.Count, "すべての日"), (o.Page.Shown.Count, Picked().Text));
        Assert.Equal(all.Count, o.Counts("HallTabs")[0]);
        var rows = o.Find<ListBox>("Cards").Items.Cast<object>().ToList();
        Assert.Equal(all.Select(f => f.Circle.Day).Distinct().Count(), rows.OfType<ComikeDayRow>().Count()); // 日ごとに見出しで区切る
        Assert.StartsWith("1日目", Assert.IsType<ComikeDayRow>(rows[0]).Text);
        Assert.Equal(o.Page.Shown.Select(e => e.Circle.Day).Order(), o.Page.Shown.Select(e => e.Circle.Day));
        Assert.Equal(all.Count, rows.OfType<ComikeCardRow>().Sum(r => r.Entries.Count));

        // 図は 1 日ずつ。戻ると「すべての日」のまま
        var last = o.Page.Shown.Last(e => e.Circle.Day == 3);
        o.Page.Select(last);
        o.Page.ShowSample("map", null);
        o.Layout();
        Assert.Equal((3, last.Circle.Hall), (Picked().Day, ((ComikeTab)o.Find<ListBox>("HallTabs").SelectedItem).Key));
        o.Page.ShowSample("cuts", null);
        Assert.Equal(0, Picked().Day);

        // 図の中で日を選んだら、その日のまま
        o.Page.ShowSample("map", null);
        days.SelectedIndex = 2;
        o.Page.ShowSample("cuts", null);
        Assert.Equal(2, Picked().Day);
        Assert.All(o.Page.Shown, e => Assert.Equal(2, e.Circle.Day));
    });

    [Fact]
    public void Map_ShowsTheHallOfTheSelectedCircle_AndFollowsTheSelection() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Find<ListBox>("DayTabs").SelectedIndex = 2;
        var west = o.Page.Shown.First(e => e.Circle.Hall == "west12");
        o.Page.Select(west);
        o.Page.ShowSample("map", null);
        o.Layout();

        // 1 枚の図は 1 つのホールなので、「すべて」から選んだサークルのホールに替わる
        Assert.Equal("west12", ((ComikeTab)o.Find<ListBox>("HallTabs").SelectedItem).Key);
        Assert.All(o.Page.Shown, e => Assert.Equal("west12", e.Circle.Hall));
        Assert.Equal(Visibility.Visible, o.Find<Border>("MapPane").Visibility);
        var map = o.Find<ComikeMapView>("Map");
        Assert.True(map.ActualWidth > 400);

        // ほかのホールのサークルの場所を見る：日もホールも替わり、大きく出す
        var zoom = map.Zoom;
        o.Page.ShowSample("map-zoom", o.Store.GetComikeFavorites("C109").First(f => f.Circle is { Day: 3, Hall: "south12" }).Circle.Place);
        Assert.Equal("south12", ((ComikeTab)o.Find<ListBox>("HallTabs").SelectedItem).Key);
        Assert.True(map.Zoom > zoom);
        Assert.True(map.ShowsNumbers);
    });

    [Fact]
    public void Cut_IsSaved_AndReplacesTheWorkPicture() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var entry = o.Page.Shown.First(e => !o.Files.HasCut(e.Circle.Id) && e.Circle.Works.Count > 0);
        o.Page.Select(entry);
        _ = entry.Image; // カードに出た
        for (var i = 0; i < 100 && entry.Image is null; i++)
            await Task.Delay(20);
        Assert.False(entry.IsCut);
        Assert.Equal(Visibility.Visible, entry.WorkBadgeVisibility); // カットの代わりの作品の絵

        o.Page.SetCut(entry.Circle, Picture(3000, 1500)); // 大きい絵は縮めてしまう
        for (var i = 0; i < 100 && !entry.IsCut; i++)
        {
            _ = entry.Image;
            await Task.Delay(20);
        }
        Assert.True(entry.IsCut);
        Assert.Equal(Visibility.Collapsed, entry.WorkBadgeVisibility);
        Assert.NotNull(o.Find<Image>("CutImage").Source);
        using (var file = File.OpenRead(o.Files.CutPath(entry.Circle.Id)))
            Assert.Equal((1600, 800), BitmapDecoder.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0] is var f ? (f.PixelWidth, f.PixelHeight) : default);
        Assert.Contains("保存しました", Said(o).Status.Last());
        Assert.Null(ComikeCuts.Decode([1, 2, 3]));
        Assert.Null(ComikeCuts.Decode(Png(Picture(16, 16)))); // アイコンなどの小さな絵
    });

    /// <summary>R-18 の作品の絵は設定の「ぼかし」に従う。保存したカットはぼかさない。</summary>
    [Fact]
    public void AdultWorks_AreBlurred_WhenBlurIsOn() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        o.Scope("ShowEverything");
        var adult = o.Page.Shown.First(e => e.Circle.Works is [{ Adult: true }, ..] && !o.Files.HasCut(e.Circle.Id));
        async Task WaitAsync()
        {
            for (var i = 0; i < 100 && adult.Image is null; i++)
                await Task.Delay(20);
        }
        await WaitAsync();
        Assert.Equal(o.Shell.BlurEnabled, adult.IsBlurred);
        var hidden = o.Page.Shown[^1];
        Assert.False(hidden.HasImage); // まだ画面に出ていないもの
        o.Shell.BlurEnabled = !o.Shell.BlurEnabled;
        Assert.Equal(o.Shell.BlurEnabled, adult.IsBlurred);
        o.Shell.BlurEnabled = true;
        Assert.True(adult.IsBlurred);
        await Task.Delay(200);
        Assert.False(hidden.HasImage); // ぼかしを変えても、出ていないものまで読みに行かない
        o.Page.SetCut(adult.Circle, Picture(200, 280));
        adult.ForgetImage();
        await WaitAsync();
        Assert.True(adult.IsCut);
        Assert.False(adult.IsBlurred);
    });

    /// <summary>1 日 1 万サークルを送っても、絵を持ち続けるのは決めた数まで（古いものから手放す）。</summary>
    [Fact]
    public void Pictures_AreReleased_AfterManyCards() => UiThread.Run(async () =>
    {
        var o = await OpenAsync(favorites: false);
        o.Find<RadioButton>("ShowEverything").IsChecked = true;
        var entries = o.Page.Shown.Where(e => e.Circle.Works.Count > 0).Skip(200).Take(ComikePage.MostPictures + 20).ToList();
        Assert.Equal(ComikePage.MostPictures + 20, entries.Count);
        foreach (var part in entries.Chunk(40))
        {
            foreach (var entry in part)
                _ = entry.Image;
            for (var i = 0; i < 200 && !part.All(e => e.HasImage); i++)
                await Task.Delay(10);
        }
        Assert.True(entries[^1].HasImage);
        Assert.False(entries[0].HasImage);
        Assert.InRange(o.Page.Shown.Count(e => e.HasImage), 200, ComikePage.MostPictures);
    });

    [Fact]
    public void Import_ReadsThePdf_WithMarksAndDays() => UiThread.Run(async () =>
    {
        var o = await OpenAsync(favorites: false);
        Assert.Equal(Visibility.Collapsed, o.Find<StackPanel>("EmptyPane").FindName("EmptyImport") is Button b ? b.Visibility : Visibility.Hidden); // 一覧はあるので、ふつうの空の案内
        var circles = o.Files.LoadCircles();
        var must = circles.First(c => c is { Day: 2, Hall: "east7" });
        var want = circles.First(c => c is { Day: 2, Hall: "west12" });
        var pdf = _temp.Combine("お気に入り.pdf");
        WriteFavorites(pdf, [$"東7ホール", "2日目（12/30 水）", "#1", "◎", must.Place, must.Name, "#2", "○", want.Place, want.Name], [must.Id, want.Id, 12345]);

        await o.Page.ImportAsync([pdf]);

        Assert.Equal([(must.Id, ComikePriority.Must), (want.Id, ComikePriority.Want)], o.Store.GetComikeFavorites("C109").Select(f => (f.Circle.Id, f.Priority)));
        Assert.Equal([2, 0, 2, 0], o.Counts("DayTabs"));
        Assert.Equal(2, ((ComikeTab)o.Find<ListBox>("DayTabs").SelectedItem).Day); // 取り込んだ日から見せる
        Assert.Contains("2 件読みました", Said(o).Status.Last());
        Assert.Contains("1 件は今の一覧にありません", Said(o).Status.Last());
        Assert.Equal(Visibility.Visible, o.Find<Border>("RegisterBar").Visibility);

        // もう一度入れても増えない。コミケラボのものでない PDF・PDF でないファイルは何も変えない
        await o.Page.ImportAsync([pdf]);
        Assert.Contains("新しく入れたもの 0 件", Said(o).Status.Last());
        WriteFavorites(_temp.Combine("ほか.pdf"), ["架空の文書"], []);
        await o.Page.ImportAsync([_temp.Combine("ほか.pdf")]);
        Assert.Contains("コミケラボのお気に入りの PDF ではない", Said(o).Status.Last());
        Assert.Equal(2, o.Store.GetComikeFavorites("C109").Count);
    });

    [Fact]
    public void Empty_ExplainsHowToStart() => UiThread.Run(async () =>
    {
        var o = await OpenAsync(data: false);
        // 回の名前（ほかの催しへの切り替え）だけは、いつも出す
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed),
            (o.Find<StackPanel>("EmptyPane").Visibility, o.Find<ListBox>("DayTabs").Visibility, o.Find<Border>("ModeButtons").Visibility, o.Find<Border>("DetailPane").Visibility, o.Find<WrapPanel>("FilterPanel").Visibility));
        Assert.Equal(Visibility.Visible, o.Find<Button>("EmptyImport").Visibility);
    });

    [Fact]
    public void Register_AddsTheArtistsWithDayTags_ThenHidesTheBar() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var missing = o.Store.GetComikeFavorites("C109").Where(f => f.CreatorId is null).ToList();
        Assert.NotEmpty(missing);
        var bar = o.Find<Border>("RegisterBar");
        Assert.Equal(Visibility.Visible, bar.Visibility);
        Assert.Contains($"{missing.Count:N0} サークル", o.Find<TextBlock>("RegisterText").Text);

        o.Find<Button>("RegisterButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        for (var i = 0; i < 100 && Said(o).Status.Count == 0; i++)
            await Task.Delay(50);

        Assert.Equal(Visibility.Collapsed, bar.Visibility);
        Assert.Contains("作者別に", Said(o).Status.Last());
        var creators = o.Store.GetCreators().ToDictionary(c => c.Id);
        Assert.All(o.Store.GetComikeFavorites("C109"), f => Assert.Contains($"C109-{f.Circle.Day}日目", creators[f.CreatorId!.Value].Tags));
        Assert.DoesNotContain(creators.Values, c => c.Favorite); // 作者のお気に入りは付けない（2026-12-19）
    });

    [Fact]
    public void Parts_MoveToTheSearchBar() => UiThread.Run(async () =>
    {
        var o = await OpenAsync();
        var (box, search) = (new ContentControl(), new ContentControl());
        o.Page.PlaceParts(box, search);
        o.Page.PlaceParts(box, search); // 何度呼んでもよい
        Assert.Same(o.Page.SearchBox, box.Content);
        Assert.Same(o.Find<DockPanel>("TopBar"), search.Content);
        var (otherBox, otherSearch) = (new ContentControl(), new ContentControl());
        o.Page.PlaceParts(otherBox, otherSearch);
        Assert.Null(box.Content);
        Assert.Null(search.Content);
        Assert.NotNull(otherBox.Content);
        Assert.NotNull(otherSearch.Content);
        o.Layout(1600);
        Assert.True(o.Page.CardColumns >= 6); // 広い窓では列が増える
        o.Layout(700);
        Assert.InRange(o.Page.CardColumns, 1, 3);
    });

    /// <summary>作品の絵は、一度に 4 枚まで、後から出たものを先に取る。待ちが多すぎる古いものは取りやめる。</summary>
    [Fact]
    public void Thumbnails_TakeTheNewestFirst_AFewAtATime() => UiThread.Run(async () =>
    {
        var asked = new List<string>();
        var gate = new List<TaskCompletionSource<ImageSource?>>();
        var thumbnails = new ComikeThumbnails(work =>
        {
            asked.Add(work.Url);
            gate.Add(new());
            return gate[^1].Task;
        });
        static ComikeWork Work(int i) => new(Sources.Pixiv, $"https://example.invalid/{i}", "", false);
        var tasks = Enumerable.Range(0, 70).Select(i => thumbnails.GetAsync(Work(i))).ToList();
        Assert.Equal(["0", "1", "2", "3"], asked.Select(u => u.Split('/')[^1]));
        Assert.True((await tasks[4]).Dropped); // 待ちは 60 枚まで。古いものから取りやめる
        Assert.False(tasks[69].IsCompleted);
        gate[0].SetResult(null);
        Assert.False((await tasks[0]).Dropped);
        Assert.Equal("69", asked[4].Split('/')[^1]);
        gate[1].SetException(new IOException("架空の失敗"));
        Assert.Null((await tasks[1]).Image); // 取れなくても続ける
        Assert.Equal(6, asked.Count);
    });

    private static BitmapSource Picture(int width, int height)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, new byte[width * height * 4], width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Png(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>コミケラボのお気に入りと同じ形（文字と、サークルのページへのリンク）の 1 ページの PDF を書く。</summary>
    internal static void WriteFavorites(string path, IReadOnlyList<string> lines, IReadOnlyList<long> circles)
    {
        var text = string.Concat(lines.Select((line, i) => $"BT /F1 12 Tf 40 {780 - i * 20} Td <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(line))}> Tj ET\n"));
        var links = string.Join("\n", circles.Select((id, i) =>
            $"<< /Type /Annot /Subtype /Link /Rect [300 {780 - i * 20} 400 {795 - i * 20}] /A << /S /URI /URI (https://comicmarket-labo.com/c109/circle/{id}/) >> >>"));
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> /Annots [{links}] >>",
            $"<< /Length {text.Length} >>\nstream\n{text}endstream",
            "<< /Type /Font /Subtype /Type0 /BaseFont /KozMinPr6N-Regular /Encoding /UniJIS-UCS2-H /DescendantFonts [6 0 R] >>",
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /KozMinPr6N-Regular /CIDSystemInfo << /Registry (Adobe) /Ordering (Japan1) /Supplement 6 >> /DW 1000 >>",
        ];
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            pdf.Append($"{offset:0000000000} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(pdf.ToString()));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}
