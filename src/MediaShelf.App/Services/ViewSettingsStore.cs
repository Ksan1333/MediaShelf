using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>カードの大きさ（エクスプローラーの大・中・小アイコンに相当）。</summary>
public enum CardSize { Small, Medium, Large }

/// <summary>一覧のグループ化の基準。Auto は「おまかせ」（シリーズ・親フォルダー・ゲームの種類。AutoGrouping）。</summary>
/// <remarks>Root（登録したフォルダー）は v0.70.0 でなくした。古い設定ファイルを読めるように値だけ残し、読み込み時に Auto へ置き換える。
/// TopFolder（v0.74.0）は「いちばん上のフォルダー」: メディアの対象フォルダーのすぐ下のフォルダー（作家・ジャンルのフォルダー）ごと。
/// Tree（2026-11-22）は「フォルダーの階層」: エクスプローラーと同じく、フォルダーのカードに入っていく（メディアの既定。ShellViewModel.FolderTree）。
/// Year・Month・Day・Age（2026-11-22）は日時（年・月・日ごと）と年齢区分: いつも開け閉めできる見出しで分ける（ShellViewModel.SectionGroups）。</remarks>
public enum GroupBy { None, Kind, Folder, Root, Auto, TopFolder, Tree, Year, Month, Day, Age, Product }

/// <summary>グループの見せ方（v0.58.0）: 見出しで分ける・フォルダーにまとめる（入って中を見る）。</summary>
/// <remarks>Collapsed（見出しを畳んで並べる）は v0.70.0 でなくした。値だけ残し、読み込み時に Sections へ置き換える。</remarks>
public enum GroupDisplay { Sections, Collapsed, Folders }

/// <summary>
/// 新着の整理のまとめ方（2026-11-24 ユーザー希望「メディア別でわけるか作者別で分けるかフォルダ別で分けるか選べるようにして」）。
/// Media はメディアのカード（v1.15.0 からの既定）、Author は作者のフォルダーのカード、Folder は作品の入っているフォルダーのカード。
/// </summary>
public enum InboxGrouping { Media, Author, Folder, Tag } // Tag は 2026-11-27（新着の整理・フォルダー画面のカードのまとめ方）

/// <summary>並べ替えの基準（§5.3。最終利用日はアプリ内で開けるようになってから）。</summary>
public enum SortBy { Name, Date, Added, Modified, Size, Kind, Rating, Manual } // Manual（コレクションの手で並べた順）は 2026-12-20。 Rating（★評価）は 2026-11-22

/// <summary>ぼかしの強さ。</summary>
public enum BlurStrength { Weak, Medium, Strong }

