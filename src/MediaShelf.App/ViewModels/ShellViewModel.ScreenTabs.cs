using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 画面のタブ（v0.71.0。2026-11-04 決定「画面のタブ（場所を覚えて切替、再生は共通）」、
/// 2026-11-05 ユーザー希望「タブ機能も付けてほしい」）。仮 UI。再起動での復元は 2026-11-10 にやめた（起動はホーム 1 つ）。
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

    /// <summary>このタブで前に見た画面（戻る・進むの先。新しいものが後ろ。2026-12-19）。</summary>
    public List<ScreenTab> PagesBack { get; init; } = [];
    public List<ScreenTab> PagesForward { get; init; } = [];
    public string? OpenMedia { get; set; }
    public string? OpenGroup { get; set; }

    /// <summary>表示を覚える今のフォルダー（フォルダーの階層で入ったフォルダー。2026-11-27）。</summary>
    public string? ScopeFolder { get; set; }
    public string Search { get; set; } = "";

    /// <summary>
    /// このタブで開いていたビューア（ほかのタブに移った間だけ。戻ると出し直す）。2026-11-12 ユーザー希望「ビュワーもタブで管理できるようにしたい」。
    /// </summary>
    public ParkedViewer? Viewer { get; set; }

    /// <summary>このタブで出していた音声の画面（ほかのタブに移った間だけ。再生は止めない）。</summary>
    public WorkContentsViewModel? Audio { get; set; }

    /// <summary>このタブの動画で絞っていた左の一覧（ほかのタブに移った間だけ。動画は止めずに流したまま）。</summary>
    public (IReadOnlyList<WorkRow>? List, string Label) MediaList { get; set; }

    /// <summary>一覧の場所の名前（見ている作品の名前にしている間に、ほかのタブから動画を止めたら戻す）。</summary>
    public (string Title, string Glyph, object? TileKey, string Path)? Place { get; set; }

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
}

/// <summary>ほかのタブに移った間しまっておくビューア（閉じずにページ・読み込んだ画像をそのまま持つ）。</summary>
public sealed record ParkedViewer(ViewerViewModel Viewer, WorkRow? Work, IReadOnlyList<WorkRow> Images, IReadOnlyList<WorkRow>? List, string ListLabel);

public sealed partial class ShellViewModel
{
    /// <summary>画面のタブ（左から順）。いつも 1 つ以上ある。</summary>
    public ObservableCollection<ScreenTab> ScreenTabs { get; } = [];

    private ScreenTab _activeTab = null!;


    /// <summary>タブを切り替えている間（検索の文字を戻しても一覧を作り直さない）。</summary>
    private bool _switchingTab;

    /// <summary>タブを切り替えているところ（画面の移動ではない）。</summary>
    internal bool IsSwitchingTab => _switchingTab;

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

    /// <summary>
    /// 起動したときはホームのタブ 1 つだけ（2026-11-10 ユーザー指定「アプリを開くと勝手に複数タブ開く。これやめてほしい」）。
    /// v0.71.0 から前回のタブを開き直していたが、やめた。設定に残っている前回のタブ（Tabs）は読まず、次に保存するときに消える。
    /// </summary>
    private void InitScreenTabs()
    {
        _activeTab = new ScreenTab { IsActive = true };
        ScreenTabs.Add(_activeTab);
        RefreshTabClose();
    }

