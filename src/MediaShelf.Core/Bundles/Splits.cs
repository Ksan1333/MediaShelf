using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Core.Bundles;

/// <summary>種類をさらに分ける基準（名前で覚えるので、変えない）。</summary>
public enum SplitBy
{
    Age,
    Pages,
    Photo,
    Words,
    Seen,
    Favorite,
    Added,
    Author,
    Event,
    Series,
    Shop,
    Edition,
    ShotYear,
    Burst,
    Tags,
    Script,
    Color,
    Shape,
    Quality,
    Motion,
    FileSize,
    Subject,
    Origin,
    Language,
}

/// <summary>作品のファイルを読んで分かること（一度読んだら覚える）。値は <see cref="SplitParts"/> の言葉か、数。</summary>
public enum Trait
{
    /// <summary>本のページ数。</summary>
    Pages,

    /// <summary>絵か映像の大きさ（「1920x1080」）。</summary>
    Size,
    Color,
    Motion,
    Script,
    Age,
    Photo,
    Subject,

    /// <summary>作品名（分からなければ空）。</summary>
    Origin,
    Language,
}

/// <summary>分けるのに要る手間。</summary>
public enum SplitCost
{
    /// <summary>もう分かっていることだけで分ける。</summary>
    Known,

    /// <summary>ファイルを 1 度読む。</summary>
    Read,

    /// <summary>AI が見る。</summary>
    Ai,
}

public enum SeenState
{
    New,
    Started,
    Finished,
}

/// <summary>作品の一覧にはない材料（見た記録・ファイルを読んで分かったこと）。</summary>
public interface ISplitSource
{
    /// <summary>まだ読んでいなければ null、読んでも分からなければ <see cref="SplitParts.Unknown"/>。</summary>
    string? Trait(WorkSummary work, Trait trait);

    SeenState Seen(WorkSummary work);
}

/// <summary>基準 1 つの説明。</summary>
/// <param name="Kinds">この基準で分けられる中身。</param>
/// <param name="Needs">ファイルを読むなら、読むこと。</param>
public sealed record SplitAbout(SplitBy By, string Label, string Help, SplitCost Cost, IReadOnlyList<MediaKind> Kinds, Trait? Needs = null)
{
    public bool Fits(MediaKind kind) => Kinds.Contains(kind);
}

/// <summary>種類 1 つに使う基準。</summary>
public sealed record SplitRule(SplitBy By)
{
    /// <summary>ページ数か大きさ（MB）の境目（null は <see cref="Splits.EdgeOf"/>）。</summary>
    public int? Edge { get; init; }

    /// <summary>名前の言葉か、タグ（先に書いたものから当てはめる）。</summary>
    public IReadOnlyList<string> Words { get; init; } = [];

    /// <summary>分かれたもの → 入れる種類の Key。書いていないものは、元の種類に残す。</summary>
    public IReadOnlyDictionary<string, string> Goes { get; init; } = new Dictionary<string, string>();
}

/// <summary>分かれたものの名前（覚えるときの言葉）。</summary>
public static class SplitParts
{
    /// <summary>読んでも分からない・手がかりがない。</summary>
    public const string Unknown = "?";

    /// <summary>多すぎる値のうち、数の少ないもの。</summary>
    public const string Others = "*";

    public const string Yes = "yes", No = "no";
    public const string Long = "long", Short = "short";
    public const string Photo = "photo", Drawing = "drawing";
    public const string New = "new", Started = "started", Finished = "finished";
    public const string Month = "month", Year = "year", Old = "old";
    public const string Color = "color", Mono = "mono";
    public const string Tall = "tall", Wide = "wide", Square = "square";
    public const string Uhd = "4k", FullHd = "fhd", Small = "small";
    public const string Japanese = "ja", Foreign = "foreign";

    /// <summary>写っているもの（並べる順）。</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> Subjects =
    [
        ("person", "人"), ("animal", "動物"), ("food", "食べ物"), ("scenery", "風景"), ("building", "建物や街"), ("vehicle", "乗り物"),
        ("text", "書類や文字"), ("screen", "画面の写し"), (Drawing, "絵"),
    ];
}

/// <summary>基準の一覧（2026-12-25 ユーザー「基準をユーザーが選んで自動で分割できるように各メディア対応してほしい」「すべていれよう」）。</summary>
public static class Splits
{
    private static readonly char[] Edges = [' ', '(', ')', '-', '_'];

