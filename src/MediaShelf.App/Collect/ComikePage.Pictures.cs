using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using Microsoft.Win32;
using MenuItem = System.Windows.Controls.MenuItem;

namespace MediaShelf.App.Collect;

/// <summary>入れた絵 1 枚（詳しい欄と、大きく見る画面）。</summary>
public sealed record ComikeShot(ComikeEntry Entry, ComikePictureKind Kind, string Path, ImageSource? Image, double BlurRadius)
{
    public bool IsBlurred => BlurRadius > 0;
}

/// <summary>詳しい欄の、種類ごとの絵（1 枚なら大きく、何枚もあれば most 列に）。</summary>
public sealed record ComikeShotGroup(string Title, IReadOnlyList<ComikeShot> Shots, int Most)
{
    public int Columns => Math.Min(Shots.Count, Most);
}

/// <summary>サークルの絵（カット・お品書き・新刊・サンプル）を出す・入れる・大きく見る（2026-12-26 ユーザー希望「サークルカットと新刊とサンプルとお品書きを見れるようにしたい」）。</summary>
public partial class ComikePage
{
    static readonly ComikePictureKind[] Kinds = Enum.GetValues<ComikePictureKind>();

    /// <summary>この回の絵の枚数（一覧を読むときに、裏で数える）。</summary>
    Dictionary<(ComikePictureKind Kind, long CircleId), int> pictureCounts = [];

    bool Has(ComikeEntry entry, ComikePictureKind kind) => pictureCounts.ContainsKey((kind, entry.Circle.Id));

    // ───────────── 枠の絵 ─────────────

    /// <summary>R-18 の絵のぼかし（設定の「ぼかし」に従う）。</summary>
    double WorkBlur => shell.BlurEnabled && shell.BlurFrom <= AgeRating.R18 ? shell.BlurRadius : 0;

    /// <summary>ぼかす強さ：作品の絵は作品の R-18、入れた新刊とサンプルはサークルの R-18。カットとお品書きは、字を読むものなのでぼかさない。</summary>
    double BlurOf(ComikeCircle circle, ComikePictureKind kind, ComikeWork? work) =>
        (work?.Adult ?? circle.Adult && kind is (ComikePictureKind.New or ComikePictureKind.Sample)) ? WorkBlur : 0;

    void OnBlurChanged()
    {
        RevealOnHover = shell.RevealOnHover;
        foreach (var slot in entries.Values.SelectMany(e => e.MadeSlots).Where(s => s.HasImage))
            slot.SetBlur(slot.Own is { } own ? shell.OwnBlurOf(own) : BlurOf(slot.Entry.Circle, slot.Kind, slot.Work));
        ShowDetail();
    }

    /// <summary>入れた絵がないときの代わり：新刊は通販の表紙、サンプルはそのほかの作品の絵。</summary>
    static ComikeWork? StandIn(ComikeCircle circle, ComikePictureKind kind) => kind switch
    {
        ComikePictureKind.New => circle.Works.FirstOrDefault(w => Comike.IsShop(w.Site)),
        ComikePictureKind.Sample => circle.Works.FirstOrDefault(w => !Comike.IsShop(w.Site)),
        _ => null,
    };

    /// <summary>枠の絵を読む：入れた絵（何枚もあれば最初のもの）、なければ代わりの絵。</summary>
    async void LoadSlot(ComikeSlot slot)
    {
        RevealOnHover = shell.RevealOnHover;
        var (circle, kind, version, from) = (slot.Entry.Circle, slot.Kind, slot.Version, files);
        if (Has(slot.Entry, kind))
        {
            var width = (int)Math.Ceiling(220 * VisualTreeHelper.GetDpi(this).DpiScaleX);
            var (image, count) = await Run(() => from.PicturesOf(kind, circle.Id) is { Count: > 0 } paths ? (ComikeCuts.Load(paths[0], width), paths.Count) : (null, 0));
            if (slot.Version != version || !ReferenceEquals(from, files))
                return;
            if (image is not null)
            {
                slot.Set(image, count, null, BlurOf(circle, kind, null));
                Keep(slot);
                return;
            }
        }
        if (StandIn(circle, kind) is not { } work)
        {
            // コミケラボに作品がない人は、手元の作品で代わりをする
            if (kind == ComikePictureKind.Sample && slot.Entry.Creator is { } creator && (await OwnOf(creator)).Newest is [var own, ..]
                && await shell.OwnPictureAsync(own) is { } mine && slot.Version == version && ReferenceEquals(from, files))
            {
                slot.Set(mine, 0, null, shell.OwnBlurOf(own), own);
                Keep(slot);
            }
            return;
        }
        var (picture, dropped) = await thumbnails.GetAsync(work);
        if (slot.Version != version || !ReferenceEquals(from, files))
            return;
        if (dropped)
            slot.AskAgain();
        else if (picture is not null)
        {
            slot.Set(picture, 0, work, BlurOf(circle, kind, work));
            Keep(slot);
        }
    }

