using System.Windows;
using System.Windows.Threading;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// タブを別の窓へ移すときに持ち運ぶもの（2026-11-18 ユーザー希望「Google みたいに完全にタブで分離できるようにしてほしい」）。
/// Video は、移したタブで再生していた動画（元の窓で止めて位置を保存し、移した先で続きから開く）。Saved はその保存が済むまで。
/// </summary>
public sealed record TabTransfer(ScreenTab Tab, WorkRow? Video, Task Saved);

/// <summary>
/// 窓のまとまり（メインの窓と、タブを分けた窓。2026-11-18）。窓ごとに ShellViewModel を持ち、作品の一覧は読み直さずにメインの窓のものを共有する。
/// どれかの窓で作品が変わったら（お気に入り・タグ・名前の変更・再走査など）、ほかの窓もその一覧を受け取り直す。
/// 設定・作者別はメインの窓だけで開く。集める（サイト・ダウンロード）の画面はアプリに 1 つだけで、開いている窓へ画面ごと移す
/// （2026-11-25 ユーザー指摘「サイト、ダウンロードだとタブを分離できない」→「分けられるようにする」。前はメインの窓だけで開いていた）。
/// </summary>
public sealed class ShellWindowGroup
{
    private readonly List<ShellViewModel> _shells = [];

    public ShellWindowGroup(ShellViewModel main)
    {
        Main = main;
        main.Group = this;
        _shells.Add(main);
    }

    public ShellViewModel Main { get; }

    public IReadOnlyList<ShellViewModel> Shells => _shells;

    /// <summary>集める（サイト・ダウンロード）の画面を今出している窓（ShellView が入れる。どこにも出していなければ null）。</summary>
    public ShellViewModel? CollectHolder { get; set; }

    /// <summary>このまとまりに 1 つだけの集めるの画面（ShellView が作って入れる。型は画面の側のもの）と、それを今入れている画面。</summary>
    internal object? CollectView { get; set; }

    internal object? CollectViewHost { get; set; }

    /// <summary>窓を前に出してほしい（分けた窓から、集める・設定をメインの窓で開いたとき）。</summary>
    public event Action<ShellViewModel>? ActivateRequested;

    /// <summary>タブを分けた窓の ShellViewModel を作る（作品の一覧はメインの窓のものを使う）。</summary>
    public ShellViewModel CreateDetached()
    {
        var shell = Main.CreateDetachedShell();
        shell.Group = this;
        _shells.Add(shell);
        return shell;
    }

    /// <summary>分けた窓を閉じた。</summary>
    public void Remove(ShellViewModel shell)
    {
        if (!ReferenceEquals(shell, Main))
            _shells.Remove(shell);
    }

    /// <summary>sender の作品の一覧が変わった。ids は変わった作品（null なら全体が変わった）。</summary>
    internal void Publish(ShellViewModel sender, IReadOnlyCollection<string>? ids)
    {
        foreach (var shell in _shells.ToList())
        {
            if (!ReferenceEquals(shell, sender))
                shell.ScheduleAdopt(sender, ids);
        }
    }

    internal void RequestActivate(ShellViewModel shell) => ActivateRequested?.Invoke(shell);
}

public sealed partial class ShellViewModel
{
    /// <summary>窓のまとまり（窓が 1 つだけのテスト・見本の画面では null）。</summary>
    public ShellWindowGroup? Group { get; internal set; }

    /// <summary>タブを分けた窓（サイドバーを出さない。設定は保存しない）。</summary>
    public bool IsDetachedWindow { get; private init; }

    /// <summary>窓を閉じた（あとから届いた一覧の知らせを受け取らない）。</summary>
    private bool _windowClosed;

    /// <summary>ほかの窓の一覧を受け取っている間（受け取ったことを、また知らせ返さない）。</summary>
    private bool _adopting;

    /// <summary>
    /// 分けた窓で、移したタブをまだ入れていない（2026-11-25 ユーザー指摘「まだ引き出す瞬間が少し重い。タブを外すとききゅっとなる」）。
    /// 前は作ったときに最初の画面（メディア別のカード）の一覧を作り、すぐに移したタブの画面に作り直していた（本物の 51 万件で 0.8 秒）。
    /// </summary>
    private bool _awaitingFirstTab;