    private static readonly MediaKind[] Every = [MediaKind.Video, MediaKind.Manga, MediaKind.Image, MediaKind.Audio, MediaKind.Game, MediaKind.Mixed];

    /// <summary>画面に並べる順。</summary>
    public static IReadOnlyList<SplitAbout> All { get; } =
    [
        new(SplitBy.Words, "名前の言葉", "ファイルかフォルダーの名前に、入れた言葉があるもので分けます", SplitCost.Known, Every),
        new(SplitBy.Tags, "タグ", "選んだタグが付いているもので分けます", SplitCost.Known, Every),
        new(SplitBy.Seen, "見た・読んだ", "まだのもの・途中のもの・終わりまで見たものに分けます", SplitCost.Known, [MediaKind.Video, MediaKind.Manga, MediaKind.Audio, MediaKind.Game]),
        new(SplitBy.Favorite, "お気に入り", "お気に入りに入れたものと、それ以外に分けます", SplitCost.Known, Every),
        new(SplitBy.Added, "追加した時期", "今月・今年・それより前に分けます", SplitCost.Known, Every),
        new(SplitBy.Author, "作者が分かるか", "作った人か出ている人の名前が分かるものと、分からないものに分けます", SplitCost.Known, Every),
        new(SplitBy.Event, "即売会", "名前の「(C109)」などから、即売会ごとに分けます", SplitCost.Known, [MediaKind.Manga]),
        new(SplitBy.Series, "続き物か", "巻や話の番号が付いているものと、付いていないものに分けます", SplitCost.Known, [MediaKind.Manga, MediaKind.Video]),
        new(SplitBy.Shop, "買った所", "DLsite や Fantia など、名前かフォルダーから分かる店やサイトごとに分けます", SplitCost.Known, Every),
        new(SplitBy.Edition, "体験版か製品版か", "名前に体験版と書いてあるものと、それ以外に分けます", SplitCost.Known, [MediaKind.Game]),
        new(SplitBy.ShotYear, "撮った年", "撮った日が分かるものを、年ごとに分けます", SplitCost.Known, [MediaKind.Image, MediaKind.Video]),
        new(SplitBy.Burst, "連写か", "同じ秒に何枚も撮った写真と、それ以外に分けます", SplitCost.Known, [MediaKind.Image]),
        new(SplitBy.FileSize, "容量", "決めた大きさより大きいものと、小さいものに分けます", SplitCost.Known, Every),
        new(SplitBy.Pages, "ページ数", "厚くて、即売会や総集編の印がない本を、商業誌らしい本として分けます", SplitCost.Read, [MediaKind.Manga], Trait.Pages),
        new(SplitBy.Color, "カラーか白黒か", "本は中のページを、画像はその絵を見て分けます", SplitCost.Read, [MediaKind.Manga, MediaKind.Image], Trait.Color),
        new(SplitBy.Shape, "向き", "縦長・横長・正方形に分けます", SplitCost.Read, [MediaKind.Image, MediaKind.Video], Trait.Size),
        new(SplitBy.Quality, "画質", "4K・フル HD・それより小さいものに分けます", SplitCost.Read, [MediaKind.Video, MediaKind.Image], Trait.Size),
        new(SplitBy.Motion, "動く絵か", "動く GIF などと、止まった絵に分けます", SplitCost.Read, [MediaKind.Image], Trait.Motion),
        new(SplitBy.Script, "台本や字幕", "台本や字幕のファイルか、聞き取った字幕があるものと、ないものに分けます", SplitCost.Read, [MediaKind.Audio, MediaKind.Video], Trait.Script),
        new(SplitBy.Age, "エロかどうか", "R18・R15・一般に分けます。自分で決めた区分と DLsite の区分を先に使い、残りは AI が絵を見て決めます", SplitCost.Ai, Every, Trait.Age),
        new(SplitBy.Photo, "写真か絵か", "写真や実写と、絵やアニメに分けます", SplitCost.Ai, [MediaKind.Image, MediaKind.Video, MediaKind.Manga], Trait.Photo),
        new(SplitBy.Subject, "写っているもの", "人・食べ物・風景・画面の写しなどに分けます", SplitCost.Ai, [MediaKind.Image], Trait.Subject),
        new(SplitBy.Origin, "原作", "作品名ごとに分けます。名前の最後の「(作品名)」とタグを先に使い、残りは AI がキャラクターから考えます", SplitCost.Ai, [MediaKind.Manga, MediaKind.Image], Trait.Origin),
        new(SplitBy.Language, "言葉", "日本語と外国語に分けます。本は中の字を、音声は聞き取った文を見ます", SplitCost.Ai, [MediaKind.Manga, MediaKind.Audio], Trait.Language),
    ];

