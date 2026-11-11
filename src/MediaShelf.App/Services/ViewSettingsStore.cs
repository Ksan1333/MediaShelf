using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>カードの大きさ（エクスプローラーの大・中・小アイコンに相当）。</summary>
public enum CardSize { Small, Medium, Large }

/// <summary>一覧のグループ化の基準。Auto は「おまかせ」（シリーズ・親フォルダー・ゲームの種類。AutoGrouping）。</summary>
/// <remarks>Root（登録したフォルダー）は v0.70.0 でなくした。古い設定ファイルを読めるように値だけ残し、読み込み時に Auto へ置き換える。
/// TopFolder（v0.74.0）は「いちばん上のフォルダー」: メディアの対象フォルダーのすぐ下のフォルダー（作家・ジャンルのフォルダー）ごと。</remarks>
public enum GroupBy { None, Kind, Folder, Root, Auto, TopFolder }

/// <summary>グループの見せ方（v0.58.0）: 見出しで分ける・フォルダーにまとめる（入って中を見る）。</summary>
/// <remarks>Collapsed（見出しを畳んで並べる）は v0.70.0 でなくした。値だけ残し、読み込み時に Sections へ置き換える。</remarks>
public enum GroupDisplay { Sections, Collapsed, Folders }

/// <summary>並べ替えの基準（§5.3。最終利用日はアプリ内で開けるようになってから）。</summary>
public enum SortBy { Name, Date, Added, Modified, Size, Kind }

/// <summary>ぼかしの強さ。</summary>
public enum BlurStrength { Weak, Medium, Strong }

/// <summary>
/// 一覧の表示設定。次回起動時も引き継ぐ。
/// ぼかし（§5.9）の既定: BlurFrom 以上の年齢区分をぼかし、マウスを乗せると見える（ユーザー決定 2026-10-29: R18）。
/// マンガの読み方（§5.5）の既定: 右綴じの見開き、表紙は 1 ページだけで表示する。
/// 再生（§5.4 / §5.6）: 音量（0〜100）を次の再生にも使う。
/// 受信箱（§5.10）: InboxPreview は 1 件ずつ大きく見るプレビュー。削除（§5.13）: AllowPermanentDelete はアプリ内の完全削除（既定は許可しない）。
/// 命名（§2.4）: NamingTemplates は既定値から変えた媒体別のテンプレート（種類の名前 → テンプレート）。
/// 自分の規則（v0.25.0）: CustomNamingRules は媒体別の規則より先に当てはめる規則（上から順）。
/// 翻訳（v0.26.0）: TranslateTitles は一括命名で外国語のタイトルを訳す、TranslationDictionary は翻訳辞書（1 行ずつ「元 = 訳」）、
/// AiKind・AiUrl・AiModel はローカル AI（Ollama / LM Studio）のつなぎ先（null なら種類の既定の URL）。
/// 小さいビューア（v0.30.0）: ClickToPreview は作品の単クリックで小さいビューアを出す（v1.9.0 から既定は出さない）。
/// 再生（v0.28.0）: AutoNextWork は作品の最後まで再生したら次の作品へ進む（既定は進まない）。
/// ビューア（v0.31.0）: ReaderSlideshowSeconds はスライドショーの間隔（3 / 5 / 10 秒）。
/// タグ（v0.40.0）: AutoTags は走査のときに自動でタグを付ける（既定は付ける。2026-10-30 ユーザー決定）。
/// サイドバーの項目（v0.47.0）: SidebarItems は設定で足したサイドバーの項目（名前と絞り方。並びはこの順）。SidebarFormats は v0.46.0 の形式の画面で、読み込むときに SidebarItems へ移す。
/// 標準のライブラリ（v0.48.0）: LibraryItems はサイドバーに出す標準の項目の名前（「すべて」はいつも出す）。null は既定（動画・マンガ・音声）。
/// グループの見せ方（v0.58.0）: GroupDisplay（v0.69.0 から既定はフォルダーにまとめる。前は見出しで分ける）。
/// メディアごとの表示（v0.64.0）: CardSize・IsGridView・SortBy・SortDescending・GroupBy・GroupDisplay は共通の表示で（v0.77.0 から CardSize はいつもこれ）、
/// MediaViews に入れたメディアはその表示を使う。
/// 画面のタブ（v0.71.0）: Tabs は閉じたときのタブ（左から順）、ActiveTab は開いていたタブの番号。次の起動で開き直す。
/// AI のタグ（v0.79.0）: AiTagWhenRegistered は登録した（走査で新しく見つけた）画像・ドキュメントに AI でタグを付ける（v0.80.0 から既定は付ける。2026-11-06 ユーザー希望「最初から入れてほしい」。モデルが要る）。v0.79.0 の AiTagWhenRegistered、v0.78.0 までの InboxMoveImmediately・ConfirmImmediateMove は v0.81.0 で消した（古いファイルにあっても読まない）。
/// 入れる先（v0.81.0）: RecentDestinations は最近使った入れる先（ルートの ID と相対パス。新しい順に 5 つまで）。
/// 古い設定ファイルに無い項目は既定値になる。
/// </summary>
public sealed record ViewSettings(
    CardSize CardSize = CardSize.Medium,
    GroupBy GroupBy = GroupBy.Auto,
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
    double PlayerVolume = 100,
    int GroupingVersion = ViewSettings.CurrentGroupingVersion,
    bool InboxPreview = false,
    bool AllowPermanentDelete = false,
    Dictionary<string, string>? NamingTemplates = null,
    bool ClickToPreview = false,
    List<CustomNamingRule>? CustomNamingRules = null,
    bool TranslateTitles = false,
    string? TranslationDictionary = null,
    LocalAiKind AiKind = LocalAiKind.Ollama,
    string? AiUrl = null,
    string? AiModel = null,
    bool AutoNextWork = false,
    int ReaderSlideshowSeconds = 5,
    bool AutoTags = true,
    List<SidebarFormat>? SidebarFormats = null,
    List<SidebarEntry>? SidebarItems = null,
    List<string>? LibraryItems = null,
    string? AiTagTranslations = null,
    List<string>? PendingRescans = null,
    GroupDisplay GroupDisplay = GroupDisplay.Folders,
    Dictionary<string, MediaViewSettings>? MediaViews = null,
    bool ShowWorkInfo = false,
    int ViewDefaultsVersion = ViewSettings.CurrentViewDefaultsVersion,
    int ClickPreviewVersion = ViewSettings.CurrentClickPreviewVersion,
    int WorkInfoVersion = ViewSettings.CurrentWorkInfoVersion,
    List<ScreenTabState>? Tabs = null,
    int ActiveTab = 0,
    bool AiTagWhenRegistered = true,
    List<RecentDestinationState>? RecentDestinations = null,
    List<string>? DuplicateFolders = null,
    Dictionary<string, string>? TileColors = null,
    int TitleRulesVersion = 0,
    Dictionary<string, CardSize>? CardSizes = null)
{
    /// <summary>共通の表示（メディアごとの表示を決めていない項目で使う）。</summary>
    public MediaViewSettings CommonView => new(CardSize, IsGridView, SortBy, SortDescending, GroupBy, GroupDisplay);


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
    /// </summary>
    public const int CurrentViewDefaultsVersion = 3;

    /// <summary>メディアのまとめ方をフォルダーごとにそろえた版。</summary>
    public const int FolderGroupingDefaultsVersion = 3;

    /// <summary>
    /// 1: 単クリックの小さいビューアの既定を切にした版（v1.9.0。2026-11-09 ユーザー「邪魔な気もする」「試してほしい」）。
    /// それより前の設定ファイルの「入」は当時の既定なので、1 回だけ切にする。入に戻した分は覚える。
    /// </summary>
    public const int CurrentClickPreviewVersion = 1;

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
    GroupBy GroupBy = GroupBy.Auto,
    GroupDisplay GroupDisplay = GroupDisplay.Folders);

