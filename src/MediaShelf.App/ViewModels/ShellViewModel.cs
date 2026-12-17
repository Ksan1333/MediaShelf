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

    /// <summary>スマホから見る（2026-11-30。サーバーの設定のページ。Remote/RemotePage）。</summary>
    public bool IsRemote => Label == ShellViewModel.RemoteLabel;

    /// <summary>コミケモード（2026-12-15。Collect/ComikePage）。</summary>
    public bool IsComike => Label == ShellViewModel.ComikeLabel;

    /// <summary>作るの画面（2026-12-16。Kiln の統合）: 生成・生成結果・プロンプト・モデルと、生成の中の GPU の温度・ガイド。</summary>
    public bool IsCreate => Section == ShellViewModel.CreateSection || Host == ShellViewModel.GenerateLabel;

    /// <summary>集めるの画面（MediaPick の統合の段階3。2026-11-11）: サイトとダウンロード。同じ見出しの「新着の整理」は、ライブラリの一覧の画面。</summary>
    public bool IsCollect => Section == ShellViewModel.CollectSection && !IsInbox;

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
    /// <summary>同時に作るサムネイルの数。</summary>
    private const int ThumbnailConcurrency = 3;

    private readonly LibraryService _library;
    private readonly IFileOpener _opener;

    /// <summary>裏で読んだドライブの一覧・名前・空き（2026-11-20 フリーズ対策 #3。分けた窓とも同じものを使う）。</summary>
    private readonly DriveCache _drives;
    private readonly IDialogService _dialogs;
    private readonly ThumbnailService? _thumbnails;
    private readonly SemaphoreSlim _thumbnailGate = new(ThumbnailConcurrency);
    private readonly ViewSettingsStore? _settings;
    private readonly IClipboardService _clipboard;
    private readonly string? _dataDirectory;
    /// <summary>見出しを押して畳んだグループ。</summary>
    private readonly HashSet<string> _toggledGroups = [];
    private IReadOnlyList<WorkSummary> _allWorks = [];
    private IReadOnlyList<RootStatus> _roots = [];
    private List<WorkRow> _filtered = [];
    private List<FolderItem> _folders = [];
    private double _availableWidth;

    /// <summary>作品 ID → 一覧の項目。画面を切り替えても作り直さず、読み込んだサムネイルも使い回す（再読み込みで作り直す）。</summary>
    private Dictionary<string, WorkRow> _rowCache = [];

    /// <summary>読み込んだサムネイルを持っておく数の上限（2026-11-19。画面の外に出た古いものは手放し、また出たらディスクのキャッシュから読む）。</summary>
    private readonly ThumbnailBudget _thumbnailBudget = new(ThumbnailBudget.DefaultCapacity);
    private FolderPolicyResolver _policies = FolderPolicyResolver.Empty;

    // フォルダー画面の場所と、戻る・進むの履歴
    private FolderLocation _location = FolderLocation.Top;
    private readonly Stack<FolderLocation> _back = new();
    private readonly Stack<FolderLocation> _forward = new();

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
        _clipboard = clipboard ?? new WpfClipboardService();
        _opener = opener;
        _dialogs = dialogs;
        _thumbnails = thumbnails;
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
            // 2026-12-16: サイドバーから外した（設定の「タグ」から開く。IsNavShown）
            new("", TagsLabel, "", null),
            // MediaPick の統合の段階3（2026-11-11）: 左の一覧に「集める」の欄（サイト、ダウンロード。移行計画の画面イメージ①）
            new(CollectSection, SitesLabel, "", null),
            new(CollectSection, DownloadsLabel, "", null),
            new(CollectSection, "新着の整理", "", w => w.IsInInbox, TabLabel: "新しく入った作品"),
            new("", "要確認", "", w => w.NeedsReview || w.Kind == MediaKind.Mixed || !IsInAnyMedia(w), Host: "新着の整理"),
            // 2026-12-16: 作る（Kiln の統合）。GPU の温度はサイドバーの下のカードから、ガイドは生成の画面から開く
            new(CreateSection, GenerateLabel, "\uE945", null),
            new(CreateSection, ResultsLabel, "\uE91B", null),
            new(CreateSection, PromptsLabel, "\uE8D2", null),
            new(CreateSection, ModelsLabel, "\uE7B8", null),
            new("", HeatLabel, "\uE9CA", null, Host: GenerateLabel),
            new("", GuideLabel, "\uE82D", null, Host: GenerateLabel),
            // 2026-12-17 ユーザー指定「ツールの並びをお手入れ、スマホから見る、コミケモードにしよう。新着の整理は集めるの３つ目に」
            // 2026-12-16 ユーザー「バックアップと重複がなんかいまいち…まとめちゃうのどうかな？」: 「お手入れ」1 つにし、中の 3 つ（掃除は設定から移した）はカードから開く
            new("ツール", CareLabel, "\uE90F", null),
            // 2026-11-30 ユーザー「スマホから見るはツールに組み込んで、別ウインドウで開かないように」: サーバーの窓をやめ、ここに設定のページ
            new("ツール", RemoteLabel, "", null),
            // 2026-12-15 ユーザー希望「できればコミケモードが欲しいんだ。ツールあたりに」（重複は最後のまま。分割線はそのすぐ下）
            new("ツール", ComikeLabel, "", null),
            new("", BackupLabel, "\uE895", null, Host: CareLabel),
            new("", DuplicatesHubLabel, "\uE8C8", null, Host: CareLabel),
            new("", CleanupLabel, "\uEA99", null, Host: CareLabel),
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
        var view = settings?.Load() ?? new ViewSettings();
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
        SortBy = view.SortBy;
        SortDescending = view.SortDescending;
        LoadMediaViews(view); // v0.64.0: 上の代入で覚えた途中の値を、読んだ共通の表示で置き換える
        _readerOptions = new ReaderOptions(view.ReaderSpread, view.ReaderRightToLeft, view.ReaderCoverAlone,
            ViewerViewModel.SlideshowChoices.Contains(view.ReaderSlideshowSeconds) ? view.ReaderSlideshowSeconds : 5);
        _playerVolume = Math.Clamp(view.PlayerVolume, 0, 100);
        IsInboxPreview = view.InboxPreview;
        _inboxGrouping = Enum.IsDefined(view.InboxGrouping) ? view.InboxGrouping : InboxGrouping.Media;
        _folderGrouping = view.FolderGrouping is { } folderGrouping && Enum.IsDefined(folderGrouping) ? folderGrouping : null;
        IsSidebarCollapsed = view.SidebarCollapsed;
        TabsInSidebar = view.TabsInSidebar;
        DateRail = view.DateRail;
        _libraryHome.Path = string.IsNullOrWhiteSpace(view.LibraryHome) ? null : view.LibraryHome;
        _closedGroups.UnionWith(view.ClosedSideGroups ?? []);
        RefreshNavSections();
        KeyMap = new KeyMap(view.Keys);
        _recentFolders.AddRange(view.RecentFolders ?? []);
        _lastDuplicates = view.LastDuplicates;
        ClickToPreview = view.ClickToPreview;
        SplitWithGallery = view.SplitWithGallery; // 2026-11-22: ギャラリーと並べる
        SplitRatio = ClampSplitRatio(view.SplitRatio);
        ShowWorkInfoOnOpen = view.ShowWorkInfo;
        DetailsPaneOn = view.ShowDetailsPane; // 2026-11-22: 詳細ペイン
        AutoNextWork = view.AutoNextWork;
        AiTagWhenRegistered = view.AiTagWhenRegistered;
        _recentDestinations = [.. view.RecentDestinations ?? []];
        _duplicateFolders.AddRange(view.DuplicateFolders ?? []); // v1.12.0: 重複を探すフォルダー
        _duplicateOffFolders.UnionWith((view.DuplicateOffFolders ?? []).Intersect(_duplicateFolders, StringComparer.OrdinalIgnoreCase));
        _mirrorOffPairs.UnionWith(view.BackupOffPairs ?? []);
        LoadDuplicateRules(view.DuplicateRulesOff); // 2026-11-20 重複画面の段階②: 自動で選ぶの外した規則
        FindSimilarImages = view.DuplicateSimilarImages; // 2026-11-24: 似ている画像も探すか
        LoadDuplicateKeepFolders(view.DuplicateKeepFolders); // 同じ日の段階③: 残す側のフォルダー（探すフォルダーを読んだあと）
        LoadDuplicateExcludedFolders(view.DuplicateExcludedFolders); // 2026-11-21: 重複を探さないフォルダー（探すフォルダーを読んだあと）
        LoadIgnoredDuplicates(view.IgnoredDuplicates); // 同じ日: 無視した重複の組
        _recycleJournalChecked = view.RecycleJournalChecked; // 2026-11-22: ごみ箱へ移したのに DB に残った分を、操作の記録から確かめたか
        if (settings is not null)
            LoadTileColors(view); // v1.12.0: ライブラリのアイコンの色（設定ファイルのない画面＝テストでは、共通の色の表に触らない）
        var legacyLibraryItems = LoadMedia(view);
        var groupingDefaults = view.ViewDefaultsVersion < ViewSettings.FolderGroupingDefaultsVersion && ApplyFolderGroupingDefaults();
        groupingDefaults |= view.ViewDefaultsVersion < ViewSettings.FolderTreeDefaultsVersion && ApplyFolderTreeDefaults(); // 2026-11-22: フォルダーの階層
        RefreshAiModelState(); // v0.61.0: 訳はアプリの Danbooru 対応表だけを使う（設定で書く訳の行は読まない）
        _pendingRescans.UnionWith(view.PendingRescans ?? []);
        _titleRulesVersion = view.TitleRulesVersion;
        _autoTagsRemoved = view.AutoTagsRemoved;
        _tagCommonLimit = view.TagCommonLimit;
        _scanScopeVersion = view.ScanScopeVersion;
        _mediaFormatsVersion = view.MediaFormatsVersion;
        CardWidth = MinCardWidthFor(CardSize);
        ColumnCount = 5;
        InitScreenTabs(); // v0.71.0: 画面のタブ（2026-11-10 から前回のタブは開かない）
        SelectedNav = NavItems.First(n => n.Label == MediaHubLabel); // v0.69.0: フォルダーがホームの下に来たので、名前で選ぶ
        StatusText = "フォルダーを追加すると作品を読み込みます";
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

    public ObservableCollection<RootRow> Roots { get; } = [];

    /// <summary>ルートが 1 つもない（設定の「ルート」に案内を出す）。</summary>
    /// <summary>
    /// 走査するフォルダーがない（設定の「まだフォルダーがありません」）。2026-11-22: 裏の登録（ルート）ではなく、メディアの対象フォルダーで見る
    /// （R18 にするためだけに裏で登録したフォルダーしかなければ、まだフォルダーはない）。
    /// </summary>
    public bool HasNoRoots => !_media.Any(m => m.Folders.Count > 0);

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

    /// <summary>フォルダー画面のアドレスバー。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Breadcrumb> Breadcrumbs { get; private set; }

    public bool IsFolderMode => SelectedNav?.IsFolderBrowser == true;

    // 選んだ項目の画面に必ず切り替える（未実装の項目は「準備中」を出す）
    public bool IsGalleryPage => SelectedNav?.IsGallery == true;

    /// <summary>
    /// 一覧の上の検索欄と絞り込み（お気に入り・年齢区分・メディア）を出すか。新着の整理（要確認のタブも）には出さない
    /// （2026-11-13 ユーザー希望「整理画面では検索お気に入りのみ年齢区分タグメディアいらないです」）。
    /// </summary>
    public bool ShowGalleryFilterBar => IsGalleryPage && !IsInboxPage && SelectedNav?.Host != "新着の整理";

    public bool IsSettingsPage => SelectedNav?.IsSettings == true;

    public bool IsPlaceholderPage => SelectedNav is { IsGallery: false, IsSettings: false, IsTags: false, IsAuthors: false, IsBackup: false, IsDuplicates: false, IsCare: false, IsCleanup: false, IsHome: false, IsCollect: false, IsRemote: false, IsComike: false, IsCreate: false };

    public bool IsTagsPage => SelectedNav?.IsTags == true;

    public bool ShowEmpty => IsGalleryPage && IsEmpty && !(IsFolderMode && _diskPending); // 2026-11-20: フォルダー画面は読み終わるまで出さない

    /// <summary>設定画面: アプリのデータ（DB・設定・サムネイル・操作の記録）の場所。</summary>
    public string DataDirectory => _dataDirectory ?? "";

    public string VersionText { get; } = "v" + (typeof(ShellViewModel).Assembly
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?").Split('+')[0];

    public FolderLocation CurrentLocation => _location;

    public bool CanGoBack => _back.Count > 0;

    public bool CanGoForward => _forward.Count > 0;

    public bool CanGoUp => FolderParent(_location) is not null;

    /// <summary>カード表示用に Works を ColumnCount ずつ区切った行（グループ化中は見出し行を挟む）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<GalleryRow> Rows { get; private set; }

    /// <summary>リスト表示用（グループ化中はグループ見出し付き）。</summary>
    [ObservableProperty]
    public partial ICollectionView? ListItems { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewMode), nameof(ViewModeLabel), nameof(CardTitleFontSize), nameof(CardTitleLineHeight), nameof(CardTitleHeight), nameof(CardSubtitleFontSize), nameof(BackgroundViewMode))]
    public partial CardSize CardSize { get; set; }

    /// <summary>
    /// カード下のファイル名の欄は小さめにする（ユーザー指定 2026-10-29）。全文はツールチップ。
    /// 2026-11-23: ファイル名をそのまま出すようにして 1 行では切れやすくなったので、2 行まで折り返す（短い名前でも 2 行分の高さを取り、カードの高さをそろえる）。
    /// </summary>
    public double CardTitleFontSize => CardSize switch
    {
        CardSize.Small => 11,
        CardSize.Large => 13,
        _ => 12,
    };

    /// <summary>カードの名前の 1 行の高さ。</summary>
    public double CardTitleLineHeight => Math.Round(CardTitleFontSize * 1.4);

    /// <summary>カードの名前の欄の高さ（2 行分）。</summary>
    public double CardTitleHeight => CardTitleLineHeight * 2;

    /// <summary>カードの名前の下の行（件数・容量など）。2026-12-15: 読みにくかったので 1 つ大きくした（前は 10・11）。</summary>
    public double CardSubtitleFontSize => CardSize == CardSize.Small ? 11 : 12;

    /// <summary>右クリックメニューのチェック用: カード表示ならカードの大きさ、リスト表示なら "Details"。</summary>
    public string ViewMode => IsGridView ? CardSize.ToString() : "Details";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupByLabel))]
    public partial GroupBy GroupBy { get; set; }

    /// <summary>設定画面に出す今の表示（日本語）。</summary>
    public string ViewModeLabel => !IsGridView ? "詳細（リスト）" : IsMasonry ? CardSize switch
    {
        CardSize.Large => "段組み（大）",
        CardSize.Small => "段組み（小）",
        _ => "段組み（中）",
    } : CardSize switch
    {
        CardSize.Large => "大アイコン",
        CardSize.Small => "小アイコン",
        _ => "中アイコン",
    };

    public string GroupByLabel => GroupByLabelOf(GroupBy);

    public static string GroupByLabelOf(GroupBy groupBy) => groupBy switch
    {
        GroupBy.Auto => "おまかせ",
        GroupBy.Kind => "種類",
        GroupBy.Folder => "フォルダー",
        GroupBy.TopFolder => "いちばん上のフォルダー",
        GroupBy.Tree => "フォルダーの階層",
        GroupBy.Year => "年ごと",
        GroupBy.Month => "月ごと",
        GroupBy.Day => "日ごと",
        GroupBy.Age => "年齢区分",
        _ => "なし",
    };

    /// <summary>カードの列数。表示幅に合わせて View が設定する。</summary>
    [ObservableProperty]
    public partial int ColumnCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThumbHeight))]
    public partial double CardWidth { get; private set; }

    /// <summary>サムネイル部分の高さ（4:3）。</summary>
    public double ThumbHeight => Math.Round(CardWidth * 0.75);

    public const double CardGap = 16;

    /// <summary>
    /// タグ別・作者別のカードの幅。2026-11-13 ユーザー指摘「タグ別はなんか画面端まで描画されなくて一部スペースができてることがある」:
    /// 前は作品の一覧（別の画面）の幅で決めた CardWidth を使っていたので、その一覧の幅と違うと右が空いていた。自分の幅で決める。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlockThumbHeight))]
    public partial double BlockCardWidth { get; private set; } = 160;

    public double BlockThumbHeight => Math.Round(BlockCardWidth * 0.75);

    private double _blockAvailableWidth;

    /// <summary>タグ別・作者別の一覧の幅から、カードの幅を決める（基準の幅は作品のカードと同じ。余りはカードを広げて横いっぱいにする）。</summary>
    public void SetBlockCardLayout(double availableWidth)
    {
        if (availableWidth <= 0)
            return;
        _blockAvailableWidth = availableWidth;
        var target = MinCardWidthFor(CardSize) + 20; // 名前を読めるよう作品のカードより少し広め
        var columns = Math.Max(1, (int)((availableWidth + CardGap) / (target + CardGap)));
        BlockCardWidth = Math.Floor((availableWidth + CardGap) / columns - CardGap);
    }

    /// <summary>
    /// カードの基準の幅（v0.59.0）。この幅で並ぶだけ列を作り、余りはカードを少し広げて横いっぱいにする。
    /// v0.58.0 までは列数を 大 4・中 7・小 11 に決めていたため、最大化するとカードが大きくなりすぎた（2026-11-04 ユーザー指摘「たくさん並べてほしい」）。
    /// 幅 1000 前後（1280 の窓）では今までと同じくらいの列数になる。
    /// </summary>
    public static double MinCardWidthFor(CardSize size) => size switch
    {
        CardSize.Small => 80,
        CardSize.Large => 180,
        _ => 120,
    };

    /// <summary>表示幅から列数とカード幅を決める（基準の幅で並ぶだけの列。窓を広げると列が増える）。</summary>
    public void SetCardLayout(double availableWidth)
    {
        if (availableWidth <= 0)
            return;
        _availableWidth = availableWidth;
        var (target, gap) = IsMasonry ? (MasonryColumnWidthFor(CardSize), MasonryGap) : (MinCardWidthFor(CardSize), CardGap);
        var columns = Math.Max(1, (int)((availableWidth + gap) / (target + gap)));
        CardWidth = Math.Floor((availableWidth + gap) / columns - gap);
        ColumnCount = columns;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListView), nameof(ViewMode), nameof(ViewModeLabel), nameof(BackgroundViewMode), nameof(IsPlainGrid), nameof(IsMasonryShown))]
    public partial bool IsGridView { get; set; }

    partial void OnIsGridViewChanged(bool value)
    {
        RaisePostView();
        BuildListItems();
        RememberView();
        SaveSettings();
    }

    partial void OnCardSizeChanged(CardSize value)
    {
        SetCardLayout(_availableWidth);
        SetBlockCardLayout(_blockAvailableWidth);
        RaiseWall();
        RememberView();
        SaveSettings();
    }

    partial void OnGroupByChanged(GroupBy value)
    {
        if (!_applyingView)
            _tagJumpKey = null; // v0.69.1: グループを選び直したら、その通りに分ける
        _toggledGroups.Clear();
        var leftMedia = LeaveGroupsForViewChange();
        if (!_applyingView && _scopeFolder is { } scope)
        {
            // 2026-11-27: フォルダーの中で選び直したら、そのフォルダーにいたまま（フォルダーの階層ならそのフォルダーの中、ほかの分け方ならそのフォルダーの中の作品）
            _openGroup = value == GroupBy.Tree ? scope : null;
            leftMedia = false;
        }
        if (_applyingView)
            return; // 項目の切り替え中（このあと一覧を作り直す）
        ResetShown();
        if (leftMedia || UsesMediaCards)
            ApplyFilter(); // v0.69.0: メディアのカードから出た・入れるようになった
        else
            ApplyGrouping();
        RememberView();
        SaveSettings();
    }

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
            _readerOptions.Spread, _readerOptions.RightToLeft, _readerOptions.CoverAlone, _playerVolume,
            InboxPreview: IsInboxPreview,
            ClickToPreview: ClickToPreview, AutoNextWork: AutoNextWork,
            ReaderSlideshowSeconds: _readerOptions.SlideshowSeconds,
            LibraryItems: null,
            PendingRescans: _pendingRescans.Count > 0 ? [.. _pendingRescans] : null, GroupDisplay: _commonView.GroupDisplay,
            MediaViews: _mediaViews.Count > 0 ? new(_mediaViews) : null, ShowWorkInfo: ShowWorkInfoOnOpen,
            AiTagWhenRegistered: AiTagWhenRegistered, // 2026-11-10: タブは保存しない（起動はホーム 1 つ）
            RecentDestinations: [.. _recentDestinations],
            DuplicateFolders: _duplicateFolders.Count > 0 ? [.. _duplicateFolders] : null,
            TileColors: _tileColors.Count > 0 ? new Dictionary<string, string>(_tileColors) : null,
            TitleRulesVersion: _titleRulesVersion,
            ScanScopeVersion: _scanScopeVersion,
            CardSizes: _cardSizes.Count > 0 ? new Dictionary<string, CardSize>(_cardSizes) : null,
            SidebarCollapsed: IsSidebarCollapsed,
            TabsInSidebar: TabsInSidebar,
            DateRail: DateRail,
            LibraryHome: _libraryHome.Path,
            Theme: Themes.Palette.Chosen,
            Keys: KeyMap.Save(),
            LastDuplicates: _lastDuplicates,
            DuplicateOffFolders: _duplicateOffFolders.Count > 0 ? [.. _duplicateOffFolders] : null,
            BackupOffPairs: _mirrorOffPairs.Count > 0 ? [.. _mirrorOffPairs] : null,
            RecentFolders: _recentFolders.Count > 0 ? [.. _recentFolders] : null,
            ClosedSideGroups: _closedGroups.Count > 0 ? [.. _closedGroups] : null,
            DuplicateRulesOff: DuplicateRulesOff(),
            DuplicateSimilarImages: FindSimilarImages,
            DuplicateKeepFolders: _duplicateKeepFolders.Count > 0 ? [.. _duplicateKeepFolders] : null,
            DuplicateExcludedFolders: _duplicateExcludedFolders.Count > 0 ? [.. _duplicateExcludedFolders] : null,
            IgnoredDuplicates: IgnoredDuplicatesState(),
            RecycleJournalChecked: _recycleJournalChecked,
            ShowAgeBadges: ShowAgeBadges,
            SplitWithGallery: SplitWithGallery,
            SplitRatio: SplitRatio,
            ShowDetailsPane: DetailsPaneOn,
            InboxGrouping: _inboxGrouping,
            FolderGrouping: _folderGrouping,
            AutoTagsRemoved: _autoTagsRemoved,
            TagCommonLimit: _tagCommonLimit,
            FolderViews: _folderViews.Count > 0 ? new(_folderViews) : null,
            MediaFormatsVersion: _mediaFormatsVersion,
            Masonry: _commonView.Masonry));
    }

    // ---- 並べ替え（§5.3） ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortLabel), nameof(SortShortLabel))]
    public partial SortBy SortBy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortLabel), nameof(SortShortLabel), nameof(IsSortAscending))]
    public partial bool SortDescending { get; set; }

    public bool IsSortAscending => !SortDescending;

    partial void OnSortByChanged(SortBy value)
    {
        // 2026-11-27 ユーザー希望「評価と色ラベルの概念はいらないです」: 前に覚えた「評価」の並べ替えは名前にする
        if (value == SortBy.Rating)
        {
            SortBy = SortBy.Name;
            return;
        }
        OnSortChanged();
    }
    partial void OnSortDescendingChanged(bool value) => OnSortChanged();

    private void OnSortChanged()
    {
        if (_applyingView)
            return; // 項目の切り替え中（このあと一覧を作り直す）
        ApplyFilter();
        RememberView();
        SaveSettings();
    }

    public string SortLabel => SortLabelOf(SortBy) + (SortDescending ? "（降順）" : "（昇順）");

    /// <summary>並べ方の短い名前（作者のページの見出しの下に、そのまま出す）。</summary>
    public string SortShortLabel => (SortBy, SortDescending) switch
    {
        (SortBy.Date, true) => "新しい順",
        (SortBy.Date, false) => "古い順",
        (SortBy.Size, true) => "大きい順",
        (SortBy.Size, false) => "小さい順",
        (SortBy.Name, false) => "名前順",
        _ => SortLabel,
    };

    public static string SortLabelOf(SortBy sortBy) => sortBy switch
    {
        SortBy.Date => "日付（投稿日・発行日）",
        SortBy.Added => "追加日",
        SortBy.Modified => "更新日",
        SortBy.Size => "容量",
        SortBy.Kind => "種類",
        SortBy.Rating => "評価",
        _ => "名前",
    };

    [RelayCommand]
    private void SetSortBy(SortBy sortBy) => SortBy = sortBy;

    /// <summary>
    /// v0.60.0: 詳細（リスト）の列の見出しを押した。違う列ならその列で昇順に、同じ列なら向きを逆にする（エクスプローラーと同じ）。
    /// </summary>
    [RelayCommand]
    private void SortByHeader(SortBy sortBy)
    {
        if (SortBy == sortBy)
        {
            SortDescending = !SortDescending;
            return;
        }
        SortBy = sortBy;
        SortDescending = false;
    }

    [RelayCommand]
    private void SortAscending() => SortDescending = false;

    [RelayCommand]
    private void SortDescendingOrder() => SortDescending = true;

    /// <summary>
    /// 作品を並べ替える（§5.3）。rows は作品の一覧の並び（CatalogStore.WorkOrder: フォルダーが先・名前（ファイル名・フォルダー名）の Windows の比べ方）で来るので、
    /// 名前順では並べ直さず、ほかの基準では順序を保つ並べ替え（同じ値なら名前の順のまま）にする（20 万件規模で比較の回数を減らすため）。
    /// 2026-11-20 ユーザー指摘「ギャラリーの名前での並び順などがエクスプローラーの並び方と一致しない」: エクスプローラーと同じく、どの基準でもフォルダーの作品が先で、
    /// 降順は昇順をそっくり逆にする（フォルダーは後ろになり、同じ値の中も名前の逆順）。前は降順でも同じ値の中は名前の昇順で、フォルダーとファイルを混ぜていた。
    /// 日付（投稿日・発行日）のない作品は、昇順・降順とも後ろ（その中は名前の順。降順なら逆）。グループ化はこの後に安定な並べ替えで行うので、グループ内もこの順になる。
    /// 差分で入れる位置を決める比べ方（RowOrder）も同じ決まりにする。
    /// </summary>
    private List<WorkRow> Sort(IEnumerable<WorkRow> rows)
    {
        List<WorkRow> sorted;
        if (SortBy == SortBy.Date && IsAuthorView)
            return [.. ByPostDate(rows, r => (r.Work, r.SortDateText), SortDescending)];
        if (SortBy == SortBy.Date)
        {
            var dated = new List<WorkRow>();
            var undated = new List<WorkRow>();
            foreach (var row in rows)
                (row.SortDateText.Length == 0 ? undated : dated).Add(row);
            sorted = ByDate(dated);
            if (SortDescending)
            {
                sorted.Reverse();
                undated.Reverse();
            }
            sorted.AddRange(undated);
            return sorted;
        }
        // 作者のページは、いろいろなフォルダーの作品を一緒に並べるところ。フォルダーの作品も、ほかの作品と同じ並びに入れる（新しい順で、うしろに回さない）
        Func<WorkRow, int> folders = IsAuthorView ? _ => 0 : FolderRank;
        sorted = SortBy switch
        {
            SortBy.Added => [.. rows.OrderBy(folders).ThenBy(r => r.Work.CreatedAt)],
            SortBy.Modified => [.. rows.OrderBy(folders).ThenBy(r => r.Work.ModifiedAt ?? r.Work.CreatedAt)],
            SortBy.Size => [.. rows.OrderBy(folders).ThenBy(r => r.Work.SizeBytes)],
            SortBy.Kind => [.. rows.OrderBy(folders).ThenBy(r => Array.IndexOf(KindOrder, r.Kind))],
            SortBy.Rating => [.. rows.OrderBy(folders).ThenBy(r => r.Work.Rating)],
            _ => [.. rows],
        };
        if (SortDescending)
            sorted.Reverse();
        return sorted;
    }

    /// <summary>
    /// 日付のある行を、フォルダーが先・日付の順に並べる（同じ日付の中は元の並びのまま。OrderBy・ThenBy と同じ結果）。
    /// 2026-12-15: 日付は作品が 21 万件あっても数千種類なので、同じ日付を集めてから日付だけを比べる（1 件ずつ比べると 0.1 秒以上かかっていた）。
    /// </summary>
    internal static List<WorkRow> ByDate(IEnumerable<WorkRow> dated)
    {
        var days = new Dictionary<(int Rank, string Date), List<WorkRow>>();
        var count = 0;
        foreach (var row in dated)
        {
            var key = (FolderRank(row), row.SortDateText);
            if (!days.TryGetValue(key, out var day))
                days[key] = day = [];
            day.Add(row);
            count++;
        }
        var sorted = new List<WorkRow>(count);
        foreach (var (_, day) in days.OrderBy(d => d.Key.Rank).ThenBy(d => d.Key.Date, StringComparer.Ordinal))
            sorted.AddRange(day);
        return sorted;
    }

    /// <summary>エクスプローラーと同じくフォルダーが先: フォルダーの作品は 0、ファイル・ファイルの束は 1。</summary>
    private static int FolderRank(WorkRow row) => WorkOrdering.FolderRank(row.Work);

    /// <summary>
    /// フォルダー画面のフォルダーの並び（2026-11-20 エクスプローラーと同じにした。昇順ならファイルより先、降順なら後ろ。Items）。
    /// 名前は Windows の比べ方（前は文字コードの自然順）。容量はフォルダーの大きさ（読んでいなければ 0 なので名前の順）、追加日・更新日はフォルダーの更新日時
    /// （ファイルの行と同じ）、日付（投稿日・発行日）は名前の日付（なければ後ろ）、種類は名前の順。同じ値なら名前の順で、降順は昇順をそっくり逆にする
    /// （前は降順でも名前以外は昇順のままで、追加日・更新日・日付・種類は名前の昇順だった）。
    /// </summary>
    private IEnumerable<FolderItem> SortFolders(IEnumerable<FolderItem> folders)
    {
        var byName = ExplorerOrder.Sort(folders, f => f.Title);
        List<FolderItem> sorted;
        if (SortBy == SortBy.Date)
        {
            var dated = byName.Where(f => FolderFormats.DateOf(f.Title) is not null).OrderBy(f => FolderFormats.DateOf(f.Title), StringComparer.Ordinal).ToList();
            var undated = byName.Where(f => FolderFormats.DateOf(f.Title) is null).ToList();
            if (SortDescending)
            {
                dated.Reverse();
                undated.Reverse();
            }
            return [.. dated, .. undated];
        }
        sorted = SortBy switch
        {
            SortBy.Size => [.. byName.OrderBy(f => f.SizeBytes)],
            SortBy.Added or SortBy.Modified => [.. byName.OrderBy(f => f.ModifiedUtc)],
            _ => byName,
        };
        if (SortDescending)
            sorted.Reverse();
        return sorted;
    }

    // ---- ぼかし（§5.9） ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlurLabel))]
    public partial bool BlurEnabled { get; set; }

    /// <summary>この区分以上をぼかす（R15 なら R15 と R18）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlurLabel))]
    public partial AgeRating BlurFrom { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlurRadius), nameof(BlurLabel))]
    public partial BlurStrength BlurStrength { get; set; }

    /// <summary>マウスを乗せている間だけ、ぼかしを外す。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlurLabel))]
    public partial bool RevealOnHover { get; set; }

    partial void OnBlurEnabledChanged(bool value) => OnBlurChanged();
    partial void OnBlurFromChanged(AgeRating value) => OnBlurChanged();
    partial void OnBlurStrengthChanged(BlurStrength value) => OnBlurChanged();
    partial void OnRevealOnHoverChanged(bool value) => SaveSettings();

    /// <summary>
    /// カードの右上に年齢区分の札（一般・R15・R18。区分ごとの色）を出す（2026-11-22 ユーザー希望「ギャラリーで年齢区分でグループ化できるというか
    /// 年齢区分をラベルで出してほしいような気がする」。既定は出す）。未分類には出さない。出さないにしても、ぼかしたカードには前と同じく出す。
    /// </summary>
    [ObservableProperty]
    public partial bool ShowAgeBadges { get; set; } = true;

    partial void OnShowAgeBadgesChanged(bool value) => SaveSettings();

    private void OnBlurChanged()
    {
        foreach (var row in _rowCache.Values.Concat(_diskRows.Values).Concat(_folderCovers.Values.SelectMany(c => c.Covers)))
            ApplyBlur(row);
        SaveSettings();
    }

    /// <summary>未分類はぼかさない（ユーザー決定 2026-10-29）。</summary>
    private bool ShouldBlur(WorkSummary work) =>
        BlurEnabled && work.EffectiveAgeRating != AgeRating.Unrated && work.EffectiveAgeRating >= BlurFrom;

    public double BlurRadius => BlurStrength switch
    {
        BlurStrength.Weak => 8,
        BlurStrength.Strong => 36,
        _ => 18,
    };

    public string BlurLabel => !BlurEnabled ? "今の設定: ぼかさない"
        : $"今の設定: {AgeLabels.For(BlurFrom)}{(BlurFrom == AgeRating.R18 ? "" : " 以上")}をぼかす ／ 強さ: "
          + BlurStrength switch { BlurStrength.Weak => "弱", BlurStrength.Strong => "強", _ => "中" }
          + (RevealOnHover ? " ／ マウスを乗せると見える" : " ／ マウスを乗せても外さない");

    [RelayCommand]
    private void SetBlurFrom(AgeRating rating) => BlurFrom = rating;

    [RelayCommand]
    private void SetBlurStrength(BlurStrength strength) => BlurStrength = strength;

    public bool IsListView => !IsGridView;

    public bool HasSelectedWork => SelectedWork is not null;

    public bool HasNoSelectedWork => SelectedWork is null;

    /// <summary>選択中の作品（フォルダーを選んでいるときは null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedWork), nameof(HasNoSelectedWork))]
    public partial WorkRow? SelectedWork { get; set; }

    /// <summary>選択中の項目（作品またはフォルダー）。</summary>
    [ObservableProperty]
    public partial GalleryItem? SelectedItem { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    /// <summary>
    /// 状態欄の「くわしく」で出す行（2026-11-23 状態欄の文が長くて切れていた）。状態欄には要点だけを出し、くわしくは押して見る。
    /// 状態欄の文が変わったら消す（SetStatus で一緒に決める）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusDetails))]
    public partial IReadOnlyList<string> StatusDetails { get; private set; } = [];

    public bool HasStatusDetails => StatusDetails.Count > 0;

    private bool _settingStatus;

    partial void OnStatusTextChanged(string value)
    {
        if (!_settingStatus)
            StatusDetails = [];
    }

    /// <summary>状態欄に要点を出し、くわしくを「くわしく」で見られるようにする。</summary>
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

    /// <summary>状態欄の「くわしく」。</summary>
    [RelayCommand]
    private void ShowStatusDetails()
    {
        if (StatusDetails.Count > 0)
            _dialogs.ShowInfo("くわしく", StatusText, StatusDetails);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRescanMedia))]
    [NotifyCanExecuteChangedFor(nameof(AddRootCommand), nameof(AddFoldersCommand), nameof(RemoveRootCommand), nameof(RenameCommand), nameof(DeleteCommand))]
    public partial bool IsScanning { get; private set; }

    public bool IsEmpty => Items.Count == 0;

    public string CountText => IsFolderMode && _diskPending && Items.Count == 0 ? "" // 2026-11-20 フリーズ対策 #3: 読み終わるまで「0 ファイル」と出さない
        : (IsFolderMode && _folders.Count > 0
        ? Works.Count == 0 ? $"{_folders.Count:N0} フォルダー" : $"{_folders.Count:N0} フォルダー・{Works.Count:N0} ファイル" // v0.78.0: 作品がない階層では「0 件」を出さない
        : IsTreeView ? TreeCountText() // 2026-11-22: フォルダーの階層は「N フォルダー・M 件（全 K 件）」
        : IsInGroup ? $"{OpenGroupLabel}: {Items.Count:N0} 件（全 {Works.Count:N0} 件）"
        : Items.Count > 0 && Items[0] is GroupCard ? $"{Items.Count:N0} グループ・{Works.Count:N0} 件"
        : IsFolderMode ? $"{Works.Count:N0} ファイル"
        : $"{Works.Count:N0} 件") + (IsMultiSelected ? $"（{SelectionCount:N0} 件を選択中）" : "");

    public string EmptyMessage => _allWorks.Count == 0
        ? "まだ作品がありません。作品の入ったフォルダーを追加してください。"
        : IsInboxPage
            ? _allWorks.Any(w => w.Policy.Handling == FolderHandling.Inbox || w.AwaitsReview)
                ? "新着の整理は空です。新しく増えた作品はすべて確認しました。"
                : "新着の整理のフォルダーがありません。登録したフォルダーのすぐ下に「@tmp」フォルダーを作ると、そこが新着の整理になります（フォルダー画面で右クリックし「扱い › 新着の整理」を選んでも指定できます）。"
            : IsAuthorView && !HasActiveFilter && string.IsNullOrWhiteSpace(SearchText) ? NoAuthorWorksText
            : IsFanMedia && CurrentMedia!.Folders.Count == 0
                ? "ファンサイトのフォルダーがまだ選ばれていません。背景を右クリックして「このメディアの設定…」を開き、投稿を作者ごとに入れたフォルダーを対象フォルダーに足してください。名前の最後の番号で投稿ごとに束ね、1 投稿 1 行で並べます。"
            : "条件に合う作品はありません。";

    partial void OnSelectedNavChanged(NavItem value)
    {
        _inboxStayOnCards = false; // 2026-11-23: 新着の整理を開き直したら、カードが 1 枚ならまた中に入る
        _tagJumpKey = null; // v0.69.1: 項目を切り替えたら、タグから来た一覧ではなくなる（タグを押したときは、このあとで付け直す）
        // 2026-11-13 ユーザー希望「タグが他の画面に行っても保持されるがこれはOFFで」: 項目を切り替えたら、タグの絞り込み（含む・除く）を外す。
        // タグから来た一覧（ShowTagJump）は、このあとでそのタグを付け直す
        ClearTagFilterStates();
        HideHoverPreview();
        if (value is not { IsHome: true })
            ClearResumeTexts(); // v0.60.0: 続きからの位置はホームのカードだけに出す
        RaisePageTabs(); // v0.66.0: 左の一覧の選択（タブなら持ち主）と画面の中のタブ
        OnPropertyChanged(nameof(ViewerItemsText));
        OnPropertyChanged(nameof(IsHoverPreviewPage));
        OnPropertyChanged(nameof(IsFolderMode));
        OnPropertyChanged(nameof(ShowWorkFilters));
        OnPropertyChanged(nameof(CanUseMediaFilter));
        OnPropertyChanged(nameof(IsGalleryPage));
        OnPropertyChanged(nameof(ShowGroupBar));
        OnPropertyChanged(nameof(GroupCrumbs));
        OnPropertyChanged(nameof(IsSettingsPage));
        if (IsSettingsPage)
            RefreshMediaRows(); // 2026-11-12: 右クリックで変えた一覧の分け方を、設定の行にも出す
        OnPropertyChanged(nameof(IsPlaceholderPage));
        ResetRandomTag(); // 2026-11-24: タグ別を開くたびにランダムのタグを選び直す
        OnPropertyChanged(nameof(IsTagsPage));
        OnPropertyChanged(nameof(IsAuthorsPage));
        OnPropertyChanged(nameof(IsArtistsPage));
        OnPropertyChanged(nameof(IsAuthorCardsPage));
        OnPropertyChanged(nameof(VisibleAuthorItems)); // 作者のカードの画面のときだけ並べる
        NotifyBackgroundMenu();
        OnPropertyChanged(nameof(IsAuthorView));
        OnPropertyChanged(nameof(ShowAuthorParts));
        OnPropertyChanged(nameof(CanGroup));
        RaiseWall();
        if (!IsAuthorView)
            LeaveAuthorPage();
        OnPropertyChanged(nameof(IsTagView));
        OnPropertyChanged(nameof(IsInboxPage));
        OnPropertyChanged(nameof(ShowFolderTree));
        OnPropertyChanged(nameof(ShowDiskTree));
        OnPropertyChanged(nameof(ShowTagTreeInView));
        OnPropertyChanged(nameof(ShowGalleryFilterBar));
        OnPropertyChanged(nameof(ShowMediaTree));
        OnPropertyChanged(nameof(ShowAuthorTreeInView));
        RaiseSidebarTree(); // 2026-11-27: サイドバーの下の段のツリー
        RaiseCardGrouping(); // 2026-11-27: カードのまとめ方（フォルダー画面・新着の整理）
        SelectMediaInTree();
        SelectAuthorInTree();
        CloseTagSuggestions();
        if (IsTagView)
            SelectTagInTree(TagViewName); // 2026-11-13: タグの作品の画面でも左のツリーでそのタグを選ぶ
        OnPropertyChanged(nameof(ShowInboxPreview));
        OnPropertyChanged(nameof(ShowDetailPane));
        OnPropertyChanged(nameof(IsBackupPage));
        OnPropertyChanged(nameof(IsDuplicatesPage));
        OnPropertyChanged(nameof(IsCleanupPage));
        OnPropertyChanged(nameof(IsCarePage));
        OnPropertyChanged(nameof(IsRemotePage));
        OnPropertyChanged(nameof(IsComikePage));
        RaiseCreate();
        OnPropertyChanged(nameof(IsCollectPage));
        OnPropertyChanged(nameof(CollectPageName));
        OnPropertyChanged(nameof(IsHomePage));
        OnPropertyChanged(nameof(IsHomeWelcome));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowAddFolders));
        OnPropertyChanged(nameof(EmptyMessage));
        if (value.IsSettings)
        {
            _ = LoadExcludedAsync();
            _ = LoadBackupsAsync();
        }
        if (value.IsBackup || value.IsCare)
        {
            _ = LoadInterruptedAsync();
            _ = LoadBackupsAsync();
        }
        if (value.IsDuplicates)
            _ = LoadDuplicateBackupTargetsAsync(); // 2026-11-20 重複画面の段階①: 完全バックアップの先のチップに印を付ける（裏で読む）
        RefreshMediaFilters(keepChecks: false); // 2026-11-13: 項目を切り替えたら、メディアの絞り込みを外す（v0.56.0〜 は拡張子）
        ApplyViewFor(value); // v0.64.0: メディアだけの表示があれば、その表示にする
        LeaveGroups(); // v0.69.0: 「すべて」のメディアのカードからも出る
        ResetShown();
        // 2026-11-25 ユーザー指摘「タブを外すときキュッとなる」: タブを切り替えている間は、このあとタブの場所（入っているメディア・グループ）にしてから
        // 一覧を作るので、ここでは作らない（前は 2 回作っていた。1 回目は入っていたメディアを外したままの一覧で、メディア別では全作品を当てはめ直していた）
        if (!_switchingTab)
            ApplyFilter();
        if (value.IsHome)
            _ = RefreshHomeAsync();
        UpdateTabTitle(); // v0.71.0
    }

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

    partial void OnColumnCountChanged(int value) => BuildRows();

    // タグの画面は平らに並べる。2026-11-23 ユーザー指摘「フォルダー画面でグループ化してもグループ化されない」: フォルダー画面も日時・年齢区分の見出しで分ける
    // （フォルダーの階層は、フォルダー画面がもともとエクスプローラーのように入る形なので平らのまま）
    private bool IsGrouped => ListGroupBy != GroupBy.None && (!IsFolderMode || IsSectionOnlyGroup(ListGroupBy)) && !IsTagJump && !IsAuthorView && !IsTagView;

    /// <summary>フォルダー画面を日時・年齢区分の見出しで分けるときの、フォルダーをまとめる見出し（いちばん上に出す）。</summary>
    public const string FolderGroupLabel = "フォルダー";

    /// <summary>フォルダー画面を見出しで分けている。</summary>
    private bool IsFolderSectioned => IsFolderMode && IsSectionGrouped;

    /// <summary>
    /// 一覧を分ける基準。2026-11-22: 新着の整理のメディアのカードの中はフォルダーの階層にせず、新着の整理で選んだ分け方と見せ方
    /// （共通の表示。分け方もフォルダーの階層ならおまかせ）でまとめる（メディアの既定をフォルダーの階層にする前と同じ）。
    /// </summary>
    private GroupBy ListGroupBy => IsInboxCustomGrouping ? _inboxGrouping == InboxGrouping.Author ? GroupBy.TopFolder : GroupBy.Folder
        : !IsInboxTree ? GroupBy
        // 2026-11-24 ユーザー指摘「新着整理でグループ化すると何選んでも作者でグループ化されてる？」: メディア別のカードの中は、フォルダー・作者で分けずに並べる
        // （前はおまかせ（親フォルダー）・ファンサイトは作者の見出しで分け、@tmp の下のフォルダー＝作者になって、どのまとめ方も同じに見えた。作者で分けるときは「作者別」）
        : _commonView.GroupBy is GroupBy.Tree ? GroupBy.None : _commonView.GroupBy;


    /// <summary>一覧の見せ方（新着の整理のメディアのカードの中でフォルダーの階層の代わりに共通の表示を使うときは、その見せ方。ListGroupBy）。</summary>
    /// <remarks>2026-11-22: 日時・年齢区分はいつも見出しで分ける（SectionGroups）。
    /// 2026-11-22: 見せ方を選ぶメニューはなくした。フォルダーの階層はいつもフォルダーのカードに入る形（GroupDisplay は前の値・新着の整理の中のまとめ方だけに使う）。</remarks>
    private GroupDisplay ListGroupDisplay => IsInboxCustomGrouping ? GroupDisplay.Folders
        : IsSectionOnlyGroup(ListGroupBy) ? GroupDisplay.Sections : IsInboxTree ? _commonView.GroupDisplay
        : ListGroupBy == GroupBy.Tree ? GroupDisplay.Folders : GroupDisplay;

    /// <summary>新着の整理で、メディアの表示がフォルダーの階層（共通の表示の分け方・見せ方を使う）。</summary>
    private bool IsInboxTree => GroupBy == GroupBy.Tree && IsInboxPage;

    /// <summary>実際に使っているグループの基準（おまかせで種類が混ざっていれば Kind）。</summary>
    private GroupBy _effectiveGroupBy;

    partial void OnItemsChanged(IReadOnlyList<GalleryItem> oldValue, IReadOnlyList<GalleryItem> newValue)
    {
        // 一覧が変わったら（検索・絞り込み・移動）、起点以外の選択を外す
        foreach (var item in oldValue ?? [])
        {
            if (item.IsSelected && !ReferenceEquals(item, SelectedItem))
                item.IsSelected = false;
        }
        OnSelectionChanged();
    }

    /// <summary>
    /// v0.78.0（2026-11-06 ユーザー指摘）: カードの左上の種類の札は、一覧に種類が 2 つ以上あるときだけ出す
    /// （「動画」の一覧の全部のカードに「動画」と出ていた）。
    /// </summary>
    [ObservableProperty]
    public partial bool ShowKindBadges { get; private set; } = true;

    /// <summary>v1.7.0: 要確認の理由をカードに出すか。受信箱の「要確認」だけ（ほかの一覧では 1 枚だけ背が伸びるので、札のツールチップにする）。</summary>
    public bool ShowReviewReasons => SelectedNav?.Label == "要確認";

    partial void OnItemsChanged(IReadOnlyList<GalleryItem> value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowAddFolders));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(CountText));
        ShowKindBadges = _filtered.Select(r => r.Kind).Distinct().Skip(1).Any();
        OnPropertyChanged(nameof(ShowReviewReasons));
        RaisePostView(); // v1.15.0: ファンサイトの投稿の一覧に切り替わる
        BuildRows();
        BuildListItems();
    }

    /// <summary>
    /// リスト表示の項目。20 万件規模では作るのに時間がかかるので、リスト表示のときだけ作る。
    /// v0.58.0: 最初は ShownLimit 件だけ入れ、下までスクロールしたら足す（ShowMore）。
    /// </summary>
    private void BuildListItems()
    {
        if (UsesCardRows)
        {
            ListItems = null;
            _listSource = null;
            return;
        }
        _listSource = new ObservableCollection<GalleryItem>(Items.Take(_shownLimit));
        var list = new ListCollectionView(_listSource);
        if (IsSectionGrouped)
            list.GroupDescriptions.Add(new PropertyGroupDescription(nameof(WorkRow.GroupLabel)));
        ListItems = list;
        LoadPostFiles(_listSource); // v1.15.0: ファンサイトの投稿の行のファイルの一覧
    }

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

    /// <summary>
    /// カード表示の行を作る。v0.58.0: カードは ShownLimit 枚まで（残りは下までスクロールするか「さらに表示」で足す）。
    /// 前と同じ行はそのまま残し、変わったところから後ろだけを入れ替える（足したときにスクロールの位置が飛ばない）。
    /// </summary>
    private void BuildRows()
    {
        var columns = Math.Max(1, ColumnCount);
        var rows = new List<GalleryRow>();
        var budget = _shownLimit;
        var total = 0;
        if (!IsSectionGrouped)
        {
            total = Items.Count;
            AddCardRows(rows, Items, columns, ref budget);
        }
        else
        {
            // Works はグループ順に並んでいるので、同じ見出しは連続している
            var cut = false;
            IEnumerable<(string Key, List<GalleryItem> Items)> groups = Works.GroupBy(r => r.GroupLabel).Select(g => (g.Key, g.ToList<GalleryItem>()));
            if (IsFolderSectioned && _folders.Count > 0)
                groups = groups.Prepend((FolderGroupLabel, _folders.ToList<GalleryItem>())); // フォルダー画面: フォルダーはいちばん上の見出し
            foreach (var group in groups)
            {
                var items = group.Items;
                var collapsed = IsGroupCollapsed(group.Key);
                if (!collapsed)
                    total += items.Count;
                // 出しきったら、次の開いたグループから後ろ（見出しも）は足したときに出す。畳んだ見出しはカードを使わないので出す
                cut |= budget <= 0 && !collapsed;
                if (cut)
                    continue;
                var first = items[0] as WorkRow;
                rows.Add(new GroupHeaderRow(group.Key, items.Count, collapsed, _effectiveGroupBy == GroupBy.Kind ? first?.Kind : null,
                    _effectiveGroupBy == GroupBy.Age ? first?.EffectiveAgeRating : null));
                if (!collapsed)
                    AddCardRows(rows, items, columns, ref budget);
            }
        }
        var shown = _shownLimit - budget;
        if (total > shown)
            rows.Add(new MoreRow(total - shown));
        if (IsAuthorView && AuthorPage is { } page)
            rows.Insert(0, new AuthorHeaderRow(page));
        ReplaceRows(rows);
        BuildMasonryItems(rows);
        OnPropertyChanged(nameof(HasMoreToShow));
        RailChanged?.Invoke();
    }

    private static void AddCardRows(List<GalleryRow> rows, IReadOnlyList<GalleryItem> items, int columns, ref int budget)
    {
        for (var i = 0; i < items.Count && budget > 0; i += columns)
        {
            // 2026-11-23: Skip は頭から数え直すので（28 万件で行の数 × 位置）、位置で取り出す
            var row = new GalleryItem[Math.Min(Math.Min(columns, budget), items.Count - i)];
            for (var j = 0; j < row.Length; j++)
                row[j] = items[i + j];
            budget -= row.Length;
            rows.Add(new CardRow(row));
        }
    }

    /// <summary>前の行と同じところまでは残し、その後ろだけを入れ替える。ほとんど変わったら丸ごと入れ替える。</summary>
    private void ReplaceRows(List<GalleryRow> next)
    {
        if (Rows is not ObservableCollection<GalleryRow> current)
        {
            Rows = new ObservableCollection<GalleryRow>(next);
            return;
        }
        var same = 0;
        while (same < current.Count && same < next.Count && SameRow(current[same], next[same]))
            same++;
        if (same == 0 || current.Count - same > 400)
        {
            Rows = new ObservableCollection<GalleryRow>(next);
            return;
        }
        for (var i = current.Count - 1; i >= same; i--)
            current.RemoveAt(i);
        for (var i = same; i < next.Count; i++)
            current.Add(next[i]);
    }

    private static bool SameRow(GalleryRow a, GalleryRow b) => (a, b) switch
    {
        (CardRow x, CardRow y) => x.Items.Count == y.Items.Count && x.Items.Zip(y.Items).All(p => ReferenceEquals(p.First, p.Second)),
        (GroupHeaderRow x, GroupHeaderRow y) => x == y,
        (AuthorHeaderRow x, AuthorHeaderRow y) => x == y,
        _ => false,
    };

    /// <summary>絞り込み結果をグループ順に並べ替える。グループ内は並べ替えの設定の順のまま（安定な並べ替え）。</summary>
    private void ApplyGrouping()
    {
        if (!UsesMediaCards)
            _openMedia = null;
        if (IsAuthorView)
        {
            ApplyAuthorGrouping(); // v1.15.0: 作者の画面はメディアのフォルダーのカード
            return;
        }
        if (ActiveCardGrouping is { } cardGrouping)
        {
            ApplyCardGrouping(cardGrouping); // 2026-11-27: フォルダー画面のカード・新着の整理のタグ別
            return;
        }
        if (UsesMediaCards && _openMedia is null)
        {
            // v0.69.0: 「すべて」の一番上はメディアのカード
            _openGroup = null;
            _effectiveGroupBy = GroupBy.Auto;
            Works = _filtered.ToList();
            var cards = BuildMediaCards();
            // 2026-11-23: 新着の整理でメディアのカードが 1 枚だけなら、開いたときからその中の作品を並べる（カードを押す手間をなくす）。
            // 戻るでカードの一覧へ出たときは、出たままにする（項目を選び直すまで）
            if (UsesInboxMediaCards && !_inboxStayOnCards && cards is [GroupCard { MediaId: { } only }])
            {
                OpenMediaCard(only);
                return;
            }
            Items = cards;
            RaiseGroupState();
            return;
        }
        if (IsTagJump)
        {
            // v0.69.1: タグを押して出した一覧はグループに分けず、並べ替えの順のまま平らに並べる
            _openGroup = null;
            _effectiveGroupBy = GroupBy.None;
            Works = _filtered.ToList();
            Items = [.. Works];
            RaiseGroupState();
            return;
        }
        // おまかせ:種類が混ざっていれば種類で、1 つの種類ならシリーズ・親フォルダー・ゲームの種類でまとめる
        // v1.15.0（2026-11-11 ユーザー希望「アーティスト名ごとにグループ分けして、その中に作品を出したい」）: ファンサイトのおまかせは作家（対象フォルダーのすぐ下のフォルダー）ごと
        var groupBy = ListGroupBy; // 2026-11-22: 新着の整理ではフォルダーの階層を使わない
        _effectiveGroupBy = groupBy == GroupBy.Auto && IsFanMedia ? GroupBy.TopFolder
            : groupBy == GroupBy.Auto && AutoGrouping.IsMixed(_filtered) ? GroupBy.Kind
            // 2026-11-22 フォルダーの階層: 見出しで分けるときは、いちばん上からのフォルダーの道筋の見出し
            : groupBy == GroupBy.Tree && !IsGrouped ? GroupBy.None
            : groupBy;
        var treeFolders = _effectiveGroupBy == GroupBy.Tree && ListGroupDisplay == GroupDisplay.Folders;
        var source = FolderScopedRows(_filtered, treeFolders); // 2026-11-27: フォルダーの中で日時などで分けているときは、そのフォルダーの中の作品だけ
        MediaShelf.Core.Model.MediaDefinition? media = null;
        if (_effectiveGroupBy == GroupBy.Auto && !IsFolderMode)
            AutoGrouping.Assign(source);
        else if (IsSectionOnlyGroup(_effectiveGroupBy))
        {
            // 2026-11-22 日時・年齢区分: 見出しは並べるときに付ける（GroupBySections）
        }
        else
        {
            media = _effectiveGroupBy is GroupBy.TopFolder or GroupBy.Tree ? CurrentMedia : null; // 作品ごとに探さない（2026-11-20 フリーズ対策 #2）
            var inboxAuthors = IsInboxCustomGrouping && _inboxGrouping == InboxGrouping.Author;
            var inboxFolders = IsInboxCustomGrouping && _inboxGrouping == InboxGrouping.Folder ? InboxFolderNames(source) : null;
            foreach (var row in source)
                row.GroupLabel = _effectiveGroupBy switch
                {
                    GroupBy.Kind => row.KindLabel,
                    GroupBy.Folder when inboxFolders is not null => InboxFolderOf(row, inboxFolders),
                    GroupBy.Folder => row.LocationLabel,
                    GroupBy.TopFolder when inboxAuthors => InboxAuthorOf(row),
                    GroupBy.TopFolder => TopFolderLabel(row, media),
                    GroupBy.Tree => treeFolders ? TreePlaceOf(row, media).Folder : TreeHeading(row, media), // 作品の入っているフォルダー
                    _ => "",
                };
        }
        Works = IsFolderMode && !IsGrouped ? source.ToList() : _effectiveGroupBy switch
        {
            GroupBy.None => source.ToList(),
            GroupBy.Tree when treeFolders => source.ToList(),
            GroupBy.Kind => source.OrderBy(r => Array.IndexOf(KindOrder, r.Kind)).ToList(),
            GroupBy.Year or GroupBy.Month or GroupBy.Day or GroupBy.Age => GroupBySections(source, _effectiveGroupBy),
            _ => GroupInOrder(source),
        };
        if (IsGrouped && treeFolders)
            Items = BuildTreeItems(media); // 2026-11-22: 今のフォルダーのすぐ下のフォルダーのカードと、じかに入っている作品
        else if (IsGrouped && ListGroupDisplay == GroupDisplay.Folders)
        {
            // v0.58.0 フォルダーにまとめる: グループを 1 枚のカードにし、ダブルクリックで中に入る
            if (_openGroup is not null && Works.Any(r => r.GroupLabel == _openGroup))
                Items = [.. Works.Where(r => r.GroupLabel == _openGroup)];
            else
            {
                _openGroup = null;
                Items = BuildGroupCards();
            }
        }
        else
        {
            _openGroup = null;
            // 2026-11-20: エクスプローラーと同じく、昇順ならフォルダーが先、降順ならファイルの後ろ
            // 2026-11-23: 見出しで分けるときは、フォルダーはいつもいちばん上の「フォルダー」の見出し
            foreach (var folder in _folders)
                folder.GroupLabel = IsFolderSectioned ? FolderGroupLabel : "";
            Items = !IsFolderMode ? [.. Works] : SortDescending && !IsFolderSectioned ? [.. Works, .. _folders] : [.. _folders, .. Works];
        }
        RaiseGroupState();
    }

    private void RaiseGroupState()
    {
        UpdateDestinationScope(); // v1.15.0: 新着の整理のメディアのカードに入ったら、入れる先をそのメディアだけに
        OnPropertyChanged(nameof(IsInGroup));
        OnPropertyChanged(nameof(ShowPlainCrumb)); // 2026-11-27: グループの帯が出る・消える
        RaiseRescanScope(); // メディア別のカードに入った・出た
        OnPropertyChanged(nameof(ShowGroupBar));
        OnPropertyChanged(nameof(OpenGroupLabel));
        OnPropertyChanged(nameof(GroupCrumbText));
        OnPropertyChanged(nameof(GroupCrumbs));
        OnPropertyChanged(nameof(GroupBackToolTip));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(CanToggleAllGroups));
        OnPropertyChanged(nameof(CanCreateFolder)); // 2026-11-23: フォルダーの階層の中でもフォルダーを作れる
        UpdateTabTitle(); // v0.71.0: グループに入る・出る
    }

    /// <summary>
    /// 見出し（GroupLabel）ごとにまとめ、見出しを並べる。グループの中は今の並び（並べ替えの結果）のまま。
    /// 全件を見出しで並べ替えるより速い（20 万件でも見出しの数だけ比べる）。
    /// 見出しは 2026-11-20 からエクスプローラーと同じ Windows の比べ方で、場所の見出し（「ルート › フォルダー › …」）は「 › 」ごとに比べる（親が先。フォルダーの木の順）。
    /// </summary>
    private static List<WorkRow> GroupInOrder(IEnumerable<WorkRow> rows)
    {
        var groups = new Dictionary<string, List<WorkRow>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!groups.TryGetValue(row.GroupLabel, out var list))
                groups[row.GroupLabel] = list = [];
            list.Add(row);
        }
        return groups.OrderBy(g => g.Key, GroupLabelOrder).SelectMany(g => g.Value).ToList();
    }

    /// <summary>グループの見出しの並び（「 › 」ごとに Windows の比べ方。親が先）。</summary>
    internal static readonly IComparer<string> GroupLabelOrder = Comparer<string>.Create((a, b) => ExplorerOrder.CompareSegments(a, b, " › "));

    /// <summary>同期で読み込む（画面書き出し用）。通常は ReloadAsync を使う。</summary>
    public void Reload()
    {
        Interlocked.Increment(ref _worksVersion);
        Apply(LoadSnapshot().Data);
    }

    /// <summary>
    /// 全部を読み直す。読んでいる間に別の読み直し・作品の差し替えが始まったら、読んだ内容は古いので読み直す
    /// （2026-11-08: 名前を変える前に始めた読み直しがあとから終わると、古い名前の一覧に戻り「見つかりません。再走査してください」になっていた）。
    /// </summary>
    public async Task ReloadAsync()
    {
        var version = Interlocked.Increment(ref _worksVersion);
        var shownIndex = Volatile.Read(ref _tagIndex);
        // 起動のキャッシュから出しているときは、キャッシュの形にして比べ、同じなら差し替えない（2026-11-12）
        var compare = IsShowingCachedWorks;
        // 一覧にまだ何も出ていないとき（キャッシュのない最初の起動など）だけ、読み込み中の印を出す
        using var loading = _allWorks.Count == 0 && !compare ? BeginLoading("ライブラリを読み込んでいます…") : null;
        // 2026-11-19: キャッシュを書いたあと DB に書き込みがなければ（DB の印が同じ）、全部を読み直さない
        if (compare && await CacheStillMatchesDatabaseAsync() && version == Volatile.Read(ref _worksVersion))
        {
            IsShowingCachedWorks = false;
            return;
        }
        var read = await Task.Run(() => ReadForReload(compare));
        while (version != Volatile.Read(ref _worksVersion))
        {
            version = Volatile.Read(ref _worksVersion);
            read = await Task.Run(() => ReadForReload(compare));
        }
        if (compare && SameAsCache(read.Bytes, read.Same, read.Token, shownIndex))
            return;
        IsShowingCachedWorks = false;
        Apply(read.Data, read.Rows);
        if (!compare)
            UpdateWorksCacheLater(read.Data.Item2, token: read.Token); // ふつうの読み直し（走査のあとなど）は、出してから裏でキャッシュを書き換える
    }

    /// <summary>一覧の作品を読み直す・差し替えるたびに増やす（読んでいる途中の読み直しに、内容が古くなったと知らせる）。</summary>
    private int _worksVersion;

    /// <summary>
    /// 変えた作品（お気に入り・タグ・年齢区分）だけを DB から読み直して一覧に反映し、同じ作品を選び直す。
    /// 全体を読み直さないので、20 万件規模でも待たない。
    /// </summary>
    private async Task RefreshWorksAsync(IReadOnlyCollection<string> ids)
    {
        // タグの件数は DB で数えず（230 万件を数えると 1 秒）、差し替えた一覧から数える（2026-11-12）
        // 一覧の差し替えとタグの数え上げ（24 万件・タグ数百万個）も裏で行う。前は画面のスレッドで数え直していて、
        // ビューアでお気に入りを押すたびに一瞬止まっていた（2026-11-13 ユーザー指摘「お気に入りを押すと一瞬止まるのやめてほしい」）
        // 2026-11-20 フリーズ対策 #2: 今の画面の一覧は作り直さず、変えた作品の行をその場で差し替える（出る・出ない・並びが変わる作品だけを入れ直す）。
        // タブの件数も数え直さず、変えた作品の分だけ足し引きする（15 万件の画面で保存すると 150〜220 ms 止まっていた）
        var before = _allWorks;
        var (changes, tags, next, index) = await Task.Run(() =>
        {
            var changes = Changes(before, _library.ListWorks(ids));
            var next = ReplaceInOrder(before, changes);
            return (changes, _library.GetTagInfosWithoutCounts(), next, WorkTagIndex.Build(next));
        });
        Interlocked.Increment(ref _worksVersion);
        if (ReferenceEquals(before, _allWorks))
        {
            SetAllWorks(next, changes);
            Volatile.Write(ref _tagIndex, index);
        }
        else
        {
            // 裏で読んでいるあいだに一覧が変わった: 今の一覧で組み直して差し替える（数え上げは CurrentTagIndex がし直す）
            changes = Changes(_allWorks, [.. changes.Select(c => c.After).OfType<WorkSummary>()]);
            SetAllWorks(ReplaceInOrder(_allWorks, changes), changes);
        }
        TagItems = MakeTagItems(CountTags(tags));
        RefreshTagFilters();
        RefreshMediaFilters();
        RefreshDiskRowValues(); // 2026-11-22: フォルダー画面のファイルの行にも、ライブラリの作品の年齢区分・タグを出し直す（行はそのまま）
        // 一覧・カードを作り直さず、選択も前のまま（同じ行・同じカード）なら選び直さない。中身で変わる文字だけ出し直す
        if (ApplyWorkChanges(changes) || !CanApplyByDiff || !SelectionStays(ids))
            RestoreSelection(ids);
        else
            OnSelectedContentChanged();
        PublishLibrary(ids); // 2026-11-18: タブを分けた窓にも知らせる
    }

    /// <summary>ごみ箱へ移した作品を一覧から除く（全体を読み直さない）。</summary>
    private async Task RemoveWorksAsync(IReadOnlySet<string> ids)
    {
        var tags = await Task.Run(_library.GetTagInfosWithoutCounts);
        var next = FirstIndexOf(ids);
        Interlocked.Increment(ref _worksVersion);
        List<WorkChange> changes = [.. _allWorks.Where(w => ids.Contains(w.Id)).Select(w => new WorkChange(w, null))];
        SetAllWorks(ReplaceInOrder(_allWorks, changes), changes); // 2026-11-20 フリーズ対策 #2: タブの件数は除いた作品の分だけ引く
        TagItems = MakeTagItems(CountTags(tags));
        RefreshTagFilters();
        RefreshMediaFilters();
        ApplyWorkChanges(changes); // 除いた作品だけを今の一覧から外す
        OnSelectionChanged();
        SelectNextAfterRemoval(next);
        PublishLibrary(ids); // 2026-11-18: タブを分けた窓にも知らせる
    }

    /// <summary>DB から全部を読む。Token は読む前に受け取った DB の印（キャッシュに書く。2026-11-19）。</summary>
    private ((IReadOnlyList<RootStatus>, IReadOnlyList<WorkSummary>, FolderPolicyResolver, IReadOnlyList<TagInfo>,
        IReadOnlyList<FolderFormat>) Data, string? Token) LoadSnapshot()
    {
        // 印は読む前に受け取る（読んでいる途中の書き込みでも印が消えるので、古い一覧に新しい印が付くことはない）
        var token = _library.BeginWorksSnapshot();
        Interlocked.Increment(ref _fullLoadCount);
        // 2026-11-29（ADR 0013）: 集めるで保存した音声作品を新着の整理に出すので、一覧を読む前に保存の記録を読み直す
        var roots = _library.GetRoots();
        RefreshReviewSaves(roots);
        // 2026-11-12 ユーザー指摘「音声のメディア別が崩れすぎてる」: ファイルが消えた作品（見つからない）は一覧に出さない。
        // フォルダーの名前を変えたあとの古いパスの作品が、自動のタグが付いているので消されずに残り、新しい作品の横に並んでいた（全体で約 9 万件）。
        // DB には残す（ファイルが戻れば同じ作品としてタグ・お気に入りごと戻る）。
        // 2026-11-12 ユーザー希望「全体的に動作を軽量化」: 見つからない作品は DB から読まない（そのタグが 230 万件のうち 200 万件あった）
        var works = _library.ListWorks(includeMissing: false);
        var index = WorkTagIndex.Build(works); // 画面のスレッドで数えずに済むように
        Volatile.Write(ref _tagIndex, index);
        // タグの件数は DB で数えず、出す作品から数える（起動のキャッシュから出すときと同じ。見つからない作品の分を数えない）
        var counts = index.Counts.ToDictionary(c => TagNames.Key(c.Name), c => c.Count, StringComparer.Ordinal);
        return ((roots, works, _library.GetFolderPolicies(), _library.GetTagInfos(counts), _library.GetFolderFormats()), token);
    }

    /// <summary>ReloadAsync が裏でする分: DB から全部を読み、compare なら起動のキャッシュと比べ、違って差し替えるときの行を作っておく。</summary>
    private ((IReadOnlyList<RootStatus>, IReadOnlyList<WorkSummary>, FolderPolicyResolver, IReadOnlyList<TagInfo>,
        IReadOnlyList<FolderFormat>) Data, string? Token, byte[]? Bytes, bool Same, PreparedRows? Rows) ReadForReload(bool compare)
    {
        var (data, token) = LoadSnapshot();
        var bytes = compare ? CacheBytesOf(data.Item2) : null;
        var same = bytes is not null && MatchesCache(bytes);
        return (data, token, bytes, same, same ? null : PrepareRows(data.Item1, data.Item2));
    }

    private void Apply((IReadOnlyList<RootStatus> Roots, IReadOnlyList<WorkSummary> Works, FolderPolicyResolver Policies, IReadOnlyList<TagInfo> Tags,
        IReadOnlyList<FolderFormat> Formats) data, PreparedRows? rows = null)
    {
        UiActivity.Mark("Apply"); // 2026-11-20 フリーズ対策の見張り（全体の読み直しを画面に出す。フォルダーの有無も見る）
        FolderFormatList = data.Formats;
        if (!_roots.Select(r => r.CurrentPath).SequenceEqual(data.Roots.Select(r => r.CurrentPath)))
            ResetDiskTree(); // 2026-11-13: フォルダー画面の左のツリーの「登録したフォルダー」
        _roots = data.Roots;
        RestartRootWatchers(); // 2026-11-22: 登録したフォルダーの変化を見張る
        RefreshMediaRows(); // 対象フォルダーの表示はルートの名前を使う
        _allWorks = data.Works;
        RaisePageTabs(); // v0.66.0: タブの件数
        _policies = data.Policies;
        RefreshFolderListRows();
        ResetDiskTreeIfFoldersChanged(); // 2026-11-22: 左のツリーの「登録したフォルダー」はメディアの対象フォルダーと新着の整理
        // v1.4.2: 読み込み済みのサムネイルは、同じ作品（場所と大きさが同じ）の新しい行に引き継ぐ（全部を読み直してもカードがちらつかない）
        _thumbnailCarry = _rowCache.Values
            .Where(r => r.LoadedThumbnail is not null)
            .ToDictionary(r => r.Work.Id, r => (r.Work, r.LoadedThumbnail!));
        _thumbnailBudget.Clear(); // 引き継いだ絵は、新しい行に渡したときに数え直す（持っている数は上限のまま）
        ReplaceRows(rows); // 2026-12-15: 裏で作っておいた行を使う（前は空にして、出すときに全部作っていた）
        TagItems = MakeTagItems(data.Tags); // v0.69.0: 代表の作品（カードの絵）を選ぶので、作品と一覧の行を作り直してから
        if (_location.RootId is { } rootId && rootId != FolderLocation.Disk && _roots.All(r => r.Root.Id != rootId))
            _location = FolderLocation.Top;
        RefreshRootRows();
        OnPropertyChanged(nameof(HasNoRoots));
        RefreshTagFilters();
        RefreshMediaFilters();
        BuildDestinations(); // v0.79.0: 新着の整理の入れる先（ルートの名前・フォルダーの扱いを使う）
        ApplyFilter();
        if (IsHomePage)
            _ = RefreshHomeAsync();
        PublishLibrary(); // 2026-11-18: タブを分けた窓にも知らせる（全体）
    }

    /// <summary>
    /// 設定の「ルート」の行（作品の数・つながっているか）を、今のルートと作品の一覧で作り直す。
    /// counts は裏で数えたルートごとの作品の数（なければここで数える。27 万件で約 0.03 秒）。
    /// </summary>
    private void RefreshRootRows(IReadOnlyDictionary<string, int>? counts = null)
    {
        Roots.Clear();
        counts ??= CountByRoot(_allWorks);
        foreach (var root in _roots)
        {
            Roots.Add(new RootRow(root.Root.DisplayName, root.CurrentPath ?? "", counts.GetValueOrDefault(root.Root.Id), root.State switch
            {
                RootState.Offline => "オフライン",
                RootState.Missing => "見つからない",
                _ => "",
            }, root.Root.Id));
        }
    }

    /// <summary>ルートごとの作品の数。</summary>
    private static Dictionary<string, int> CountByRoot(IEnumerable<WorkSummary> works)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var work in works)
            counts[work.RootId] = counts.GetValueOrDefault(work.RootId) + 1;
        return counts;
    }

    private void ApplyFilter()
    {
        if (_awaitingFirstTab)
            return; // 2026-11-25: 分けた窓は、移したタブを入れるまで一覧を作らない（作ってもすぐ捨てる）
        UiActivity.Mark("ApplyFilter"); // 2026-11-20 フリーズ対策の見張り（今の画面の一覧を作り直す。#2）
        if (SelectedNav?.IsHome == true)
        {
            BuildHome(); // v0.57.0: 作品が変わったら（お気に入り・走査など）ホームも作り直す
            return;
        }
        if (IsAuthorsPage)
        {
            // v1.15.0。作り直したときだけ、アーティストの画面（段階4）が読み直す
            if (BuildAuthors())
                RaiseAuthorsRebuilt();
            return;
        }
        if (IsTagsPage)
        {
            RefreshFilteredTags(); // 2026-11-13: タグ別の絞り込み（お気に入り・年齢区分・メディア）
            return;
        }
        if (SelectedNav?.Filter is not { } filter)
            return;
        if (IsFolderMode)
        {
            // 2026-11-13: フォルダー画面は PC のフォルダーをそのまま見る（ライブラリの作品は使わない）
            // 2026-11-27: カードのまとめ方を選んでいれば、このフォルダーの中のライブラリの作品をカードでまとめる（ShellViewModel.CardGrouping.cs）
            if (ApplyFolderCards(SearchKeys.Normalize(SearchText.Trim())))
            {
                ApplyGrouping();
                return;
            }
            ApplyDisk(SearchKeys.Normalize(SearchText.Trim()));
            ApplyGrouping();
            return;
        }
        var (workShown, rowShown) = ShownFilters(filter); // 差分の反映（ApplyWorkChanges）と同じ決め方
        var matched = (IsAuthorView ? AuthorPageWorks().Select(w => w.Work) : FilterWorks(_allWorks, workShown)).Select(RowFor).Where(rowShown);
        _folders = [];
        _filtered = Sort(matched);
        ApplyGrouping();
        RefreshAuthorsBehindPage();
    }

    /// <summary>
    /// 作品を絞る（並びはそのまま）。2026-11-25 ユーザー指摘「タブを外すときキュッとなる」: メディア別などの絞り込みは作品ごとに全部のメディアに当てはめるので、
    /// 本物の 51 万件で 0.2 秒ほどかかっていた。たくさんあるときは並列で当てはめる（絞り込みは作品を読むだけ。画面のスレッドはその間待つ）。
    /// </summary>
    private static IEnumerable<WorkSummary> FilterWorks(IReadOnlyList<WorkSummary> works, Func<WorkSummary, bool> keep)
    {
        if (works.Count < 20_000)
            return works.Where(keep);
        var kept = new bool[works.Count];
        System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, works.Count, 8_192), range =>
        {
            for (var at = range.Item1; at < range.Item2; at++)
                kept[at] = keep(works[at]);
        });
        return works.Where((_, at) => kept[at]);
    }

    /// <summary>作品の一覧の項目（あれば使い回す）。</summary>
    private WorkRow RowFor(WorkSummary work)
    {
        if (_rowCache.TryGetValue(work.Id, out var row))
            return row;
        row = NewRow(work, _roots.FirstOrDefault(r => r.Root.Id == work.RootId));
        TakeCarriedThumbnail(row);
        _rowCache[work.Id] = row;
        return row;
    }

    /// <summary>全部を読み直す前に読み込んであったサムネイル（作品の Id ごと。RowFor で新しい行に渡したら消す）。</summary>
    private Dictionary<string, (WorkSummary Work, System.Windows.Media.ImageSource Image)> _thumbnailCarry = [];

    /// <summary>フォルダー画面の「上へ」の先（ドライブの一番上からはドライブの一覧）。</summary>
    private static FolderLocation? FolderParent(FolderLocation location) => location.Parent;

    private void UpdateBreadcrumbs()
    {
        UiActivity.Mark("UpdateBreadcrumbs"); // 2026-11-20 フリーズ対策の見張り（#3。ドライブの名前は裏で読んだ値を使う）
        // 2026-11-13: PC › ドライブ › フォルダー…
        var crumbs = new List<Breadcrumb> { new("PC", FolderLocation.Top) };
        if (_location.IsDisk && Path.GetPathRoot(_location.Path) is { Length: > 0 } drive)
        {
            crumbs.Add(new Breadcrumb(DriveLabel(drive), FolderLocation.OnDisk(drive)));
            var path = drive;
            foreach (var part in _location.Path[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                path = Path.Combine(path, part);
                crumbs.Add(new Breadcrumb(part, FolderLocation.OnDisk(path)));
            }
        }
        // 深いフォルダーは、PC・ドライブと最後の 3 つだけを出し、間は「…」にまとめる（押すとまとめた最後のフォルダーへ）
        if (crumbs.Count > 6)
            crumbs = [crumbs[0], crumbs[1], new Breadcrumb("…", crumbs[^4].Location), .. crumbs.TakeLast(3)];
        Breadcrumbs = crumbs;
        OnPropertyChanged(nameof(CurrentLocation));
        RaiseRescanScope(); // フォルダーの画面は開いているフォルダーを走査し直す
        RestartFolderWatcher(); // 2026-11-22: 開いているフォルダーの変化を見張る
        _ = RefreshOpenFolderAsync(); // 2026-11-13: 開いたフォルダーの中身が変わっていたら、そのフォルダーだけを読み直す
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CanGoUp));
        UpdateTabTitle(); // v0.71.0: フォルダーを移る
    }

    /// <summary>フォルダー画面で場所を移る（履歴に積む）。</summary>
    public void NavigateTo(FolderLocation location)
    {
        if (location == _location)
            return;
        _back.Push(_location);
        _forward.Clear();
        MoveTo(location);
    }

    private void MoveTo(FolderLocation location)
    {
        _location = location;
        _diskPath = null; // 開くたびにディスクから読み直す
        SelectedItem = null;
        ResetShown();
        ApplyFilter();
    }

    /// <summary>戻る（Alt+← / マウスの戻るボタン）。</summary>
    [RelayCommand]
    private void GoBack()
    {
        if (!IsFolderMode || _back.Count == 0)
            return;
        _forward.Push(_location);
        MoveTo(_back.Pop());
    }

    /// <summary>進む（Alt+→ / マウスの進むボタン）。</summary>
    [RelayCommand]
    private void GoForward()
    {
        if (!IsFolderMode || _forward.Count == 0)
            return;
        _back.Push(_location);
        MoveTo(_forward.Pop());
    }

    /// <summary>上のフォルダーへ（Alt+↑ / Backspace）。</summary>
    [RelayCommand]
    private void GoUp()
    {
        if (IsInGroup)
        {
            CloseGroup();
            return;
        }
        if (IsFolderMode && FolderParent(_location) is { } parent)
            NavigateTo(parent);
    }

    /// <summary>アドレスバーの区切りを押したとき。</summary>
    [RelayCommand]
    private void GoToBreadcrumb(Breadcrumb? crumb)
    {
        if (crumb is not null)
            NavigateTo(crumb.Location);
    }

    /// <summary>ダブルクリック・Enter: フォルダーなら中に入り、作品なら開く。</summary>
    [RelayCommand]
    private async Task OpenItemAsync(GalleryItem? item)
    {
        item ??= SelectedItem;
        if (item is WorkRow)
            _galleryActive = false; // 2026-11-22: ギャラリーと並べているとき、開いたらキーは右のビューアに効かせる
        if (item is FolderItem folder)
            NavigateTo(folder.Location);
        else if (item is GroupCard { MediaId: { } mediaId })
            OpenMediaCard(mediaId); // v0.69.0: 「すべて」のメディアのカード
        else if (item is GroupCard card)
            OpenGroup(card.GroupKey); // 2026-11-22: フォルダーの階層のカードはフォルダー（同じ名前のフォルダーがあっても見分ける）
        else if (item is WorkRow disk && IsFolderMode && IsLoose(disk.Work))
            await OpenDiskFileAsync(disk); // 2026-11-13: フォルダー画面のファイル
        else if (item is WorkRow row)
            await OpenAsync(row);
    }

    /// <summary>フォルダーの右クリック「エクスプローラーで開く」。</summary>
    [RelayCommand]
    private void OpenFolderInExplorer(FolderItem? folder)
    {
        var title = folder?.Title ?? "";
        string Said(OpenResult result) => result == OpenResult.Opened ? $"「{title}」を開きました" : $"「{title}」を開けませんでした";
        if (folder is { Location.IsDisk: true })
        {
            var disk = folder.Location.Path;
            OpenInBackground(() => _opener.Open(disk), Said); // 2026-11-20 フリーズ対策 #3: 確かめと起動は裏で
            return;
        }
        if (folder?.Location.RootId is not { } rootId)
            return;
        var root = _roots.FirstOrDefault(r => r.Root.Id == rootId);
        if (root is not { State: RootState.Online, CurrentPath: { } rootPath })
        {
            StatusText = $"「{folder.Title}」のドライブが接続されていません";
            return;
        }
        var path = Path.Combine(rootPath, folder.Location.Path);
        OpenInBackground(() => _opener.Open(path), Said);
    }

    private string? RootPathOf(WorkRow row) => RootPathOf(row.Work);

    private string? RootPathOf(WorkSummary work) =>
        _roots.FirstOrDefault(r => r.Root.Id == work.RootId) is { State: RootState.Online, CurrentPath: { } path } ? path : null;

    /// <summary>表示された項目のサムネイルをバックグラウンドで作る（UI スレッドでデコードしない）。</summary>
    private async Task LoadThumbnailAsync(WorkRow row)
    {
        if (_thumbnails is not null && IsLoose(row.Work) && row.Work.Unit == WorkUnit.File)
        {
            // ライブラリの外のファイル（v1.13.0）はパスと更新日時でサムネイルを作る（2026-11-13: フォルダー画面のファイルも。並べて作る数を絞る）
            var loose = row.Work;
            await _thumbnailGate.WaitAsync();
            try
            {
                ShowThumbnail(row, await Task.Run(() => _thumbnails.LoadFile(loose.SourcePath, loose.UpdatedAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }
            finally
            {
                _thumbnailGate.Release();
            }
            return;
        }
        if (_thumbnails is null || RootPathOf(row) is not { } rootPath)
            return;
        await _thumbnailGate.WaitAsync();
        try
        {
            ShowThumbnail(row, await Task.Run(() => _thumbnails.Load(row.Work, rootPath)));
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    /// <summary>表示中の全項目のサムネイルを同期で読み込む（画面書き出し用）。</summary>
    public void LoadAllThumbnails() => LoadThumbnailsNow(Works);

    internal void LoadThumbnailsNow(IEnumerable<WorkRow> rows)
    {
        if (_thumbnails is null)
            return;
        foreach (var row in rows)
            ShowThumbnail(row, IsLoose(row.Work) ? _thumbnails.LoadFile(row.Work.SourcePath, row.Work.UpdatedAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture))
                : RootPathOf(row) is { } rootPath ? _thumbnails.Load(row.Work, rootPath) : null);
    }

    [RelayCommand]
    private void Select(GalleryItem? item) => SelectedItem = item;

    [RelayCommand]
    private void ShowGrid()
    {
        IsMasonry = false;
        IsGridView = true;
    }

    [RelayCommand]
    private void ShowList() => IsGridView = false;

    /// <summary>右クリックメニューの「表示」。カードの大きさを選ぶとカード表示に戻す（段組みのときは段組みのまま、列の幅を変える）。</summary>
    [RelayCommand]
    private void SetCardSize(CardSize size)
    {
        CardSize = size;
        IsGridView = true;
    }

    [RelayCommand]
    // 2026-11-22: メニューに出すのは なし・フォルダーの階層・日時・年齢区分だけ。なくした分け方は設定を読むときにフォルダーの階層にする（ViewSettingsStore.Supported）
    private void SetGroupBy(GroupBy groupBy) => GroupBy = groupBy == GroupBy.Root ? GroupBy.Tree : groupBy;

    /// <summary>グループ見出しのクリックで折りたたむ／開く。</summary>
    [RelayCommand]
    private void ToggleGroup(GroupHeaderRow? header)
    {
        if (header is null)
            return;
        if (!_toggledGroups.Add(header.Label))
            _toggledGroups.Remove(header.Label);
        GroupToggleVersion++; // リスト表示の見出しも同じ状態
        BuildRows();
    }

    [RelayCommand(CanExecute = nameof(CanAddRoot))]
    private async Task AddRootAsync()
    {
        // 2026-11-21 ユーザー希望「フォルダを足す画面で複数フォルダを選びたい」: 選んだものを順に登録し、新しく足した分をまとめて走査する
        var folders = _dialogs.PickFolders("ライブラリに追加するフォルダー");
        var added = new List<string>();
        var already = new List<string>();
        foreach (var folder in folders)
        {
            // v0.62.0: 重なるフォルダーは断らずに 1 つの登録にまとめる（中なら何もしない）。基本メディアにも出す
            if (await RegisterFolderAsync(folder, addToBuiltinMedia: true) is not { Root: { } root } result)
                continue;
            if (!result.IsNew)
                already.Add(folder);
            else if (!added.Contains(root.Id))
                added.Add(root.Id);
        }
        if (added.Count == 0)
        {
            if (already.Count > 0)
                StatusText = already.Count == 1 ? $"「{already[0]}」はもう足してあります" : $"選んだ {already.Count:N0} 個のフォルダーはもう足してあります";
            return;
        }
        await ReloadAsync();
        await ScanRootsAsync(added);
    }

    private bool CanAddRoot() => !IsScanning;

    /// <summary>
    /// 設定の「ルート」の「登録を外す…」（v0.59.0。2026-11-04 ユーザー希望「登録したルートを削除したい」）。
    /// 確かめてから、そのルートの作品とアプリの中の記録を消す。フォルダー・ファイルには触れない（もう一度追加すれば作品は走査で戻る。タグ・お気に入りは戻らない）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAddRoot))]
    private async Task RemoveRootAsync(RootRow? root)
    {
        if (root is null || root.Id.Length == 0)
            return;
        await ConfirmAndRemoveRootAsync(root, $"「{root.Name}」の登録を外しますか？", "登録を外す");
    }

    /// <summary>確かめてから登録を外す（v0.59.0。v0.62.0 から使われなくなったフォルダーの確認にも使う）。外したら true。</summary>
    private async Task<bool> ConfirmAndRemoveRootAsync(RootRow root, string heading, string confirmText)
    {
        var marked = _allWorks.Where(w => w.RootId == root.Id).ToList();
        var favorites = marked.Count(w => w.IsFavorite);
        var tagged = marked.Count(w => w.Tags.Count > 0);
        var details = new List<string>
        {
            $"フォルダー: {(root.Path.Length > 0 ? root.Path : root.Name)}",
            $"アプリから消えるもの: 作品 {marked.Count:N0} 件の登録" + (favorites > 0 ? $"・お気に入り {favorites:N0} 件" : "") + (tagged > 0 ? $"・タグを付けた作品 {tagged:N0} 件" : ""),
            "続きから・しおり・フォルダーの設定（扱い・年齢区分・形式）・最近使った入れる先も消えます",
            "フォルダーとファイルはそのまま残ります（消しも動かしもしません）",
        };
        if (!_dialogs.Confirm(heading,
                "もう一度足せば作品は走査で戻りますが、タグ・お気に入り・続きからは戻りません。", details, confirmText))
            return false;
        await Task.Run(() => _library.RemoveRoot(root.Id));
        // v0.81.0 から: 最近使った入れる先のうち、このフォルダーの中のものも忘れる
        if (_pendingRescans.Remove(root.Id) | _recentDestinations.RemoveAll(r => r.RootId == root.Id) > 0)
            SaveSettings();
        await ReloadAsync();
        StatusText = $"「{root.Name}」の登録を外しました（ファイルはそのままです）";
        return true;
    }

    /// <summary>
    /// 走査中に出す場所（「「@KX\1_anime・@KX\1_av」」、4 か所からは「「@KX\1_anime・@KX\1_av」ほか 5 か所」。"" はルートの名前だけ）。
    /// 2026-11-22: ルート全体の走査でも、ルートの名前ではなく実際に読むフォルダーを出す。
    /// </summary>
    public static string ScanPlaceText(string rootName, IReadOnlyList<string> folders)
    {
        var places = folders.Select(f => f.Trim('\\') is { Length: > 0 } relative ? rootName + "\\" + relative : rootName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return places.Count <= 3 ? $"「{string.Join("・", places)}」" : $"「{string.Join("・", places.Take(2))}」ほか {places.Count - 2:N0} か所";
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ScanAllAsync(CancellationToken cancellationToken)
    {
        IsScanning = true;
        try
        {
            var only = _scanOnly;
            _scanOnly = null;
            var folders = _scanFolders; // v1.15.0: メディアの再走査はそのフォルダーだけ
            _scanFolders = null;
            var auto = _autoRefreshName; // 開いたフォルダーの自動の読み直し
            _autoRefreshName = null;
            var roots = (await Task.Run(_library.GetRoots, cancellationToken)).Where(r => only is null || only.Contains(r.Root.Id)).ToList();
            // v0.79.0: 走査の前からあった作品（新しく登録した作品だけに AI のタグを付けるため。一覧を読む前の走査でも DB から数える）。
            // 2026-11-17: ID だけを読む（前は見つからない作品を含めて、すべての作品をタグごと読んでいた）
            // 2026-11-22: ライブラリの外で AI で読んであった結果を、走査で入った作品へ移すのにも使う（登録したときの AI の設定を切っていても読む）
            var before = await Task.Run(() => AiTagWhenRegistered || _library.HasFileAiResults() ? _library.ListWorkIds() : null, cancellationToken);
            int works = 0, added = 0, missing = 0, issues = 0, skipped = 0;
            int bundled = 0, bundledVolumes = 0;
            var bundleErrors = new List<string>();
            var scanned = new List<(RootStatus Root, IReadOnlyCollection<string> Folders)>();
            // 2026-12-01。ADR 0015: 「巻を 1 つの zip にまとめる」を選んだメディア・フォルダーは、走査より先に、すべてのルートの巻をまとめる
            // （2026-12-01 ユーザー指摘「走査中としかでてなくていまどのまんがをどこまで進めたのかがわかりにくい」: 前はルートごとに走査の直前にまとめていたので、
            // 前のルートの走査が終わるまでまとめ始めず、「走査中」しか出なかった。今は何シリーズ目か・どのまんがのどの巻か・段階・大きさを出す）
            var mergePlans = new List<(RootStatus Root, MediaShelf.Organizing.VolumeBundlePlan Plan)>();
            foreach (var root in roots.Where(r => r.State == RootState.Online))
            {
                var part = folders?.GetValueOrDefault(root.Root.Id);
                var found = await Task.Run(() => _library.PlanVolumeMerges(root, part), cancellationToken);
                mergePlans.AddRange(found.Select(plan => (root, plan)));
            }
            if (mergePlans.Count > 0)
            {
                var merged = await MergeVolumesWithProgressAsync(mergePlans, cancellationToken);
                bundled += merged.Bundles;
                bundledVolumes += merged.Volumes;
                bundleErrors.AddRange(merged.Errors);
            }
            foreach (var root in roots)
            {
                // v0.54.0: 進み具合は走査の欄に出す（AI のタグなどの進み具合と入れ替わらない）。遅れて届いた進み具合は、欄を消したあとは書かない
                var part = folders?.GetValueOrDefault(root.Root.Id);
                // 2026-11-22 ユーザー指摘「年齢区分でR18にしてるだけのフォルダが走査対象になってたり」: ルート全体の走査でも、ルートの名前ではなく実際に読む場所
                // （メディアの対象フォルダー・新着の整理）を出す。読む場所のない登録（R18 にしただけのフォルダーなど）は「走査中」を出さない（ディスクも読まない）
                if (part is null && root.State != RootState.Online && !HasNoScanScope && !IsScanTargetRoot(root.Root.Id))
                    continue; // つながっていない、読む場所のない登録は「未接続」にも数えない
                var targets = part ?? await Task.Run(() => _library.ScanTargets(root), cancellationToken);
                var place = ScanPlaceText(root.Root.DisplayName, targets ?? [""]);
                var activity = part is null && targets is { Count: 0 } ? null : BeginActivity($"{place}を走査中…");
                var progress = activity is null ? null : new ThrottledProgress<int>(count => activity.Text = $"{place}を走査中… {count:N0} ファイル");
                ScanSummary? summary;
                try
                {
                    summary = await Task.Run(() => part is null ? _library.ScanRoot(root, progress, cancellationToken)
                        : _library.ScanFolders(root, part, progress, cancellationToken), cancellationToken);
                }
                finally
                {
                    if (activity is not null)
                        EndActivity(activity);
                }
                if (summary is null)
                {
                    skipped++;
                    continue;
                }
                scanned.Add((root, part ?? [""]));
                if (part is null && _pendingRescans.Remove(root.Root.Id)) // フォルダーだけの走査では、形式の変更のあとの走査の印は残す
                    SaveSettings();
                works += summary.Works;
                added += summary.Added;
                missing += summary.Missing;
                issues += summary.Issues;
            }
            // 2026-11-17: 走査した範囲の作品だけを入れ替える（前はライブラリ全体を読み直し、作品の行もすべて作り直していた。
            // 開いたフォルダーの自動の読み直しでも、そのたびに 2〜3 秒・約 650 MB を使っていた）。ルートの場所・つながりが変わっていたら全体を読み直す
            await MergeScannedAsync(scanned, roots: true);
            if (auto is not null)
            {
                // 開いたフォルダーの自動の読み直し（2026-11-13）: 増えた・消えたものがあったときだけ知らせる
                if (added > 0 || missing > 0)
                    StatusText = $"「{auto}」の変化を読み込みました（新規 {added:N0}、見つからない {missing:N0}）";
            }
            else
                StatusText = $"走査完了: 作品 {works:N0}（新規 {added:N0}、見つからない {missing:N0}）・問題 {issues:N0} 件"
                    + (skipped > 0 ? $"・未接続のルート {skipped} 件は保留" : "");
            if (bundled > 0 || bundleErrors.Count > 0)
            {
                var bundleText = (bundled > 0 ? $"巻を {bundled:N0} 個の zip にまとめました（{bundledVolumes:N0} 巻。元の書庫はごみ箱へ）" : "")
                    + (bundleErrors.Count > 0 ? $"{(bundled > 0 ? "・" : "")}まとめられなかったシリーズ {bundleErrors.Count:N0} 件" : "");
                StatusText = auto is not null ? bundleText : $"{StatusText}・{bundleText}";
                if (bundleErrors.Count > 0 && auto is null)
                    _dialogs.ShowInfo("まとめられなかったシリーズがあります", "これらのシリーズは元の書庫のまま残しています。", bundleErrors);
            }
            if (before is not null && added > 0)
                _registeredAiTagging = TagRegisteredWithAiAsync(before); // 裏で付ける（走査は待たない。進み具合は AI のタグの欄）
        }
        catch (OperationCanceledException)
        {
            StatusText = "走査を中止しました（中止したルートの DB は変更していません）";
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>
    /// 開く: マンガ・画像はアプリ内のビューア（P2-1）、動画はアプリ内のプレイヤー（P2-3）、
    /// 音声は中身のメニュー（まだ再生しない。2026-10-29 ユーザー希望）、ゲームは起動（P2-4）、それ以外は既定のアプリ。
    /// v0.56.0: 新しい形式（rar・epub・psd など）は既定のアプリ、HTML5 ゲームは既定のブラウザ（D14）。
    /// </summary>
    [RelayCommand]
    private async Task OpenAsync(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out _))
            return;
        _galleryActive = false; // 2026-11-22: ギャラリーと並べているとき、開いたらキーは右のビューアに効かせる
        EnterTreeFolderOf(row); // 2026-11-22: フォルダーの階層で今のフォルダーにない作品なら、そのフォルダーに入る（ビューアの一覧もそのフォルダー）
        // ゲームは確認の画面・展開（右下のパネル）があるので出さない
        using var loading = row.Work.Kind == MediaKind.Game ? null : BeginLoading($"「{row.Title}」を開いています…");
        if (CanOpenInApp(row.Work) || await IsVideoPostWithPicturesAsync(row))
            await OpenViewerAsync(row);
        else if (CanPlay(row.Work) && HasContents(row.Work))
            await ShowContentsAsync(row);
        else if (CanPlay(row.Work))
            await OpenPlayerAsync(row);
        else if (row.Work.Reason == MediaShelf.Scanning.WorkDetector.HtmlGameReason)
            OpenInBrowser(row); // HTML5 ゲーム（v0.56.0）は index.html を既定のブラウザで開く
        else if (row.Work.Kind == MediaKind.Game && _games is not null)
            await LaunchGameAsync(row);
        else
            OpenExternal(row);
    }

    /// <summary>右クリックの「既定のアプリで開く」（関連付けられたアプリ。実行ファイルは開かない）。</summary>
    [RelayCommand]
    private void OpenExternal(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out var path))
            return;
        var title = row.Title;
        OpenInBackground(() => _opener.Open(path), result => result switch // 2026-11-20 フリーズ対策 #3: 確かめと起動は裏で
        {
            OpenResult.Opened => $"「{title}」を開きました",
            OpenResult.NotFound => $"「{title}」が見つかりません。再走査してください",
            OpenResult.Blocked => "実行ファイルは「既定のアプリで開く」では開きません（ゲームは「起動」で起動します）",
            OpenResult.SelfAssociated => SelfAssociatedText(title, null), // 既定のアプリが MediaShelf 自身（2026-11-28）
            _ => $"「{title}」を開けませんでした",
        });
    }

    /// <summary>右クリックの「ブラウザで開く」: ブラウザで開く形式の作品の HTML を既定のブラウザで開く（ユーザーが選んだときだけ）。</summary>
    [RelayCommand]
    private void OpenInBrowser(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out _))
            return;
        // 2026-11-20 フリーズ対策 #3: HTML を探す（DB を読む）のと、確かめて起動するのは裏で
        var (title, work, roots) = (row.Title, row.Work, _roots);
        OpenInBackground(() => _library.BrowserPageOf(work, roots) is { } page ? _opener.Open(page) : OpenResult.NotFound, result => result switch
        {
            OpenResult.Opened => $"「{title}」をブラウザで開きました",
            OpenResult.NotFound => $"「{title}」の HTML が見つかりません。再走査してください",
            _ => $"「{title}」をブラウザで開けませんでした",
        });
    }

    /// <summary>右クリックの「ファイルの場所を開く」。エクスプローラーで作品を選んだ状態にする（ファイルは開かない）。</summary>
    [RelayCommand]
    private void Reveal(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out var path))
            return;
        var title = row.Title;
        OpenInBackground(() => _opener.Reveal(path), result => result switch // 2026-11-20 フリーズ対策 #3: 確かめと起動は裏で
        {
            OpenResult.Opened => $"「{title}」の場所を開きました",
            OpenResult.NotFound => $"「{title}」が見つかりません。再走査してください",
            _ => $"「{title}」の場所を開けませんでした",
        });
    }

    [RelayCommand]
    private void CopyPath(WorkRow? row)
    {
        if (TryResolvePath(ref row, out var path))
            Copy(path, "パス");
    }

    [RelayCommand]
    private void CopyTitle(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is not null)
            Copy(row.Title, "タイトル");
    }

    /// <summary>
    /// 右クリックの「名前の変更」（F2）。ファイル作品は拡張子を変えず、付属ファイルも合わせて変える。
    /// 入力のたびに計画を作って検証・プレビューし、決定後に計画を作りなおして実行する（§5.11）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditFiles))]
    private async Task RenameAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is not null && IsBesideViewer)
        {
            // 2026-11-22: ギャラリーと並べた左のギャラリーから。見ている作品なら、ビューアの帯と同じくファイルを放してから変えて開き直す
            await RenameViewedAsync(row);
            RebindViewedRows();
            return;
        }
        if (row is not null && AskRename(row) is { } name)
            await ApplyRenameAsync(row, name);
    }

    /// <summary>新しい名前を聞く（保管フォルダーの作品は聞かない。キャンセルは null）。</summary>
    private string? AskRename(WorkRow row)
    {
        if (row.Work.IsKept)
        {
            StatusText = $"「{row.Title}」は保管フォルダーの作品なので、名前を変更しません";
            return null;
        }
        var work = row.Work;
        var roots = _roots;
        // フォルダーとファイルの束（v0.44.0）は拡張子なし。束は番号の前の名前を変え、番号と拡張子はそのまま
        var isFile = work.Unit == WorkUnit.File;
        var current = isFile ? Path.GetFileNameWithoutExtension(work.SourcePath) : Path.GetFileName(work.SourcePath);
        return _dialogs.PromptRename($"「{row.Title}」の名前を変更", current, isFile ? Path.GetExtension(work.SourcePath) : null,
            input =>
            {
                if (input == current)
                    return new RenamePreview("", []);
                var preview = _library.PlanRename(work, roots, input);
                return new RenamePreview(preview.Error,
                    preview.Moves.Select(m => $"{Path.GetFileName(m.From)}  →  {Path.GetFileName(m.To)}").ToList());
            });
    }

    /// <summary>名前を変える。afterReload は一覧を読み直した直後に呼ぶ（ビューアを開き直す）。</summary>
    private async Task ApplyRenameAsync(WorkRow row, string name, Func<Task>? afterReload = null)
    {
        var work = row.Work;
        var roots = _roots;
        var error = await Task.Run(() =>
        {
            var plan = _library.PlanRename(work, roots, name);
            return plan.IsValid ? _library.Rename(work, plan) : plan.Error;
        });
        StatusText = error ?? $"名前を「{name}」に変更しました";
        await MergeWorksAsync([work.Id]); // 2026-11-17: その作品だけを読み直す（前はライブラリ全体を読み直していた）
        SelectedWork = Works.FirstOrDefault(w => w.Work.Id == work.Id);
        if (afterReload is not null)
            await afterReload();
    }

    /// <summary>
    /// 右クリックの「削除」（Delete）。ごみ箱へ移す（完全削除はしない。§5.13）。確認なしですぐ移し、Ctrl+Z で戻せる（2026-11-20）。
    /// 複数選択中は選んだ作品をまとめて移す。保管フォルダーの作品と、計画を作れない作品（見つからない等）は除き、状態欄に理由を出す。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync(WorkRow? row)
    {
        if (IsBesideViewer)
        {
            await ChangeBesideViewerAsync(TargetsOf(row), PrepareDeleteAsync); // 2026-11-22: ギャラリーと並べた左のギャラリーから
            return;
        }
        if (await PrepareDeleteAsync(TargetsOf(row)) is { } change)
            await change.Run();
    }

    /// <summary>削除の計画を作る（消せる作品がないときは null）。ファイルを変えるのは Run。</summary>
    private async Task<PreparedChange?> PrepareDeleteAsync(IReadOnlyList<WorkRow> targets)
    {
        if (targets.Count == 0)
            return null;
        var single = targets.Count == 1 ? targets[0] : null;
        // ライブラリの外のファイル（フォルダー画面のファイル・エクスプローラーから開いたファイル）は、ファイルとしてごみ箱へ移す（保管の決まりは作品だけ）
        var files = targets.Where(t => IsLoose(t.Work)).ToList();
        var candidates = targets.Where(t => !IsLoose(t.Work) && !t.Work.IsKept).ToList();
        if (candidates.Count == 0 && files.Count == 0)
        {
            StatusText = single is not null
                ? $"「{single.Title}」は保管フォルダーの作品なので、削除しません"
                : "選んだ作品はすべて保管フォルダーの作品なので、削除しません";
            return null;
        }
        var roots = _roots;
        var (plans, lostFiles) = await Task.Run(() => (
            candidates.Select(r => (Row: r, Plan: _library.PlanDelete(r.Work, roots))).ToList(),
            files.Where(f => !File.Exists(f.Work.SourcePath) && !Directory.Exists(f.Work.SourcePath)).ToHashSet()));
        var ready = plans.Where(p => p.Plan.IsValid).ToList();
        var readyFiles = files.Where(f => !lostFiles.Contains(f)).ToList();
        var skipped = plans.Where(p => !p.Plan.IsValid).Select(p => (p.Row, p.Plan.Error))
            .Concat(lostFiles.Select(f => (Row: f, Error: (string?)"見つかりません")))
            .ToList();
        if (ready.Count == 0 && readyFiles.Count == 0)
        {
            StatusText = single is not null
                ? $"「{single.Title}」は削除できません: {skipped[0].Error}"
                : $"削除できる作品がありません（「{skipped[0].Row.Title}」: {skipped[0].Error}）";
            return null;
        }

        // v0.79.0（2026-11-06 ユーザー決定「即時反映」）: 受信箱ではごみ箱へ確認なしで移していた。
        // 2026-11-20 ユーザー指摘「ビュワーでの削除にダイアログが挟まる」「整理画面と同じような操作感にしてほしい」: どの画面でも確認なしで移し、
        // Ctrl+Z（状態欄の「元に戻す」）でごみ箱から戻せるようにした。移さなかった作品（保管・見つからない など）は状態欄に出す
        var notes = "";
        var keptCount = targets.Count - files.Count - candidates.Count;
        if (single is null && keptCount > 0)
            notes += $"。保管フォルダーの {keptCount:N0} 件は移しません";
        if (single is null && skipped.Count > 0)
            notes += $"。{skipped.Count:N0} 件は移せません（「{skipped[0].Row.Title}」: {skipped[0].Error}）";
        // ビューアの左の一覧を絞っていれば、消す前の並びを覚える（Ctrl+Z で戻したら元の位置に出す。次の作品を開くと絞った一覧から外れるので、ここで覚える）
        var viewerBefore = (_viewerList, _viewerListLabel);

        return new PreparedChange([.. ready.Select(p => p.Row), .. readyFiles], async () =>
        {
            var since = DateTime.UtcNow;
            var (results, fileResults) = await Task.Run(() => (
                ready.Select(p => (p.Row, p.Plan, Error: _library.Recycle(p.Row.Work, p.Plan))).ToList(),
                readyFiles.Select(f => (Row: f, Error: _library.RecycleLoose(f.Work.SourcePath))).ToList()));
            var recycled = results.Where(r => r.Error is null).ToList();
            var recycledFiles = fileResults.Where(r => r.Error is null).Select(r => r.Row).ToList();
            var failed = results.Where(r => r.Error is not null).Select(r => (r.Row, r.Error)).Concat(fileResults.Where(r => r.Error is not null)).ToList();
            var removed = recycled.Select(r => r.Row).Concat(recycledFiles).ToList();
            var unit = recycled.Count == 0 ? "個の項目" : "件";
            var label = single is not null ? $"「{UndoName(single.Title)}」をごみ箱へ移した" : $"{removed.Count:N0} {unit}をごみ箱へ移した";
            RememberRecycled([.. recycled.Select(r => (r.Row.Work, r.Plan))], [.. recycledFiles.Select(f => f.Work.SourcePath)], since, label, viewerBefore);
            var undo = removed.Count > 0 ? "（Ctrl+Z で元に戻せます）" : "";
            StatusText = single is not null
                ? failed.FirstOrDefault().Error ?? $"「{UndoName(single.Title)}」をごみ箱へ移しました{undo}"
                : failed.Count == 0
                    ? $"{removed.Count:N0} {unit}をごみ箱へ移しました{undo}{notes}"
                    : $"{removed.Count:N0} {unit}をごみ箱へ移しました{undo}。{failed.Count:N0} 件は移せませんでした（「{failed[0].Row.Title}」: {failed[0].Error}）{notes}";
            if (SelectedWork is { } selected && removed.Contains(selected))
                SelectedWork = null;
            // フォルダー画面: 消したファイルをすぐ一覧から外す（ディスクを読み直すまで残っていた。2026-11-20 ユーザー指摘「削除したのにギャラリーで残留したまま」）
            ForgetDiskPaths([.. recycled.SelectMany(r => r.Plan.Paths.Select(p => Path.Combine(r.Plan.RootPath, p))), .. recycledFiles.Select(f => f.Work.SourcePath)]);
            if (results.Any(r => r.Error is not null))
                await ReloadAsync();
            else if (recycled.Count > 0)
                await RemoveWorksAsync(recycled.Select(r => r.Row.Work.Id).ToHashSet());
            else
                ApplyFilter();
        });
    }

    /// <summary>名前の変更: 走査中・保管フォルダーの作品・複数選択中は使えない（右クリックの項目を淡色にする）。</summary>
    private bool CanEditFiles(WorkRow? row) => !IsScanning && (row ?? SelectedWork)?.Work.IsKept != true && TargetsOf(row).Count <= 1;

    /// <summary>削除: 走査中は使えない。対象（複数選択中は選んだ作品）に保管フォルダー以外の作品が 1 件でもあれば使える。</summary>
    private bool CanDelete(WorkRow? row) => !IsScanning && TargetsOf(row).Any(t => !t.Work.IsKept);

    // ---- 年齢区分・フォルダー設定（§5.1 / §5.9） ----

    /// <summary>右クリックの「年齢区分」。value は inherit（フォルダーに従う）/ unrated / general / r15 / r18。対象は右クリックで選んだ作品。</summary>
    [RelayCommand]
    private async Task SetWorkAgeRatingAsync(string? value)
    {
        if (value is null || TargetsOf(null) is not { Count: > 0 } targets)
            return;
        AgeRating? rating = value == "inherit" ? null : EnumText.Parse<AgeRating>(value);
        var works = targets.Select(t => t.Work).ToList();
        await Task.Run(() => _library.SetWorkAgeRatings(works, rating));
        var label = targets.Count > 1 ? $"{targets.Count:N0} 件" : $"「{targets[0].Title}」";
        StatusText = rating is { } r
            ? $"{label}の年齢区分を{AgeLabels.For(r)}にしました"
            : $"{label}の年齢区分を、フォルダーの設定に従うようにしました";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
    }

    /// <summary>フォルダーの右クリックの「扱い」。value は inherit（親に従う）/ organize（整理対象）/ keep（保管）。</summary>
    [RelayCommand]
    private Task SetFolderHandlingAsync(string? value) => value is null ? Task.CompletedTask
        : UpdateFolderSettingAsync(
            s => s with { Handling = value == "inherit" ? null : EnumText.Parse<FolderHandling>(value) },
            value switch { "keep" => "保管にしました（名前の変更・削除をしません）", "organize" => "整理対象にしました", _ => "扱いを親フォルダーに従うようにしました" });

    /// <summary>フォルダーの右クリックの「既定の年齢区分」。value は inherit / unrated / general / r15 / r18。</summary>
    [RelayCommand]
    private Task SetFolderAgeRatingAsync(string? value) => value is null ? Task.CompletedTask
        : UpdateFolderSettingAsync(
            s => s with { AgeRating = value == "inherit" ? null : EnumText.Parse<AgeRating>(value) },
            value == "inherit" ? "既定の年齢区分を親フォルダーに従うようにしました"
                : $"既定の年齢区分を{AgeLabels.For(EnumText.Parse<AgeRating>(value))}にしました（中の作品に受け継がれます）");

    /// <summary>
    /// フォルダーの右クリックの「音楽フォルダーにする / やめる」（v0.25.0）。中の音声を 1 曲ずつの作品にする（受け継ぐ）。
    /// 作品の分け方が変わるので、設定のあと走査して反映する（ファイルには触れない）。
    /// </summary>
    [RelayCommand]
    private async Task SetFolderMusicAsync(string? value)
    {
        if (value is null || IsScanning)
            return;
        var music = value == "on";
        if (SelectedItem is FolderItem { SettingLocation.RootId: { } musicRoot })
            MarkRescan([musicRoot]);
        await UpdateFolderSettingAsync(s => s with { IsMusic = music ? true : null },
            music ? "音楽フォルダーにしました（中の音声を 1 曲ずつの作品にします）" : "音楽フォルダーをやめました");
        var message = StatusText;
        await ScanAllCommand.ExecuteAsync(null);
        StatusText = $"{message}。走査して反映しました";
    }

    /// <summary>
    /// フォルダーの右クリックの「巻を 1 つの zip にまとめる」（2026-12-01。ADR 0015。2026-12-01 ユーザー希望「同じ種類だけど巻が違うものが別のrarとしてばらばらになっているが、
    /// 走査するたびに1つのファイルにまとめることは可能か？」）。付けたら、続けて走査してまとめる（元の書庫はごみ箱へ）。
    /// </summary>
    [RelayCommand]
    private async Task ToggleFolderMergeVolumesAsync()
    {
        if (IsScanning || SelectedItem is not FolderItem folder)
            return;
        var on = !folder.IsMergeVolumesOwn;
        if (on && !_dialogs.Confirm($"「{folder.Title}」の巻を 1 つの zip にまとめますか？",
                "走査のたびに、このフォルダーのすぐ下にある同じシリーズの書庫（例: 作品名_v01.rar・作品名_v02-03.rar）を「作品名.zip」にまとめます。",
                [
                    "zip の中には元の書庫をそのまま入れます（中の名前が重なったら「(1)」を付けます）",
                    "書いた zip を読み直して元と同じかを確かめてから、元の書庫をごみ箱へ移します（ごみ箱に入らないシリーズはまとめません）",
                    "元の書庫の作品のタグ・続きから・しおりは、まとめた zip には引き継ぎません",
                    "巻の名前の変更・削除は、ビューアのサイドバーの巻を右クリックしてできます",
                    "このあとすぐ走査してまとめます（大きいフォルダーは時間がかかります）",
                ], "まとめる"))
            return;
        await UpdateFolderSettingAsync(s => s with { MergeVolumes = on ? true : null },
            on ? "巻を 1 つの zip にまとめるようにしました" : "巻をまとめるのをやめました（まとめた zip はそのままです）");
        if (!on)
            return;
        var message = StatusText;
        await ScanAllCommand.ExecuteAsync(null);
        StatusText = $"{message}。{StatusText}";
    }

    /// <summary>右クリックで選んだフォルダーに直接付けた設定を変える（DB は裏で書く）。</summary>
    private async Task UpdateFolderSettingAsync(Func<FolderSetting, FolderSetting> change, string message)
    {
        if (SelectedItem is not FolderItem { SettingLocation: { RootId: { } rootId } setting } folder)
            return;
        var path = setting.Path;
        await Task.Run(() =>
        {
            var own = _library.GetFolderPolicies().Own(rootId, path) ?? new FolderSetting(rootId, path, null, null);
            _library.SetFolderSetting(change(own));
        });
        StatusText = $"「{folder.Title}」: {message}";
        // 2026-11-17: そのフォルダーの作品とフォルダーの設定だけを読み直す（前はライブラリ全体を読み直していた）
        await MergeAsync(new WorksChange { Folders = [(rootId, [path])], Policies = true });
        SelectedItem = Items.OfType<FolderItem>().FirstOrDefault(f => f.Location == folder.Location);
    }

    private void Copy(string text, string what) =>
        StatusText = _clipboard.SetText(text) ? $"{what}をコピーしました: {text}" : $"{what}をコピーできませんでした（クリップボードが使用中）";

    /// <summary>作品（null なら選択中の作品）の今のフルパス。ドライブが未接続なら状態欄に知らせて false。</summary>
    private bool TryResolvePath([NotNullWhen(true)] ref WorkRow? row, [NotNullWhen(true)] out string? path)
    {
        row ??= SelectedWork;
        path = row is null ? null : LibraryService.ResolveWorkPath(row.Work, _roots);
        if (row is not null && path is null)
            StatusText = $"「{row.Title}」のドライブが接続されていません";
        return path is not null;
    }
}
