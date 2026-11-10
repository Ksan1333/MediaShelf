using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 画面のタブ（v0.71.0。2026-11-04 決定「画面のタブ（場所を覚えて切替、再生は共通）」「タブは再起動で復元する」、
/// 2026-11-05 ユーザー希望「タブ機能も付けてほしい」）。仮 UI。
/// タブごとに 左の一覧の項目・フォルダー画面の場所（戻る・進むの履歴も）・入っているグループ（メディアのカード）・検索の文字 を覚える。
/// 絞り込み（お気に入り・年齢区分・タグ・拡張子）・表示の設定・再生中の音声と動画・ビューアは、どのタブでも共通。
/// 今のタブの値は ShellViewModel の欄そのもので、ほかのタブに移るとき・保存するときに Capture でタブへ写す。
/// </summary>
public sealed partial class ScreenTab : ObservableObject
{
    public string NavLabel { get; set; } = "";
    public FolderLocation Location { get; set; } = FolderLocation.Top;
    public List<FolderLocation> Back { get; set; } = [];
    public List<FolderLocation> Forward { get; set; } = [];
    public string? OpenMedia { get; set; }
    public string? OpenGroup { get; set; }
    public string Search { get; set; } = "";

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    [ObservableProperty]
    public partial string Glyph { get; set; } = "";

    /// <summary>札の色を決めるもの（v1.7.0。左の一覧の項目。Views/NavTiles）。</summary>
    [ObservableProperty]
    public partial object? TileKey { get; set; }

    /// <summary>ツールチップ（「すべて › 動画 › フォルダー名」など）。</summary>
    [ObservableProperty]
    public partial string Path { get; set; } = "";

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    /// <summary>× を出すか（タブが 1 つだけなら閉じない）。</summary>
    [ObservableProperty]
    public partial bool CanClose { get; set; }

    public ScreenTabState ToState() => new(NavLabel, Location.RootId, Location.RootId is null ? null : Location.Path, OpenMedia, OpenGroup,
        Search.Length > 0 ? Search : null);

    public static ScreenTab FromState(ScreenTabState state) => new()
    {
        NavLabel = state.Nav,
        Location = state.RootId is { } root ? new FolderLocation(root, state.Path ?? "") : FolderLocation.Top,
        OpenMedia = state.Media,
        OpenGroup = state.Group,
        Search = state.Search ?? "",
        Title = state.Nav,
    };
}

public sealed partial class ShellViewModel
{
    /// <summary>画面のタブ（左から順）。いつも 1 つ以上ある。</summary>
    public ObservableCollection<ScreenTab> ScreenTabs { get; } = [];

    private ScreenTab _activeTab = null!;

    /// <summary>保存してあったタブ（RestoreTabs で開くまで、保存のときはこれをそのまま書く）。</summary>
    private List<ScreenTabState>? _savedTabs;

    private int _savedActiveTab;

    /// <summary>起動してホームを出してから、前回のタブを開き直すまでの間か（この間に画面を変えたら _movedDuringStartup）。</summary>
    private bool _watchingStartup;

    private bool _movedDuringStartup;

    /// <summary>起動したときのホーム（App から呼ぶ）。このあと RestoreTabs までに画面を変えたら、前回のタブには切り替えない。</summary>
    public void ShowHomeAtStartup()
    {
        ShowHome();
        _watchingStartup = true;
        _movedDuringStartup = false;
    }

    /// <summary>タブを切り替えている間（検索の文字を戻しても一覧を作り直さない）。</summary>
    private bool _switchingTab;

    /// <summary>今のタブ。タブの帯で選ぶと、そのタブの場所に切り替える。</summary>
    public ScreenTab ActiveTab
    {
        get => _activeTab;
        set
        {
            if (value is not null)
                ActivateTab(value);
        }
    }

    private void InitScreenTabs(ViewSettings view)
    {
        _activeTab = new ScreenTab { IsActive = true };
        ScreenTabs.Add(_activeTab);
        if (view.Tabs is { Count: > 0 } tabs)
        {
            _savedTabs = tabs;
            _savedActiveTab = Math.Clamp(view.ActiveTab, 0, tabs.Count - 1);
        }
        RefreshTabClose();
    }