    internal ShellViewModel CreateDetachedShell()
    {
        var shell = new ShellViewModel(_library, _opener, _dialogs, _thumbnails, _settings, _clipboard, _dataDirectory, _players, _games, _flashPlayer, _drives)
        {
            IsDetachedWindow = true,
            _awaitingFirstTab = true,
            RefreshFoldersOnOpen = RefreshFoldersOnOpen,
            WatchFileChanges = WatchFileChanges,
            ScrubVideoCards = ScrubVideoCards,
            YieldSaves = YieldSaves,
            WarmVideo = WarmVideo,
            PinnedSource = PinnedSource,
            TabsInSidebar = TabsInSidebar,
            DateRail = DateRail,
            FallbackLibraryHome = FallbackLibraryHome,
            _libraryHome = _libraryHome,
            Create = Create,
        };
        shell.WatchJobs(Jobs);
        shell._pinned = _pinned;
        shell._places = _places;
        shell._collectionNames = _collectionNames;
        shell._closedGroups.UnionWith(_closedGroups);
        shell.KeyMap = KeyMap;
        shell._recentFolders.AddRange(_recentFolders);
        shell._lastDuplicates = _lastDuplicates;
        shell.AdoptLibrary(this, null);
        shell.StatusText = ""; // 作ったときの「フォルダーを追加すると…」は、一覧を受け取った分けた窓には当てはまらない
        return shell;
    }

    /// <summary>
    /// メインの窓だけで開く項目（設定・コミケモード）。集める（サイト・ダウンロード）は 2026-11-25 から分けた窓でも開ける
    /// （画面は 1 つだけで、開いた窓へ移す。ほかの窓がサイト・ダウンロードを出していれば、その窓を前に出す。OnSelectedNavChanged）。
    /// 作者別は 2026-12-16 から（棚を窓ごとに作るようにした）。
    /// </summary>
    private static bool IsMainOnly(NavItem? nav) => nav is { IsSettings: true } or { IsComike: true } or { IsShoot: true } or { IsEventGuide: true };

    /// <summary>タブを帯の外へ出して、別の窓に分けられるか（タブが 2 つ以上・メインの窓だけの画面でない）。</summary>
    public bool CanDetachTab(ScreenTab tab) =>
        Group is not null && !IsViewerOnly && ScreenTabs.Count > 1 && ScreenTabs.Contains(tab)
        && !ReferenceEquals(tab, _editorTab) && !IsMainOnly(ReferenceEquals(tab, _activeTab) ? SelectedNav : FindNav(tab.NavLabel));

    /// <summary>
    /// タブをこの窓から外して、別の窓へ持ち運べるようにする。今のタブなら、場所を覚えてビューアをしまい、となりのタブを開く。
    /// 再生中の動画は止めて位置を保存する（移した先で続きから開く）。allowLast は最後のタブも外す（窓ごと別の窓へ入れるとき。このあと窓を閉じる）。
    /// </summary>
    public TabTransfer? TakeTab(ScreenTab tab, bool allowLast = false)
    {
        if (!ScreenTabs.Contains(tab) || (ScreenTabs.Count <= 1 && !allowLast) || ReferenceEquals(tab, _editorTab)) // 編集しているタブは動かさない
            return null;
        WorkRow? video = null;
        if (Player is { IsVideo: true } && ReferenceEquals(tab, _playerTab))
        {
            video = _playerWork;
            StopPlayer();
        }
        if (ReferenceEquals(tab, _activeTab))
        {
            if (ScreenTabs.Count > 1)
            {
                var index = ScreenTabs.IndexOf(tab);
                ActivateTab(ScreenTabs[index + 1 < ScreenTabs.Count ? index + 1 : index - 1]); // 場所を覚え、ビューアをしまってから移る
            }
            else
            {
                CaptureActiveTab();
                ParkViewer(tab);
                _activeTab = new ScreenTab(); // この窓はこのあと閉じる。外したタブに、この窓の場所を書き込まないように
            }
        }
        ScreenTabs.Remove(tab);
        tab.IsActive = false;
        RefreshTabClose();
        return new TabTransfer(tab, video, _progressSave);
    }

