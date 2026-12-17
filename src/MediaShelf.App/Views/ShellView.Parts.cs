using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

// 部品（上の帯・サイドバー・一覧など）の中の、ここからも使うもの。部品をまたぐ処理（タブの置き場所・並べて表示・ドラッグ）は ShellView にある。
public partial class ShellView
{
    private ShellPage[] Parts => [Top];

    // 上の帯
    internal FrameworkElement ScreenTabStrip => Top.ScreenTabStrip;
    internal FrameworkElement TopNav => Top.TopNav;
    internal Decorator TopTabHost => Top.TopTabHost;
    internal ListBox ScreenTabBox => Top.ScreenTabBox;
    internal TextBox GallerySearchBox => Top.GallerySearchBox;
    internal TextBox SettingsSearchBox => Top.SettingsSearchBox;
    internal TextBox TagSearchBox => Top.TagSearchBox;
    internal TextBox AuthorSearchBox => Top.AuthorSearchBox;
    internal ContentControl SiteAddressHost => Top.SiteAddressHost;
    internal ContentControl ArrivalSearchHost => Top.ArrivalSearchHost;
    internal ContentControl ArtistsSearchHost => Top.ArtistsSearchHost;
    internal ContentControl CreateSearchHost => Top.CreateSearchHost;
}
