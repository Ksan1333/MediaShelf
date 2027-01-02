using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// ナビゲーションの項目。Glyph は Segoe Fluent Icons の文字。Filter が null の項目は未実装（選べない）。
/// Section ごとに見出しを付けて表示する（空の Section は見出しなし）。IsFolderBrowser はフォルダー画面（エクスプローラーと同じ操作で行き来する）。
/// </summary>
public sealed record NavItem(string Section, string Label, string Glyph, Func<WorkSummary, bool>? Filter, bool IsFolderBrowser = false,
    string? Description = null, MediaDefinition? Media = null, string? Host = null, string? TabLabel = null)
{
    /// <summary>
    /// 左の一覧には出さず、Host（左の一覧の項目の名前）の画面の中のタブとして出す（v0.66.0。要確認は受信箱、一括命名は整理の中）。
    /// TabLabel はタブに出す名前（なければ Label）。
    /// </summary>
    public bool IsTab => Host is not null;

    /// <summary>メディアの定義の項目（v0.54.0）。名前は変えられるので、見分けるときは Media.Id を使う。</summary>
    public bool IsMedia => Media is not null;

    /// <summary>メディアの色の元（<see cref="MediaTone"/>）。</summary>
    public MediaTone? Tone { get; init; }

    /// <summary>アイコンが絵文字（D20。v0.55.0）。</summary>
    public bool IsEmojiGlyph => Media?.IsEmojiIcon == true;

    /// <summary>作品の一覧を出す画面か（それ以外は設定画面・準備中の画面）。</summary>
    public bool IsGallery => Filter is not null;

    public bool IsSettings => Label == "設定";

    /// <summary>左の一覧ではなく、下の段に小さく出す項目（ガイド・設定。2026-11-10）。</summary>
    public bool IsFooter => Label is "設定";

    public bool IsTags => Label == ShellViewModel.TagsLabel;

    /// <summary>作者のカードの画面（v1.15.0）。1 人の作者の画面は Host が「作者」の項目。</summary>
    public bool IsAuthors => Label == ShellViewModel.AuthorsLabel && Host is null;

    /// <summary>受信箱（§5.10）: 受信箱のフォルダーの、まだ確認していない作品。</summary>
    public bool IsInbox => Label == "新着の整理";

    /// <summary>バックアップの画面（v0.79.0: 整理の画面をやめ、バックアップへの反映・削除予定・中断した操作だけをここに出す）。</summary>
    public bool IsBackup => Label == "バックアップ";

    /// <summary>重複ファイルの画面（v1.12.0）。</summary>
    public bool IsDuplicates => Label == "重複";

    /// <summary>お手入れ（2026-12-16。バックアップ・重複・掃除のカード）と、その中の掃除。</summary>
    public bool IsCare => Label == ShellViewModel.CareLabel;

    public bool IsCleanup => Label == ShellViewModel.CleanupLabel && Host == ShellViewModel.CareLabel;

    /// <summary>おすすめ（2026-12-20）。</summary>
    public bool IsRecommend => Label == ShellViewModel.RecommendLabel;

    /// <summary>コレクションの一覧（2026-12-20）。1 つの中身の画面は Host が「コレクション」の項目。</summary>
    public bool IsCollections => Label == ShellViewModel.CollectionsLabel && Host is null;

    /// <summary>見た・読んだ記録の集計（2026-12-20）。</summary>
    public bool IsStats => Label == ShellViewModel.StatsLabel;

    /// <summary>ファイルの見張り（2026-12-20。お手入れの中）。</summary>
    public bool IsWatch => Label == ShellViewModel.WatchLabel;

    /// <summary>容量を減らす（お手入れの中）。</summary>
    public bool IsShrink => Label == ShellViewModel.ShrinkLabel;

    /// <summary>スマホから見る（2026-11-30。サーバーの設定のページ。Remote/RemotePage）。</summary>
    public bool IsRemote => Label == ShellViewModel.RemoteLabel;

    /// <summary>コミケモード（2026-12-15。Collect/ComikePage）。</summary>
    public bool IsComike => Label == ShellViewModel.ComikeLabel;

    /// <summary>撮影会・コスプレイベントの日程（2026-12-23。Collect/ShootPage）。</summary>
    public bool IsShoot => Label == ShellViewModel.ShootLabel;

    /// <summary>コミケのお役立ち情報（2026-12-23）。</summary>
    public bool IsEventGuide => Label == ShellViewModel.EventGuideLabel;

    /// <summary>データの救出（2026-12-19。RecoveryPage）。</summary>
    public bool IsRecovery => Label == ShellViewModel.RecoveryLabel;

    /// <summary>はじめの準備（2026-12-25。LibrarySetupPage）。</summary>
    public bool IsLibrarySetup => Label == ShellViewModel.LibrarySetupLabel;

    /// <summary>作るの画面（2026-12-16。Kiln の統合）: 生成・生成結果・プロンプト・モデルと、生成の中の GPU の温度・ガイド。</summary>
    public bool IsCreate => (Section == ShellViewModel.CreateSection || Host is ShellViewModel.GenerateLabel or ShellViewModel.PromptsLabel) && Label != ShellViewModel.CreateSitesLabel;

    /// <summary>集めるの画面（MediaPick の統合の段階3。2026-11-11）: サイトとダウンロード。同じ見出しの「新着の整理」は、ライブラリの一覧の画面。</summary>
    public bool IsCollect => Section == ShellViewModel.CollectSection && !IsInbox || Label == ShellViewModel.CreateSitesLabel; // AIのサイトは、集めるのサイトの画面で出す

    /// <summary>ホーム（v0.57.0）。</summary>
    public bool IsHome => Label == "ホーム";
}