    /// <summary>
    /// 前回のタブを開き直す（起動して読み込んだあとに 1 回だけ。App から呼ぶ）。保存したタブがなければ何もしない（ホームのまま）。
    /// 項目（メディア）がなくなっていたらホームにする。フォルダー・グループがなくなっていたら一番上に戻る。
    /// </summary>
    public void RestoreTabs()
    {
        var moved = _watchingStartup && (_movedDuringStartup || ScreenTabs.Count != 1 || !SelectedNav.IsHome
            || !string.IsNullOrEmpty(SearchText) || IsViewerOpen || Player is not null);
        _watchingStartup = false;
        if (_savedTabs is not { } saved)
            return;
        _savedTabs = null;
        if (moved)
        {
            // 読み込みの間に自分で画面を変えていたら、そこに居続ける（2026-11-10 ユーザー指摘「起動直後に違う画面に行ったりする」）。
            // 前回のタブは後ろに足すだけで、切り替えない
            foreach (var state in saved)
            {
                var tab = ScreenTab.FromState(state);
                ScreenTabs.Add(tab);
                DescribeTab(tab, FindNav(tab.NavLabel));
            }
            RefreshTabClose();
            SaveSettings();
            return;
        }
        ScreenTabs.Clear();
        foreach (var state in saved)
            ScreenTabs.Add(ScreenTab.FromState(state));
        _activeTab = ScreenTabs[_savedActiveTab];
        _activeTab.IsActive = true;
        ApplyTabState(_activeTab);
        foreach (var tab in ScreenTabs.Where(t => !t.IsActive))
            DescribeTab(tab, FindNav(tab.NavLabel));
        RefreshTabClose();
        OnPropertyChanged(nameof(ActiveTab));
    }

    /// <summary>タブを選ぶ（今のタブの場所を覚えてから、そのタブの場所に移る）。</summary>
    private void ActivateTab(ScreenTab tab)
    {
        if (ReferenceEquals(tab, _activeTab) || !ScreenTabs.Contains(tab))
            return;
        CaptureActiveTab();
        _activeTab.IsActive = false;
        _activeTab = tab;
        tab.IsActive = true;
        ApplyTabState(tab);
        OnPropertyChanged(nameof(ActiveTab));
        SaveSettings();
    }

    /// <summary>今の場所を今のタブに写す。</summary>
    private void CaptureActiveTab()
    {
        var tab = _activeTab;
        tab.NavLabel = SelectedNav?.Label ?? "";
        tab.Location = _location;
        tab.Back = [.. _back.Reverse()];
        tab.Forward = [.. _forward.Reverse()];
        tab.OpenMedia = _openMedia;
        tab.OpenGroup = _openGroup;
        tab.Search = SearchText ?? "";
    }

    /// <summary>タブの場所にする（項目・フォルダーの場所と履歴・グループ・検索）。</summary>
    private void ApplyTabState(ScreenTab tab)
    {
        var nav = FindNav(tab.NavLabel) ?? _nav.First(n => n.IsHome);
        _switchingTab = true;
        try
        {
            _location = tab.Location.RootId is { } root && _roots.Count > 0 && _roots.All(r => r.Root.Id != root) ? FolderLocation.Top : tab.Location;
            _back.Clear();
            foreach (var location in tab.Back)
                _back.Push(location);
            _forward.Clear();
            foreach (var location in tab.Forward)
                _forward.Push(location);
            SelectedItem = null;
            SearchText = tab.Search;
            if (!ReferenceEquals(SelectedNav, nav))
                SelectedNav = nav; // 項目の切り替えと同じ（ビューの設定・拡張子・ホームの読み込み）
            _tagJumpKey = null;
            _openMedia = tab.OpenMedia;
            _openGroup = tab.OpenGroup;
            ResetShown();
            ApplyFilter();
            UpdateBreadcrumbs();
        }
        finally
        {
            _switchingTab = false;
        }
        UpdateTabTitle();
    }

    private NavItem? FindNav(string label)
    {
        if (label is "受信箱" or "整理")
            label = "新着の整理"; // v1.12.0: 「受信箱」は「新着の整理」に名前を変えた（前の版で保存したタブ。途中の名前「整理」も）
        return _nav.FirstOrDefault(n => n.Label == label && IsNavReachable(n));
    }

    /// <summary>今のタブの名前を今の場所に合わせる（項目・フォルダー・グループを移ったとき）。</summary>
    private void UpdateTabTitle()
    {
        if (_activeTab is null || _switchingTab || SelectedNav is null)
            return;
        var host = HostOf(SelectedNav);
        string title, path;
        if (IsFolderMode && _location.RootId is not null)
        {
            var crumbs = Breadcrumbs ?? [];
            title = crumbs.Count > 0 ? crumbs[^1].Label : host.Label;
            path = string.Join(" › ", [host.Label, .. crumbs.Skip(1).Select(c => c.Label)]);
        }
        else if (IsGalleryPage && IsInGroup)
        {
            title = _openGroup is not null ? GroupName(_openGroup) : OpenMediaLabel;
            path = $"{host.Label} › {OpenGroupLabel}";
        }
        else
        {
            title = host.Label;
            path = host.Label;
        }
        _activeTab.Title = title;
        _activeTab.Glyph = host.Glyph;
        _activeTab.TileKey = host;
        _activeTab.Path = path;
    }

    /// <summary>今のタブでないタブの名前（項目の名前とグループ・フォルダーの名前だけ。開くと正しい名前にする）。</summary>
    private static void DescribeTab(ScreenTab tab, NavItem? nav)
    {
        var label = nav?.Label ?? "ホーム";
        var last = tab.OpenGroup is { Length: > 0 } group ? group
            : tab.Location.RootId is not null && tab.Location.Path.Length > 0 ? System.IO.Path.GetFileName(tab.Location.Path)
            : null;
        tab.Title = last ?? label;
        tab.Glyph = nav?.Glyph ?? "";
        tab.TileKey = nav;
        tab.Path = last is null ? label : $"{label} › {last}";
    }

