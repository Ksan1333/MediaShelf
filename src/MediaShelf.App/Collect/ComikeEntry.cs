using System.Text;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Collect;

/// <summary>即売会のサークル 1 つ（サイドバーの行・カットのカード・配置図の印で同じものを使う）。</summary>
public sealed partial class ComikeEntry : ObservableObject
{
    /// <summary>行きたさの色（◎ 金・○ 青・△ 灰）。作者別に登録しているだけの人は緑。</summary>
    static Brush MustBrush => Themes.Palette.Brush("WarningFill");
    static readonly Brush WantBrush = Frozen(0x64, 0xB5, 0xFF), MaybeBrush = Frozen(0xB8, 0xB8, 0xC0), KnownBrush = Frozen(0x30, 0xD1, 0x58);

    readonly Action<ComikeSlot>? loadImage;
    readonly Func<ComikeEntry, ComikePictureKind>? pickFace;

    /// <param name="loadImage">枠の絵を読みに行く。画面に出たときに 1 回だけ呼ぶ。</param>
    /// <param name="pickFace">一覧の行に出す絵の種類。</param>
    public ComikeEntry(ComikeCircle circle, Action<ComikeSlot>? loadImage = null, Func<ComikeEntry, ComikePictureKind>? pickFace = null)
    {
        Circle = circle;
        (this.loadImage, this.pickFace) = (loadImage, pickFace);
    }

    public ComikeCircle Circle { get; private set; }

    /// <summary>行きたさ（お気に入りに入れていなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark), nameof(MarkVisibility), nameof(Brush), nameof(Hint), nameof(FavoriteVisibility), nameof(AddVisibility))]
    public partial ComikePriority? Priority { get; set; }

