using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MediaShelf.Remote.Shelf;

/// <summary>行きたさ（△ 余裕があれば・○ 行きたい・◎ 本命）。None はお気に入りでない・お気に入りから外す。Extra は、お気に入りに入れていなかったのに買った（＋）。</summary>
public enum ComikeMark { None = 0, Maybe = 1, Want = 2, Must = 3, Extra = 4 }

/// <summary>PC に入れた絵の種類（サークルカットのほか）。</summary>
public enum ComikeShotKind { Menu, New, Sample }

/// <summary>開催日。日付が分からない回は null。</summary>
public sealed record ComikeBoardDay(int Day, DateOnly? Date);

/// <summary>ホール（配置図 1 枚ぶん）。</summary>
/// <param name="HasMap">配置図がある（企業ブースにはない）。</param>
public sealed record ComikeBoardHall(string Id, string Name, bool HasMap = true);

/// <summary>サークルのページ（公式カタログ・pixiv・X など）。</summary>
public sealed record ComikeBoardLink(string Site, string Name, string Url);

/// <summary>サークルの作品・商品 1 つ。</summary>
/// <param name="Saved">絵を PC がもう持っているか（false なら、端末が見るときに PC が取りに行く）。</param>
public sealed record ComikeBoardWork(string Site, string SiteName, string Url, bool Adult, bool Saved)
{
    public string Key => KeyOf(Url);

    /// <summary>通販のページ（新刊の絵がまだないとき、代わりに出す）。</summary>
    public bool Shop { get; init; }

    /// <summary>絵を頼むときの名前（作品の URL から決まる）。並びの番号だと、PC の一覧が新しくなったとき、端末に残した絵が別の作品のものになる。</summary>
    public static string KeyOf(string url) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..10];
}

/// <summary>同じ人の、ほかの日・ほかの場所。</summary>
public sealed record ComikeBoardPlace(long Id, int Day, string Place);

/// <summary>サークル 1 つ（お気に入り・作者別の人と、1 つだけ聞かれたとき）。</summary>
public sealed record ComikeBoardCircle(long Id, int Day, string Hall, string Place, string Name, string Author, string Genre)
{
    public bool Adult { get; init; }
    public string? X { get; init; }
    public IReadOnlyList<string> Originals { get; init; } = [];
    public IReadOnlyList<ComikeBoardLink> Links { get; init; } = [];
    public IReadOnlyList<ComikeBoardWork> Works { get; init; } = [];
    /// <summary>お品書き・新刊のお知らせの投稿。</summary>
    public IReadOnlyList<string> Menus { get; init; } = [];
    /// <summary>PC に入れたお品書きの画像（「番号-版」）。</summary>
    public IReadOnlyList<string> Shots { get; init; } = [];
    /// <summary>PC に入れた新刊の画像（「番号-版」）。</summary>
    public IReadOnlyList<string> News { get; init; } = [];
    /// <summary>前に「サンプル」として入れた画像。置き場所が別で、番号が新刊と重なるので分けて渡し、端末の画面で新刊に続ける。</summary>
    public IReadOnlyList<string> Samples { get; init; } = [];
    /// <summary>保存したサークルカットの版（なければ null）。変わったら端末も読み直す。</summary>
    public string? Cut { get; init; }
    public ComikeMark Mark { get; init; }
    public string? Memo { get; init; }
    /// <summary>買えた・買えなかった（出した金額・委託の有無）の行と、前の版で書いた買うもの（書き方は PC の ComikeResult と同じ）。</summary>
    public string? Buys { get; init; }
    /// <summary>「回った」を押した日時（まだなら null）。</summary>
    public DateTimeOffset? Visited { get; init; }
    /// <summary>作者別に登録してある作者の名前（いなければ null）。</summary>
    public string? Creator { get; init; }
    /// <summary>その作者の、作者別の中のキー（作者別のページを開くのに使う。いなければ null）。</summary>
    public string? CreatorKey { get; init; }
    /// <summary>作者のアイコン（「作者の番号-版」。作者別に登録していて、PC がアイコンを持っているとき）。</summary>
    public string? Face { get; init; }
    /// <summary>同じ人の、ほかの日・ほかの場所（一覧では日ごとに別のサークルなので、片方だけを入れていることがある）。</summary>
    public IReadOnlyList<ComikeBoardPlace> Others { get; init; } = [];
}

/// <summary>すべてのサークルの一覧の 1 行（約 3 万行。作品とリンクは、開いたときに 1 つずつ聞く）。</summary>
public sealed record ComikeBoardRow(long Id, int Day, string Hall, string Place, string Name, string Author, string Genre, bool Adult, string? X, IReadOnlyList<string> Originals);

/// <summary>会場の地図の絵 1 枚（ホールの間の通り方など）。</summary>
/// <param name="Shot">「番号-版」。</param>
/// <param name="Url">元の投稿（自分で選んだ画像なら null）。</param>
/// <param name="At">投稿した日時か、入れた日時。</param>
public sealed record ComikeBoardVenue(string Shot, string? Url, DateTimeOffset At);

