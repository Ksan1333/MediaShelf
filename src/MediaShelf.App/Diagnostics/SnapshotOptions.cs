using System.IO;
using System.Globalization;
using MediaShelf.App.Services;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// コマンドライン: --render-snapshot &lt;out.png&gt; [--size 1280x800] [--scale 1.0] [--demo]
/// [--card-size small|medium|large] [--group-by none|kind|folder|topfolder|auto|tree|year|month|day|age（none 以外はメディアの画面にも当てる。2026-11-22）] [--list]
/// [--page サイドバーの項目名（例: 設定・フォルダー）] [--folder フォルダー画面で開く場所（最初のルートからの相対パス。"." はルートの一番上）]
/// [--sort name|date|added|modified|size|kind] [--desc]
/// [--dialog rename|rename-error|delete|tags|tag-merge|tag-rename-error|game-exe|zip-extract（--demo の作品・タグで、右クリックやタグ画面から開く画面を描く）]
/// [--multi（--demo の作品を 3 件選んだ状態。--dialog tags / delete と組み合わせると、まとめた編集・削除の画面）]
/// [--favorites（お気に入りだけ表示）] [--item-marks（文字起こしの札・切り取った半透明の見本）] [--tag タグ名（そのタグを含む作品に絞り込む）] [--split（--open で開いたビューア・動画の左にギャラリーを並べた状態。2026-11-22）]
/// [--open タイトルの一部（その作品をアプリ内のビューアで開いた画面）] [--open-next N（開いてから N 回ページを送る）] [--contents ファイル名の一部（--open の作品の中身の画面で、そのファイルを選ぶ）] [--play（--open の音声の作品をメニューの「続きから再生」で再生する）] [--preview（新着の整理の右の欄）] [--one-by-one（一括命名の「1 件ずつ確認」）]
/// [--settings-tab メディア|受信箱|表示|タグ|削除|その他（--page 設定 の節までスクロール。v0.65.0 はタブ、v1.0.2 から 1 ページ）]
/// [--settings-tab ようこそ（--page ホーム で、新しく入れた人のホーム。2026-12-19）]
/// [--settings-tab media|author|folder（--page 新着の整理 のまとめ方。2026-11-24）]
/// [--destination-search 言葉（--page 受信箱 の「入れる先を探す」に入れた状態。v0.81.0）]
/// [--history（--demo の「夜明けの記録」の名前を一度変えて選んだ状態。名前の履歴は DB にだけ残る）]
/// [--tabs（画面のタブを 3 つにした状態。2 つ目・3 つ目は「動画」「受信箱」。v0.71.0）]
/// [--detached（--page で開いた画面のタブを別の窓に分けた状態。2026-11-18）]
/// [--dialog undo|undo-menu（ごみ箱へ移したあと Ctrl+Z で戻せる状態の状態欄・一覧の余白の右クリック）|drop-target（フォルダー画面でファイルをドラッグしてフォルダーの上にあるとき）。2026-11-20]
/// [--dialog external-drop|external-drop-move（エクスプローラーからファイルを別のドライブ・同じドライブからドラッグして、一覧のフォルダー・メディアのカードの上にあるとき。2026-11-22）]
/// [--dialog db-upgrade|db-upgrade-stop|db-upgrade-error（DB の版を上げる前の複製を取っている窓・やめるかを確かめているところ・複製の置き場の空きがなくて上げられなかったところ。ライブラリは要らない。2026-11-22）]
/// [--dialog ai-age（AI が決めた年齢区分の見本。--page 画像 --list と組み合わせる。2026-11-21）]
/// [--dialog duplicates-videos（重複の画面の「似ている動画」。架空の動画の組）・duplicates-compare（並べて見る窓）]
/// [--dialog duplicates-folder（重複の画面で、左のツリーの「フォルダー」の一番大きいフォルダーを選んだ状態。--page 重複 と組み合わせる。2026-11-21）]
/// [--dialog disk-file-menu（フォルダー画面で画像をすべて選んだときの、ファイルの右クリック。--page フォルダー --folder と組み合わせる。2026-11-22）]
/// [--dialog registered-folders（フォルダー画面の左のツリーの「登録したフォルダー」の見本。ルートは R18 にしただけの上のフォルダーで、メディアの対象はその中。--page フォルダー と組み合わせる。2026-11-22）]
/// [--dialog group-collapsed（見出しで分けた一覧の、最初の見出しを畳んだ状態。--page 動画 --group-by age などと組み合わせる。2026-11-22）]
/// [--dialog edit-gif・edit-gif-changed（GIF の編集の画面。開いたところ・前後を切って直したところ。--page 画像 と組み合わせる。2026-12-26）]
/// [--dialog edit-video・edit-video-changed・edit-video-tall（動画の編集の画面。開いたところ・直したところ・縦長の動画。この PC に ffmpeg があるときだけ。2026-12-30）]
/// [--dialog edit-image・edit-image-changed（画像の編集の画面。開いたところ・切り抜きと色を直したところ。--page 画像 と組み合わせる。2026-12-26）]
/// [--dialog toast・toast-details（操作の結果の知らせ。どの画面にも重ねられる。2026-12-23）]
/// [--dialog loose-ai（ライブラリの外のファイルを AI で読んだ結果の見本。架空のCG集にまだ走査していない画像を 2 枚足す。--page フォルダー --folder 60_picture架空のCG集 と組み合わせる。2026-11-22）]
/// [--dialog collection・collection-opened（コレクションの中・鍵を開けた状態）・collection-pick・collection-rule・collection-lock・collection-pin（窓）。--page コレクション と組み合わせる] [--dialog inbox-pixiv（新着の整理で、pixiv の何枚かの作品を選んだ状態。--page 新着の整理 と組み合わせる）] [--dialog inbox-saved-audio|inbox-saved-audio-menu（新着の整理で、集めるで保存した音声作品（架空の音声作品を DLsite で保存した記録を作る）を選んだ状態・その作品の右クリック。--page 新着の整理 と組み合わせる。2026-11-29 ADR 0013）]
/// </summary>
public sealed record SnapshotOptions(string OutputPath, int Width, int Height, double Scale, bool Demo = false)
{
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 800;

