using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>詳しい欄の頭：作者別のページの見出し（<see cref="AuthorHeader"/>）と同じ形で、顔・名前・場所・サイトを出す。</summary>
public partial class ComikePage
{
    /// <summary>作者のアイコンを読む（作者別と同じもの。まだ取っていなければ、裏で取りに行く）。見本とテストでは null。</summary>
    readonly Action<CreatorFace>? loadFace;

    /// <summary>行と詳しい欄に出す顔：作者別の作者ならそのアイコン（X・pixiv などのもの）、ほかは名前の頭文字。</summary>
    CreatorFace FaceOf(ComikeEntry entry)
    {
        if (entry.Creator is { } creator)
        {
            var known = new CreatorFace(creator);
            loadFace?.Invoke(known);
            return known;
        }
        var name = ComikeCreators.Authors(entry.Circle).FirstOrDefault() ?? entry.Circle.Name;
        return new CreatorFace(new CreatorSummary(0, name.Trim(), null, false, [], [], 0, 0, default));
    }

    CreatorFace? bannerFace;
    (ImageSource? Picture, ImageSource? Soft) softened;

    void ShowBanner(ComikeEntry entry)
    {
        var circle = entry.Circle;
        if (!ReferenceEquals(bannerFace, entry.Avatar))
        {
            if (bannerFace is not null)
                bannerFace.PropertyChanged -= OnBannerFaceChanged;
            bannerFace = entry.Avatar;
            bannerFace.PropertyChanged += OnBannerFaceChanged;
        }
        DetailFace.Face = bannerFace;
        ShowBackdrop();
        NameText.Text = circle.Name;
        NameText.ToolTip = circle.Name;
        AdultBadge.Visibility = circle.Adult ? Visibility.Visible : Visibility.Collapsed;
        AuthorText.Text = circle.Author;
        AuthorText.Visibility = circle.Author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PlaceText.Text = entry.PlaceText;
        HallName.Text = comike.IsComike ? comike.Halls.FirstOrDefault(h => h.Key == circle.Hall)?.Name ?? "" : circle.Place.Length > 0 ? "地図で見る" : "";
        HallName.Visibility = HallName.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        HallButton.IsEnabled = !ComikeCompanies.IsCompany(circle); // 場所のデータがない
        DayText.Text = comike.DayText(circle.Day) is { Length: > 0 } day ? day : comike.Title;
        ShowKinds(circle);
        ArtistText.Text = entry.IsKnown ? "作者別で開く" : "作者別に登録";
        ArtistButton.ToolTip = entry.Creator is { } creator ? $"作者別で「{creator.Name}」のページを開く" : "この人を作者別に登録する（お気に入り・日・ジャンルのタグを付ける）";
        ArtistButton.Visibility = entry.IsKnown || CanRegister(entry) ? Visibility.Visible : Visibility.Collapsed;
        ShowLinks(entry);
    }

    void OnBannerFaceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CreatorFace.Avatar))
            ShowBackdrop();
    }

    /// <summary>地：作者のアイコンを、ぼかして暗くしたもの。</summary>
    void ShowBackdrop()
    {
        var picture = bannerFace?.Avatar;
        if (!ReferenceEquals(softened.Picture, picture))
            softened = (picture, picture is null ? null : AuthorHeader.Soften(picture));
        Backdrop.Background = softened.Soft is null ? null : new ImageBrush(softened.Soft) { Stretch = Stretch.UniformToFill };
        Shade.Visibility = softened.Soft is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>ジャンルと原作の札（作者別のタグと同じ形）。押すと、この回のそのサークルを並べる。</summary>
    void ShowKinds(ComikeCircle circle)
    {
        KindTags.Children.Clear();
        List<(string Name, bool IsOriginal)> kinds = [.. new[] { (circle.Genre, false) }.Where(k => k.Genre.Length > 0), .. circle.Originals.Where(o => o != circle.Genre).Select(o => (o, true))];
        foreach (var (name, isOriginal) in kinds)
        {
            var pill = new Button { Style = (Style)FindResource("TagPill"), Content = new TextBlock { Text = name }, IsEnabled = circles.Count > 0, ToolTip = $"「{name}」のサークルを並べる" };
            pill.Click += (_, _) => OpenKind(name, isOriginal);
            KindTags.Children.Add(pill);
        }
        KindTags.Visibility = kinds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>詳しい欄に並べているページ（テスト用）。</summary>
    internal IReadOnlyList<ComikeSite> LinkList { get; private set; } = [];

    /// <summary>
    /// その人のサイトの丸い印（作者別の見出しと同じ並び・同じ形で、開くのは即売会の中）。登録した人なら、右クリックのメニューと、アカウントを足す「＋」も同じ。
    /// 公式カタログ・コミケラボは「…」の中（<see cref="OnCircleMore"/>）。
    /// </summary>
    void ShowLinks(ComikeEntry entry)
    {
        LinkList = [.. SitesOf(entry).Where(s => s.Kind != MenuSearch)]; // お品書きは、下の「X で探す」から
        Links.Children.Clear();
        var (desk, row) = (shell.Creators, entry.Creator is { } creator ? new ArtistRow(new Services.Artist("", creator.Name, creator, null), null) : null);
        foreach (var site in LinkList.Where(s => s.Kind is not (Catalog or Labo)))
        {
            var button = site.Account is { } dot
                ? new Button { Style = (Style)FindResource("AccountButton"), Content = new AccountDot(dot, desk) }
                : new Button { Style = (Style)FindResource("GlassButton"), Content = new TextBlock { Text = site.Label }, Margin = new Thickness(8, 2, 0, 10) };
            var name = site.Account is { } named ? CreatorDesk.NameOf(named) : site.Label;
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => OpenPage(site);
            var own = desk is not null && row?.Data is { } c && c.Accounts.Contains(site.Account);
            button.ToolTip = own ? $"{name}\nクリックで開く・右クリックでほかの操作" : $"{name}\n{site.Url}";
            if (own)
                button.MouseRightButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    desk!.AccountMenuFor(row!, site.Account!, button).IsOpen = true;
                };
            Links.Children.Add(button);
        }
        if (desk is null || row is null)
            return;
        var add = new Button { Style = (Style)FindResource("AccountButton"), Content = AuthorHeader.AddMark((FontFamily)FindResource("IconFont")), ToolTip = "アカウントを足す・直す" };
        AutomationProperties.SetName(add, "アカウントを足す");
        add.Click += (_, _) =>
        {
            desk.Edit(row);
            _ = ReloadAsync(); // 直した登録を、この画面にも出す
        };
        Links.Children.Add(add);
    }

    /// <summary>「…」：右クリックと同じメニュー（公式カタログ・コミケラボ・お品書きを探す・絵を入れる など）。</summary>
    void OnCircleMore(object sender, RoutedEventArgs e)
    {
        if (selected is { } entry)
            OpenMenu(entry, CircleMore);
    }
}
