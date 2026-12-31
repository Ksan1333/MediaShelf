using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Creators;

// 作者のメニュー（棚のカード・サイドバーの一覧・作者のページの見出し）と、アカウントのメニュー。
internal sealed partial class CreatorDesk
{
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    /// <summary>
    /// 作者を右クリックしたときのメニュー。手元に作品のある人は、メディア別のカードと同じメニュー（ShellView の CardMenu。お気に入り・タグ・年齢区分・入れる先などを、
    /// その人の作品にまとめて行う。2026-11-13 ユーザー希望「作者別とタグ別でも出るようにしてよ」）に、作者の登録の操作を足す。
    /// </summary>
    internal ContextMenu MenuFor(ArtistRow row, FrameworkElement at)
    {
        ContextMenu menu;
        if (row.Local is { } local && at.TryFindResource("CardMenu") is ContextMenu cardMenu)
        {
            at.Tag = shell; // CardMenu は PlacementTarget.Tag（ShellViewModel）の操作を使う
            menu = cardMenu;
            menu.DataContext = local;
        }
        else
        {
            menu = NewMenu(at);
            menu.Items.Add(Item("開く", "\uE8E5", () => Open(row), isBold: true));
            menu.Items.Add(Item("新しいタブで開く", "\uE8A7", () => OpenInNewTab(row)));
            menu.Items.Add(PinItem(row));
        }
        menu.PlacementTarget = at;
        menu.Items.Add(new Separator());
        AddCreatorItems(menu.Items, row);
        return menu;
    }

    /// <summary>作者のページの見出しの「…」のメニュー。</summary>
    internal ContextMenu PageMenuFor(ArtistRow row, FrameworkElement at)
    {
        var menu = NewMenu(at);
        menu.PlacementTarget = at;
        menu.Items.Add(PinItem(row));
        menu.Items.Add(new Separator());
        if (row.Local is not null)
        {
            menu.Items.Add(Item("フォルダーを開く", "\uE838", () => shell.RevealAuthorFolders(row.Key, row.Name)));
            menu.Items.Add(Item("この人のフォルダーを再走査", "\uE72C", () => _ = shell.RescanAuthorFoldersAsync(row.Key, row.Name)));
            menu.Items.Add(new Separator());
        }
        AddCreatorItems(menu.Items, row);
        return menu;
    }

    /// <summary>サイドバーの「ピン留め」（手元に作品のない作者は CardMenu を使わないので、ここで足す）。</summary>
    private MenuItem PinItem(ArtistRow row)
    {
        var place = ShellViewModel.AuthorPlace(row.Name);
        return Item(shell.PinTextOf(place), "\uE718", () => shell.TogglePlace(place));
    }

    private static ContextMenu NewMenu(FrameworkElement at) => new() { Style = (Style)at.FindResource("DarkContextMenu") };

    private void AddCreatorItems(ItemCollection items, ArtistRow row)
    {
        if (row.Data is { } c)
        {
            items.Add(Item("作者の登録を編集…", "\uE70F", () => Edit(row)));
            items.Add(Item(c.Favorite ? "作者をお気に入りから外す" : "作者をお気に入りにする", c.Favorite ? "\uE735" : "\uE734", () => ToggleFavorite(row)));
            items.Add(SearchMenu(row));
            AddShootSearch(items, row);
            items.Add(Item("店を探す（新作の知らせ）…", "\uE719", () => FindShops(row)));
            items.Add(Item("アイコンを取り直す", "\uE895", () => RefetchAvatar(row)));
        }
        else
        {
            items.Add(Item("作者に登録…", "\uE8FA", () => Register(row)));
            items.Add(SearchMenu(row));
            AddShootSearch(items, row);
        }
        if (!ShellViewModel.IsTmpAuthorKey(row.Key)) // 「@tmp」の人は、登録してから
            items.Add(Item("ほかの作者と統合…", "\uE8AB", () => _ = MergeAsync(row)));
        if (row.IsRegistered)
        {
            items.Add(new Separator());
            items.Add(Item("作者の登録を削除…", "\uE74D", () => Delete(row)));
        }
    }

    /// <summary>「X で撮影会を探す」（2026-12-23 ユーザー決定）。本人の投稿と、名前の入った主催者の告知を、画面の中の X で検索する。</summary>
    private void AddShootSearch(ItemCollection items, ArtistRow row)
    {
        if (!shell.IsFeatureOn(MediaShelf.Core.Features.Feature.Comike) || ShellViewModel.IsTmpAuthorKey(row.Key))
            return;
        items.Add(Item("X で撮影会を探す", "\uE722", () =>
        {
            openUrl(CreatorSearch.ShootUrl(row.Name, row.Data?.Accounts.FirstOrDefault(a => a.Source == Sources.X)?.AccountId));
            Say($"「{row.Name}」の撮影会を X で探しています。");
        }));
    }

    private static MenuItem Item(string header, string glyph, Action click, bool isBold = false)
    {
        // メニューの項目では「_」が下線の印になって消えるので、「__」にする
        var item = new MenuItem { Header = header.Replace("_", "__", StringComparison.Ordinal), Icon = new TextBlock { Text = glyph, FontFamily = IconFont } };
        if (isBold)
            item.FontWeight = FontWeights.Bold;
        item.Click += (_, _) => click();
        return item;
    }