    public CardSize CardSize { get; init; } = CardSize.Medium;
    public GroupBy GroupBy { get; init; } = GroupBy.None;

    /// <summary>グループの見せ方（v0.58.0）。</summary>
    public GroupDisplay GroupDisplay { get; init; } = GroupDisplay.Sections;
    public bool List { get; init; }

    /// <summary>--masonry: 一覧を段組み（絵の形に合わせる）で描く。</summary>
    public bool Masonry { get; init; }

    /// <summary>ライトの色で描く（--light。2026-12-16）。</summary>
    public bool Light { get; init; }

    /// <summary>色の組（--skin 桜 など。設定の名前）。</summary>
    public string Skin { get; init; } = "";

    /// <summary>窓の背景に敷く画像のファイル（--background）。</summary>
    public string? Background { get; init; }

    /// <summary>--switch-look: いつものダークで一度描いてから、上の見た目にその場で替えて描く（起動のときから替えた絵と同じになるはず）。</summary>
    public bool SwitchLook { get; init; }
    public string? Page { get; init; }
    public string? Folder { get; init; }
    public string? Dialog { get; init; }
    public SortBy SortBy { get; init; } = SortBy.Name;
    public bool SortDescending { get; init; }
    public bool FavoritesOnly { get; init; }

    /// <summary>カードの印の見本（文字起こしの札・切り取った半透明）。</summary>
    public bool ItemMarks { get; init; }
    public string? Tag { get; init; }
    public bool Multi { get; init; }
    public string? Open { get; init; }
    /// <summary>--open-file: ほかのアプリから渡されたパスを開いた画面（v1.13.0）。相対パスは見本のライブラリの置き場所から。</summary>
    public string? OpenFile { get; init; }
    public int OpenNext { get; init; }

    /// <summary>--open で再生した作品の中身の画面を出し、名前にこれを含むファイルを選ぶ（空なら選ばない）。</summary>
    public string? Contents { get; init; }

    /// <summary>--open の音声の作品は開くとメニューだけが出るので、「続きから再生」を押して再生する（--contents がなければメニューは閉じる）。</summary>
    public bool Play { get; init; }

    /// <summary>新着の整理の右の欄（1 件ずつのプレビュー）を出した状態で描く。</summary>
    public bool Preview { get; init; }

    public bool OneByOne { get; init; }

    /// <summary>サイドバーを閉じた状態で描く（--no-sidebar）。</summary>
    public bool NoSidebar { get; init; }

    /// <summary>--demo の「夜明けの記録」の名前を一度変え、その作品を選んだ状態にする（v0.25.0。名前の履歴の見本）。</summary>
    public bool History { get; init; }


