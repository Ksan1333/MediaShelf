using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using Microsoft.Win32;
using MenuItem = System.Windows.Controls.MenuItem;

namespace MediaShelf.App.Collect;

/// <summary>入れた絵 1 枚（詳しい欄と、大きく見る画面）。</summary>
/// <param name="Label">「お品書き」（何枚もあれば「お品書き 2 / 3」）。</param>
/// <param name="Poster">その絵の元の投稿をした、ほかの人の X のアカウント（その人の投稿か、分からなければ null）。</param>
public sealed record ComikeShot(ComikeEntry Entry, ComikePictureKind Kind, string Path, ImageSource? Image, double BlurRadius, string Label, string? Poster = null)
{
    public bool IsBlurred => BlurRadius > 0;

    /// <summary>左上の札（種類で分けずに並べるので、これで見分ける）。</summary>
    public string KindName => ComikeFiles.NameOf(Kind);

    /// <summary>絵の形（横 ÷ 縦。まだ読めていなければ、同人誌の表紙くらい）。</summary>
    public double Ratio => Image is BitmapSource { PixelHeight: > 0 } b ? (double)b.PixelWidth / b.PixelHeight : 0.7;

    public bool IsStranger => Poster is not null;

    public string StrangerText => $"@{Poster} の投稿";

    public string Hint => $"{Label}{(IsStranger ? $"（{StrangerText}）" : "")}\nクリックで大きく見る・右クリックで移す・消すなど";
}

/// <summary>サークルの絵（カット・お品書き・新刊・サンプル）を出す・入れる・大きく見る（2026-12-26 ユーザー希望「サークルカットと新刊とサンプルとお品書きを見れるようにしたい」）。</summary>
public partial class ComikePage
{
    /// <summary>並べる順（2026-12-31：どの種類も 1 つの並びにして、種類は札で見分ける）。</summary>
    static readonly ComikePictureKind[] Kinds = [ComikePictureKind.Menu, ComikePictureKind.New, ComikePictureKind.Sample, ComikePictureKind.Cut];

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