/// <summary>サイドバーに出すフォルダーの形式（v0.46.0）。</summary>
public sealed record SidebarFormat(string FormatId, string Label);

/// <summary>
/// 画面のタブ（v0.71.0）の保存の形。Nav は左の一覧の項目の名前、RootId・Path はフォルダー画面の場所（一番上なら null）、
/// Media・Group は入っているメディアのカード・グループ、Search は検索の文字。戻る・進むの履歴は保存しない。
/// </summary>
public sealed record ScreenTabState(string Nav, string? RootId = null, string? Path = null, string? Media = null, string? Group = null, string? Search = null);

/// <summary>
/// 設定で足したサイドバーの項目（v0.47.0。2026-10-30 ユーザー決定: ファンに限らず、設定から自分で項目を足す。絞り方はフォルダー・媒体の種類・フォルダーの形式）。
/// 絞り方は組み合わせられる（すべてに合う作品を出す）。Folder はルートの中の相対パス（空ならルート全体）。Kinds が空なら種類を問わない。
/// </summary>
public sealed record SidebarEntry(string Id, string Label, string? FormatId = null, string? RootId = null, string? Folder = null, List<MediaKind>? Kinds = null)
{
    public bool HasCondition => FormatId is not null || RootId is not null || Kinds is { Count: > 0 };
}

/// <summary>表示設定を JSON ファイルに保存する。読めない・壊れている場合は既定値を使う。</summary>
public sealed class ViewSettingsStore(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public ViewSettings Load()
    {
        try
        {
            if (!File.Exists(path))
                return new();
            var text = File.ReadAllText(path);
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
            if (!text.Contains($"\"{nameof(ViewSettings.ClickPreviewVersion)}\"", StringComparison.Ordinal))
                settings = settings with { ClickToPreview = false };
            if (!text.Contains($"\"{nameof(ViewSettings.WorkInfoVersion)}\"", StringComparison.Ordinal))
                settings = settings with { ShowWorkInfo = false };
            return WithoutRemovedViews(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    /// <summary>v0.70.0 でなくしたグループ「登録したフォルダー」・見せ方「見出しを畳んで並べる」を、残っている選択肢へ置き換える。</summary>
    public static ViewSettings WithoutRemovedViews(ViewSettings settings) => settings with
    {
        GroupBy = Supported(settings.GroupBy),
        GroupDisplay = Supported(settings.GroupDisplay),
        MediaViews = settings.MediaViews?.ToDictionary(p => p.Key, p => p.Value with { GroupBy = Supported(p.Value.GroupBy), GroupDisplay = Supported(p.Value.GroupDisplay) }),
    };

    public static GroupBy Supported(GroupBy value) => value == GroupBy.Root ? GroupBy.Auto : value;

    public static GroupDisplay Supported(GroupDisplay value) => value == GroupDisplay.Collapsed ? GroupDisplay.Sections : value;

    /// <summary>一時ファイルに書いてから置き換える（書き込み途中で壊さない）。失敗しても例外にしない。</summary>
    public void Save(ViewSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>最近使った入れる先（v0.81.0）。Path はルートからの相対パス。</summary>
public sealed record RecentDestinationState(string RootId, string Path);