/// <summary>
/// 一覧の表示設定。次回起動時も引き継ぐ。
/// ぼかし（§5.9）の既定: BlurFrom 以上の年齢区分をぼかし、マウスを乗せると見える（ユーザー決定 2026-10-29: R18）。
/// マンガの読み方（§5.5）の既定: 右綴じの見開き、表紙は 1 ページだけで表示する。
/// 再生（§5.4 / §5.6）: 音量（0〜100）を次の再生にも使う。
/// 受信箱（§5.10）: InboxPane は、選んだ作品を大きく出す右の欄。アプリ内の完全削除は 2026-11-23 になくした（ユーザー希望）。
/// 小さいビューア（v0.30.0）: HoverToPreview は、要確認で作品にマウスを乗せると出す。
/// 再生（v0.28.0）: AutoNextWork は作品の最後まで再生したら次の作品へ進む（既定は進まない）。
/// ビューア（v0.31.0）: ReaderSlideshowSeconds はスライドショーの間隔（3 / 5 / 10 秒）。
/// タグ（v0.40.0）: 走査のときの自動のタグは 2026-11-23 になくした（ユーザー希望。前に付けたタグは残る）。
/// 標準のライブラリ（v0.48.0）: LibraryItems はサイドバーに出す標準の項目の名前（「すべて」はいつも出す）。null は既定（動画・マンガ・音声）。
/// グループの見せ方（v0.58.0）: GroupDisplay（v0.69.0 から既定はフォルダーにまとめる。前は見出しで分ける）。
/// メディアごとの表示（v0.64.0）: CardSize・IsGridView・SortBy・SortDescending・GroupBy・GroupDisplay は共通の表示で（v0.77.0 から CardSize はいつもこれ）、
/// MediaViews に入れたメディアはその表示を使う。
/// AI のタグ（v0.79.0）: AiTagWhenRegistered は登録した（走査で新しく見つけた）画像・ドキュメントに AI でタグを付ける（v0.80.0 から既定は付ける。2026-11-06 ユーザー希望「最初から入れてほしい」。モデルが要る）。v0.79.0 の AiTagWhenRegistered、v0.78.0 までの InboxMoveImmediately・ConfirmImmediateMove は v0.81.0 で消した（古いファイルにあっても読まない）。
/// 入れる先（v0.81.0）: RecentDestinations は最近使った入れる先（ルートの ID と相対パス。新しい順に 5 つまで）。
/// ギャラリーと並べる（2026-11-22）: SplitWithGallery はビューア・動画を開いている間に左にギャラリーを並べる（既定は並べない）、SplitRatio は右のビューアの幅の割合。
/// 古い設定ファイルに無い項目は既定値になる。使わなくなった項目（一括命名の規則・翻訳・ローカル AI のつなぎ先・サイドバーの項目・画面のタブ・
/// AI のタグの訳）は 2026-11-11 に消した（ユーザー希望「使ってない設定があれば整理して」）。古いファイルにあっても読まず、次に保存したときに消える。
/// </summary>
public sealed record ViewSettings(
    CardSize CardSize = CardSize.Medium,
    GroupBy GroupBy = GroupBy.Tree,
    bool IsGridView = true,
    bool BlurEnabled = true,
    AgeRating BlurFrom = AgeRating.R18,
    BlurStrength BlurStrength = BlurStrength.Medium,
    bool RevealOnHover = true,
    SortBy SortBy = SortBy.Name,
    bool SortDescending = false,
    bool ReaderSpread = true,
    bool ReaderRightToLeft = true,
    bool ReaderCoverAlone = true,
    double PlayerVolume = 100, // 100 まで。上の分は下の 2 つ
    double AudioBoost = 0,
    double VideoBoost = 0,
    double ReadingTextSize = 15, // 音声の画面の台本の字
    bool AudioListHidden = false, // 音声の画面の左の一覧をしまう
    int GroupingVersion = ViewSettings.CurrentGroupingVersion,
    bool InboxPane = true, // 新着の整理の右の欄（選んだ作品を大きく・入れる先・確認済み・ごみ箱）
    bool HoverToPreview = true,
    bool AutoNextWork = false,
    int ReaderSlideshowSeconds = 5,
    List<string>? LibraryItems = null,
    List<string>? PendingRescans = null,
    GroupDisplay GroupDisplay = GroupDisplay.Folders,
    Dictionary<string, MediaViewSettings>? MediaViews = null,
    bool ShowWorkInfo = false,
    int ViewDefaultsVersion = ViewSettings.CurrentViewDefaultsVersion,
    int WorkInfoVersion = ViewSettings.CurrentWorkInfoVersion,
    bool AiTagWhenRegistered = true,
    List<RecentDestinationState>? RecentDestinations = null,
    List<string>? DuplicateFolders = null,
    int TitleRulesVersion = 0,
    int ScanScopeVersion = 0,
    Dictionary<string, CardSize>? CardSizes = null,
    bool SidebarCollapsed = false,
    List<string>? DuplicateRulesOff = null,
    List<string>? DuplicateKeepFolders = null,
    List<string>? DuplicateExcludedFolders = null,
    List<IgnoredDuplicateState>? IgnoredDuplicates = null,
    bool RecycleJournalChecked = false,
    bool ShowAgeBadges = true,
    bool ShowRatings = false,
    bool ShowBookmarks = false,
    bool SplitWithGallery = false,
    double SplitRatio = 0.5,
    bool ShowDetailsPane = false,
    bool DuplicateSimilarImages = true,
    bool DuplicateSimilarVideos = true,
    InboxGrouping InboxGrouping = InboxGrouping.Media,
    InboxGrouping? FolderGrouping = null, // 2026-11-27: フォルダー画面のカードのまとめ方（null はエクスプローラーのまま）
    bool AutoTagsRemoved = false,
    int TagCommonLimit = 5_000,
    Dictionary<string, FolderViewSettings>? FolderViews = null,
    int MediaFormatsVersion = 0,
    int PostRulesVersion = 0, // 2026-12-20: 1 = pixiv の何枚かの作品を 1 作品にまとめ直した
    Themes.AppTheme Theme = Themes.AppTheme.Dark, // 2026-12-16: 画面の色（ダーク・ライト・Windows に合わせる）
    string Skin = "", // 2026-12-17: 色の組（空は標準）
    string? BackgroundPicture = null, // 2026-12-17: 窓の背景の画像（データのフォルダーに写したファイルの名前）
    Themes.PictureStrength BackgroundStrength = Themes.PictureStrength.Medium,
    bool SideTabs = false, // 2026-12-17: 画面のタブをサイドバーに縦に並べる（はじめは窓のいちばん上。前の TabsInSidebar は引き継がない）
    Dictionary<string, string>? Keys = null, // 2026-12-16: 変えたキーの割り当て（操作の Id → キー。空は「なし」）
    ViewModels.DuplicateMemo? LastDuplicates = null, // 2026-12-16: 前に重複を探した日と、空けられる大きさ（お手入れに出す）
    ViewModels.WatchMemo? LastWatch = null, // 2026-12-20: 前にファイルの見張りで調べた日と、残りの数
    bool WatchWhenIdle = false, // 2026-12-20: PC を使っていないときに、少しずつ調べる
    ViewModels.ShrinkMemo? LastShrink = null, // 2026-12-20: 前に容量を減らせるものを調べた日と、見込み
    List<string>? ShrinkFolders = null, // 2026-12-20: 容量を減らすものを調べるフォルダー（なければ登録したフォルダーすべて）
    int ShrinkKeepDays = 30, // 2026-12-20: 変換する前のファイルを残す日数
    bool ShrinkFitScreen = false, // 2026-12-21: 容量を減らす変換で、動画を画面の大きさまで縮める
    List<string>? RecommendOff = null, // 2026-12-20: おすすめで、出さないことにした段
    int LockMinutes = 10, // 2026-12-20: 鍵付きのコレクションを、操作がないときに閉じるまでの分（0 はアプリを閉じるまで）
    bool HideLockedNames = true, // 2026-12-20: 鍵付きのコレクションの名前を一覧で伏せる
    string CollectionSort = "hand", // 2026-12-23: コレクションの一覧の並べ方（hand は手で並べた順）
    bool CollectionSortDescending = false,
    string? PhotoRec = null, // 2026-12-20: データの救出で開く PhotoRec の場所
    int AwayLimitDays = 30, // 2026-12-20: 別の場所のコピーを、古いと知らせるまでの日数
    List<string>? SpeechFolders = null, // 2026-12-20: 新しい動画と音声を文字に起こすフォルダー
    List<string>? ContentFolders = null, // 2026-12-20: 中身の文字で探すために足したフォルダー
    List<string>? DuplicateOffFolders = null, // 2026-12-16: 重複を探すフォルダーのうち、チェックを外したもの
    List<string>? BackupOffPairs = null, // 2026-12-16: お手入れでチェックを外した、完全バックアップの組
    List<string>? RecentFolders = null, // 2026-12-16: フォルダーの画面で最近開いたフォルダー（新しいタブの窓に出す）
    List<ViewModels.PinnedPlace>? PinnedPlaces = null, // 2026-12-23: サイドバーにピン留めした場所（フォルダーのほか）
    List<string>? ClosedSideGroups = null, // 2026-12-16: 左のツリーで閉じてあるまとまり
    string? LibraryHome = null, // 2026-12-17: メディアのフォルダーを作る場所（null は MediaShelf が選ぶ）
    bool LookUpDlsiteInfo = true, // 2026-12-23: 音声作品の情報を DLsite で調べて入れる
    bool LookUpBookInfo = false, // 2027-01-01: 同人誌・CG 集の情報を DLsite で調べて入れる（名前を送るので、はじめはオフ）
    bool LookUpBooksOnHitomi = false, // DLsite にない本を hitomi.la で調べる
    IReadOnlyList<string>? BookMedia = null, // 本の情報を調べるメディア（1 度もオンにしていなければ null）
    bool ShowCaptions = false, // 音声の画面の下の字幕
    bool LookUpSeriesNames = true, // 2026-12-19: 漫画の題名と作者を Wikipedia と国立国会図書館サーチで調べて入れる
    bool CheckNewReleases = true, // 2026-12-18: 持っている漫画の新刊を国立国会図書館サーチで調べる（ホームのカード）
    bool CheckShoots = true, // 2026-12-23: 撮影会・コスプレイベントの日程を、1 日に 1 回読む
    bool CheckEvents = true, // 2026-12-23: 即売会（コミケ・コミティアなど）の新しい回と一覧を、1 日に 1 回調べる
    bool CheckShopNews = true, // 2026-12-23: 登録した作者の新作を店のページで調べる（ホームのカード・おすすめの段）
    bool FindAuthorShops = true, // 2026-12-23: 作者の店を自動で探して登録する
    bool ShopNewsAdult = false, // 2026-12-23: 作者の新作で、R-18 の店・品も見る（18 歳以上の人がオンにしたとき）
    Dictionary<string, bool>? Features = null, // 2026-12-19: 機能の入・切（FeatureFlags のキー → 入。ないものは初めの値）
    bool AskFeatures = false, // 2026-12-19: 新しく入れた人が、使う機能の型をまだ選んでいない（ホームの「ようこそ」）
    bool PhoneAutostart = false, // 2026-12-19: 「スマホから見る」を切る前に「Windows の起動時に起動」を入れていた
    bool DateRail = true, // 2026-12-16: 日付の順の一覧で、スクロールバーの代わりに日付の列を出す
    bool WritesFileMemos = true, // 2026-12-31: 作者とタグを、ファイルのメモにも書く
    DateTime? MemosSince = null, // 2026-12-31: これよりあとにライブラリに入った作品のメモを、読み書きする
    bool Masonry = false) // 2026-12-15: 段組み。MediaFormatsVersion は 2026-11-28: 1 = zip のメディアに rar・7z を足した（ShellViewModel.AddArchiveFormatsOnceAsync）
{
    /// <summary>見た目（テーマ・色の組・背景の画像）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Themes.Look Look => new(Theme, Skin ?? "", BackgroundPicture, BackgroundStrength);

    /// <summary>共通の表示（メディアごとの表示を決めていない項目で使う）。設定ファイルには書かない。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public MediaViewSettings CommonView => new(CardSize, IsGridView, SortBy, SortDescending, GroupBy, GroupDisplay, Masonry);


    /// <summary>
    /// 1: 「おまかせ」のグループを足した版（v0.14.0）。それより前の設定ファイルの「なし」は、
    /// ユーザーが選んだものではなく当時の既定なので、1 回だけ「おまかせ」に変える（2026-10-29 ユーザー希望）。
    /// </summary>
    public const int CurrentGroupingVersion = 1;

    /// <summary>
    /// 2: 既定の表示を「おまかせ」＋「フォルダーにまとめる」にした版（v0.69.0）。それより前の設定ファイルは、
    /// 共通の表示とメディアごとの表示のグループを 1 回だけこの既定にそろえる（2026-11-05 ユーザー決定「今回だけ全部そろえる」）。
    /// 3: メディアのまとめ方を、作者などのフォルダーごと（いちばん上のフォルダー）にした版（2026-11-11 ユーザー希望
    /// 「音声メディアのまとめかたは 04_voice/作者^あああ みたいなフォルダごとにグループ化してほしい。…画像は一番下のフォルダで分けて」）。
    /// 2 までの設定ファイルは、ゲーム以外のメディアの表示を 1 回だけそろえる（画像はいちばん下のフォルダー）。
    /// 4: メディアのまとめ方を「フォルダーの階層」（エクスプローラーのようにフォルダーに入っていく）にした版（2026-11-22 ユーザー希望
    /// 「全てのメディア別をフォルダで分け入れるようにしてください。（エクスプローラーみたいな感じ」）。3 までの設定ファイルは、すべてのメディアの表示を 1 回だけそろえる。
    /// 5: 音声を、作者のフォルダーに分けずに平らに並べるようにした版（2027-01-02 ユーザー希望「作者別のフォルダにわけず、全て同じように出したい」。
    /// 作者はタグ「作者:名前」にあり、作者別の画面で分けて見られる）。4 までの設定ファイルは、フォルダーで分けていた音声の表示を 1 回だけそろえる。
    /// </summary>
    public const int CurrentViewDefaultsVersion = 5;

    /// <summary>音声を平らに並べるようにそろえた版。</summary>
    public const int FlatAudioDefaultsVersion = 5;

    /// <summary>メディアのまとめ方をフォルダーごとにそろえた版。</summary>
    public const int FolderGroupingDefaultsVersion = 3;

    /// <summary>メディアのまとめ方を「フォルダーの階層」にそろえた版。</summary>
    public const int FolderTreeDefaultsVersion = 4;

    /// <summary>
    /// 1: 開いたときに情報の欄を出さない（既定）にそろえた版（v1.15.0。2026-11-11 ユーザー「エクスプローラーから開いたとき以外も情報は標準で閉じてほしい」）。
    /// それより前の設定ファイルの「出す」は、1 回だけ「出さない」にする。そのあと設定で出すにした分は覚える。
    /// </summary>
    public const int CurrentWorkInfoVersion = 1;
}