/// <summary>設定の「ルート」の 1 行（v0.57.0 からサイドバーには出さない）。Path は今のパス（つながっていなければ空）。</summary>
public sealed record RootRow(string Name, string Path, int WorkCount, string StateLabel, string Id = "")
{
    public string WorkCountText => $"{WorkCount:N0} 作品";
}

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly LibraryService _library;
    private readonly IFileOpener _opener;

    /// <summary>裏で読んだドライブの一覧・名前・空き（2026-11-20 フリーズ対策 #3。分けた窓とも同じものを使う）。</summary>
    private readonly DriveCache _drives;
    private readonly IDialogService _dialogs;
    private readonly ThumbnailService? _thumbnails;
    private readonly ViewSettingsStore? _settings;
    private readonly IClipboardService _clipboard;
    private readonly string? _dataDirectory;
    private IReadOnlyList<WorkSummary> _allWorks = [];
    private IReadOnlyList<RootStatus> _roots = [];
    private FolderPolicyResolver _policies = FolderPolicyResolver.Empty;

    /// <summary>グループ化の順序（種類はナビゲーションと同じ順）。</summary>
    private static readonly MediaKind[] KindOrder =
        [MediaKind.Video, MediaKind.Manga, MediaKind.Audio, MediaKind.Game, MediaKind.Image, MediaKind.Mixed];

    public ShellViewModel(LibraryService library, IFileOpener opener, IDialogService dialogs,
        ThumbnailService? thumbnails = null, ViewSettingsStore? settings = null, IClipboardService? clipboard = null,
        string? dataDirectory = null, IMediaPlayerFactory? players = null, IGameLauncher? games = null, string? flashPlayer = null,
        DriveCache? drives = null)
    {
        _library = library;
        _drives = drives ?? DriveCache.Inline(); // テスト・見本の画面は前と同じく、使うところで読む（アプリは AppComposition が裏で読むものを渡す）
        _players = players;
        _games = games;
        _flashPlayer = flashPlayer;
        _dataDirectory = dataDirectory;
        if (!string.IsNullOrEmpty(dataDirectory))
        {
            library.Sorting ??= new SortingRecord(dataDirectory);
            library.Covers ??= new WorkCovers(dataDirectory);
        }
        _clipboard = clipboard ?? new WpfClipboardService();
        _opener = opener;
        _dialogs = dialogs;
        _thumbnails = thumbnails;
        var view = settings?.Load() ?? new ViewSettings();
        // サイドバーの絞り込みが見るので、一覧を作る前に読む
        var isNew = settings is { Exists: false };
        _features = new FeatureFlags(view.Features, existing: !isNew);
        WatchJobs();
        IsChoosingFeatures = isNew || view.AskFeatures;
        _phoneAutostart = view.PhoneAutostart;
        // 画面構成は §4。セクション分けはユーザー指定（2026-10-28）
        _nav =
        [
            new("", "ホーム", "", null), // v0.57.0: 続きから・最近追加・お気に入り・最近使った（ShellViewModel.Home.cs）
            // v0.69.0（2026-11-05 ユーザー希望「サイドバーのフォルダをホームと同じセクションに」）: フォルダー画面はホームの下（見出しなし）
            new("ライブラリ", "フォルダー", "", w => IsInShownMedia(w), IsFolderBrowser: true), // 2026-11-12 ユーザー指示「フォルダー画面もメディアで登録したファイルのみだしてください」: 隠していないメディアに入る作品だけ
            // v0.79.0（2026-11-06 ユーザー指定「[ホーム、フォルダ、受信箱、バックアップ] ライブラリ[すべて、メディア…] コレクション[タグ] アプリ[ガイド、設定]」）:
            // 仕分けの見出しと整理の画面（移動の計画・タグの規則）はなくした。受信箱とバックアップはホームの下（見出しなし）。要確認は受信箱の中のタブ（Host）
            // v0.72.0（2026-11-05 ユーザー回答「隠したメディアは出さない」）: 隠したメディアだけに入る作品は出さない（ホームと同じ）。どのメディアにもない作品は出す（「その他」）
            // 2026-11-11 ユーザー指定「ライブラリセクションをすべて、メディア別、作者別、タグ別としてまとめて」「全ては消してフォルダを持ってこよう」:
            // ライブラリは フォルダー・メディア別・作者別（2026-12-16 にタグ別を外した）。「すべて」は「メディア別」にした（メディアのカードが並ぶ画面）。
            // メディアは左の一覧に出さず、メディア別のカードから入る（入っているあいだ左の一覧はメディア別を選んで見せる）
            new("ライブラリ", MediaHubLabel, "", w => IsInShownMedia(w) || !IsInAnyMedia(w)),
            // v0.54.0: ここにメディアの定義（画像・動画・ドキュメント・音声・ゲーム…）を DB の並びで入れる（LoadMedia。D1: アニメは無い）
            // v0.60.0: 「棚」はまだ使えないので、サイドバーから外した（できたら戻す。P1-4）
            // 2026-11-10 ユーザー指定「やっぱりバックアップ・重複はサイドバーに出そう。サイドバーがごちゃついてるので直してほしい」:
            // ホームのタブ（v1.12.0 の途中）をやめ、見出し「ツール」に。ガイドと設定は一覧の下の段（NavItem.IsFooter。見出し「アプリ」はなくした）
            // v1.8.0（2026-11-09 ユーザー指定「サイドバーのタグをホーム、フォルダ、受信箱、バックアップのセクションに」）: 見出し「コレクション」はなくした
            // v1.15.0（2026-11-11 ユーザー希望「作者ごとにメディアを横断して確認できる機能」・決定「左の一覧に作者」）
            new("ライブラリ", AuthorsLabel, "", null),
            new("ライブラリ", RecommendLabel, "\uE82F", null), // 2026-12-20
            new("ライブラリ", CollectionsLabel, "\uE81E", null), // 2026-12-20
            // 2026-12-16: サイドバーから外した（設定の「タグ」から開く。IsNavShown）
            new("", TagsLabel, "", null),
            // 2026-12-23 ユーザー決定（「サイドバーをもっと虹色になるように並べたい」）: ライブラリ（青）→ イベント（緑）→ 作る（橙）→ 集める（赤）→ ツール（紫）→ PC（白）。
            // いちばん使うライブラリを上に残す向きの虹。色は NavTiles
            // 2026-12-23 ユーザー決定: コミケモード（2026-12-15。ツールの中だった）をコミケ以外の即売会にも広げて、「イベント」の見出しに
            new(EventSection, ComikeLabel, "", null),
            new(EventSection, ShootLabel, "\uE722", null),
            new(EventSection, EventGuideLabel, "\uE946", null),
            // 2026-12-16: 作る（Kiln の統合）。GPU の温度はサイドバーの下のカードから、ガイドは生成の画面から開く
            // 2027-01-02 ユーザー「作るをサイト、生成、生成結果、プロンプト・モデル、記録の並びに変えて、プロンプトとモデルを一緒にしてほしい」
            new(CreateSection, CreateSitesLabel, "\uE774", null),
            new(CreateSection, GenerateLabel, "\uE945", null),
            new(CreateSection, ResultsLabel, "\uE91B", null),
            new(CreateSection, PromptsLabel, "\uE8D2", null, TabLabel: "プロンプト"),
            new("", ModelsLabel, "\uE7B8", null, Host: PromptsLabel),
            new(CreateSection, TrendsLabel, "\uE9F9", null),
            new("", HeatLabel, "\uE9CA", null, Host: GenerateLabel),
            new("", GuideLabel, "\uE82D", null, Host: GenerateLabel),
            // MediaPick の統合の段階3（2026-11-11）: 左の一覧に「集める」の欄（サイト。ダウンロードは 2026-12-22 からサイトの右の欄。移行計画の画面イメージ①）
            new(CollectSection, SitesLabel, "", null),
            new(CollectSection, "新着の整理", "", w => w.IsInInbox, TabLabel: "新しく入った作品"),
            new("", "要確認", "", w => w.NeedsReview || w.Kind == MediaKind.Mixed || !IsInAnyMedia(w), Host: "新着の整理"),
            // 2026-12-17 ユーザー指定「ツールの並びをお手入れ、スマホから見る、コミケモードにしよう。新着の整理は集めるの３つ目に」
            // 2026-12-16 ユーザー「バックアップと重複がなんかいまいち…まとめちゃうのどうかな？」: 「お手入れ」1 つにし、中の 3 つ（掃除は設定から移した）はカードから開く
            new("ツール", CareLabel, "\uE90F", null),
            // 2026-12-19 ユーザー決定: データの救出。今ある行の位置を変えないように、最後に足す
            new("ツール", RecoveryLabel, "\uE95E", null),
            new("ツール", StatsLabel, "\uE9D2", null), // 2026-12-20
            new("ツール", LibrarySetupLabel, "\uE7B8", null), // 2026-12-25
            new("", BackupLabel, "\uE895", null, Host: CareLabel),
            new("", DuplicatesHubLabel, "\uE8C8", null, Host: CareLabel),
            new("", CleanupLabel, "\uEA99", null, Host: CareLabel),
            new("", WatchLabel, "\uE9D9", null, Host: CareLabel),
            new("", ShrinkLabel, "\uE73F", null, Host: CareLabel),
            // 2027-01-02 ユーザー「お手入れにスマホから見るを入れてくれますか」（前は「ツール」の 2 つ目）
            new("", RemoteLabel, "\uE8EA", null, Host: CareLabel),
            new("", "設定", "", null),
        ];
        var nav = new ListCollectionView(_nav);
        nav.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NavItem.Section)));
        nav.Filter = o => o is NavItem item && IsNavShown(item);
        NavView = nav;
        SearchText = "";
        TagSearchText = "";
        TagItems = [];
        InitFilters();
        Works = [];
        Items = [];
        Rows = [];
        Breadcrumbs = [];
        CardSize = view.CardSize;
        GroupBy = view.GroupBy;
        GroupDisplay = view.GroupDisplay;
        IsGridView = view.IsGridView;
        IsMasonry = view.Masonry;
        BlurEnabled = view.BlurEnabled;
        BlurFrom = view.BlurFrom;
        BlurStrength = view.BlurStrength;
        RevealOnHover = view.RevealOnHover;
        ShowAgeBadges = view.ShowAgeBadges;
        ShowRatings = view.ShowRatings;
        ShowBookmarks = view.ShowBookmarks;
        SortBy = view.SortBy;
        SortDescending = view.SortDescending;
        LoadMediaViews(view); // v0.64.0: 上の代入で覚えた途中の値を、読んだ共通の表示で置き換える
        _readerOptions = new ReaderOptions(view.ReaderSpread, view.ReaderRightToLeft, view.ReaderCoverAlone,
            ViewerViewModel.SlideshowChoices.Contains(view.ReaderSlideshowSeconds) ? view.ReaderSlideshowSeconds : 5);
        _playerVolume = SavedVolume.Of(view.PlayerVolume, view.AudioBoost, view.VideoBoost);
        _readingTextSize = Math.Clamp(view.ReadingTextSize, 13, 30);
        ShowsCaptions = view.ShowCaptions;
        HidesAudioList = view.AudioListHidden;
        IsInboxPreview = view.InboxPane;
        _inboxGrouping = Enum.IsDefined(view.InboxGrouping) ? view.InboxGrouping : InboxGrouping.Media;
        _folderGrouping = view.FolderGrouping is { } folderGrouping && Enum.IsDefined(folderGrouping) ? folderGrouping : null;
        IsSidebarCollapsed = view.SidebarCollapsed;
        TabsInSidebar = view.SideTabs;
        DateRail = view.DateRail;
        _libraryHome.Path = string.IsNullOrWhiteSpace(view.LibraryHome) ? null : view.LibraryHome;
        _closedGroups.UnionWith(view.ClosedSideGroups ?? []);
        _places = [.. view.PinnedPlaces ?? []];
        KeyMap = new KeyMap(view.Keys);
        _recentFolders.AddRange(view.RecentFolders ?? []);
        _lastDuplicates = view.LastDuplicates;
        _lastWatch = view.LastWatch;
        _lastShrink = view.LastShrink;
        _shrinkFolders.AddRange(view.ShrinkFolders ?? []);
        _shrinkKeepDays = view.ShrinkKeepDays;
        _shrinkFitScreen = view.ShrinkFitScreen;
        WatchWhenIdle = view.WatchWhenIdle;
        _recommendOff.UnionWith(view.RecommendOff ?? []);
        LockMinutes = view.LockMinutes;
        HideLockedNames = view.HideLockedNames;
        _photoRec = view.PhotoRec;
        _contentFolders.AddRange(view.ContentFolders ?? []);
        _awayLimitDays = view.AwayLimitDays;
        _speechFolders.AddRange(view.SpeechFolders ?? []);
        HoverToPreview = view.HoverToPreview;
        _checkNewReleases = view.CheckNewReleases;
        (_checkShopNews, _findAuthorShops, _shopNewsAdult) = (view.CheckShopNews, view.FindAuthorShops, view.ShopNewsAdult);
        _checkEvents = view.CheckEvents;
        _checkShoots = view.CheckShoots;
        _lookUpSeriesNames = view.LookUpSeriesNames;
        _lookUpDlsiteInfo = view.LookUpDlsiteInfo;
        (_lookUpBookInfo, _lookUpBooksOnHitomi, _bookMedia) = (view.LookUpBookInfo, view.LookUpBooksOnHitomi, view.BookMedia);
        SplitWithGallery = view.SplitWithGallery; // 2026-11-22: ギャラリーと並べる
        (_collectionSort, _collectionSortDescending) = (view.CollectionSort, view.CollectionSortDescending);
        SplitRatio = ClampSplitRatio(view.SplitRatio);
        ShowWorkInfoOnOpen = view.ShowWorkInfo;
        DetailsPaneOn = view.ShowDetailsPane; // 2026-11-22: 詳細ペイン
        AutoNextWork = view.AutoNextWork;
        AiTagWhenRegistered = view.AiTagWhenRegistered;
        (WritesFileMemos, _memosSince) = (view.WritesFileMemos, view.MemosSince);
        WorksChanged += SyncMemosSoon;
        _recentDestinations = [.. view.RecentDestinations ?? []];
        _duplicateFolders.AddRange(view.DuplicateFolders ?? []); // v1.12.0: 重複を探すフォルダー
        _duplicateOffFolders.UnionWith((view.DuplicateOffFolders ?? []).Intersect(_duplicateFolders, StringComparer.OrdinalIgnoreCase));
        _mirrorOffPairs.UnionWith(view.BackupOffPairs ?? []);
        LoadDuplicateRules(view.DuplicateRulesOff); // 2026-11-20 重複画面の段階②: 自動で選ぶの外した規則
        FindSimilarVideos = view.DuplicateSimilarVideos;
        FindSimilarImages = view.DuplicateSimilarImages; // 2026-11-24: 似ている画像も探すか
        LoadDuplicateKeepFolders(view.DuplicateKeepFolders); // 同じ日の段階③: 残す側のフォルダー（探すフォルダーを読んだあと）
        LoadDuplicateExcludedFolders(view.DuplicateExcludedFolders); // 2026-11-21: 重複を探さないフォルダー（探すフォルダーを読んだあと）
        LoadIgnoredDuplicates(view.IgnoredDuplicates); // 同じ日: 無視した重複の組
        _recycleJournalChecked = view.RecycleJournalChecked; // 2026-11-22: ごみ箱へ移したのに DB に残った分を、操作の記録から確かめたか
        WorksChanged += ReadMediaAges; // 2027-01-02: メディアのアイコンの色は、中の作品の年齢区分で決まる
        var legacyLibraryItems = LoadMedia(view);
        var groupingDefaults = view.ViewDefaultsVersion < ViewSettings.FolderGroupingDefaultsVersion && ApplyFolderGroupingDefaults();
        groupingDefaults |= view.ViewDefaultsVersion < ViewSettings.FolderTreeDefaultsVersion && ApplyFolderTreeDefaults(); // 2026-11-22: フォルダーの階層
        groupingDefaults |= view.ViewDefaultsVersion < ViewSettings.FlatAudioDefaultsVersion && ApplyFlatAudioDefaults(); // 2027-01-02: 音声は平らに
        RefreshAiModelState(); // v0.61.0: 訳はアプリの Danbooru 対応表だけを使う（設定で書く訳の行は読まない）
        _pendingRescans.UnionWith(view.PendingRescans ?? []);
        _titleRulesVersion = view.TitleRulesVersion;
        _autoTagsRemoved = view.AutoTagsRemoved;
        _tagCommonLimit = view.TagCommonLimit;
        _scanScopeVersion = view.ScanScopeVersion;
        _mediaFormatsVersion = view.MediaFormatsVersion;
        _postRulesVersion = view.PostRulesVersion;
        CardWidth = MinCardWidthFor(CardSize);
        ColumnCount = 5;
        InitScreenTabs(); // v0.71.0: 画面のタブ（2026-11-10 から前回のタブは開かない）
        SelectedNav = NavItems.First(n => n.Label == MediaHubLabel); // v0.69.0: フォルダーがホームの下に来たので、名前で選ぶ
        Note("フォルダーを追加すると作品を読み込みます");
        // 読み込んだ値をそのまま書き戻さないよう、最後に設定する
        _settings = settings;
        if (legacyLibraryItems || groupingDefaults)
            SaveSettings(); // v0.48.0 の LibraryItems は DB の「左の一覧に出す」に移したので消す。まとめ方をそろえたら覚える
    }

    private readonly ObservableCollection<NavItem> _nav;

    /// <summary>サイドバーの項目（v0.47.0 から、設定で足した項目も入る）。</summary>
    public IReadOnlyList<NavItem> NavItems => _nav;

    /// <summary>サイドバー用（セクションごとにまとめたもの）。</summary>
    public ICollectionView NavView { get; }

    [ObservableProperty]
    public partial NavItem SelectedNav { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; }

    /// <summary>表示中の作品（フォルダー画面ではフォルダーを除いた作品だけ）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<WorkRow> Works { get; private set; }

    /// <summary>表示中の項目（フォルダー画面ではフォルダーが先、続いて作品）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<GalleryItem> Items { get; private set; }

    public bool IsFolderMode => SelectedNav?.IsFolderBrowser == true;

    // 選んだ項目の画面に必ず切り替える（未実装の項目は「準備中」を出す）
    public bool IsGalleryPage => SelectedNav?.IsGallery == true;

    /// <summary>
    /// 一覧の上の検索欄と絞り込み（お気に入り・年齢区分・メディア）を出すか。新着の整理（要確認のタブも）は 2026-11-13 から出していなかったが、
    /// どのギャラリーも同じ操作にした（2026-12-23 ユーザー希望「ギャラリー画面はすべて似た操作をしたい。新着の整理もね」）。
    /// </summary>
    public bool ShowGalleryFilterBar => IsGalleryPage;

    private bool IsInboxScreen => IsInboxPage || SelectedNav?.Host == "新着の整理";

    /// <summary>検索か絞り込みで、出すものを減らしているか。</summary>
    private bool IsNarrowed => HasActiveFilter || !string.IsNullOrWhiteSpace(SearchText);

    public bool IsSettingsPage => SelectedNav?.IsSettings == true;

    public bool IsPlaceholderPage => SelectedNav is { IsGallery: false, IsSettings: false, IsTags: false, IsAuthors: false, IsBackup: false, IsDuplicates: false, IsCare: false, IsCleanup: false, IsWatch: false, IsShrink: false, IsRecommend: false, IsCollections: false, IsStats: false, IsHome: false, IsCollect: false, IsRemote: false, IsComike: false, IsShoot: false, IsEventGuide: false, IsRecovery: false, IsLibrarySetup: false, IsCreate: false };

    public bool IsTagsPage => SelectedNav?.IsTags == true;

    public bool ShowEmpty => IsGalleryPage && IsEmpty && !(IsFolderMode && _diskPending); // 2026-11-20: フォルダー画面は読み終わるまで出さない

    /// <summary>設定画面: アプリのデータ（DB・設定・サムネイル・操作の記録）の場所。</summary>
    public string DataDirectory => _dataDirectory ?? "";

    public string VersionText { get; } = "v" + (typeof(ShellViewModel).Assembly
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?").Split('+')[0];

    /// <summary>カード表示用に Works を ColumnCount ずつ区切った行（グループ化中は見出し行を挟む）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<GalleryRow> Rows { get; private set; }

    /// <summary>リスト表示用（グループ化中はグループ見出し付き）。</summary>
    [ObservableProperty]
    public partial ICollectionView? ListItems { get; private set; }

    /// <summary>v0.69.0: 一括命名をなくしたあとも、前の名前の規則・翻訳の設定を消さないために持っておく（使わない）。</summary>

    // v0.64.0: 一覧の表示は共通の表示（_commonView）を書き、メディアだけの表示は MediaViews に書く
    private void SaveSettings()
    {
        if (_settings is null)
            return;
        if (IsDetachedWindow)
        {
            // 2026-11-18: タブを分けた窓は設定ファイルに書かない（メインの窓の設定を古い値で上書きしない）。ビューアの読み方・音量だけメインの窓に渡す
            Group?.Main.AdoptSharedOptions(_readerOptions, _playerVolume);
            return;
        }
        _settings.Save(new ViewSettings(
            _commonView.CardSize, _commonView.GroupBy, _commonView.IsGridView, BlurEnabled, BlurFrom, BlurStrength, RevealOnHover,
            _commonView.SortBy, _commonView.SortDescending,
            _readerOptions.Spread, _readerOptions.RightToLeft, _readerOptions.CoverAlone, _playerVolume.Level, _playerVolume.AudioBoost, _playerVolume.VideoBoost, _readingTextSize,
            InboxPane: IsInboxPreview,
            HoverToPreview: HoverToPreview, AutoNextWork: AutoNextWork,
            ReaderSlideshowSeconds: _readerOptions.SlideshowSeconds,
            LibraryItems: null,
            PendingRescans: _pendingRescans.Count > 0 ? [.. _pendingRescans] : null, GroupDisplay: _commonView.GroupDisplay,
            MediaViews: _mediaViews.Count > 0 ? new(_mediaViews) : null, ShowWorkInfo: ShowWorkInfoOnOpen,
            AiTagWhenRegistered: AiTagWhenRegistered, // 2026-11-10: タブは保存しない（起動はホーム 1 つ）
            RecentDestinations: [.. _recentDestinations],
            DuplicateFolders: _duplicateFolders.Count > 0 ? [.. _duplicateFolders] : null,
            TitleRulesVersion: _titleRulesVersion,
            ScanScopeVersion: _scanScopeVersion,
            CardSizes: _cardSizes.Count > 0 ? new Dictionary<string, CardSize>(_cardSizes) : null,
            SidebarCollapsed: IsSidebarCollapsed,
            SideTabs: TabsInSidebar,
            DateRail: DateRail,
            WritesFileMemos: WritesFileMemos, MemosSince: _memosSince,
            CheckNewReleases: CheckNewReleases,
            CheckShoots: CheckShoots, CheckEvents: CheckEvents, CheckShopNews: CheckShopNews, FindAuthorShops: FindAuthorShops, ShopNewsAdult: ShopNewsAdult,
            LookUpSeriesNames: LookUpSeriesNames,
            LookUpDlsiteInfo: LookUpDlsiteInfo,
            LookUpBookInfo: LookUpBookInfo, LookUpBooksOnHitomi: LookUpBooksOnHitomi, BookMedia: _bookMedia,
            ShowCaptions: ShowsCaptions, AudioListHidden: HidesAudioList,
            Features: _features.ToSaved(),
            AskFeatures: IsChoosingFeatures,
            PhoneAutostart: _phoneAutostart,
            LibraryHome: _libraryHome.Path,
            Theme: Look.Theme, Skin: Look.Skin, BackgroundPicture: Look.Picture, BackgroundStrength: Look.Strength,
            Keys: KeyMap.Save(),
            LastDuplicates: _lastDuplicates,
            LastWatch: _lastWatch,
            LastShrink: _lastShrink,
            ShrinkFolders: _shrinkFolders.Count > 0 ? [.. _shrinkFolders] : null,
            ShrinkKeepDays: _shrinkKeepDays,
            ShrinkFitScreen: _shrinkFitScreen,
            WatchWhenIdle: WatchWhenIdle,
            RecommendOff: _recommendOff.Count > 0 ? [.. _recommendOff] : null,
            LockMinutes: LockMinutes,
            HideLockedNames: HideLockedNames,
            PhotoRec: _photoRec,
            AwayLimitDays: _awayLimitDays,
            SpeechFolders: _speechFolders.Count > 0 ? [.. _speechFolders] : null,
            ContentFolders: _contentFolders.Count > 0 ? [.. _contentFolders] : null,
            DuplicateOffFolders: _duplicateOffFolders.Count > 0 ? [.. _duplicateOffFolders] : null,
            BackupOffPairs: _mirrorOffPairs.Count > 0 ? [.. _mirrorOffPairs] : null,
            RecentFolders: _recentFolders.Count > 0 ? [.. _recentFolders] : null,
            PinnedPlaces: _places.Count > 0 ? [.. _places] : null,
            ClosedSideGroups: _closedGroups.Count > 0 ? [.. _closedGroups] : null,
            DuplicateRulesOff: DuplicateRulesOff(),
            DuplicateSimilarImages: FindSimilarImages,
            DuplicateSimilarVideos: FindSimilarVideos,
            DuplicateKeepFolders: _duplicateKeepFolders.Count > 0 ? [.. _duplicateKeepFolders] : null,
            DuplicateExcludedFolders: _duplicateExcludedFolders.Count > 0 ? [.. _duplicateExcludedFolders] : null,
            IgnoredDuplicates: IgnoredDuplicatesState(),
            RecycleJournalChecked: _recycleJournalChecked,
            ShowAgeBadges: ShowAgeBadges,
            ShowRatings: ShowRatings,
            ShowBookmarks: ShowBookmarks,
            SplitWithGallery: SplitWithGallery,
            CollectionSort: _collectionSort,
            CollectionSortDescending: _collectionSortDescending,
            SplitRatio: SplitRatio,
            ShowDetailsPane: DetailsPaneOn,
            InboxGrouping: _inboxGrouping,
            FolderGrouping: _folderGrouping,
            AutoTagsRemoved: _autoTagsRemoved,
            TagCommonLimit: _tagCommonLimit,
            FolderViews: _folderViews.Count > 0 ? new(_folderViews) : null,
            MediaFormatsVersion: _mediaFormatsVersion,
            PostRulesVersion: _postRulesVersion,
            Masonry: _commonView.Masonry));
    }

    public bool HasSelectedWork => SelectedWork is not null;

    public bool HasNoSelectedWork => SelectedWork is null;

    /// <summary>選択中の作品（フォルダーを選んでいるときは null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedWork), nameof(HasNoSelectedWork))]
    public partial WorkRow? SelectedWork { get; set; }

    /// <summary>選択中の項目（作品またはフォルダー）。</summary>
    [ObservableProperty]
    public partial GalleryItem? SelectedItem { get; set; }

    /// <summary>
    /// 操作の結果などの知らせ。画面の下にトースト（<see cref="Views.Toast"/>）で出し、しばらくすると消える（2026-12-23）。
    /// 同じ文でも、入れるたびに出し直す。画面を見れば分かることは <see cref="Note"/> にする。
    /// </summary>
    public string StatusText
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                if (!_settingStatus)
                    StatusDetails = [];
                OnPropertyChanged();
            }
            if (_noting)
                return;
            if (StatusSaid is { } said)
                said(value);
            else
                _waitingStatus = value;
        }
    } = "";

    /// <summary>知らせを出すとき（出す画面がまだなければ、<see cref="TakeWaitingStatus"/> で受け取る）。</summary>
    internal event Action<string>? StatusSaid;

    private string? _waitingStatus;
    private bool _noting;

    internal string? TakeWaitingStatus()
    {
        var waiting = _waitingStatus;
        _waitingStatus = null;
        return waiting;
    }

    /// <summary>画面を見れば分かること（作品を開いた・タグで絞った など）は、書くだけでトーストには出さない。</summary>
    internal void Note(string text)
    {
        _noting = true;
        try { StatusText = text; }
        finally { _noting = false; }
    }

    /// <summary>
    /// 知らせの「くわしく」で出す行（2026-11-23 状態欄の文が長くて切れていた）。知らせには要点だけを出し、くわしくは押して見る。
    /// 知らせの文が変わったら消す（SetStatus で一緒に決める）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusDetails))]
    public partial IReadOnlyList<string> StatusDetails { get; private set; } = [];

    public bool HasStatusDetails => StatusDetails.Count > 0;

    private bool _settingStatus;

    /// <summary>知らせに要点を出し、くわしくを「くわしく」で見られるようにする。</summary>
    internal void SetStatus(string summary, IReadOnlyList<string> details)
    {
        _settingStatus = true;
        try
        {
            StatusText = summary;
            StatusDetails = details;
        }
        finally
        {
            _settingStatus = false;
        }
    }

    /// <summary>知らせの「くわしく」。</summary>
    [RelayCommand]
    private void ShowStatusDetails()
    {
        if (StatusDetails.Count > 0)
            _dialogs.ShowInfo("くわしく", StatusText, StatusDetails);
    }

    public bool IsEmpty => Items.Count == 0;

    public string CountText => IsFolderMode && _diskPending && Items.Count == 0 ? "" // 2026-11-20 フリーズ対策 #3: 読み終わるまで「0 ファイル」と出さない
        : (IsFolderMode && _folders.Count > 0
        ? Works.Count == 0 ? $"{_folders.Count:N0} フォルダー" : $"{_folders.Count:N0} フォルダー・{Works.Count:N0} ファイル" // v0.78.0: 作品がない階層では「0 件」を出さない
        : IsTreeView ? TreeCountText() // 2026-11-22: フォルダーの階層は「N フォルダー・M 件（全 K 件）」
        : IsInGroup ? $"{OpenGroupLabel}: {Items.Count:N0} 件（全 {Works.Count:N0} 件）"
        : _hasAlbumCards ? $"{Items.Count:N0} 件（1 曲ずつ数えると {Works.Count:N0} 件）"
        : Items.Count > 0 && Items[0] is GroupCard ? $"{Items.Count:N0} グループ・{Works.Count:N0} 件"
        : IsFolderMode ? $"{Works.Count:N0} ファイル"
        : $"{Works.Count:N0} 件") + (IsMultiSelected ? $"（{SelectionCount:N0} 件を選択中）" : "");

    public string EmptyMessage => _allWorks.Count == 0
        ? "まだ作品がありません。作品の入ったフォルダーを追加してください。"
        : IsInboxPage && !IsNarrowed
            ? _allWorks.Any(w => w.Policy.Handling == FolderHandling.Inbox || w.AwaitsReview)
                ? "新着の整理は空です。新しく増えた作品はすべて確認しました。"
                : "新着の整理は空です。登録したフォルダーのすぐ下の「@tmp」フォルダーに入れた作品が、ここに並びます（フォルダー画面で右クリックし「扱い › 新着の整理」を選んだフォルダーの作品も並びます）。"
            : IsAuthorView && !HasActiveFilter && string.IsNullOrWhiteSpace(SearchText) ? NoAuthorWorksText
            : IsFanMedia && CurrentMedia!.Folders.Count == 0
                ? "ファンサイトのフォルダーがまだ選ばれていません。背景を右クリックして「このメディアの設定…」を開き、投稿を作者ごとに入れたフォルダーを対象フォルダーに足してください。名前の最後の番号で投稿ごとに束ね、1 投稿 1 行で並べます。"
            : "条件に合う作品はありません。";

    /// <summary>設定画面の「データのフォルダーを開く」。</summary>
    [RelayCommand]
    private void OpenDataDirectory()
    {
        if (_dataDirectory is not null && Directory.Exists(_dataDirectory))
            _opener.Open(_dataDirectory);
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_switchingTab)
            return; // v0.71.0: タブの切り替え（このあとで一覧を作り直す）
        if (IsHomePage)
            return; // 2026-12-15: ホームの検索欄は、Enter を押したときに探す（SearchEverything）
        if (ShowGalleryFilterBar)
            RefreshTagSuggestions(value); // 2026-11-13: 2 文字以上でタグの候補
        else
            CloseTagSuggestions();
        ResetShown();
        ApplyFilter();
    }

    /// <summary>v1.7.0: 要確認の理由をカードに出すか。受信箱の「要確認」だけ（ほかの一覧では 1 枚だけ背が伸びるので、札のツールチップにする）。</summary>
    public bool ShowReviewReasons => SelectedNav?.Label == "要確認";

    partial void OnSelectedItemChanged(GalleryItem? oldValue, GalleryItem? newValue)
    {
        // 単独で選んだときは、ほかの選択を外す（Ctrl / Shift での追加は _extendingSelection）
        if (!_extendingSelection)
        {
            if (oldValue is not null) oldValue.IsSelected = false;
            ClearSelectionFlags(newValue);
        }
        if (newValue is not null) newValue.IsSelected = true;
        SelectionEnd = newValue;
        FollowQuickLook(newValue);
        SelectedWork = newValue as WorkRow;
        PrepareVideo(SelectedWork);
        OnSelectionChanged();
        EnsureShown(newValue);
        // 2026-11-22: ギャラリーと並べているとき、左のギャラリーで選んだ作品を右のビューアに出す（エクスプローラーのプレビューと同じ）
        if (newValue is WorkRow row && IsGalleryActive && !_extendingSelection && !_syncingSelection)
            ShowInSplitViewer(row);
    }

    partial void OnSelectedWorkChanged(WorkRow? value)
    {
        if (value is not null)
            SelectedItem = value;
        else if (SelectedItem is WorkRow)
            SelectedItem = null;
    }

    [RelayCommand]
    private void Select(GalleryItem? item) => SelectedItem = item;
}