    /// <summary>
    /// ほかの窓から移したタブを入れて開く。index は入れる位置（負なら右端）。replaceStart は、窓を作ったときのホームのタブを除く（分けた窓）。
    /// </summary>
    public void AttachTab(TabTransfer transfer, int index = -1, bool replaceStart = false)
    {
        var tab = transfer.Tab;
        _awaitingFirstTab = false; // ここから一覧を作る（ActivateTab の中で 1 回）
        var start = replaceStart ? ScreenTabs.ToList() : [];
        if (tab.Viewer is { } parked)
            tab.Viewer = parked with { Work = parked.Work is null ? null : OwnRow(parked.Work), Images = [.. parked.Images.Select(OwnRow)], List = parked.List?.Select(OwnRow).ToList() };
        CaptureActiveTab();
        ScreenTabs.Insert(index < 0 ? ScreenTabs.Count : Math.Min(index, ScreenTabs.Count), tab);
        RefreshTabClose();
        ActivateTab(tab);
        foreach (var old in start)
        {
            DisposeParkedViewer(old);
            ScreenTabs.Remove(old);
        }
        RefreshTabClose();
        if (transfer.Video is { } video)
            _ = ResumeVideoAsync(video, transfer.Saved);
    }

    /// <summary>移した先で、動画を続きから開く（元の窓の位置の保存が済んでから）。</summary>
    private async Task ResumeVideoAsync(WorkRow video, Task saved)
    {
        await saved;
        if (IsLoose(video.Work))
            await OpenLooseRowAsync(video); // ライブラリの外の動画（続きからの位置は残さない）
        else
            await OpenPlayerAsync(OwnRow(video));
    }

    /// <summary>
    /// この窓の一覧の項目（ほかの窓の項目を、この窓のものに置き換える。お気に入りなどの変化がこの窓に届くように）。
    /// ライブラリの外のファイルはそのまま使う。
    /// </summary>
    private WorkRow OwnRow(WorkRow row) => IsLoose(row.Work) ? row : RowFor(row.Work);

    /// <summary>窓を閉じた: 再生を止めて位置を保存し、ビューアを閉じ、まとまりから外れる。</summary>
    public void ReleaseWindow()
    {
        if (_windowClosed)
            return;
        _windowClosed = true;
        StopFolderWatcher();
        HideHoverPreview();
        StopPlayer();
        DisposeViewer();
        DropEditor();
        Jobs.Updated -= OnJobsUpdated; // 列は最初の窓のもので、この窓より長く残る
        ForgetUndo(); // この窓の取り消しの履歴（2026-11-20）
        foreach (var tab in ScreenTabs)
            DisposeParkedViewer(tab);
        Group?.Remove(this);
        if (!_progressSave.Wait(TimeSpan.FromSeconds(5)))
            MediaShelf.App.Collect.CrashLog.Write("分けた窓を閉じる 続きからの位置の保存が 5 秒で終わらなかった");
    }

    /// <summary>作品の一覧が変わったことを、ほかの窓に知らせる。</summary>
    private void PublishLibrary(IReadOnlyCollection<string>? ids = null)
    {
        if (!_adopting)
            Group?.Publish(this, ids);
    }

    private ShellViewModel? _adoptFrom;
    private HashSet<string>? _adoptIds = [];

    /// <summary>ほかの窓の一覧を受け取る（続けて届いた知らせはまとめ、画面の処理が空いたときに一度だけ受け取る）。</summary>
    internal void ScheduleAdopt(ShellViewModel source, IReadOnlyCollection<string>? ids)
    {
        if (_windowClosed)
            return;
        var pending = _adoptFrom is not null;
        _adoptFrom = source;
        if (ids is null)
            _adoptIds = null;
        else
            _adoptIds?.UnionWith(ids);
        if (!pending)
            Post(AdoptPending, DispatcherPriority.Background);
    }