/// <summary>
/// 一覧の表示（v0.64.0）。メディアの「表示」タブで、そのメディアだけの表示を決めたときに ViewSettings.MediaViews（メディアの Id → 表示）へ入れる。
/// 決めていないメディアと、メディア以外の項目（すべて・フォルダーなど）は共通の表示（ViewSettings.CommonView）を使う。
/// </summary>
public sealed record MediaViewSettings(
    CardSize CardSize = CardSize.Medium,
    bool IsGridView = true,
    SortBy SortBy = SortBy.Name,
    bool SortDescending = false,
    GroupBy GroupBy = GroupBy.Tree,
    GroupDisplay GroupDisplay = GroupDisplay.Folders,
    bool Masonry = false);

/// <summary>
/// フォルダーだけの並べ替えとグループ（2026-11-27 ユーザー希望「グループ化や並び替えの設定はそのフォルダだけに限定してそれは記憶して」）。
/// フォルダーの階層で入ったフォルダーで変えたときに ViewSettings.FolderViews（フォルダー〔ルートの Id|相対パス〕→ 表示）へ入れる。
/// </summary>
public sealed record FolderViewSettings(SortBy SortBy = SortBy.Name, bool SortDescending = false, GroupBy GroupBy = GroupBy.Tree);

/// <summary>表示設定を JSON ファイルに保存する。読めない・壊れている場合は既定値を使う。</summary>
public sealed class ViewSettingsStore(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>設定のファイルがある（前から使っている）。</summary>
    public bool Exists => File.Exists(path) || File.Exists(PreviousOf(path));

    /// <summary>1 つ前に書いた設定。書いている途中で PC の電源が切れて壊れたときに、ここから読む。</summary>
    internal static string PreviousOf(string file) => file + ".previous";

    public ViewSettings Load()
    {
        Flush();
        // 一瞬使用中なだけ・壊れているだけで既定に戻すと、次の保存で、決めたことが全部消える
        return Read(path) ?? Read(PreviousOf(path)) ?? new();
    }

    /// <summary>ファイルの文字。一瞬使用中なら待ってやり直し、なければ（読めなければ）null。</summary>
    internal static string? ReadText(string file)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.Exists(file) ? File.ReadAllText(file) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 10)
                    return null;
                Thread.Sleep(50);
            }
        }
    }

    private static ViewSettings? Read(string file)
    {
        if (ReadText(file) is not { } text)
            return null;
        try
        {
            var settings = JsonSerializer.Deserialize<ViewSettings>(text, Options) ?? new();
            // 古い設定ファイル（GroupingVersion がない）の「なし」は当時の既定なので「おまかせ」にする
            if (!text.Contains($"\"{nameof(ViewSettings.GroupingVersion)}\"", StringComparison.Ordinal))
                settings = settings with { GroupBy = settings.GroupBy == GroupBy.None ? GroupBy.Auto : settings.GroupBy };
            // v0.69.0: 前の版の設定ファイルは、グループを 1 回だけ「おまかせ」＋「フォルダーにまとめる」にそろえる（そのあと変えた分は覚える）
            if (!text.Contains($"\"{nameof(ViewSettings.ViewDefaultsVersion)}\"", StringComparison.Ordinal))
            {
                settings = settings with
                {
                    GroupBy = GroupBy.Auto,
                    GroupDisplay = GroupDisplay.Folders,
                    MediaViews = settings.MediaViews?.ToDictionary(p => p.Key, p => p.Value with { GroupBy = GroupBy.Auto, GroupDisplay = GroupDisplay.Folders }),
                    ViewDefaultsVersion = ViewSettings.CurrentViewDefaultsVersion,
                };
            }
            if (!text.Contains($"\"{nameof(ViewSettings.WorkInfoVersion)}\"", StringComparison.Ordinal))
                settings = settings with { ShowWorkInfo = false };
            return WithoutRemovedViews(settings);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>v0.70.0 でなくしたグループ「登録したフォルダー」・見せ方「見出しを畳んで並べる」を、残っている選択肢へ置き換える。</summary>
    public static ViewSettings WithoutRemovedViews(ViewSettings settings) => settings with
    {
        GroupBy = Supported(settings.GroupBy),
        GroupDisplay = Supported(settings.GroupDisplay),
        MediaViews = settings.MediaViews?.ToDictionary(p => p.Key, p => p.Value with { GroupBy = Supported(p.Value.GroupBy), GroupDisplay = Supported(p.Value.GroupDisplay) }),
        FolderViews = settings.FolderViews?.ToDictionary(p => p.Key, p => p.Value with { GroupBy = Supported(p.Value.GroupBy) }),
    };

    /// <remarks>2026-11-22 ユーザー希望「いまあるグループ化のよくわからん項目はすべて消してさっきのだけ残して」: 選べるのは なし・フォルダーの階層・日時（年・月・日）・年齢区分だけ。
    /// なくしたもの（おまかせ・種類・フォルダー・いちばん上のフォルダー・登録したフォルダー）はフォルダーの階層にする。</remarks>
    public static GroupBy Supported(GroupBy value) => value is GroupBy.Root or GroupBy.Auto or GroupBy.Kind or GroupBy.Folder or GroupBy.TopFolder ? GroupBy.Tree : value;

    public static GroupDisplay Supported(GroupDisplay value) => value == GroupDisplay.Collapsed ? GroupDisplay.Sections : value;

    /// <summary>
    /// 設定を書く。中身はここで文字にし、ファイルに書くのは裏のスレッド（ディスクが忙しいと、数 KB を書くだけで画面が 7〜9 秒止まったため）。
    /// 続けて保存したときは、最後のものだけを書く。書き終わるのを待つには <see cref="Flush"/>。
    /// </summary>
    public void Save(ViewSettings settings)
    {
        SaveText(_file, JsonSerializer.Serialize(settings, Options));
    }

    /// <summary>設定の文字を裏で書く（<see cref="PreviousOf"/> に 1 つ前を残す）。読む前に <see cref="Flush"/> を呼ぶ。</summary>
    internal static void SaveText(string file, string text)
    {
        lock (Gate)
        {
            Waiting[Path.GetFullPath(file)] = text;
            if (_writing is null)
                _writing = Task.Run(WriteWaiting);
        }
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, string> Waiting = new(StringComparer.OrdinalIgnoreCase);
    private static Task? _writing;

    private readonly string _file = Path.GetFullPath(path);

    /// <summary>まだ書いていない設定を書き終えるまで待つ（アプリを終える前・読み直す前）。時間内に終わらなければ false。</summary>
    public static bool Flush(TimeSpan? limit = null)
    {
        Task? writing;
        lock (Gate)
            writing = _writing;
        return writing is null || writing.Wait(limit ?? TimeSpan.FromSeconds(10));
    }

    private static void WriteWaiting()
    {
        while (true)
        {
            KeyValuePair<string, string> next;
            lock (Gate)
            {
                if (Waiting.Count == 0)
                {
                    _writing = null;
                    return;
                }
                next = Waiting.First();
                Waiting.Remove(next.Key);
            }
            Write(next.Key, next.Value);
        }
    }

    /// <summary>一時ファイルに書いてから置き換える（書き込み途中で壊さない）。失敗しても例外にしない。</summary>
    private static void Write(string file, string text)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var temp = file + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
                    stream.Flush(flushToDisk: true);
                }
                if (File.Exists(file))
                    File.Copy(file, PreviousOf(file), overwrite: true);
                File.Move(temp, file, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 5)
                    return;
                Thread.Sleep(100); // ウイルス対策などが一瞬つかんでいる
            }
        }
    }
}

/// <summary>最近使った入れる先（v0.81.0）。Path はルートからの相対パス。</summary>
public sealed record RecentDestinationState(string RootId, string Path);

/// <summary>
/// 無視した重複の組（2026-11-21 ユーザー希望「重複で無視する組みを選べるようにしたい」）。Hash は中身、Paths は無視したときの組のファイル（フルパス）。
/// 次に探したとき、同じ中身で、ファイルがみな Paths の中にある組は出さない（コピーが新しく増えたら、また出す）。
/// </summary>
public sealed record IgnoredDuplicateState(string Hash, List<string> Paths);