    /// <summary>絵を持っておく枠の数。「すべて」（1 日 1 万サークル）を送っても、絵がたまり続けないようにする。</summary>
    internal const int MostPictures = 300;

    readonly LinkedList<ComikeSlot> pictured = [];

    /// <summary>いちばん前に読んだ絵を手放す（また画面に出たら読み直す。今見えているものなら、すぐ読み直す）。</summary>
    void Keep(ComikeSlot slot)
    {
        pictured.AddLast(slot);
        while (pictured.Count > MostPictures)
        {
            var oldest = pictured.First!.Value;
            pictured.RemoveFirst();
            if (!pictured.Contains(oldest)) // 入れ直して、あとでもう一度読んだもの
                oldest.Forget();
        }
    }

    async void LoadTile(ComikeWorkTile tile) => tile.Image = (await thumbnails.GetAsync(tile.Work)).Image;

    async void LoadOwn(ComikeOwnTile tile) => tile.Image = await shell.OwnPictureAsync(tile.Work);

    // ───────────── 作者の手元の作品 ─────────────

    /// <summary>詳しい欄に出す、手元の作品の数。</summary>
    const int MostOwn = 12;

    /// <summary>ライブラリの作品が替わったら、少し待って出し直す（走査の間は続けて替わる）。</summary>
    readonly DispatcherTimer ownTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };

    void WaitForOwn()
    {
        ownTimer.Stop();
        if (IsVisible)
            ownTimer.Start();
    }

    /// <summary>手元の作品を出し直す（起動してすぐは、まだ作品を読んでいないことがある）。</summary>
    internal void RefreshOwn()
    {
        ownTimer.Stop();
        foreach (var slot in entries.Values.Where(e => e.Creator is not null && e.Circle.Works.Count == 0).SelectMany(e => e.MadeSlots).Where(s => s is { Kind: ComikePictureKind.Sample, HasImage: false }))
            slot.Forget();
        if (selected is { Creator: not null } entry)
            ShowOwn(entry);
    }

    Task<AuthorHoldings> OwnOf(CreatorSummary creator) => shell.OwnWorksOfAsync(creator.Name, MostOwn);

    /// <summary>作者別に登録している人の、手元の作品を出す。</summary>
    async void ShowOwn(ComikeEntry entry)
    {
        if (OwnWorks.Tag != entry)
            ShowOwnTiles(entry, AuthorHoldings.None);
        if (entry.Creator is not { } creator)
            return;
        var found = await OwnOf(creator);
        if (ReferenceEquals(entry, selected) && ReferenceEquals(entry.Creator, creator))
            ShowOwnTiles(entry, found);
    }

    void ShowOwnTiles(ComikeEntry entry, AuthorHoldings found)
    {
        OwnWorks.Tag = entry;
        var tiles = found.Newest.Select(w => new ComikeOwnTile(w, shell.OwnBlurOf(w), LoadOwn)).ToList();
        if (OwnWorks.ItemsSource is not List<ComikeOwnTile> now || !now.Select(t => (t.Work, t.BlurRadius)).SequenceEqual(tiles.Select(t => (t.Work, t.BlurRadius))))
            OwnWorks.ItemsSource = tiles; // 同じなら、絵を読み直さない
        OwnTitle.Text = $"手元の作品　{found.Count:N0}";
        OwnHeader.Visibility = OwnWorks.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var none = entry.Circle.Works.Count == 0 && found.Count == 0 && !ComikeCompanies.IsCompany(entry.Circle) && comike.IsComike;
        NoWorks.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnOwnWorkClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ComikeOwnTile tile)
            shell.OpenOwnWork(tile.Work);
        e.Handled = true;
    }

    void OnOwnAll(object sender, RoutedEventArgs e)
    {
        if (selected?.Creator is { } creator)
            openArtist(creator.Name);
    }

    /// <summary>一覧の行に出す絵：お品書き・新刊・カットの順に入れたもの、なければ通販の表紙か、作品の絵。</summary>
    ComikePictureKind FaceOf(ComikeEntry entry) =>
        Has(entry, ComikePictureKind.Menu) ? ComikePictureKind.Menu : Has(entry, ComikePictureKind.New) ? ComikePictureKind.New : Has(entry, ComikePictureKind.Cut) ? ComikePictureKind.Cut
        : entry.Circle.Works.Any(w => Comike.IsShop(w.Site)) ? ComikePictureKind.New : ComikePictureKind.Sample;

    // ───────────── 入れる・移す・消す ─────────────

    /// <summary>絵の書き込みは 1 つずつ（番号と pictures.json がぶつからないように）。</summary>
    readonly SemaphoreSlim writing = new(1, 1);

    /// <summary>裏で書いて、終わったら枠・詳しい欄・数を新しくする。書けなければ理由を出して false。</summary>
    async Task<bool> WriteAsync(ComikeEntry entry, Action<ComikeFiles> write)
    {
        var (into, id) = (files, entry.Circle.Id);
        string? error = null;
        await writing.WaitAsync();
        List<(ComikePictureKind Kind, int Count)> counts;
        try
        {
            counts = await Run(() =>
            {
                try { write(into); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException) { error = ex.Message; }
                return Kinds.Select(k => (k, into.PicturesOf(k, id).Count)).ToList();
            });
        }
        finally { writing.Release(); }
        if (ReferenceEquals(into, files))
            PicturesChanged(entry, counts);
        if (error is not null)
            status("絵を保存できませんでした：" + error);
        return error is null;
    }

    void PicturesChanged(ComikeEntry entry, IReadOnlyList<(ComikePictureKind Kind, int Count)> counts)
    {
        foreach (var (kind, count) in counts)
            if (count > 0)
                pictureCounts[(kind, entry.Circle.Id)] = count;
            else
                pictureCounts.Remove((kind, entry.Circle.Id));
        foreach (var slot in entry.MadeSlots)
            slot.Forget();
        entry.RefreshFace();
        if (ReferenceEquals(entry, selected))
        {
            ShowCut(entry);
            ShowShots(entry);
        }
        Map.ForgetTip();
        ShowTotals();
        ShowCount();
        if (ReferenceEquals(entry, largeEntry) && LargePane.Visibility == Visibility.Visible)
            _ = ShowLargeAsync(entry, largeShots[largeAt].Path, largeShots[largeAt].Kind, largeShots.Take(largeAt).Count(s => s.Kind == largeShots[largeAt].Kind));
    }

    /// <summary>絵を入れる（カットは 1 枚なので置き換える）。入れられたら true。</summary>
    /// <param name="paths">保存したファイルを、絵の順に足す。</param>
    /// <param name="source">元の投稿の URL（分かれば。あとで開ける）。投稿から入れたサークルは、◎ でなければ ○ にする（2026-12-27 ユーザー希望）。</param>
    internal async Task<bool> AddPicturesAsync(ComikeEntry entry, IReadOnlyList<(ComikePictureKind Kind, BitmapSource Image)> pictures, string? source = null, bool quiet = false, List<string>? paths = null)
    {
        foreach (var (_, image) in pictures)
            if (image.CanFreeze)
                image.Freeze();
        var from = files;
        var saved = await WriteAsync(entry, into =>
        {
            var added = new List<string>();
            try
            {
                foreach (var (kind, image) in pictures)
                {
                    var path = ComikeCuts.SavePicture(into, kind, entry.Circle.Id, image);
                    if (kind != ComikePictureKind.Cut)
                        added.Add(path);
                    paths?.Add(path);
                    into.SetSource(path, source);
                }
            }
            catch
            {
                added.ForEach(System.IO.File.Delete); // もう一度入れたときに重ならないよう、今足した分は戻す
                throw;
            }
        });
        var marked = saved && ReferenceEquals(from, files) && PostLink.KeyOf(source) is not null && MarkWanted(entry);
        if (saved && !quiet)
            SayAdded(entry, pictures.Select(p => p.Kind), 0, marked);
        return saved;
    }

    /// <summary>投稿から入れたサークルに ○ を付ける（◎ はそのまま）。付けたら true。</summary>
    bool MarkWanted(ComikeEntry entry)
    {
        if (entry.Priority is ComikePriority.Want or ComikePriority.Must)
            return false;
        SetPriority(entry, ComikePriority.Want);
        return true;
    }

    void SayAdded(ComikeEntry entry, IEnumerable<ComikePictureKind> kinds, int buys, bool marked) =>
        status($"「{entry.Name}」に、{string.Join("・", kinds.GroupBy(k => k).OrderBy(g => g.Key).Select(g => $"{ComikeFiles.NameOf(g.Key)} {g.Count()} 枚").Concat(buys > 0 ? [$"買うもの {buys} つ"] : []))}を保存し"
            + (marked ? $"、{Comike.MarkOf(ComikePriority.Want)} {Comike.NameOf(ComikePriority.Want)} にしました。" : "ました。"));

    internal void AddPicture(ComikeEntry entry, ComikePictureKind kind, BitmapSource image, string? source = null) => _ = AddPicturesAsync(entry, [(kind, image)], source);

    /// <summary>公式カタログのページから読んだカットを保存する。</summary>
    internal Task<bool> SetCutAsync(ComikeCircle circle, BitmapSource image, bool quiet = false) => AddPicturesAsync(EntryOf(circle), [(ComikePictureKind.Cut, image)], quiet: quiet);

    async Task MoveShotAsync(ComikeShot shot, ComikePictureKind to)
    {
        if (await WriteAsync(shot.Entry, into => into.MovePicture(shot.Path, to, shot.Entry.Circle.Id)))
            status($"{ComikeFiles.NameOf(to)}へ移しました。");
    }

    /// <summary>絵をごみ箱へ移す（Ctrl+Z で戻せる）。</summary>
    internal async Task RemoveAsync(ComikeEntry entry, ComikePictureKind kind, string path)
    {
        var (from, what) = (files, $"「{ViewModels.ShellViewModel.UndoName(entry.Name)}」の{ComikeFiles.NameOf(kind)}");
        async Task Again()
        {
            if (ReferenceEquals(from, files))
                await WriteAsync(entry, into =>
                {
                    if (kind != ComikePictureKind.Cut)
                        into.KeepNumber(path);
                });
        }
        if (await shell.RecycleEventPictureAsync(path, what, Again) is { } error)
        {
            status("絵を消せませんでした：" + error);
            return;
        }
        await Again();
        status($"{what}をごみ箱へ移しました（Ctrl+Z で元に戻せます）。");
    }

    void PickPictures(ComikeEntry entry, ComikePictureKind kind)
    {
        var dialog = new OpenFileDialog
        {
            Title = $"「{entry.Name}」の{ComikeFiles.NameOf(kind)}に使う画像" + (kind == ComikePictureKind.Cut ? "" : "（複数選べます）"),
            Filter = "画像|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|すべてのファイル|*.*", Multiselect = kind != ComikePictureKind.Cut,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            _ = AddFilesAsync(entry, kind, dialog.FileNames);
    }

    internal async Task AddFilesAsync(ComikeEntry entry, ComikePictureKind kind, IReadOnlyList<string> paths)
    {
        if (kind == ComikePictureKind.Cut)
            paths = [paths[0]];
        var images = await Run(() => paths.Select(ComikeCuts.FromFile).OfType<BitmapSource>().Select(i => { if (i.CanFreeze) i.Freeze(); return i; }).ToList());
        if (images.Count == 0)
            status("この画像は読めませんでした。");
        else if (await AddPicturesAsync(entry, [.. images.Select(i => (kind, i))]) && images.Count < paths.Count)
            status($"{paths.Count:N0} 枚のうち {images.Count:N0} 枚を入れました。残りは画像として読めませんでした。");
    }

    void PastePicture(ComikeEntry entry, ComikePictureKind kind)
    {
        if (ComikeCuts.FromClipboard() is { } image)
            AddPicture(entry, kind, image);
        else
            status("クリップボードに画像がありません。");
    }

    // ───────────── メニュー ─────────────

    ContextMenu MenuAt(UIElement at) => new() { PlacementTarget = at, Placement = PlacementMode.MousePoint, Style = (Style)FindResource("DarkContextMenu") };

    /// <summary>その種類の絵を入れる方法。</summary>
    void AddKindItems(ItemsControl menu, ComikeEntry entry, ComikePictureKind kind)
    {
        if (kind == ComikePictureKind.Cut)
            menu.Items.Add(Item("公式カタログを開いてカットを保存", () => OpenPage(SitesOf(entry)[0])));
        else if (Comike.MenuSearchUrl(comike.Id, entry.Circle) is { Length: > 0 } url)
            menu.Items.Add(Item("X で投稿を探す", () => FindPosts(entry, MenuSearch, url)));
        if (kind != ComikePictureKind.Cut && Comike.PixivWorksUrl(entry.Circle) is { Length: > 0 } works)
            menu.Items.Add(Item("pixiv で作品を探す", () => FindPosts(entry, Sources.Pixiv, works)));
        menu.Items.Add(Item("画像を選ぶ…", () => PickPictures(entry, kind)));
        menu.Items.Add(Item("コピーした画像を入れる", () => PastePicture(entry, kind)));
    }

    /// <summary>サークルの右クリックに、種類ごとの入れ方を足す。</summary>
    void AddPictureItems(ItemsControl menu, ComikeEntry entry)
    {
        foreach (var kind in Kinds.Where(k => entry.HasCuts || k != ComikePictureKind.Cut))
        {
            var sub = new MenuItem { Header = $"{ComikeFiles.NameOf(kind)}を入れる" };
            AddKindItems(sub, entry, kind);
            menu.Items.Add(sub);
        }
    }

    void OnSlotClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeSlot slot)
            return;
        e.Handled = true;
        if (Mode is View.Cuts or View.Map)
            Select(slot.Entry);
        if (slot.Work is { } work)
            OpenPage(new(work.Site, Comike.SiteName(work.Site), work.Url));
        else if (slot.Own is { } own)
            shell.OpenOwnWork(own);
        else if (slot.Count > 0)
            ShowLarge(slot.Entry, kind: slot.Kind);
        else
            OpenSlotMenu((FrameworkElement)sender, slot);
    }

    void OnSlotRightClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeSlot slot)
            return;
        e.Handled = true;
        OpenSlotMenu((FrameworkElement)sender, slot);
    }

    void OpenSlotMenu(FrameworkElement at, ComikeSlot slot)
    {
        var menu = MenuAt(at);
        if (slot.Count > 0)
            menu.Items.Add(Item("大きく見る", () => ShowLarge(slot.Entry, kind: slot.Kind)));
        if (slot.Work is { } work)
            menu.Items.Add(Item($"{Comike.SiteName(work.Site)} のページを開く", () => OpenPage(new(work.Site, Comike.SiteName(work.Site), work.Url))));
        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        AddKindItems(menu, slot.Entry, slot.Kind);
        if (slot.Count == 1)
        {
            menu.Items.Add(new Separator());
            AddRemove(menu, slot.Entry, slot.Kind);
        }
        menu.IsOpen = true;
    }

    /// <summary>1 枚だけのときの「消す」（何枚もあるときは、大きく見て 1 枚ずつ）。</summary>
    void AddRemove(ItemsControl menu, ComikeEntry entry, ComikePictureKind kind) => menu.Items.Add(Item($"{ComikeFiles.NameOf(kind)}を消す", () =>
    {
        if (files.PicturesOf(kind, entry.Circle.Id) is [var path, ..])
            _ = RemoveAsync(entry, kind, path);
    }));

    // ───────────── 詳しい欄の絵 ─────────────

    void ShowCut(ComikeEntry entry)
    {
        var image = Has(entry, ComikePictureKind.Cut) ? ComikeCuts.Load(files.CutPath(entry.Circle.Id), 400) : null;
        CutImage.Source = image;
        NoCut.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
        CutFrame.Visibility = entry.HasCuts ? Visibility.Visible : Visibility.Collapsed;
        LayHead(entry);
    }

    void OnCutClick(object sender, MouseButtonEventArgs e)
    {
        if (selected is { } entry && Has(entry, ComikePictureKind.Cut))
            ShowLarge(entry, kind: ComikePictureKind.Cut);
        else
            OpenCutMenu();
    }

    void OnCutRightClick(object sender, MouseButtonEventArgs e) => OpenCutMenu();

    void OpenCutMenu()
    {
        if (selected is not { } entry)
            return;
        var menu = MenuAt(CutFrame);
        AddKindItems(menu, entry, ComikePictureKind.Cut);
        if (Has(entry, ComikePictureKind.Cut))
            AddRemove(menu, entry, ComikePictureKind.Cut);
        menu.IsOpen = true;
    }

    int shotsVersion;

    /// <summary>選んだサークルのお品書き・新刊・サンプル。</summary>
    async void ShowShots(ComikeEntry entry)
    {
        var (version, from) = (++shotsVersion, files);
        var some = Kinds.Any(k => k != ComikePictureKind.Cut && Has(entry, k));
        FindMenuButton.Visibility = entry.Circle.X is not null ? Visibility.Visible : Visibility.Collapsed;
        FindWorkButton.Visibility = entry.Circle.Pixiv is not null ? Visibility.Visible : Visibility.Collapsed;
        MenuHint.Visibility = some ? Visibility.Collapsed : Visibility.Visible;
        MenuHint.Text = "名前の下の欄に X の投稿か pixiv の作品の URL を貼って「登録」を押すと、絵を保存します。画像をここへ落としても入ります。";
        if (!some || MenuShots.Tag != entry)
            MenuShots.ItemsSource = null;
        MenuShots.Tag = entry;
        if (!some)
            return;
        var blur = BlurOf(entry.Circle, ComikePictureKind.New, null);
        var (width, most) = isWide ? (560, 3) : (340, 2);
        var groups = await Run(() => ShotsOf(from, entry, blur, width).GroupBy(s => s.Kind).Where(g => g.Key != ComikePictureKind.Cut)
            .Select(g => new ComikeShotGroup(ComikeFiles.NameOf(g.Key) + (g.Count() > 1 ? $"　{g.Count()} 枚" : ""), [.. g], most)).ToList());
        if (version == shotsVersion)
            MenuShots.ItemsSource = groups;
    }

    /// <summary>そのサークルに入れた絵の全部（<paramref name="width"/> が 0 なら、絵は読まない）。</summary>
    static List<ComikeShot> ShotsOf(ComikeFiles from, ComikeEntry entry, double blur, int width) =>
        [.. Kinds.SelectMany(k => from.PicturesOf(k, entry.Circle.Id).Select(p => new ComikeShot(entry, k, p, width > 0 ? ComikeCuts.Load(p, width) : null, k is ComikePictureKind.New or ComikePictureKind.Sample ? blur : 0)))];

    void FindPosts(ComikeEntry entry, string kind, string url)
    {
        if (Mode is View.Cuts or View.Map)
            Select(entry);
        OpenPage(new(kind, "", url)); // 見つけた投稿・作品を押すと、右の欄で保存できる
    }

    void OnFindMenu(object sender, RoutedEventArgs e)
    {
        if (selected is { } entry && Comike.MenuSearchUrl(comike.Id, entry.Circle) is { Length: > 0 } url)
            FindPosts(entry, MenuSearch, url);
    }

    void OnFindWork(object sender, RoutedEventArgs e)
    {
        if (selected is { } entry && Comike.PixivWorksUrl(entry.Circle) is { Length: > 0 } url)
            FindPosts(entry, Sources.Pixiv, url);
    }

    void OnPickMenu(object sender, RoutedEventArgs e)
    {
        if (selected is not { } entry)
            return;
        var menu = MenuAt(PickMenuButton);
        menu.Placement = PlacementMode.Bottom;
        foreach (var kind in Kinds.Where(k => k != ComikePictureKind.Cut))
            menu.Items.Add(Item($"{ComikeFiles.NameOf(kind)}の画像を選ぶ…", () => PickPictures(entry, kind)));
        menu.Items.Add(new Separator());
        foreach (var kind in Kinds.Where(k => k != ComikePictureKind.Cut))
            menu.Items.Add(Item($"コピーした画像を{ComikeFiles.NameOf(kind)}に", () => PastePicture(entry, kind)));
        menu.IsOpen = true;
    }

    void OnShot(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeShot shot)
            return;
        e.Handled = true;
        if (e.ChangedButton == MouseButton.Left)
            ShowLarge(shot.Entry, shot.Path);
        else
            OpenShotMenu((UIElement)sender, shot);
    }

    async void OpenShotMenu(UIElement at, ComikeShot shot)
    {
        var from = files;
        var source = await Run(() => from.SourceOf(shot.Path));
        var menu = MenuAt(at);
        if (LargePane.Visibility != Visibility.Visible)
            menu.Items.Add(Item("大きく見る", () => ShowLarge(shot.Entry, shot.Path)));
        if (source is not null)
            menu.Items.Add(Item("元の投稿を開く", () => OpenPage(new("", "", source))));
        if (shot.Kind != ComikePictureKind.Cut)
            foreach (var to in Kinds.Where(k => k != ComikePictureKind.Cut && k != shot.Kind))
                menu.Items.Add(Item($"{ComikeFiles.NameOf(to)}へ移す", () => _ = MoveShotAsync(shot, to)));
        menu.Items.Add(Item("消す", () => _ = RemoveAsync(shot.Entry, shot.Kind, shot.Path)));
        menu.IsOpen = true;
    }

    // ───────────── 大きく見る ─────────────

    ComikeEntry? largeEntry;
    List<ComikeShot> largeShots = [];
    int largeAt, largeVersion;
    string? largeSource;
    readonly Views.PictureZoom largeZoom;

    /// <summary>見ているサークルが最後に入っていた一覧。印を変えて絞り込みから外れても、その続きへ進める（別の一覧にしたら空）。</summary>
    List<ComikeEntry> largeList = [];

    /// <summary>絵を画面いっぱいに見せる（null で閉じる）。場所を言わなければ、その種類の最初の絵。</summary>
    void ShowLarge(ComikeEntry? entry, string? path = null, ComikePictureKind? kind = null) => _ = ShowLargeAsync(entry, path, kind);

    /// <param name="at">その絵がもうないとき（消した・移した）に見せる、同じ種類の何枚目か。</param>
    internal async Task ShowLargeAsync(ComikeEntry? entry, string? path = null, ComikePictureKind? kind = null, int at = 0)
    {
        var (version, from) = (++largeVersion, files);
        var shots = entry is null ? [] : await Run(() => ShotsOf(from, entry, 0, 0));
        if (version != largeVersion)
            return;
        SaveMemo(); // ほかのサークルへ移る前に、下の段に書いた買うものを入れる
        if (entry is null || shots.Count == 0)
        {
            (largeEntry, largeShots, LargeImage.Source) = (null, [], null);
            swapped |= LargePane.Visibility == Visibility.Visible;
            var focused = LargePane.IsKeyboardFocusWithin;
            LargePane.Visibility = Visibility.Collapsed;
            BrowserHost.Visibility = Visibility.Visible;
            ShowInside();
            if (focused)
                FocusInside();
            return;
        }
        (largeEntry, largeShots) = (entry, shots);
        ShowLargeBar();
        var index = path is null ? -1 : shots.FindIndex(s => s.Path == path);
        if (index < 0 && shots.FindIndex(s => s.Kind == kind) is >= 0 and var start)
            index = start + Math.Min(at, shots.Count(s => s.Kind == kind) - 1);
        await ShowLargeAtAsync(Math.Max(0, index));
    }

    async Task ShowLargeAtAsync(int index)
    {
        if (index < 0 || index >= largeShots.Count)
            return;
        var (version, from, shot) = (++largeVersion, files, largeShots[index]);
        largeAt = index;
        var same = largeShots.Where(s => s.Kind == shot.Kind).ToList();
        LargeText.Text = $"{shot.Entry.PlaceText}　{shot.Entry.Name}　—　{ComikeFiles.NameOf(shot.Kind)}{(same.Count > 1 ? $" {same.IndexOf(shot) + 1} / {same.Count}" : "")}";
        LargeBack.IsEnabled = index > 0;
        LargeForward.IsEnabled = index < largeShots.Count - 1;
        swapped |= LargePane.Visibility != Visibility.Visible;
        LargePane.Visibility = Visibility.Visible;
        BrowserHost.Visibility = Visibility.Hidden; // ブラウザーは、いつもいちばん手前に出る
        ShowInside();
        if (!LargeBuys.IsKeyboardFocusWithin) // 書いている途中で絵が替わっても（消した・足した）、続けて書けるように
            LargePane.Focus();
        var (image, source) = await Run(() => (ComikeCuts.Load(shot.Path, 0), from.SourceOf(shot.Path)));
        if (version != largeVersion)
            return;
        largeSource = source;
        LargePost.IsEnabled = source is not null;
        LargePost.Opacity = source is not null ? 1 : 0.45;
        LargePost.ToolTip = source is not null ? "この絵を入れた X の投稿を開く" : "この絵は、投稿から入れたものではありません";
        // 小さいカットは 3 倍まで大きくする
        (LargeImage.MaxWidth, LargeImage.MaxHeight) = image is BitmapSource b ? (b.PixelWidth * 3d, b.PixelHeight * 3d) : (double.PositiveInfinity, double.PositiveInfinity);
        LargeImage.Source = image;
        largeZoom.Reset();
        if (image is null)
            LargeText.Text += "　（この絵は開けませんでした）";
    }

    /// <summary>下の段：見ているサークルの印・回った・買うもの。</summary>
    void ShowLargeBar()
    {
        if (largeEntry is not { } entry)
            return;
        ShowMarks(entry, LargeMust, LargeWant, LargeMaybe);
        LargeMarkText.Visibility = entry.AddVisibility;
        LargeVisited.Visibility = LargeBuys.Visibility = LargeTotal.Visibility = entry.FavoriteVisibility;
        (LargeVisited.IsChecked, LargeVisited.Content) = (entry.IsVisited, entry.VisitedText);
        ShowTexts(entry);
    }

    void OnLargeMark(object sender, RoutedEventArgs e)
    {
        if (largeEntry is not { } entry)
            return;
        SetPriority(entry, PressedMark(entry, sender));
        ShowLargeBar(); // 外すのをやめたら、印を元に戻す
        LargePane.Focus(); // 続けて ↓ や Space を押したとき、印が変わらないように
    }

    void OnLargeVisited(object sender, RoutedEventArgs e)
    {
        if (largeEntry is { } entry)
            SetVisited(entry, !entry.IsVisited);
        LargePane.Focus();
    }

    void OnLargeBuysChanged(object sender, TextChangedEventArgs e) => LargeTotal.Text = TotalText(LargeBuys.Text);

    /// <summary>書いている間は欄を上へ伸ばし、離れたら入れる。</summary>
    void OnLargeBuysFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        var writing = e.RoutedEvent == Keyboard.GotKeyboardFocusEvent;
        LargeBuys.MaxHeight = writing ? 230 : LargeBuys.MinHeight;
        if (!writing)
            SaveMemo();
    }

    /// <summary>絵を動かさずに押した：買うものを書いていれば、書くのを終える。そうでなければ閉じる。</summary>
    void OnLargePressed(bool onPicture)
    {
        if (LargeBuys.IsKeyboardFocusWithin)
            LargePane.Focus();
        else if (onPicture)
            ShowLarge(null);
    }

    /// <summary>前（-1）・次（+1）の、絵を入れてあるサークルへ。同じ種類の絵から見せる。</summary>
    internal async Task ShowLargeBesideAsync(int step)
    {
        if (largeEntry is null)
            return;
        var kind = largeShots[largeAt].Kind;
        var list = shown.Contains(largeEntry) || !largeList.Contains(largeEntry) ? shown : largeList;
        for (var i = list.IndexOf(largeEntry) + step; i >= 0 && i < list.Count; i += step)
        {
            var next = list[i];
            if (!Kinds.Any(k => Has(next, k)))
                continue;
            if (Mode is View.Cuts or View.Map)
                Select(next);
            await ShowLargeAsync(next, kind: kind);
            return;
        }
        status(step > 0 ? "この後ろに、絵を入れたサークルはありません。" : "この前に、絵を入れたサークルはありません。");
    }

    void OnLargeClose(object sender, RoutedEventArgs e) => ShowLarge(null);

    void OnLargeBack(object sender, RoutedEventArgs e) => _ = ShowLargeAtAsync(largeAt - 1);

    void OnLargeForward(object sender, RoutedEventArgs e) => _ = ShowLargeAtAsync(largeAt + 1);

    void OnLargeNextCircle(object sender, RoutedEventArgs e) => _ = ShowLargeBesideAsync(1);

    void OnLargePreviousCircle(object sender, RoutedEventArgs e) => _ = ShowLargeBesideAsync(-1);

    void OnLargePost(object sender, RoutedEventArgs e)
    {
        if (largeSource is { } url)
            OpenPage(new("", "", url));
    }

    void OnLargeRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (largeShots.Count > largeAt)
            OpenShotMenu(LargeImage, largeShots[largeAt]);
    }

    // ───────────── キーと、落としたもの ─────────────

    void OnPageKeyDown(object sender, KeyEventArgs e)
    {
        var typing = e.OriginalSource is TextBoxBase;
        if (LargePane.Visibility == Visibility.Visible)
        {
            switch (e.Key)
            {
                case Key.Escape when LargeBuys.IsKeyboardFocusWithin: LargePane.Focus(); break; // 書くのを終える。もう一度で閉じる
                case Key.Escape: ShowLarge(null); break;
                case Key.Left when !typing: _ = ShowLargeAtAsync(largeAt - 1); break;
                case Key.Right when !typing: _ = ShowLargeAtAsync(largeAt + 1); break;
                case Key.Up when !typing: _ = ShowLargeBesideAsync(-1); break;
                case Key.Down when !typing: _ = ShowLargeBesideAsync(1); break;
                default: return;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Mode is (View.Site or View.Genres) && !typing)
        {
            CloseOver();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && CloseSide(typing))
            e.Handled = true;
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && !typing)
            e.Handled = Paste();
    }

    /// <summary>右に開いているもの（準備・まとめて入れる・詳しい欄）を、Esc で閉じる。詳しい欄に書いているときは、まず書くのを終える。</summary>
    bool CloseSide(bool typing)
    {
        if (Mode is not (View.Cuts or View.Map) || typing && !(PlanPane.IsKeyboardFocusWithin || BulkPane.IsKeyboardFocusWithin || DetailPane.IsKeyboardFocusWithin))
            return false; // 上の検索欄に書いているときなど
        if (PlanPane.Visibility == Visibility.Visible)
            OnPlan(this, new RoutedEventArgs());
        else if (BulkPane.Visibility == Visibility.Visible)
            OnBulkClose(this, new RoutedEventArgs());
        else if (DetailPane.Visibility != Visibility.Visible || Mode == View.Cuts && !typing)
            return false; // 一覧の右の欄は、いつも出しておく
        else if (!typing)
            OnDetailClose(this, new RoutedEventArgs());
        FocusInside();
        return true;
    }

    /// <summary>一覧か地図のキー（↑ ↓ など）を、すぐ使えるようにする。</summary>
    void FocusInside() => (Mode == View.Map ? (UIElement)Map : Cards).Focus();

    /// <summary>Ctrl+V：X の投稿か pixiv の作品の URL なら開いて保存の欄に出し、画像なら選んだサークルのお品書きに入れる。</summary>
    public bool Paste()
    {
        if (ClipboardText() is { } text && PostLink.Find(text).Count > 0)
            StartTweets(text);
        else if (ComikeCuts.FromClipboard() is not { } image)
            return false;
        else if (selected is { } entry)
            AddPicture(entry, ComikePictureKind.Menu, image);
        else
            status("先にサークルを選んでください。");
        return true;
    }

    static string? ClipboardText()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (System.Runtime.InteropServices.COMException) { return null; } // ほかのアプリがクリップボードを使っている
    }

    /// <summary>PDF を落とすとお気に入りの取り込み、画像を落とすとその枠の種類（枠の外ならお品書き）、投稿・作品のリンクを落とすと、開いて保存の欄に出す。</summary>
    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = Dropped(e) is { } files ? files.Any(IsPdf) && comike.IsComike || PlaceUnder(e).Entry is not null ? DragDropEffects.Copy : DragDropEffects.None
            : PostLink.Find(DroppedText(e)).Count > 0 ? DragDropEffects.Copy | DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        if (Dropped(e) is not { } dropped)
        {
            if (DroppedText(e) is { } text && PostLink.Find(text).Count > 0)
            {
                e.Handled = true;
                StartTweets(text);
            }
            return;
        }
        e.Handled = true;
        if (dropped.Where(IsPdf).ToList() is { Count: > 0 } pdfs && comike.IsComike)
        {
            _ = ImportAsync(pdfs);
            return;
        }
        var (entry, kind) = PlaceUnder(e);
        if (entry is null)
        {
            status("先にサークルを選んでください。");
            return;
        }
        if (Mode is View.Cuts or View.Map)
            Select(entry);
        _ = AddFilesAsync(entry, kind, dropped);
    }

    /// <summary>落とす先のサークルと種類（枠の上ならその種類。行の上ならその人のお品書き、ほかなら選んでいる人のお品書き）。</summary>
    (ComikeEntry? Entry, ComikePictureKind Kind) PlaceUnder(DragEventArgs e) => (e.OriginalSource as FrameworkElement)?.DataContext switch
    {
        ComikeSlot slot => (slot.Entry, slot.Kind),
        ComikeShot shot => (shot.Entry, shot.Kind),
        ComikeEntry entry => (entry, ComikePictureKind.Menu),
        _ => (selected, CutFrame.IsVisible && e.OriginalSource is DependencyObject at && CutFrame.IsAncestorOf(at) ? ComikePictureKind.Cut : ComikePictureKind.Menu),
    };

    static string[]? Dropped(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files ? files : null;

    static string? DroppedText(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.UnicodeText) ? e.Data.GetData(DataFormats.UnicodeText) as string : null;

    static bool IsPdf(string path) => path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
}