    /// <summary>タブを選ぶ（今のタブの場所を覚えてから、そのタブの場所に移る）。</summary>
    private void ActivateTab(ScreenTab tab)
    {
        if (ReferenceEquals(tab, _activeTab) || !ScreenTabs.Contains(tab))
            return;
        CaptureActiveTab();
        ParkViewer(_activeTab);
        _activeTab.Audio = IsContentsOpen ? Contents : null;
        _activeTab.IsActive = false;
        _activeTab = tab;
        tab.IsActive = true;
        BeginViewedSwap();
        IsSheetExpanded = tab.Audio is { } audio && ReferenceEquals(audio, Contents); // 音声の画面も、開いたタブにいる間だけ
        ApplyTabState(tab);
        RestoreViewer(tab);
        if (IsVideoOpen || IsContentsOpen && Viewer is null)
            (_viewerList, _viewerListLabel) = tab.MediaList;
        EndViewedSwap();
        if (ViewedRow() is null)
            SetViewerCurrent(null);
        if (Player is { IsVideo: true })
            NotifyVideoShown(); // 動画は、開いたタブにいる間だけ出す
        OnPropertyChanged(nameof(ActiveTab));
        OnPropertyChanged(nameof(IsEditorShown)); // 編集の画面も、開いたタブにいる間だけ
        if (!IsEditorShown)
            Editor?.PauseVideo();
        SaveSettings();
        _ = LeaveViewerOnlyIfNothingOpenAsync(); // ビュワーだけで起動したあと、一覧のタブへ移った
    }

    /// <summary>今の場所を今のタブに写す。</summary>
    private void CaptureActiveTab() => CapturePlace(_activeTab);

    private void CapturePlace(ScreenTab tab)
    {
        tab.NavLabel = SelectedNav?.Label ?? "";
        tab.Location = _location;
        tab.Back = [.. _back.Reverse()];
        tab.Forward = [.. _forward.Reverse()];
        tab.OpenMedia = _openMedia;
        tab.OpenGroup = _openGroup;
        tab.ScopeFolder = _scopeFolder;
        tab.Search = SearchText ?? "";
    }