    public static SplitAbout Of(SplitBy by) => All.First(a => a.By == by);

    /// <summary>中身ごとの、まず試すとよい基準。</summary>
    public static IReadOnlyList<SplitBy> Recommended(MediaKind most) => most switch
    {
        MediaKind.Manga => [SplitBy.Age, SplitBy.Pages],
        MediaKind.Video => [SplitBy.Age, SplitBy.Photo],
        MediaKind.Image => [SplitBy.Photo, SplitBy.Subject],
        MediaKind.Audio => [SplitBy.Age, SplitBy.Script],
        MediaKind.Game => [SplitBy.Age, SplitBy.Edition],
        _ => [SplitBy.Age],
    };

    public static bool HasEdge(SplitBy by) => by is SplitBy.Pages or SplitBy.FileSize;

    public static bool HasWords(SplitBy by) => by is SplitBy.Words or SplitBy.Tags;

    /// <summary>使う人が決めていないときの境目。ページ数は、手元の商業誌の 97% が入り、同人誌の取り違えが 2% に収まった値。</summary>
    public static int EdgeOf(SplitRule rule, MediaKind most) => rule.Edge ?? (rule.By == SplitBy.Pages ? 150 : most switch
    {
        MediaKind.Image => 10,
        MediaKind.Manga => 300,
        _ => 1000,
    });

    /// <summary>画面に出す名前。</summary>
    public static string LabelOf(SplitBy by, string part, int edge = 0) => (by, part) switch
    {
        (SplitBy.Words or SplitBy.Tags, SplitParts.No) => "どれもない",
        (SplitBy.Words or SplitBy.Tags, _) => part,
        (SplitBy.Event, SplitParts.No) => "即売会の印がない",
        (SplitBy.Shop, SplitParts.No) => "どこかは分からない",
        (SplitBy.Origin, SplitParts.No) => "原作が分からない",
        (SplitBy.ShotYear, SplitParts.Unknown) => "撮った日が分からない",
        (_, SplitParts.Unknown) => "分からない",
        (_, SplitParts.Others) => "そのほか",
        (SplitBy.Age, nameof(AgeRating.General)) => "一般",
        (SplitBy.Age, _) => part,
        (SplitBy.Pages, SplitParts.Long) => $"{edge:N0} ページ以上（商業誌らしい）",
        (SplitBy.Pages, _) => "それより薄いか、同人誌の印がある",
        (SplitBy.Photo, SplitParts.Photo) => "写真・実写",
        (SplitBy.Photo, _) => "絵・アニメ",
        (SplitBy.Seen, SplitParts.New) => "まだ",
        (SplitBy.Seen, SplitParts.Started) => "途中",
        (SplitBy.Seen, _) => "終わりまで",
        (SplitBy.Favorite, SplitParts.Yes) => "お気に入り",
        (SplitBy.Favorite, _) => "それ以外",
        (SplitBy.Added, SplitParts.Month) => "今月",
        (SplitBy.Added, SplitParts.Year) => "今年",
        (SplitBy.Added, _) => "それより前",
        (SplitBy.Author, SplitParts.Yes) => "作者が分かる",
        (SplitBy.Author, _) => "作者が分からない",
        (SplitBy.Series, SplitParts.Yes) => "続き物",
        (SplitBy.Series, _) => "番号のないもの",
        (SplitBy.Edition, SplitParts.Yes) => "体験版",
        (SplitBy.Edition, _) => "製品版",
        (SplitBy.ShotYear, _) => part + "年",
        (SplitBy.Burst, SplitParts.Yes) => "連写",
        (SplitBy.Burst, _) => "1 枚だけ",
        (SplitBy.Script, SplitParts.Yes) => "台本か字幕がある",
        (SplitBy.Script, _) => "台本も字幕もない",
        (SplitBy.Color, SplitParts.Color) => "カラー",
        (SplitBy.Color, _) => "白黒",
        (SplitBy.Shape, SplitParts.Tall) => "縦長",
        (SplitBy.Shape, SplitParts.Wide) => "横長",
        (SplitBy.Shape, _) => "正方形",
        (SplitBy.Quality, SplitParts.Uhd) => "4K",
        (SplitBy.Quality, SplitParts.FullHd) => "フル HD",
        (SplitBy.Quality, _) => "それより小さい",
        (SplitBy.Motion, SplitParts.Yes) => "動く絵",
        (SplitBy.Motion, _) => "止まった絵",
        (SplitBy.FileSize, SplitParts.Long) => $"{edge:N0} MB 以上",
        (SplitBy.FileSize, _) => "それより小さい",
        (SplitBy.Subject, _) => SplitParts.Subjects.FirstOrDefault(s => s.Key == part).Label ?? part,
        (SplitBy.Language, SplitParts.Japanese) => "日本語",
        (SplitBy.Language, _) => "外国語",
        _ => part,
    };

