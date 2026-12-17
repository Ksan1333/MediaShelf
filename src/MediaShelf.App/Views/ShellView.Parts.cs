using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

// 部品（上の帯・サイドバー・一覧など）の中の、ここからも使うもの。部品をまたぐ処理（タブの置き場所・並べて表示・ドラッグ）は ShellView にある。
public partial class ShellView
{
    private ShellPage[] Parts => [Top, Nav, Side, Activity, Status, Bar, List, Trees];

    // 上の帯
    internal FrameworkElement ScreenTabStrip => Top.ScreenTabStrip;
    internal Decorator TopTabHost => Top.TopTabHost;
    internal ListBox ScreenTabBox => Top.ScreenTabBox;

    // タブの下の 2 段
    internal TextBox GallerySearchBox => Nav.GallerySearchBox;
    internal TextBox SettingsSearchBox => Nav.SettingsSearchBox;
    internal TextBox TagSearchBox => Nav.TagSearchBox;
    internal TextBox AuthorSearchBox => Nav.AuthorSearchBox;
    internal ContentControl SiteAddressHost => Nav.SiteAddressHost;
    internal ContentControl ArrivalSearchHost => Nav.ArrivalSearchHost;
    internal ContentControl ArtistsSearchHost => Nav.ArtistsSearchHost;
    internal ContentControl ComikeBoxHost => Nav.ComikeBoxHost;
    internal ContentControl CreateSearchHost => Nav.CreateSearchHost;
    internal ContentControl ArrivalToolsHost => Nav.ArrivalToolsHost;
    internal ContentControl ArtistsToolsHost => Nav.ArtistsToolsHost;
    internal ContentControl CreateToolsHost => Nav.CreateToolsHost;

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
    internal ContentControl ComikeSearchHost => Bar.ComikeSearchHost;

    // 一覧
    internal ItemsControl CardList => List.CardList;
    internal ItemsControl MasonryList => List.MasonryList;
    internal ListView WorkListView => List.WorkListView;
}
