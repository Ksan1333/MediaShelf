using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

// 部品（上の帯・サイドバー・一覧など）の中の、ここからも使うもの。部品をまたぐ処理（タブの置き場所・並べて表示・ドラッグ）は ShellView にある。
public partial class ShellView
{
    private ShellPage[] Parts => [Top, Side, Activity, Status, Bar, List];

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
    internal Grid SidebarSplit => Side.SidebarSplit;
    internal Grid SidebarTrees => Side.SidebarTrees;
    internal FrameworkElement SideTabs => Side.SideTabs;
    internal Decorator SideTabHost => Side.SideTabHost;
    internal TreeView DiskTreeView => Side.DiskTreeView;
    internal TreeView FolderTree => Side.FolderTree;
    internal ListBox ViewerItemList => Side.ViewerItemList;
    internal TextBlock VersionText => Side.VersionText;
    internal ContentControl ArtistsSideHost => Side.ArtistsSideHost;
    internal ContentControl ComikeSideHost => Side.ComikeSideHost;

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