    /// <summary>分かれるものが決まっている基準の、並べる順（即売会や原作のように決まっていないものは空）。</summary>
    public static IReadOnlyList<string> PartsOf(SplitBy by) => by switch
    {
        SplitBy.Age => [nameof(AgeRating.R18), nameof(AgeRating.R15), nameof(AgeRating.General)],
        SplitBy.Pages or SplitBy.FileSize => [SplitParts.Long, SplitParts.Short],
        SplitBy.Photo => [SplitParts.Photo, SplitParts.Drawing],
        SplitBy.Seen => [SplitParts.New, SplitParts.Started, SplitParts.Finished],
        SplitBy.Added => [SplitParts.Month, SplitParts.Year, SplitParts.Old],
        SplitBy.Color => [SplitParts.Color, SplitParts.Mono],
        SplitBy.Shape => [SplitParts.Tall, SplitParts.Wide, SplitParts.Square],
        SplitBy.Quality => [SplitParts.Uhd, SplitParts.FullHd, SplitParts.Small],
        SplitBy.Subject => [.. SplitParts.Subjects.Select(s => s.Key)],
        SplitBy.Language => [SplitParts.Japanese, SplitParts.Foreign],
        SplitBy.Favorite or SplitBy.Author or SplitBy.Series or SplitBy.Edition or SplitBy.Burst or SplitBy.Script or SplitBy.Motion => [SplitParts.Yes, SplitParts.No],
        _ => [],
    };

    /// <summary>
    /// 先に選んでおく入れ先。「エロ同人誌」のように、名前が対になった種類か「商業誌」があるときだけ（ほかは元の種類に残す）。
    /// </summary>
    public static IReadOnlyDictionary<string, string> Suggest(SplitBy by, BundleKind kind, IReadOnlyList<BundleKind> kinds)
    {
        var goes = new Dictionary<string, string>();
        if (by == SplitBy.Age)
        {
            var (plain, adult) = Adult(kind.Name);
            if (kinds.FirstOrDefault(k => k != kind && Adult(k.Name) is var other && other.Plain == plain && other.IsAdult != adult) is { } pair)
                goes[adult ? nameof(AgeRating.General) : nameof(AgeRating.R18)] = pair.Key;
        }
        else if (by == SplitBy.Pages && !IsCommercial(kind.Name) && kinds.FirstOrDefault(k => IsCommercial(k.Name) && k.Holds(MediaKind.Manga)) is { } commercial)
        {
            goes[SplitParts.Long] = commercial.Key;
        }
        return goes;

        static bool IsCommercial(string name) => name.Contains("商業", StringComparison.Ordinal) || name.Contains("単行本", StringComparison.Ordinal);

        static (string Plain, bool IsAdult) Adult(string name)
        {
            var text = FolderNames.Normalize(name).ToLowerInvariant().Trim(Edges);
            foreach (var word in new[] { "エロ", "r18", "r-18", "成人向け", "成人", "アダルト", "18禁" })
                if (text.Length > word.Length && (text.StartsWith(word, StringComparison.Ordinal) || text.EndsWith(word, StringComparison.Ordinal)))
                    return (text.Replace(word, "", StringComparison.Ordinal).Trim(Edges), true);
            return (text, false);
        }
    }
}