    // ───────────── 作者の手元の作品（サンプルの枠の代わり） ─────────────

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
    }

    Task<AuthorHoldings> OwnOf(CreatorSummary creator) => shell.OwnWorksOfAsync(creator.Name, 1);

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
        if (ReferenceEquals(entry, selected))
            ShowShots(entry);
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
            SayAdded(entry, pictures.Select(p => p.Kind), marked);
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

    void SayAdded(ComikeEntry entry, IEnumerable<ComikePictureKind> kinds, bool marked) =>
        status($"「{entry.Name}」に、{string.Join("・", kinds.GroupBy(k => k).OrderBy(g => g.Key).Select(g => $"{ComikeFiles.NameOf(g.Key)} {g.Count()} 枚"))}を保存し"
            + (marked ? $"、{Comike.MarkOf(ComikePriority.Want)} {Comike.NameOf(ComikePriority.Want)} にしました。" : "ました。"));

    internal void AddPicture(ComikeEntry entry, ComikePictureKind kind, BitmapSource image, string? source = null) => _ = AddPicturesAsync(entry, [(kind, image)], source);

    /// <summary>公式カタログのページから読んだカットを保存する。</summary>
    internal Task<bool> SetCutAsync(ComikeCircle circle, BitmapSource image, bool quiet = false) => AddPicturesAsync(EntryOf(circle), [(ComikePictureKind.Cut, image)], quiet: quiet);

    async Task MoveShotAsync(ComikeShot shot, ComikePictureKind to)
    {
        if (await WriteAsync(shot.Entry, into => into.MovePicture(shot.Path, to, shot.Entry.Circle.Id)))
            status($"{ComikeFiles.NameOf(to)}へ移しました。");
    }

    /// <summary>絵をごみ箱へ移す（Ctrl+Z で戻せる）。移せたら true。</summary>
    internal async Task<bool> RemoveAsync(ComikeEntry entry, ComikePictureKind kind, string path)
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
            return false;
        }
        await Again();
        status($"{what}をごみ箱へ移しました（Ctrl+Z で元に戻せます）。");
        return true;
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
        if (kind == ComikePictureKind.Cut && SitesOf(entry).Find(s => s.Kind == Catalog) is { } catalog)
            menu.Items.Add(Item("公式カタログを開いてカットを保存", () => OpenPage(catalog)));
        if (kind != ComikePictureKind.Cut && Comike.MenuSearchUrl(comike.Id, entry.Circle) is { Length: > 0 } url)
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

    int shotsVersion;

    /// <summary>選んだサークルの絵の全部と、上の札で選んだ種類（null はすべて）。</summary>
    List<ComikeShot> shots = [];
    ComikePictureKind? shotKind;

    /// <summary>選んだサークルのお品書き・新刊・サンプル・カット。</summary>
    async void ShowShots(ComikeEntry entry)
    {
        var (version, from) = (++shotsVersion, files);
        var some = Kinds.Any(k => Has(entry, k));
        FindMenuButton.Visibility = entry.Circle.X is not null ? Visibility.Visible : Visibility.Collapsed;
        FindWorkButton.Visibility = entry.Circle.Pixiv is not null ? Visibility.Visible : Visibility.Collapsed;
        MenuHint.Visibility = some ? Visibility.Collapsed : Visibility.Visible;
        MenuHint.Text = (entry.Circle.X is not null ? "「X で探す」で本人の投稿を開き、「出ている投稿をまとめて入れる」を押すと、お品書き・新刊・サンプルの絵が入ります。" : "") + "上の欄に X の投稿か pixiv の作品の URL を貼って「登録」を押すと、絵を保存します。画像をここへ落としても入ります。";
        if (!some || MenuShots.Tag != entry)
            (shots, shotKind) = ([], null);
        FillShots();
        MenuShots.Tag = entry;
        if (!some)
            return;
        var blur = BlurOf(entry.Circle, ComikePictureKind.New, null);
        var own = OwnXOf(entry);
        var read = await Run(() => ShotsOf(from, entry, blur, 560, own));
        if (version != shotsVersion)
            return;
        shots = read;
        FillShots();
    }

    /// <summary>絵を並べる。2 種類以上あれば、上に種類の札（「すべて 12・お品書き 3・新刊 2」）を出す。</summary>
    void FillShots()
    {
        ShotKinds.Children.Clear();
        var kinds = shots.GroupBy(s => s.Kind).ToList();
        if (kinds.All(k => k.Key != shotKind))
            shotKind = null;
        if (kinds is [var only])
            ShotKinds.Children.Add(new TextBlock { Text = $"{ComikeFiles.NameOf(only.Key)}　{only.Count():N0}", Style = (Style)FindResource("Sub"), Margin = new Thickness(2, 7, 0, 8) }); // 選ぶものがない
        else if (kinds.Count > 1)
        {
            Add("すべて", shots.Count, null);
            foreach (var kind in kinds)
                Add(ComikeFiles.NameOf(kind.Key), kind.Count(), kind.Key);
        }
        MenuShots.ItemsSource = shotKind is { } picked ? shots.Where(s => s.Kind == picked).ToList() : shots;
        ShowStrangers();

        void Add(string name, int count, ComikePictureKind? kind)
        {
            var chip = new Chip(name, $"{count:N0}") { IsOn = kind == shotKind, Margin = new Thickness(0, 0, 8, 8) };
            chip.Click += (_, _) =>
            {
                shotKind = kind;
                FillShots();
            };
            ShotKinds.Children.Add(chip);
        }
    }

    /// <summary>そのサークルに入れた絵の全部（<paramref name="width"/> が 0 なら、絵は読まない）。</summary>
    /// <param name="own">その人の X のアカウント（空なら、ほかの人の投稿かは見分けない）。</param>
    static List<ComikeShot> ShotsOf(ComikeFiles from, ComikeEntry entry, double blur, int width, HashSet<string> own)
    {
        var sources = own.Count > 0 ? from.ReadSources() : [];
        return [.. Kinds.SelectMany(k => from.PicturesOf(k, entry.Circle.Id) is var paths ? paths.Select((p, i) => new ComikeShot(entry, k, p, width > 0 ? ComikeCuts.Load(p, width) : null, k is ComikePictureKind.New or ComikePictureKind.Sample ? blur : 0,
            ComikeFiles.NameOf(k) + (paths.Count > 1 ? $" {i + 1} / {paths.Count}" : ""), PosterOf(p))) : [])];

        string? PosterOf(string path) => PostLink.Find(sources.GetValueOrDefault(from.KeyOf(path))) is [{ User: { } user }, ..] && !own.Contains(user) ? user : null;
    }

    // ───────────── ほかの人の投稿から入った絵 ─────────────

    /// <summary>そのサークルの人の X のアカウント（一覧に載っているものと、作者別に登録したもの）。「このままでよい」と言ったサークルと、分からない人は空。</summary>
    HashSet<string> OwnXOf(ComikeEntry entry) => ComikePlan.IdsOf(plan.GetValueOrDefault(ComikePlan.MixedOk)).Contains(entry.Circle.Id) ? [] : XOf(entry);

    static HashSet<string> XOf(ComikeEntry entry) =>
        new(new[] { CreatorAccounts.Parse(entry.Circle.XUrl) }.Concat(entry.Creator?.Accounts ?? []).Where(a => a?.Source == Sources.X).Select(a => a!.AccountId), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ほかの人の投稿から入った絵を知らせ、まとめて外せるようにする（2026-12-31 ユーザー指摘「２日目の海鳩堂の画像がめっちゃ混ざりすぎておかしい」。
    /// まとめて登録したときに、前の人の投稿を次の人に入れていた。直す前に入ったものは、ここで外す）。
    /// </summary>
    void ShowStrangers()
    {
        var strangers = shots.Where(s => s.IsStranger).ToList();
        StrangerBar.Visibility = strangers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (strangers.Count == 0)
            return;
        var posters = strangers.Select(s => s.Poster!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        StrangerText.Text = $"ほかの人の投稿の絵が {strangers.Count:N0} 枚入っています（{string.Join("・", posters.Take(4).Select(p => "@" + p))}{(posters.Count > 4 ? $" ほか {posters.Count - 4} 人" : "")}）。";
        StrangerRemove.Content = $"{strangers.Count:N0} 枚を外す";
    }

    async void OnStrangerRemove(object sender, RoutedEventArgs e) => await RemoveStrangersAsync();

    /// <summary>ほかの人の投稿の絵を、まとめてごみ箱へ移す。</summary>
    internal async Task RemoveStrangersAsync()
    {
        if (selected is not { } entry)
            return;
        StrangerRemove.IsEnabled = StrangerKeep.IsEnabled = false;
        try
        {
            var strangers = shots.Where(s => s.IsStranger).ToList();
            var removed = 0;
            foreach (var shot in strangers)
                if (await RemoveAsync(shot.Entry, shot.Kind, shot.Path))
                    removed++;
            if (removed == strangers.Count) // 外せなかったときは、理由を出したまま
                status($"「{entry.Name}」から、ほかの人の投稿の絵を {removed:N0} 枚外しました（ごみ箱にあります。Ctrl+Z で 1 枚ずつ戻せます）。" + (entry.Circle.X is not null ? "正しい絵は「X で探す」から入れ直せます。" : ""));
        }
        finally { StrangerRemove.IsEnabled = StrangerKeep.IsEnabled = true; }
    }

    /// <summary>合同誌の相手の投稿など、正しい絵だった：このサークルでは、もう知らせない。</summary>
    void OnStrangerKeep(object sender, RoutedEventArgs e)
    {
        if (selected is not { } entry)
            return;
        var ids = ComikePlan.IdsOf(plan.GetValueOrDefault(ComikePlan.MixedOk));
        if (ids.Add(entry.Circle.Id))
            SetPlan(ComikePlan.MixedOk, string.Join(' ', ids));
        ShowShots(entry);
    }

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
        if (entry.HasCuts)
        {
            menu.Items.Add(new Separator());
            var cut = new MenuItem { Header = "カットを入れる" };
            AddKindItems(cut, entry, ComikePictureKind.Cut);
            menu.Items.Add(cut);
        }
        menu.IsOpen = true;
    }

    /// <summary>絵の角を丸く切る（作者のページの絵と同じ）。</summary>
    void OnShotSizeChanged(object sender, SizeChangedEventArgs e) => ((UIElement)sender).Clip = new RectangleGeometry(new Rect(e.NewSize), 12, 12);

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

    /// <summary>
    /// 大きい絵の枠を、窓に合わせた 16:9 にする（2026-12-31 ユーザー希望「今のモーダルはでかすぎるので、16:9のモーダルにしてほしい」）。
    /// 広い窓では 8 割弱、狭い窓では字が読めるように、端まで使う。
    /// </summary>
    void FitLarge()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
            return;
        var width = Math.Max(ActualWidth * 0.78, Math.Min(ActualWidth * 0.96, 1000));
        width = Math.Round(Math.Min(width, ActualHeight * (ActualHeight < 640 ? 0.94 : 0.86) * 16 / 9));
        (LargeCard.Width, LargeCard.Height) = (width, Math.Round(width * 9 / 16));
        LargeSide.Width = new GridLength(width >= 900 ? 280 : 236);
    }

    /// <summary>絵を大きく見せる（null で閉じる）。場所を言わなければ、その種類の最初の絵。</summary>
    void ShowLarge(ComikeEntry? entry, string? path = null, ComikePictureKind? kind = null) => _ = ShowLargeAsync(entry, path, kind);

    /// <param name="at">その絵がもうないとき（消した・移した）に見せる、同じ種類の何枚目か。</param>
    internal async Task ShowLargeAsync(ComikeEntry? entry, string? path = null, ComikePictureKind? kind = null, int at = 0)
    {
        var (version, from) = (++largeVersion, files);
        var own = entry is null ? [] : OwnXOf(entry);
        var shots = entry is null ? [] : await Run(() => ShotsOf(from, entry, 0, 0, own));
        if (version != largeVersion)
            return;
        SaveMemo(); // ほかのサークルへ移る前に、下の段に入れている金額を入れる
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
        LargeText.Text = shot.Label + (shot.IsStranger ? $"　（{shot.StrangerText}）" : "");
        LargeBack.IsEnabled = index > 0;
        LargeForward.IsEnabled = index < largeShots.Count - 1;
        swapped |= LargePane.Visibility != Visibility.Visible;
        LargePane.Visibility = Visibility.Visible;
        BrowserHost.Visibility = Visibility.Hidden; // ブラウザーは、いつもいちばん手前に出る
        ShowInside();
        if (!LargeResult.IsKeyboardFocusWithin) // 金額を入れている途中で絵が替わっても（消した・足した）、続けて書けるように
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

    /// <summary>右の列：見ているサークルの名前・場所・印と、買えたか。</summary>
    void ShowLargeBar()
    {
        if (largeEntry is not { } entry)
            return;
        (LargeName.Text, LargeName.ToolTip) = (entry.Name, entry.Name);
        LargePlace.Text = string.Join("　", new[] { comike.DayText(entry.Circle.Day), entry.PlaceText, entry.Circle.Author }.Where(t => t.Length > 0));
        ShowMarks(entry, LargeMust, LargeWant, LargeMaybe);
        LargeMarkText.Text = MarkTextOf(entry);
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

    /// <summary>ホイールをためて、1 目盛りで 1 枚（目盛りの細かいホイールやタッチパッドで、飛ばしすぎないように）。</summary>
    int wheel;

    /// <summary>ホイール：前後の絵（Ctrl を押していれば拡大。<see cref="Views.PictureZoom"/> が先に受ける）。</summary>
    void OnLargeWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        TurnLarge(e.Delta);
    }

    internal void TurnLarge(int delta)
    {
        wheel = Math.Sign(wheel) == -Math.Sign(delta) ? delta : wheel + delta;
        if (Math.Abs(wheel) < Mouse.MouseWheelDeltaForOneLine)
            return;
        var step = wheel > 0 ? -1 : 1;
        wheel = 0;
        _ = ShowLargeAtAsync(largeAt + step); // 最初と最後では止まる
    }

    bool pressedOutside;

    void OnLargeDown(object sender, MouseButtonEventArgs e)
    {
        pressedOutside = ReferenceEquals(e.OriginalSource, LargePane);
        if (!pressedOutside && LargeResult.IsKeyboardFocusWithin && e.OriginalSource is DependencyObject at && !LargeResult.IsAncestorOf(at))
            LargePane.Focus(); // 金額を入れ終えた
    }

    /// <summary>枠の外側を押したら閉じる。</summary>
    void OnLargeUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (pressedOutside && ReferenceEquals(e.OriginalSource, LargePane))
            ShowLarge(null);
        pressedOutside = false;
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
                case Key.Escape when typing: LargePane.Focus(); break; // 書くのを終える。もう一度で閉じる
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
        else if (e.Key == Key.Escape && (CloseSide(typing) || !typing && LeaveMap()))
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

    /// <summary>大きい地図から一覧へ戻る（Esc と「戻る」）。</summary>
    internal bool LeaveMap()
    {
        if (Mode != View.Map)
            return false;
        GoTo(View.Cuts);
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
        _ => (selected, ComikePictureKind.Menu),
    };

    static string[]? Dropped(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files ? files : null;

    static string? DroppedText(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.UnicodeText) ? e.Data.GetData(DataFormats.UnicodeText) as string : null;

    static bool IsPdf(string path) => path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
}