    /// <summary>--info: ビューア・動画の右に情報の欄を出す（v0.67.0）。</summary>
    public bool Info { get; init; }
    /// <summary>作品の★としおりを、設定で入れた状態で描く（2026-12-19。ふだんは出さない）。</summary>
    public bool Marks { get; init; }

    /// <summary>--in-group: 一覧の最初のグループ（フォルダーにまとめたカード）に入った状態で描く（v0.80.0）。</summary>
    public bool InGroup { get; init; }

    /// <summary>--tabs: 画面のタブを足した状態で描く（v0.71.0。今のタブは 1 つ目）。</summary>
    public bool Tabs { get; init; }

    /// <summary>--detached: --page で開いた画面のタブを別の窓に分けた状態で描く（2026-11-18。サイドバーを出さない）。</summary>
    public bool Detached { get; init; }

    /// <summary>--split: --open で開いたビューア・動画の左にギャラリーを並べた状態で描く（2026-11-22。「ギャラリーと並べる」）。</summary>
    public bool Split { get; init; }

    /// <summary>--page の整理の画面で、タイトルにこれを含む作品にマウスを乗せたときの小さいビューアだけを描く（v0.29.0。Popup は画面画像に写らないため）。--open-next でページを送る。</summary>
    public string? Hover { get; init; }

    /// <summary>--page の一覧を、この拡張子だけに絞り込んだ状態で描く（v0.56.0。拡張子の絞り込み）。</summary>
    public string? Extension { get; init; }

    /// <summary>--page 設定 で開く設定のタブ（v0.65.0。メディア・受信箱・削除・表示・タグ・その他）。</summary>
    public string? SettingsTab { get; init; }

    /// <summary>--destination-search: 受信箱の「入れる先を探す」に言葉を入れた状態で描く（v0.81.0）。</summary>
    public string? DestinationSearch { get; init; }

    /// <summary>作者別の見本: 「--page 作者別 --settings-tab 作者のページ --open 名前」（渡さなければ、集めるを引き継ぐ前の作者のカード）。</summary>
    public static IReadOnlyList<string> ArtistTabs => DemoCreators.Scenes;

    /// <summary>コミケモードの見本（2026-12-15）: 「--page コミケモード --settings-tab 配置図」。--open で選ぶサークルの場所（例: 西く12a）。</summary>
    public static readonly IReadOnlyList<string> ComikeTabs = ["カット", "詳しい欄", "大きく見る", "振り返り", "追加で買った", "混ざった絵", "ツイート", "ツイートを入れたあと", "pixiv", "すべての日", "配置図", "配置図を拡大", "サークルのサイト", "サークルの X", "催し", "催しの地図", "催しのお品書き", "次のコミケ", "次のコミケに入れる", "次のコミケの投稿", "次のコミケの地図", "お気に入りなし", "ジャンル", "原作", "回る順", "1 日分", "まとめて入れる", "企業ブース", "企業ブースの地図", "買えた", "買えなかった", "すべてのサークル", "見つからない", "地図で見つからない"];

    /// <summary>撮影会の見本（2026-12-23）: 「--page 撮影会 --settings-tab コスプレイベント」。</summary>
    public static readonly IReadOnlyList<string> ShootTabs = ["コスプレイベント", "主催者なし", "日程にない人"];

    /// <summary>お役立ち情報の見本（2026-12-23）: 開くページ（DemoEventGuide）か「探す」。</summary>
    public static readonly IReadOnlyList<string> EventGuideTabs = ["探す", "comiket", "demo-entry", "demo-booth", "demo-cold", "demo-summer"];

    /// <summary>作るの見本（2026-12-16）: 「--page 生成 --settings-tab 生成中」など（DemoKiln.PoseAsync）。</summary>
    public static readonly IReadOnlyList<string> CreatePages = ["生成", "生成結果", "プロンプト", "モデル", "AIのサイト", "GPUの温度", "生成のコツ"];