    /// <summary>アプリの画面のスレッドなら、今の処理が済んでから行う。それ以外（テスト）ではその場で行う。</summary>
    private static void Post(Action action, DispatcherPriority priority)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && dispatcher.CheckAccess())
            dispatcher.BeginInvoke(priority, action);
        else
            action();
    }

    private void AdoptPending()
    {
        var (source, ids) = (_adoptFrom, _adoptIds);
        (_adoptFrom, _adoptIds) = (null, []);
        if (source is not null && !_windowClosed)
            AdoptLibrary(source, ids);
    }

    /// <summary>
    /// source の作品の一覧を受け取る。ルートとフォルダーの扱いが同じで、変わった作品が分かっているときは、その作品の項目だけを作り直す
    /// （全体を作り直すと、28 万件規模では一瞬止まる）。
    /// </summary>
    private void AdoptLibrary(ShellViewModel source, IReadOnlyCollection<string>? ids)
    {
        Services.UiActivity.Mark("AdoptLibrary"); // 2026-11-20 フリーズ対策の見張り（分けた窓の一覧を作り直す。#7）
        _adopting = true;
        try
        {
            Interlocked.Increment(ref _worksVersion);
            var index = Volatile.Read(ref source._tagIndex);
            var tags = source.TagItems.Select(t => t.Info).ToList();
            if (ids is not null && ReferenceEquals(_roots, source._roots) && ReferenceEquals(_policies, source._policies)
                && ReferenceEquals(FolderFormatList, source.FolderFormatList))
            {
                // 2026-11-20 フリーズ対策 #2: 元の窓と同じ差分の処理（変わった作品の行だけを差し替え・入れ直し、タブの件数は足し引きする）
                var changes = AdoptedChanges(source, ids);
                SetAllWorks(source._allWorks, changes);
                Volatile.Write(ref _tagIndex, index);
                TagItems = MakeTagItems(tags);
                RefreshTagFilters();
                RefreshMediaFilters();
                ApplyWorkChanges(changes);
                return;
            }
            Volatile.Write(ref _tagIndex, index);
            Apply((source._roots, source._allWorks, source._policies, tags, source.FolderFormatList));
            Volatile.Write(ref _tagIndex, index); // Apply の中で数え直していなければ、元の窓の索引を使う
        }
        finally
        {
            _adopting = false;
        }
    }

    /// <summary>分けた窓で変えたビューアの読み方・音量を、メインの窓に渡して保存する（分けた窓は設定ファイルに書かない）。</summary>
    private void AdoptSharedOptions(ReaderOptions reader, SavedVolume volume)
    {
        if (_readerOptions == reader && _playerVolume.Equals(volume))
            return;
        (_readerOptions, _playerVolume) = (reader, volume);
        SaveSettings();
    }

    /// <summary>
    /// 分けた窓で、メインの窓だけの項目（設定・コミケモード）を選んだ: メインの窓の新しいタブで開き、この窓は前の画面に戻す。
    /// サイトを選んだとき、ほかの窓がサイトを出していれば、その窓でその画面にして前に出し、この窓は前の画面に戻す
    /// （2026-11-25。画面は 1 つだけなので。タブの切り替え・ほかの窓から移したタブでは戻さず、画面をこの窓へ移す）。
    /// </summary>
    partial void OnSelectedNavChanged(NavItem oldValue, NavItem newValue)
    {
        if (Group is not { } group)
            return;
        if (newValue is { IsCollect: true } && oldValue is not { IsCollect: true } && !_switchingTab
            && group.CollectHolder is { IsCollectPage: true } holder && !ReferenceEquals(holder, this) && group.Shells.Contains(holder))
        {
            var from = oldValue ?? _nav.First(n => n.IsHome);
            var page = newValue.Label;
            void ToHolder()
            {
                ReturnTo(from);
                holder.ShowNavPage(page);
                group.RequestActivate(holder);
            }
            Post(ToHolder, DispatcherPriority.Normal);
            return;
        }
        if (!IsDetachedWindow || !IsMainOnly(newValue))
            return;
        var back = oldValue is not null && !IsMainOnly(oldValue) ? oldValue : _nav.First(n => n.IsHome);
        var label = newValue.Label;
        void Redirect()
        {
            ReturnTo(back);
            if (group.Main.NavItems.FirstOrDefault(n => n.Label == label) is { } nav)
                group.Main.OpenNavInNewTabCommand.Execute(nav);
            group.RequestActivate(group.Main);
        }
        Post(Redirect, DispatcherPriority.Normal);
    }
}
