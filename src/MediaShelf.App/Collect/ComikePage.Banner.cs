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
        KindText.Text = string.Join("　", new[] { circle.Genre, string.Join("・", circle.Originals.Where(o => o != circle.Genre)) }.Where(t => t.Length > 0));
        KindText.Visibility = KindText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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

    /// <summary>詳しい欄に並べているページ（テスト用）。</summary>
    internal IReadOnlyList<ComikeSite> LinkList { get; private set; } = [];

    /// <summary>その人のページ：pixiv・X・DLsite・FANZA は作者別と同じ丸い印、公式カタログなどは名前の札。</summary>
    void ShowLinks(ComikeEntry entry)
    {
        LinkList = [.. SitesOf(entry).Where(s => s.Kind != MenuSearch)]; // お品書きは、下の「X で探す」から
        Links.Children.Clear();
        foreach (var site in LinkList.OrderBy(s => AccountOf(s) is null))
        {
            var button = AccountOf(site) is { } account
                ? new Button { Style = (Style)FindResource("AccountButton"), Content = new AccountDot(account, shell.Creators) }
                : new Button { Style = (Style)FindResource("GlassButton"), Content = new TextBlock { Text = site.Label }, Margin = new Thickness(8, 2, 0, 10) };
            button.ToolTip = $"{site.Label}\n{site.Url}";
            AutomationProperties.SetName(button, site.Label);
            button.Click += (_, _) => OpenPage(site);
            Links.Children.Add(button);
        }

        static AccountRef? AccountOf(ComikeSite site) =>
            site.Kind is Sources.Pixiv or Sources.X or Sources.Dlsite or CreatorAccounts.Fanza ? CreatorAccounts.Parse(site.Url) ?? new AccountRef(site.Kind, "", site.Url) : null;
    }
}