    /// <summary>作者別に登録してある作者（いなければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark), nameof(MarkVisibility), nameof(Brush), nameof(Hint))]
    public partial CreatorSummary? Creator { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoteText))]
    public partial string? Memo { get; set; }

    /// <summary>買うもの（1 行に 1 つ。読み方は <see cref="ComikeBuys"/>）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoteText))]
    public partial string? Buys { get; set; }

    /// <summary>もう回った（一覧では淡く、地図では薄く出す）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisitedText), nameof(FirstVisibility))]
    public partial bool IsVisited { get; set; }

    /// <summary>「回った」を押した日時（最後に回った所から、次の道を出す）。</summary>
    public DateTimeOffset? VisitedAt { get; set; }

    /// <summary>回る順の番号（地図で「回る順」を出しているときの、これから回る所だけ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RouteVisibility), nameof(FirstVisibility))]
    public partial int? RouteNumber { get; set; }

    /// <summary>前の所からの長さの目安。</summary>
    [ObservableProperty]
    public partial string LegText { get; set; } = "";

    public Visibility RouteVisibility => RouteNumber is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>「次はここへ」（もう次の所なら要らない）。</summary>
    public Visibility FirstVisibility => RouteNumber > 1 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>一覧の行の 4 行目：買うものと合計、書いていなければメモ、それもなければジャンル。</summary>
    public string NoteText
    {
        get
        {
            if (ComikeBuys.Parse(Buys) is not [_, ..] items)
                return string.IsNullOrWhiteSpace(Memo) ? Circle.Genre : Memo.ReplaceLineEndings("　").Trim();
            // 完売のものは、ほかにあれば出さない。会場で買うものがなければ、通販のもの、完売のもの、あとで手に入ったものの順
            var (left, mail, sold) = (items.Where(b => b.AtVenue).ToList(), items.Where(b => b.Mail && !b.Got).ToList(), items.Where(b => b.SoldOut).ToList());
            IReadOnlyList<ComikeBuy> all = left.Count > 0 ? left : mail.Count > 0 ? mail : sold.Count > 0 ? sold : items;
            var (first, total) = (all[0], left.Count > 0 || mail.Count > 0 ? all.Sum(b => b.Total ?? 0) : 0);
            var head = left.Count > 0 ? "" : mail.Count > 0 ? mail.All(b => b.Ordered) ? "通販（注文済み）　" : "通販　" : sold.Count > 0 ? "完売　" : "入手済み　";
            return $"{head}{first.Name}{(all.Count > 1 ? $" ほか {all.Count - 1} つ" : "")}{(total > 0 ? $"　{ComikeBuys.Yen(total)}" : "")}{(left.Count > 0 && mail.Count > 0 ? $"　通販 {mail.Count}" : "")}";
        }
    }

    public string VisitedText => IsVisited ? "✓ 回った" : "回ったら押す";

    /// <summary>買うもの・回った印は、お気に入りに付ける。</summary>
    public Visibility FavoriteVisibility => IsFavorite ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>まだお気に入りに入れていないサークルの、入れるボタン。</summary>
    public Visibility AddVisibility => IsFavorite ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public bool IsFavorite => Priority is not null;

    /// <summary>作者別に登録してある。</summary>
    public bool IsKnown => Creator is not null;

    /// <summary>配置図に印を付ける。</summary>
    public bool IsMarked => IsFavorite || IsKnown;

    public string Mark => Priority is { } p ? Comike.MarkOf(p) : IsKnown ? "●" : "";
    public Visibility MarkVisibility => IsMarked ? Visibility.Visible : Visibility.Collapsed;
    public Brush Brush => Priority switch { ComikePriority.Must => MustBrush, ComikePriority.Want => WantBrush, ComikePriority.Maybe => MaybeBrush, _ => KnownBrush };

    public string Place => Circle.Place;
    public string PlaceText => Circle.Place.Length > 0 ? Circle.Place : "場所は未定";
    public string Name => Circle.Name;

    /// <summary>場所と作者（サイドバーの 2 行目）。</summary>
    public string SubText => Circle.Author.Length > 0 ? $"{PlaceText}　{Circle.Author}" : PlaceText;

    public string Hint => string.Join("\n", new[]
    {
        $"{(Circle.Hall == ComikeEvent.Whole.Key ? "" : ComikeEvent.DayName(Circle.Day) + "　")}{PlaceText}　{Circle.Name}", Circle.Author, Circle.Genre,
        Priority is { } p ? $"{Comike.MarkOf(p)} {Comike.NameOf(p)}" : IsKnown ? "作者別に登録している作者" : "",
    }.Where(t => t.Length > 0));

    /// <summary>中身を新しくする（コミケラボのデータを取り直したとき）。</summary>
    internal void Update(ComikeCircle circle)
    {
        Circle = circle;
        searchKey = null;
        OnPropertyChanged(string.Empty);
    }

    // ───────────── 絵（カット・お品書き・新刊・サンプルの 4 つの枠） ─────────────

    ComikeSlot[]? slots;

    /// <summary>サークルカットがある（コミケのカタログに載るサークルだけ。企業ブースとほかの催しにはない）。</summary>
    public bool HasCuts => Circle.Hall != ComikeEvent.Whole.Key && !ComikeCompanies.IsCompany(Circle);

    /// <summary>絵の枠。画面に出て初めて作る。</summary>
    public IReadOnlyList<ComikeSlot> Slots => slots ??= [.. Enum.GetValues<ComikePictureKind>().Where(k => HasCuts || k != ComikePictureKind.Cut)
        .Select(kind => new ComikeSlot(this, kind, loadImage))];

    internal ComikeSlot? SlotOf(ComikePictureKind kind) => Slots.FirstOrDefault(s => s.Kind == kind);

    /// <summary>もう作った枠（作りには行かない）。</summary>
    internal IReadOnlyList<ComikeSlot> MadeSlots => slots ?? [];

    ComikeSlot? face;

    /// <summary>一覧と、地図の右の一覧の行に出す絵の枠（画面に出て初めて作る）。</summary>
    public ComikeSlot? Face => face ??= SlotOf(pickFace?.Invoke(this) ?? ComikePictureKind.Menu);

    /// <summary>絵を入れた・消した・一覧を読み直した：行に出す絵を選び直す。</summary>
    internal void RefreshFace()
    {
        if (face is null || pickFace?.Invoke(this) is not { } kind || kind == face.Kind)
            return;
        face = SlotOf(kind);
        OnPropertyChanged(nameof(Face));
    }

    // ───────────── 探す ─────────────

    string? searchKey;

    /// <summary>探す言葉（<see cref="KeyOf"/> をかけたもの。空白で区切ったすべて）が、名前・作者・場所・ジャンル・原作にあるか。</summary>
    public bool Matches(IReadOnlyList<string> words)
    {
        if (words.Count == 0)
            return true;
        searchKey ??= KeyOf(Circle);
        return Matches(searchKey, words);
    }

    /// <summary>一覧に出していないサークルが合うか（裏で数えるとき。<see cref="Matches(IReadOnlyList{string})"/> と同じ決まり）。</summary>
    internal static bool Matches(ComikeCircle circle, IReadOnlyList<string> words) => Matches(KeyOf(circle), words);

    static bool Matches(string key, IReadOnlyList<string> words) => words.All(w => key.Contains(w, StringComparison.Ordinal));

    static string KeyOf(ComikeCircle circle) => KeyOf(string.Join("\n", [circle.Name, circle.Author, circle.Place, circle.Genre, circle.X ?? "", .. circle.Originals]));

    /// <summary>比べる形（全角・半角と大文字・小文字の違いを見ない）。</summary>
    public static string KeyOf(string text) => Core.Catalog.UnicodeForm.Nfkc(text).ToLowerInvariant();

    public static IReadOnlyList<string> WordsOf(string query) => KeyOf(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>サークルの絵の枠 1 つ。入れた絵がなければ、通販の表紙（新刊）か作品の絵（サンプル。それもなければ、作者の手元の作品）で代わりをする。</summary>
public sealed partial class ComikeSlot(ComikeEntry entry, ComikePictureKind kind, Action<ComikeSlot>? load) : ObservableObject
{
    public ComikeEntry Entry { get; } = entry;
    public ComikePictureKind Kind { get; } = kind;
    public string Label { get; } = ComikeFiles.NameOf(kind);

    bool asked;
    ImageSource? image;

    /// <summary>枠の絵（何枚もあれば最初のもの）。画面に出て初めて読みに行く。</summary>
    public ImageSource? Image
    {
        get
        {
            if (!asked)
            {
                asked = true;
                load?.Invoke(this);
            }
            return image;
        }
    }

    /// <summary>絵を持っているか（読みには行かない）。</summary>
    internal bool HasImage => image is not null;

    /// <summary>読み直すたびに増える（前に頼んだ絵が、あとから届いても出さない）。</summary>
    internal int Version { get; private set; }

    /// <summary>入れた絵の枚数（0 なら、代わりの絵か、空）。</summary>
    public int Count { get; private set; }

    /// <summary>代わりに出している作品（入れた絵があれば null）。</summary>
    public ComikeWork? Work { get; private set; }

    /// <summary>代わりに出している、作者の手元の作品。</summary>
    public WorkSummary? Own { get; private set; }

    /// <summary>右下の札：「3 枚」か、代わりの絵なら「通販」「作品」「手元」。</summary>
    public string Badge => Own is not null ? "手元" : Work is { } work ? Comike.IsShop(work.Site) ? "通販" : "作品" : Count > 1 ? $"{Count} 枚" : "";
    public Visibility BadgeVisibility => image is not null && Badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => image is null ? Visibility.Visible : Visibility.Collapsed;

    public string Hint => image is null ? $"{Label}を入れる"
        : Own is { } own ? $"{Label}はまだ入れていません。代わりに、手元の「{own.Title}」の絵を出しています（押すと開く・右クリックで{Label}を入れる）"
        : Work is { } work ? $"{Label}はまだ入れていません。代わりに {Comike.SiteName(work.Site)} の絵を出しています（押すとそのページ・右クリックで{Label}を入れる）"
        : $"{Label}を大きく見る（右クリックで、足す・消すなど）";

    /// <summary>ぼかす強さ（R-18 の絵だけ。0 ならぼかさない）。</summary>
    public double BlurRadius { get; private set; }

    public bool IsBlurred => BlurRadius > 0;

    internal void Set(ImageSource? value, int count, ComikeWork? work, double blur, WorkSummary? own = null)
    {
        (image, Count, Work, Own, BlurRadius) = (value, count, work, own, blur);
        asked = true;
        OnPropertyChanged(string.Empty);
    }

    internal void SetBlur(double blur)
    {
        BlurRadius = blur;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>読むのを取りやめたので、次に画面に出たときにもう一度読みに行く。</summary>
    internal void AskAgain() => asked = false;

    /// <summary>もう一度読みに行く（絵を入れた・画面を離れて絵を手放した）。</summary>
    internal void Forget()
    {
        Version++;
        (asked, image, Count, Work, Own, BlurRadius) = (false, null, 0, null, null, 0);
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>詳しい欄の作品 1 つ（サムネイル。押すとそのページ）。</summary>
public sealed partial class ComikeWorkTile(ComikeWork work, double blur, Action<ComikeWorkTile>? loadImage = null) : ObservableObject
{
    public ComikeWork Work { get; } = work;
    public string Site { get; } = Comike.SiteName(work.Site);
    public string Hint => $"{Site}{(Work.Adult ? "（R-18）" : "")}\n{Work.Url}";
    public double BlurRadius { get; } = work.Adult ? blur : 0;
    public bool IsBlurred => BlurRadius > 0;

    bool asked;
    ImageSource? image;

    public ImageSource? Image
    {
        get
        {
            if (!asked)
            {
                asked = true;
                loadImage?.Invoke(this);
            }
            return image;
        }
        set => SetProperty(ref image, value);
    }
}

/// <summary>詳しい欄の、作者の手元の作品 1 つ（押すと開く）。</summary>
internal sealed partial class ComikeOwnTile(WorkSummary work, double blur, Action<ComikeOwnTile>? loadImage = null) : ObservableObject
{
    public WorkSummary Work { get; } = work;
    public string Title => Work.Title;
    public string Hint => Work.Title;
    public double BlurRadius { get; } = blur;
    public bool IsBlurred => BlurRadius > 0;

    bool asked;
    ImageSource? image;

    public ImageSource? Image
    {
        get
        {
            if (!asked)
            {
                asked = true;
                loadImage?.Invoke(this);
            }
            return image;
        }
        set => SetProperty(ref image, value);
    }
}
