using System.IO;
using System.Globalization;
using MediaShelf.App.Services;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// コマンドライン: --render-snapshot &lt;out.png&gt; [--size 1280x800] [--scale 1.0] [--demo]
/// [--card-size small|medium|large] [--group-by none|kind|folder|root|auto] [--list]
/// [--page サイドバーの項目名（例: 設定・フォルダー）] [--folder フォルダー画面で開く場所（最初のルートからの相対パス。"." はルートの一番上）]
/// [--sort name|date|added|modified|size|kind] [--desc]
/// [--dialog rename|rename-error|delete|tags|tag-merge|tag-rename-error|game-exe（--demo の作品・タグで、右クリックやタグ画面から開く画面を描く）]
/// [--multi（--demo の作品を 3 件選んだ状態。--dialog tags / delete と組み合わせると、まとめた編集・削除の画面）]
/// [--favorites（お気に入りだけ表示）] [--tag タグ名（そのタグを含む作品に絞り込む）]
/// [--open タイトルの一部（その作品をアプリ内のビューアで開いた画面）] [--open-next N（開いてから N 回ページを送る）] [--contents ファイル名の一部（--open の作品の中身の画面で、そのファイルを選ぶ）] [--play（--open の音声の作品をメニューの「続きから再生」で再生する）] [--preview（受信箱の「大きく表示」）] [--one-by-one（一括命名の「1 件ずつ確認」）]
/// [--translate（--demo に架空の外国語の題を足し、翻訳辞書・覚えた AI の訳・一括命名の「訳す」を入れた状態。設定には書き間違いの警告の見本も出す）]
/// [--history（--demo の「夜明けの記録」の名前を一度変えて選んだ状態。詳細に前の名前が出る）]
/// </summary>
public sealed record SnapshotOptions(string OutputPath, int Width, int Height, double Scale, bool Demo = false)
{
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 800;

    public CardSize CardSize { get; init; } = CardSize.Medium;
    public GroupBy GroupBy { get; init; } = GroupBy.None;
    public bool List { get; init; }
    public string? Page { get; init; }
    public string? Folder { get; init; }
    public string? Dialog { get; init; }
    public SortBy SortBy { get; init; } = SortBy.Name;
    public bool SortDescending { get; init; }
    public bool FavoritesOnly { get; init; }
    public string? Tag { get; init; }
    public bool Multi { get; init; }
    public string? Open { get; init; }
    public int OpenNext { get; init; }

    /// <summary>--open で再生した作品の中身の画面を出し、名前にこれを含むファイルを選ぶ（空なら選ばない）。</summary>
    public string? Contents { get; init; }

    /// <summary>--open の音声の作品は開くとメニューだけが出るので、「続きから再生」を押して再生する（--contents がなければメニューは閉じる）。</summary>
    public bool Play { get; init; }

    /// <summary>受信箱の「大きく表示」（1 件ずつのプレビュー）を出した状態で描く。</summary>
    public bool Preview { get; init; }

    public bool OneByOne { get; init; }

    /// <summary>--open の作品を単クリックして、一覧の横に並べて表示した画面にする（v0.23.0）。</summary>
    public bool Split { get; init; }

    /// <summary>--demo の「夜明けの記録」の名前を一度変え、その作品を選んだ状態にする（v0.25.0。名前の履歴の見本）。</summary>
    public bool History { get; init; }

    public bool Translate { get; init; }

    /// <summary>スリープタイマーを 30 分にした状態で描く（v0.28.0）。</summary>
    public bool Sleep { get; init; }

    /// <summary>--open の動画を「音だけにする」でミニプレイヤーへ移した状態で描く（v0.28.0）。</summary>
    public bool AudioOnly { get; init; }

    public static readonly IReadOnlyList<string> Dialogs = ["rename", "rename-error", "delete", "tags", "tag-merge", "tag-rename-error", "game-exe", "revert-name"];

    /// <summary>引数を解釈する。スナップショット指定がなければ options を null にして true を返す。</summary>
    public static bool TryParse(IReadOnlyList<string> args, out SnapshotOptions? options, out string? error)
    {
        options = null;
        error = null;
        string? output = null;
        int width = DefaultWidth, height = DefaultHeight;
        double scale = 1.0;
        bool demo = false, list = false, desc = false, favorites = false, multi = false, play = false, preview = false, oneByOne = false, split = false, history = false, translate = false, sleep = false, audioOnly = false;
        var sortBy = SortBy.Name;
        var cardSize = CardSize.Medium;
        var groupBy = GroupBy.None;
        string? page = null, folder = null, dialog = null, tag = null, open = null, contents = null;
        var openNext = 0;

        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is "--demo" or "--list" or "--desc" or "--favorites" or "--multi" or "--play" or "--preview" or "--one-by-one" or "--split" or "--history" or "--translate" or "--sleep" or "--audio-only")
            {
                sleep |= name == "--sleep";
                audioOnly |= name == "--audio-only";
                preview |= name == "--preview";
                oneByOne |= name == "--one-by-one";
                split |= name == "--split";
                history |= name == "--history";
                translate |= name == "--translate";
                multi |= name == "--multi";
                play |= name == "--play";
                favorites |= name == "--favorites";
                demo |= name == "--demo";
                list |= name == "--list";
                desc |= name == "--desc";
                continue;
            }
            if (name is not ("--render-snapshot" or "--size" or "--scale" or "--card-size" or "--group-by" or "--page" or "--folder" or "--dialog" or "--sort" or "--tag" or "--open" or "--open-next" or "--contents"))
                continue;

            var value = i + 1 < args.Count ? args[++i] : null;
            var ok = value is not null && name switch
            {
                "--render-snapshot" => (output = value) is not null,
                "--size" => TryParseSize(value, out width, out height),
                "--card-size" => Enum.TryParse(value, ignoreCase: true, out cardSize) && Enum.IsDefined(cardSize),
                "--group-by" => Enum.TryParse(value, ignoreCase: true, out groupBy) && Enum.IsDefined(groupBy),
                "--page" => (page = value).Length > 0,
                "--folder" => (folder = value) is not null,
                "--dialog" => Dialogs.Contains(dialog = value),
                "--tag" => (tag = value).Length > 0,
                "--open" => (open = value).Length > 0,
                "--contents" => (contents = value) is not null,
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
            options = new SnapshotOptions(Path.GetFullPath(output), width, height, scale, demo) { CardSize = cardSize, GroupBy = groupBy, List = list, Page = page, Folder = folder, Dialog = dialog, SortBy = sortBy, SortDescending = desc, FavoritesOnly = favorites, Tag = tag, Multi = multi, Open = open, OpenNext = openNext, Contents = contents, Play = play, Preview = preview, OneByOne = oneByOne, Split = split, History = history, Translate = translate, Sleep = sleep, AudioOnly = audioOnly };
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
