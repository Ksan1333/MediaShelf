using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// 左の一覧（サイドバー）を閉じる・開く（2026-11-13 ユーザー希望「サイドバーを閉じれるようにしてほしい」）。
// サイドバーのいちばん上の ≡ か Ctrl+B で切り替える。閉じたままかどうかは設定に残し、次に起動したときも同じにする。
// 2026-11-27 ユーザー希望「Youtubeみたいにしたい」: 閉じても ≡ の幅の列を残し、項目はアイコンだけ出す。下の段のツリーは画面の中（ShowInnerTree）に出す。
public sealed partial class ShellViewModel
{
    /// <summary>左の一覧を閉じている。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidebarToggleText), nameof(ShowInnerTree), nameof(SideTabsIconOnly))]
    public partial bool IsSidebarCollapsed { get; set; }

    /// <summary>
    /// 画面のタブをサイドバーに縦に並べるか（設定の「表示」。2026-12-16 ユーザー希望「画面の並べ方はこれ参考にして」: お気に入り・PC・タブの順に縦に並べる）。
    /// 切ると、前と同じく窓のいちばん上に横に並べる。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTopTabs), nameof(SideTabsIconOnly), nameof(ShowSideTabs), nameof(TabsOnTop), nameof(TabPlaceText))]
    public partial bool TabsInSidebar { get; set; } = true;

    /// <summary>今、タブをサイドバーに出すか（ギャラリーと並べている間はサイドバーがないので、上に出す）。</summary>
    public bool ShowSideTabs => TabsInSidebar && !IsSplitShown;

    /// <summary>左の一覧で閉じてある見出し（ライブラリ・集める・ツール）。設定ファイルでは、ツリーのまとまりと一緒に覚える。</summary>
    public IReadOnlyCollection<string> ClosedNavSections { get; private set; } = [];

    /// <summary>見出しを押した。閉じたサイドバーではアイコンをいつも全部出すので、切り替えない。</summary>
    public void ToggleNavSection(string section)
    {
        if (IsSidebarCollapsed || section.Length == 0)
            return;
        if (!_closedGroups.Remove(section))
            _closedGroups.Add(section);
        RefreshNavSections();
        SaveSettings();
    }

    private void RefreshNavSections()
    {
        ClosedNavSections = [.. _closedGroups];
        OnPropertyChanged(nameof(ClosedNavSections));
    }

    public bool ShowTopTabs => !ShowSideTabs;

    /// <summary>サイドバーを閉じている間は、タブもアイコンだけ。</summary>
    public bool SideTabsIconOnly => ShowSideTabs && IsSidebarCollapsed;

    public bool TabsOnTop => !TabsInSidebar;

    /// <summary>タブの右クリックの項目（2026-12-16 ユーザー希望「タブはサイドバーでも上でもどっちでも選択できるようにしてほしい」）。</summary>
    public string TabPlaceText => TabsInSidebar ? "タブを窓の上に並べる" : "タブをサイドバーに並べる";

    [RelayCommand]
    private void ToggleTabPlace() => TabsInSidebar = !TabsInSidebar;

    /// <summary>設定の「サイドバー（縦）」「窓の上（横）」。</summary>
    [RelayCommand]
    private void SetTabPlace(string? place) => TabsInSidebar = place != "top";

    /// <summary>画面の色（2026-12-16）。色は起動のときに決まるので、選んでも替わるのは次に開いたとき。</summary>
    public Themes.AppTheme Theme => Themes.Palette.Chosen;

    public string ThemeNote => Themes.Palette.ChangesOnRestart ? "次に MediaShelf を開いたときに替わります" : "ビューアと動画は、いつも黒い地です";

    [RelayCommand]
    private void SetTheme(Themes.AppTheme theme)
    {
        Themes.Palette.Chosen = theme;
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(ThemeNote));
        SaveSettings();
    }

    partial void OnTabsInSidebarChanged(bool value) => SaveSettings();

    /// <summary>切り替えのボタンの説明。</summary>
    public string SidebarToggleText => IsSidebarCollapsed ? "サイドバーを開く (Ctrl+B)" : "サイドバーを閉じる (Ctrl+B)";

    partial void OnIsSidebarCollapsedChanged(bool value) => SaveSettings();

    /// <remarks>ギャラリーと並べている間（2026-11-22）はサイドバーを出さないので、切り替えない（つまみも隠している）。</remarks>
    [RelayCommand]
    private void ToggleSidebar()
    {
        if (!IsSplitShown)
            IsSidebarCollapsed = !IsSidebarCollapsed;
    }
}
