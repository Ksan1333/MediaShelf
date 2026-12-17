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

    private string? RootPathOf(WorkRow row) => RootPathOf(row.Work);

    private string? RootPathOf(WorkSummary work) =>
        _roots.FirstOrDefault(r => r.Root.Id == work.RootId) is { State: RootState.Online, CurrentPath: { } path } ? path : null;

    [RelayCommand]
    private void Select(GalleryItem? item) => SelectedItem = item;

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