    public static readonly IReadOnlyList<string> Dialogs = ["owned", "owned-list", "stopped-authors", "site-stopped", "setup-skips", "setup-names", "setup-kinds", "setup-kind", "setup-split-start", "setup-split", "setup-split-reading", "setup-split-part", "setup-split-result", "setup-check", "setup-check-rest", "setup-check-shape", "setup-grown", "setup-grown-only", "setup-result", "setup-inside", "edit-image", "edit-image-changed", "edit-gif", "edit-gif-changed", "edit-video", "edit-video-changed", "edit-video-tall", "transcript", "audio-albums", "audio-albums-open", "albums", "contents-menu", "contents-work-menu", "rest-menu", "text-menu", "video-away", "collection", "collection-opened", "collection-pick", "collection-rule", "collection-lock", "collection-pin", "inbox-pixiv", "inbox-page-info", "search", "search-texts", "duplicates-videos", "duplicates-compare", "jobs", "jobs-closed", "jobs-ended", "media-add", "gather", "missing-folders", "properties", "recycle-bin", "recycle-bin-purge", "shop-news", "shop-find", "quick-look", "settings-search", "palette", "palette-search", "palette-command", "palette-owned", "address", "tabs-top", "rename", "rename-error", "new-folder", "delete", "tags", "tag-merge", "tag-rename-error", "game-exe", "zip-extract", "practice", "practice-done", "practice-structure", "practice-keep", "plan-practice", "plan-practice-stopped", "plan-practice-done", "open-practice", "open-practice-video", "open-practice-audio", "open-practice-manga", "open-practice-game", "open-practice-done", "grouping-practice", "grouping-practice-top", "grouping-practice-menu", "grouping-practice-cards", "mirror", "mirror-end", "mirror-excludes", "mirror-excludes-error", "backup-progress", "media", "media-builtin", "media-folders", "media-grouping", "media-list", "media-files", "media-video", "naming-advanced", "activities", "tile-colors", "tile-color-menu", "ai-prompt", "loose-menu", "creator", "creator-taken", "shoot", "event", "card-menu", "card-menu-tree", "artist-merge", "artist-merge-flip", "background-menu", "artist-work-menu", "artist-menu", "artist-page-menu", "viewer-favorite", "undo", "undo-menu", "drop-target", "external-drop", "external-drop-move", "db-upgrade", "db-upgrade-stop", "db-upgrade-error", "duplicates-backup-target", "duplicates-keep-side", "duplicates-pair", "duplicates-recycle", "duplicates-ignore", "duplicates-ignored", "ai-age", "duplicates-folder", "duplicates-dir", "tags-random", "collect-elsewhere", "disk-file-menu", "registered-folders", "loose-ai", "toast", "toast-details", "group-collapsed", "details-pane", "bulk-rename", "scrub", "sort-menu", "group-menu", "filter-menu", "view-menu", "inbox-saved-audio", "inbox-saved-audio-menu", "volume-menu", "folder-settings-menu", "media-document", "merge-activity", "site-item", "site-creator", "site-list", "site-loading", "site-model", "site-image", "site-post", "site-hf", "site-downloads", "site-genres", "site-tags", "comike-map", "comike-venue", "booth-pick", "data-cleanup", "data-cleanup-records", "data-cleanup-confirm", "data-cleanup-progress", "data-cleanup-done"];

    /// <summary>引数を解釈する。スナップショット指定がなければ options を null にして true を返す。</summary>
    public static bool TryParse(IReadOnlyList<string> args, out SnapshotOptions? options, out string? error)
    {
        options = null;
        error = null;
        string? output = null;
        int width = DefaultWidth, height = DefaultHeight;
        double scale = 1.0;
        bool demo = false, list = false, desc = false, favorites = false, itemMarks = false, multi = false, play = false, preview = false, oneByOne = false, history = false, info = false, tabs = false, inGroup = false, detached = false, split = false, light = false, switchLook = false;
        string? skin = null, background = null;
        var sortBy = SortBy.Name;
        var cardSize = CardSize.Medium;
        var groupBy = GroupBy.None;
        var groupDisplay = GroupDisplay.Sections;
        string? openFile = null, page = null, folder = null, dialog = null, tag = null, open = null, contents = null, hover = null, ext = null, settingsTab = null, destinationSearch = null;
        var openNext = 0;
        var noSidebar = false;
        var masonry = false;

        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is "--demo" or "--list" or "--desc" or "--favorites" or "--item-marks" or "--multi" or "--play" or "--preview" or "--one-by-one" or "--history" or "--info" or "--tabs" or "--in-group" or "--no-sidebar" or "--detached" or "--split" or "--masonry" or "--light" or "--switch-look")
            {
                masonry |= name == "--masonry";
                split |= name == "--split";
                noSidebar |= name == "--no-sidebar";
                detached |= name == "--detached";
                preview |= name == "--preview";
                oneByOne |= name == "--one-by-one";
                history |= name == "--history";
                light |= name == "--light";
                switchLook |= name == "--switch-look";
                info |= name == "--info";
                tabs |= name == "--tabs";
                inGroup |= name == "--in-group";
                multi |= name == "--multi";
                play |= name == "--play";
                favorites |= name == "--favorites";
                itemMarks |= name == "--item-marks";
                demo |= name == "--demo";
                list |= name == "--list";
                desc |= name == "--desc";
                continue;
            }
            if (name is not ("--render-snapshot" or "--skin" or "--background" or "--size" or "--scale" or "--card-size" or "--group-by" or "--group-display" or "--page" or "--folder" or "--dialog" or "--sort" or "--tag" or "--open" or "--open-file" or "--open-next" or "--contents" or "--hover" or "--ext" or "--settings-tab" or "--destination-search"))
                continue;