/// <summary>1 回分：お気に入りと作者別の人（並びは 日 → ホール → 場所）。</summary>
/// <param name="AllCount">すべてのサークルの数（PC が一覧を取っていなければ 0）。</param>
/// <param name="DataVersion">すべてのサークルの一覧と配置図の版（取り直すと変わる。なければ null）。</param>
/// <param name="Blur">R-18 の絵をぼかす（PC の設定の「ぼかし」）。</param>
public sealed record ComikeBoard(string Event, IReadOnlyList<ComikeBoardDay> Days, IReadOnlyList<ComikeBoardHall> Halls,
    IReadOnlyList<ComikeBoardCircle> Circles, int AllCount, string? DataVersion, bool Blur)
{
    /// <summary>画面に出す名前（「例大祭 24」）。</summary>
    public string Title { get; init; } = Event;
    /// <summary>ジャンルか原作の書いてあるサークルがいる（ジャンルの一覧を出せる）。</summary>
    public bool HasGenres { get; init; }
    /// <summary>回る順の決め方（名前と中身の決まりは PC の ComikePlan）。</summary>
    public IReadOnlyDictionary<string, string> Plan { get; init; } = new Dictionary<string, string>();
    /// <summary>会場の地図の絵（入れた順）。</summary>
    public IReadOnlyList<ComikeBoardVenue> Venue { get; init; } = [];
}

/// <summary>選べる催し 1 つ。</summary>
public sealed record ComikeBoardEvent(string Id, string Title, string Days)
{
    /// <summary>買えなかったままの（まだ手に入れていない）サークルの数。</summary>
    public int Missing { get; init; }
    /// <summary>端末で選んでいないときに、はじめに見せる回（なければ、並びの先頭）。</summary>
    public bool IsFirst { get; init; }
}

/// <summary>端末で変えたこと。変えていないものは null。</summary>
/// <param name="Memo">新しいメモ（空文字で消す）。</param>
/// <param name="SeenMemo">お気に入りから外すとき、端末が見ていたメモ。PC のメモが違えば外さない（あとから書いたメモを消さない）。</param>
public sealed record ComikeChange(ComikeMark? Mark, string? Memo, string? SeenMemo)
{
    /// <summary>新しい買うもの（空文字で消す）。</summary>
    public string? Buys { get; init; }
    /// <summary>お気に入りから外すとき、端末が見ていた買うもの（<paramref name="SeenMemo"/> と同じ使い方）。</summary>
    public string? SeenBuys { get; init; }
    public bool? Visited { get; init; }
    /// <summary>端末で「回った」を押した日時（つながらない間に押した分が、あとから届くため）。</summary>
    public DateTimeOffset? VisitedAt { get; init; }
    /// <summary>このサークルに登録する X・pixiv の URL（空白区切り。アカウントは X・pixiv として、投稿と作品は告知のページとして覚える）。</summary>
    public string? Links { get; init; }
}

/// <summary>
/// PC の即売会の画面（2026-12-16 ユーザー希望「MediaShelfGOでもコミケモードを使いたい」）。MediaShelf 本体が collect.db と
/// collect\comike のファイルで実装して差し込む。スマホで付けた印とメモは、PC のコミケモードと同じ所に入る。
/// </summary>
public interface IComike
{
    /// <summary>見られる回（これから開かれるものを近い順に、そのあとに終わったもの）。PC にまだ何もなければ空。</summary>
    IReadOnlyList<ComikeBoardEvent> Events();

    ComikeBoard Board(string eventId);

    /// <summary>すべてのサークル（並びは 日 → ホール → 場所）。</summary>
    IReadOnlyList<ComikeBoardRow> Rows(string eventId);

    /// <summary>
    /// ホールの配置図（なければ null）。view [x, y, 幅, 高さ]・desk 机の奥行き・desks [[x, y, 幅, 高さ, ブロック, 番号, 上下に並ぶ, b が先, 壁, 置かない日]]・
    /// labels [[x, y, 大きさ, 文字]]・buildings と structures [[[x, y], …], …]・lines [[太さ, [[x, y], …]]]・toilets [[x, y]]。
    /// </summary>
    JsonObject? Map(string eventId, string hall);

    ComikeBoardCircle? Circle(string eventId, long circleId);

    /// <summary>保存したサークルカットのファイル（なければ null）。</summary>
    string? CutFile(string eventId, long circleId);

    /// <summary>作者のアイコンのファイル（作者別と同じもの。なければ null）。</summary>
    string? FaceFile(long creatorId);

    /// <summary>お品書き・新刊・前の「サンプル」の画像のファイル（なければ null）。</summary>
    string? ShotFile(string eventId, long circleId, ComikeShotKind kind, int number);

    /// <summary>会場の地図の絵のファイル（なければ null）。</summary>
    string? VenueFile(string eventId, int number);

    /// <summary>作品（<see cref="ComikeBoardWork.Key"/>）の絵のファイル。PC がまだ持っていなければ、そのサイトから 1 枚取ってから返す。取れなければ null。</summary>
    Task<string?> WorkImageAsync(string eventId, long circleId, string key, CancellationToken ct);

    /// <summary>印・メモを変え、変えたあとのサークルを返す。知らないサークルなら null。</summary>
    ComikeBoardCircle? Save(string eventId, long circleId, ComikeChange change);

    /// <summary>
    /// 端末で選んだ絵を入れ（<paramref name="kind"/> が null ならサークルカット）、入れたあとのサークルを返す。お気に入りでなければ ○ にする。
    /// 知らないサークルなら null、画像として読めなければ <see cref="InvalidDataException"/>。
    /// </summary>
    /// <param name="key">端末が絵ごとに付けた名前。返事が届かずに送り直した分を、2 枚にしない。</param>
    ComikeBoardCircle? AddPicture(string eventId, long circleId, ComikeShotKind? kind, string key, byte[] image);

    /// <summary>回る順の決め方を 1 つ書き（空なら消す）、書いたあとの全部を返す。使えない名前や中身なら null。</summary>
    IReadOnlyDictionary<string, string>? SavePlan(string eventId, string key, string value);
}