    // ───────────── 名前で探す ─────────────

    private MenuItem SearchMenu(ArtistRow row)
    {
        var menu = new MenuItem { Header = "名前で探す", Icon = new TextBlock { Text = "\uE721", FontFamily = IconFont } };
        foreach (var item in SearchItems(row))
            menu.Items.Add(item);
        return menu;
    }

    /// <summary>Google（主要なサイトにしぼる・すべて）と各サイトの検索。R-18 の作者なら成人向けのサイトも出す。</summary>
    private List<object> SearchItems(ArtistRow row)
    {
        var links = CreatorSearch.Links(row.Name, row.Data?.Adult == true);
        var items = new List<object>();
        foreach (var link in links)
        {
            if (items.Count == 2 || (link.Adult && links.TakeWhile(l => l != link).All(l => !l.Adult)))
                items.Add(new Separator());
            items.Add(Item(link.Label, link.Label.StartsWith("Google", StringComparison.Ordinal) ? "\uE721" : "\uE774", () =>
            {
                openUrl(link.Url);
                Say($"「{row.Name}」を {link.Label} で探しています。");
            }));
        }
        return items;
    }

    // ───────────── アカウント ─────────────

    /// <summary>アカウントのサイトの名前（対応していないサイトは、ホストの名前）。</summary>
    public static string SiteOf(AccountRef account) =>
        account.Source == Sources.Web && Uri.TryCreate(account.Url, UriKind.Absolute, out var url) ? url.Host.Replace("www.", "", StringComparison.Ordinal) : CreatorAccounts.SiteName(account.Source);

    /// <summary>「X　@アカウント」（対応していないサイトは、URL）。</summary>
    public static string NameOf(AccountRef account) => $"{SiteOf(account)}　{(account.Source == Sources.Web ? account.Url : account.AccountId)}";

    public void OpenAccount(AccountRef account) => openUrl(account.Url);

    /// <summary>まとめて保存できるアカウント。</summary>
    public static IReadOnlyList<AccountRef> Collectable(ArtistRow row) => [.. (row.Data?.Accounts ?? []).Where(a => BulkCollect.IsUserUrl(a.Source, a.Url))];

    /// <summary>その作者ページの作品を、サイトの画面でまとめて保存する。</summary>
    public void Collect(ArtistRow row, AccountRef account) => bulk(account.Source, account.Url, row.Name);

    /// <summary>どのアカウントの作品をまとめて保存するか選ぶメニュー。</summary>
    internal ContextMenu CollectMenuFor(ArtistRow row, FrameworkElement at)
    {
        var menu = NewMenu(at);
        menu.PlacementTarget = at;
        foreach (var account in Collectable(row))
            menu.Items.Add(Item(NameOf(account), "\uE896", () => Collect(row, account)));
        return menu;
    }

    /// <summary>アカウントの印を右クリックしたときのメニュー。</summary>
    internal ContextMenu AccountMenuFor(ArtistRow row, AccountRef account, FrameworkElement at)
    {
        var menu = NewMenu(at);
        menu.PlacementTarget = at;
        menu.Items.Add(new MenuItem { Header = NameOf(account).Replace("_", "__", StringComparison.Ordinal), IsEnabled = false });
        menu.Items.Add(Item("サイトで開く", "\uE774", () => OpenAccount(account), isBold: true));
        if (BulkCollect.IsUserUrl(account.Source, account.Url))
            menu.Items.Add(Item("このサイトの作品をまとめて保存", "\uE896", () => Collect(row, account)));
        if (CreatorProfiles.CanRead(account))
            menu.Items.Add(Item("プロフィールを読み直す（リンクとアイコン）", "\uE895", () => _ = ReloadProfileAsync(row, account)));
        menu.Items.Add(Item("URL をコピー", "\uE8C8", () => CopyUrl(account)));
        return menu;
    }

    private void CopyUrl(AccountRef account)
    {
        try
        {
            Clipboard.SetText(account.Url);
            Say($"{SiteOf(account)} の URL をコピーしました。");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Say("URL をコピーできませんでした（ほかのアプリがクリップボードを使っています）。");
        }
    }

    /// <summary>X・pixiv のプロフィールのリンクから、まだないアカウントを足し、アイコンを取り直す（上書き）。</summary>
    private async Task ReloadProfileAsync(ArtistRow row, AccountRef account)
    {
        if (row.Data is not { } c)
            return;
        Say($"「{c.Name}」の {SiteOf(account)} のプロフィールから、リンクとアイコンを読み直しています…");
        var result = await tools.Avatars.Reload(c, account);
        var links = result.Added.Count > 0 ? $"{string.Join("・", result.Added.Select(SiteOf))} のアカウントを足しました"
            : result.Elsewhere is [var first, ..] ? $"{CreatorLookup.Names([first.Account])} は「{first.Owner}」に登録してあります" : "新しいリンクはありませんでした";
        Say($"「{c.Name}」：{links}。{(result.Avatar ? "アイコンを取り直しました" : "アイコンは取れませんでした（いまのアイコンのまま）")}。");
    }
}