    /// <summary>タブの場所にする（項目・フォルダーの場所と履歴・グループ・検索）。</summary>
    private void ApplyTabState(ScreenTab tab)
    {
        var nav = NavOf(tab.NavLabel) ?? _nav.First(n => n.IsHome);
        _switchingTab = true;
        try
        {
            _location = tab.Location.RootId is { } root && root != FolderLocation.Disk && _roots.Count > 0 && _roots.All(r => r.Root.Id != root) ? FolderLocation.Top : tab.Location;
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
            if (_openMedia is not null)
                ApplyOpenMediaView();
            _openGroup = tab.OpenGroup;
            // 2026-11-27: タブのフォルダーに覚えた並べ替え・グループにする（新しいタブで開いたフォルダーのカードは OpenGroup がフォルダー）
            var scope = tab.ScopeFolder ?? (tab.OpenGroup is { } group && group.Contains(TreeRootMark) ? group : null);
            if (scope is not null)
            {
                SetFolderScope(scope);
                _openGroup = GroupBy == Services.GroupBy.Tree ? scope : null;
            }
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

    /// <summary>覚えた名前の項目（作者・タグのページも）。なくなっていれば null。</summary>
    private NavItem? NavOf(string label) => FindNav(label) ?? AuthorNavFromLabel(label) ?? TagNavFromLabel(label) ?? CollectionNavFromLabel(label);

    private NavItem? FindNav(string label) => _nav.FirstOrDefault(n => n.Label == label && IsNavReachable(n));

    /// <summary>今のタブの名前を今の場所に合わせる（項目・フォルダー・グループを移ったとき）。</summary>
    private void UpdateTabTitle()
    {
        if (_activeTab is null || _switchingTab || SelectedNav is null)
            return;
        var host = HostOf(SelectedNav);
        string title, path;
        if (!IsContentsOpen && (Viewer is not null || IsVideoFull) && ViewedRow() is { } viewed)
        {
            // 2026-11-12: ビューアを開いているタブは、見ている作品の名前。2026-11-13: 動画のプレイヤーも同じ（前は一覧の名前のままだった）
            _activeTab.Title = viewed.Title;
            _activeTab.Glyph = IsVideoFull ? ((char)0xE714).ToString() : _viewerWork is not null ? "\uE736" : "\uE8B9"; // 動画・本は読む・画像は写真
            _activeTab.TileKey = host;
            _activeTab.Path = $"{host.Label} › {viewed.Title}";
            return;
        }
        if (IsContentsOpen)
        {
            (_activeTab.Title, _activeTab.Glyph, _activeTab.TileKey) = (Contents!.Title, "\uE8D6", host);
            _activeTab.Path = $"{host.Label} › {Contents.Title}";
            return;
        }
        if (IsFolderMode && _location.RootId is not null)
        {
            var crumbs = Breadcrumbs ?? [];
            title = crumbs.Count > 0 ? crumbs[^1].Label : host.Label;
            path = string.Join(" › ", [host.Label, .. crumbs.Skip(1).Select(c => c.Label)]);
        }
        else if (IsTagView)
        {
            title = TagViewName;
            path = $"{host.Label} › {TagViewName}";
        }
        else if (IsCollectionView)
        {
            title = CollectionViewName;
            path = $"{host.Label} › {title}";
        }
        else if (IsAuthorView)
        {
            title = AuthorViewName; // メディアの札で絞っても、誰のページかが分かるように
            path = _openGroup is null ? $"{host.Label} › {AuthorViewName}" : $"{host.Label} › {AuthorViewName} › {GroupName(_openGroup)}";
        }
        else if (IsGalleryPage && IsInGroup)
        {
            title = _openGroup is not null ? OpenGroupName(_openGroup) : OpenMediaLabel;
            // 2026-11-22: フォルダーの階層は帯の区切りと同じ道筋（メディア別 › メディア › フォルダー › …）
            path = IsTreeView && GroupCrumbs is { Count: > 0 } crumbs && crumbs[0].Label == host.Label ? string.Join(" › ", crumbs.Select(c => c.Label))
                : IsTreeView && GroupCrumbs is { Count: > 0 } inner ? string.Join(" › ", [host.Label, .. inner.Select(c => c.Label)])
                : $"{host.Label} › {OpenGroupLabel}";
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
        _activeTab.Place = (title, host.Glyph, host, path);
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
            GroupCard group => new ScreenTab { NavLabel = nav, OpenMedia = _openMedia, OpenGroup = group.GroupKey, Search = SearchText ?? "" }, // フォルダーの階層はフォルダー
            _ => null,
        };
        if (tab is not null)
            AddTab(tab);
        else if (item is WorkRow { OpensInViewer: true } row)
            _ = OpenWorkInNewTabAsync(row);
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
            OpenMedia = tab.OpenMedia, OpenGroup = tab.OpenGroup, ScopeFolder = tab.ScopeFolder, Search = tab.Search,
            PagesBack = [.. tab.PagesBack], PagesForward = [.. tab.PagesForward],
        });
    }

    /// <summary>タブを閉じる（Ctrl+W・×・中クリック）。最後の 1 つは閉じない。今のタブなら右（なければ左）のタブを開く。</summary>
    [RelayCommand]
    private void CloseTab(ScreenTab? tab)
    {
        tab ??= _activeTab;
        if (ScreenTabs.Count <= 1 || !ScreenTabs.Contains(tab) || !LeaveEditor(tab))
            return;
        var index = ScreenTabs.IndexOf(tab);
        if (ReferenceEquals(tab, _activeTab))
        {
            var next = ScreenTabs[index + 1 < ScreenTabs.Count ? index + 1 : index - 1];
            ActivateTab(next);
        }
        DisposeParkedViewer(tab);
        ScreenTabs.Remove(tab);
        RefreshTabClose();
        SaveSettings();
    }

    /// <summary>
    /// タブをドラッグで並べ替える（2026-11-12 ユーザー希望「タブをドラッグで並べ替えたい」）。index は移したあとの位置。
    /// </summary>
    public void MoveTab(ScreenTab tab, int index)
    {
        var from = ScreenTabs.IndexOf(tab);
        if (from < 0)
            return;
        index = Math.Clamp(index, 0, ScreenTabs.Count - 1);
        if (from != index)
            ScreenTabs.Move(from, index);
    }