            var value = i + 1 < args.Count ? args[++i] : null;
            var ok = value is not null && name switch
            {
                "--render-snapshot" => (output = value) is not null,
                "--size" => TryParseSize(value, out width, out height),
                "--card-size" => Enum.TryParse(value, ignoreCase: true, out cardSize) && Enum.IsDefined(cardSize),
                "--group-by" => Enum.TryParse(value, ignoreCase: true, out groupBy) && Enum.IsDefined(groupBy) && groupBy != GroupBy.Root, // v0.70.0 でなくした
                "--group-display" => Enum.TryParse(value, ignoreCase: true, out groupDisplay) && Enum.IsDefined(groupDisplay) && groupDisplay != GroupDisplay.Collapsed,
                "--page" => (page = value).Length > 0,
                "--folder" => (folder = value) is not null,
                "--dialog" => Dialogs.Contains(dialog = value),
                "--tag" => (tag = value).Length > 0,
                "--skin" => (skin = Themes.Skin.All.FirstOrDefault(s => s.Label == value)?.Id) is not null,
                "--background" => File.Exists(background = Path.GetFullPath(value)),
                "--open" => (open = value).Length > 0,
                "--open-file" => (openFile = value).Length > 0,
                "--contents" => (contents = value) is not null,
                "--hover" => (hover = value).Length > 0,
                "--ext" => (ext = value).Length > 0,
                "--settings-tab" => (settingsTab = value) == "ようこそ" || ViewModels.ShellViewModel.SettingsSections.Contains(value) || ViewModels.ShellViewModel.SettingsPlaces.ContainsKey(value) || Collect.CollectView.TabNames.Contains(value) || ArtistTabs.Contains(value) || ComikeTabs.Contains(value) || ShootTabs.Contains(value) || EventGuideTabs.Contains(value) || page is not null && CreatePages.Contains(page) || page == ViewModels.ShellViewModel.RecoveryLabel || value is "media" or "author" or "folder",
                "--destination-search" => (destinationSearch = value).Length > 0,
                "--open-next" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out openNext) && openNext <= 1000,
                "--sort" => Enum.TryParse(value, ignoreCase: true, out sortBy) && Enum.IsDefined(sortBy),
                _ => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out scale) && scale is > 0 and <= 4,
            };
            if (!ok)
            {
                error = $"引数が不正です: {name} {value}";
                return false;
            }
        }

        if (output is not null)
            options = new SnapshotOptions(Path.GetFullPath(output), width, height, scale, demo) { CardSize = cardSize, GroupBy = groupBy, GroupDisplay = groupDisplay, List = list, Masonry = masonry, Light = light, Skin = skin ?? "", Background = background, SwitchLook = switchLook, Page = page, Folder = folder, Dialog = dialog, SortBy = sortBy, SortDescending = desc, FavoritesOnly = favorites, ItemMarks = itemMarks, Tag = tag, Multi = multi, Open = open, OpenFile = openFile, OpenNext = openNext, Contents = contents, Play = play, Preview = preview, OneByOne = oneByOne, History = history, Info = info, Tabs = tabs, InGroup = inGroup, Hover = hover, Extension = ext, SettingsTab = settingsTab, DestinationSearch = destinationSearch, NoSidebar = noSidebar, Detached = detached, Split = split };
        return true;
    }

    private static bool TryParseSize(string text, out int width, out int height)
    {
        width = height = 0;
        var parts = text.Split('x', 'X');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out width)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out height)
            && width is > 0 and <= 8192 && height is > 0 and <= 8192;
    }
}
