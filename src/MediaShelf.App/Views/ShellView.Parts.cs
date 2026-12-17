using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

// 部品（上の帯・サイドバー・一覧など）の中の、ここからも使うもの。部品をまたぐ処理（タブの置き場所・並べて表示・ドラッグ）は ShellView にある。
public partial class ShellView
{
    private ShellPage[] Parts => [Top, Side, Activity, Status, Bar, List, Trees];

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

    // サイドバー
    internal Border Sidebar => Side.Sidebar;
    internal ListBox SideNavList => Side.SideNavList;
    internal FrameworkElement SideTabs => Side.SideTabs;
    internal Decorator SideTabHost => Side.SideTabHost;
    internal ListBox ViewerItemList => Side.ViewerItemList;
    internal TextBlock VersionText => Side.VersionText;

    /// <summary>フォルダーのツリー（お気に入り・PC・サイドバーを閉じている間の画面の左）。</summary>
    internal TreeView[] FolderTrees => [Side.PinnedTreeView, Side.DiskTreeView, Trees.InnerDiskTree];

    // 画面の左の目次
    internal ContentControl ArtistsSideHost => Trees.ArtistsSideHost;

    // 画面の上の帯
    internal ContentControl ArrivalToolsHost => Bar.ArrivalToolsHost;
    internal ContentControl ArtistsToolsHost => Bar.ArtistsToolsHost;
    internal ContentControl ComikeSearchHost => Bar.ComikeSearchHost;
    internal ContentControl CreateToolsHost => Bar.CreateToolsHost;

    // 一覧
    internal ItemsControl CardList => List.CardList;
    internal ItemsControl MasonryList => List.MasonryList;
    internal ListView WorkListView => List.WorkListView;
}