    private void RefreshTabClose()
    {
        foreach (var tab in ScreenTabs)
            tab.CanClose = ScreenTabs.Count > 1;
    }

    /// <summary>タブを今のタブの右に足して開く。</summary>
    private void AddTab(ScreenTab tab)
    {
        CaptureActiveTab();
        ScreenTabs.Insert(ScreenTabs.IndexOf(_activeTab) + 1, tab);
        RefreshTabClose();
        ActivateTab(tab);
    }

    /// <summary>新しいタブ（Ctrl+T・＋）。ホームを開く。</summary>
    [RelayCommand]
    private void NewTab() => AddTab(new ScreenTab { NavLabel = _nav.First(n => n.IsHome).Label });

    /// <summary>左の一覧の項目を新しいタブで開く（右クリック・中クリック）。</summary>
    [RelayCommand]
    private void OpenNavInNewTab(NavItem? nav)
    {
        if (nav is null || !IsNavReachable(nav))
            return;
        AddTab(new ScreenTab { NavLabel = nav.Label });
    }

    /// <summary>フォルダー・グループ・メディアのカードを新しいタブで開く（右クリック・中クリック）。</summary>
    [RelayCommand]
    private void OpenItemInNewTab(GalleryItem? item)
    {
        var nav = SelectedNav?.Label ?? "";
        ScreenTab? tab = item switch
        {
            FolderItem folder => new ScreenTab { NavLabel = nav, Location = folder.Location },
            GroupCard { MediaId: { } media } => new ScreenTab { NavLabel = nav, OpenMedia = media, Search = SearchText ?? "" },
            GroupCard group => new ScreenTab { NavLabel = nav, OpenMedia = _openMedia, OpenGroup = group.Label, Search = SearchText ?? "" },
            _ => null,
        };
        if (tab is not null)
            AddTab(tab);
    }

    /// <summary>タブを複製する（同じ場所のタブを右に足す）。</summary>
    [RelayCommand]
    private void DuplicateTab(ScreenTab? tab)
    {
        tab ??= _activeTab;
        CaptureActiveTab();
        AddTab(new ScreenTab
        {
            NavLabel = tab.NavLabel, Location = tab.Location, Back = [.. tab.Back], Forward = [.. tab.Forward],
            OpenMedia = tab.OpenMedia, OpenGroup = tab.OpenGroup, Search = tab.Search,
        });
    }

    /// <summary>タブを閉じる（Ctrl+W・×・中クリック）。最後の 1 つは閉じない。今のタブなら右（なければ左）のタブを開く。</summary>
    [RelayCommand]
    private void CloseTab(ScreenTab? tab)
    {
        tab ??= _activeTab;
        if (ScreenTabs.Count <= 1 || !ScreenTabs.Contains(tab))
            return;
        var index = ScreenTabs.IndexOf(tab);
        if (ReferenceEquals(tab, _activeTab))
        {
            var next = ScreenTabs[index + 1 < ScreenTabs.Count ? index + 1 : index - 1];
            ActivateTab(next);
        }
        ScreenTabs.Remove(tab);
        RefreshTabClose();
        SaveSettings();
    }

    /// <summary>ほかのタブを閉じる。</summary>
    [RelayCommand]
    private void CloseOtherTabs(ScreenTab? tab)
    {
        tab ??= _activeTab;
        ActivateTab(tab);
        foreach (var other in ScreenTabs.Where(t => !ReferenceEquals(t, tab)).ToList())
            ScreenTabs.Remove(other);
        RefreshTabClose();
        SaveSettings();
    }

    /// <summary>次のタブ（Ctrl+Tab）・前のタブ（Ctrl+Shift+Tab）。端から端へ回る。</summary>
    [RelayCommand]
    private void NextTab() => StepTab(1);

    [RelayCommand]
    private void PreviousTab() => StepTab(-1);

    private void StepTab(int step)
    {
        if (ScreenTabs.Count <= 1)
            return;
        var index = (ScreenTabs.IndexOf(_activeTab) + step + ScreenTabs.Count) % ScreenTabs.Count;
        ActivateTab(ScreenTabs[index]);
    }

    /// <summary>保存するタブ（まだ前回のタブを開いていなければ、前回のものをそのまま）。</summary>
    private (List<ScreenTabState>? Tabs, int Active) TabsToSave()
    {
        if (_savedTabs is { } saved)
            return (saved, _savedActiveTab);
        if (_activeTab is null)
            return (null, 0);
        CaptureActiveTab();
        return ([.. ScreenTabs.Select(t => t.ToState())], ScreenTabs.IndexOf(_activeTab));
    }

    /// <summary>アプリを閉じるときに、今のタブの場所を保存する。</summary>
    public void SaveTabsForExit() => SaveSettings();
}