    /// <summary>ほかのタブを閉じる。</summary>
    [RelayCommand]
    private void CloseOtherTabs(ScreenTab? tab)
    {
        tab ??= _activeTab;
        if (_editorTab is { } editing && !ReferenceEquals(editing, tab) && !LeaveEditor(editing))
            return;
        ActivateTab(tab);
        foreach (var other in ScreenTabs.Where(t => !ReferenceEquals(t, tab)).ToList())
        {
            DisposeParkedViewer(other);
            ScreenTabs.Remove(other);
        }
        RefreshTabClose();
        SaveSettings();
    }

    // ---- タブごとのビューア（2026-11-12 ユーザー希望「ビュワーもタブで管理できるようにしたい」） ----

    /// <summary>今のビューアをタブにしまう（閉じない。続きからは今のページで保存しておく）。</summary>
    private void ParkViewer(ScreenTab tab)
    {
        ++_viewerOpen; // 読み込み中の作品は、ほかのタブに移ったら開かない
        _viewerLoadingId = null;
        ++_contentsOpen;
        if (IsVideoOpen || IsContentsOpen && Viewer is null)
        {
            tab.MediaList = (_viewerList, _viewerListLabel);
            _viewerList = null;
            _switchingTab = _syncingSelection = true; // しまうタブの名前は、見ている動画のまま残す
            ViewerCurrent = null;
            _switchingTab = _syncingSelection = false;
            return;
        }
        if (Viewer is not { } viewer)
            return;
        if (_viewerWork is { } book)
            SaveProgressOnLeaving(book.Work, viewer);
        tab.Viewer = new ParkedViewer(viewer, _viewerWork, _viewerImages, _viewerList, _viewerListLabel);
        _viewerWork = null;
        _viewerImages = [];
        _viewerList = null;
        // しまうタブの名前は、見ている作品のまま残す
        _switchingTab = true;
        _syncingSelection = true;
        try
        {
            Viewer = null;
            ViewerCurrent = null;
        }
        finally
        {
            _syncingSelection = false;
            _switchingTab = false;
        }
    }

    /// <summary>タブにしまったビューアを出し直す。</summary>
    private void RestoreViewer(ScreenTab tab)
    {
        if (tab.Viewer is not { } parked)
            return;
        tab.Viewer = null;
        BeginViewedSwap();
        (_viewerWork, _viewerImages, _viewerList, _viewerListLabel) = (parked.Work, parked.Images, parked.List, parked.ListLabel);
        Viewer = parked.Viewer;
        if (ViewedRow() is { } row)
            SetViewerCurrent(row);
        EndViewedSwap();
        UpdateTabTitle();
        _ = FollowPhoneAsync(); // しまっている間に、スマホで読み進めた
    }

    /// <summary>閉じるタブにしまってあったビューアと、流したままの動画を閉じる。</summary>
    private void DisposeParkedViewer(ScreenTab tab)
    {
        if (IsVideoAway && ReferenceEquals(tab, _playerTab))
            StopPlayer();
        if (tab.Viewer is not { } parked)
            return;
        tab.Viewer = null;
        if (parked.Work is { } book)
            SaveProgressOnLeaving(book.Work, parked.Viewer);
        parked.Viewer.Dispose();
    }

    /// <summary>作品を新しいタブのビューアで開く（右クリック・中クリック）。今のタブと同じ場所のタブを足してから開く。</summary>
    private async Task OpenWorkInNewTabAsync(WorkRow row)
    {
        CaptureActiveTab();
        var from = _activeTab;
        AddTab(new ScreenTab
        {
            NavLabel = from.NavLabel, Location = from.Location, Back = [.. from.Back], Forward = [.. from.Forward],
            OpenMedia = from.OpenMedia, OpenGroup = from.OpenGroup, ScopeFolder = from.ScopeFolder, Search = from.Search,
            PagesBack = [.. from.PagesBack], PagesForward = [.. from.PagesForward],
        });
        await OpenViewerAsync(row);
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

}
