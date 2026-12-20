namespace MediaShelf.Remote.Shelf;

/// <summary>
/// 外の端末に見せる 1 冊（漫画の作品、または「巻ごとの書庫をまとめた書庫」の中の 1 巻）。
/// 巻の ID は「作品 ID:巻の番号」（設計書 4.2）。ID は端末の保存済み・続きからに結びつくので、変えない。
/// </summary>
/// <param name="Folder">置いてあるフォルダー（シリーズにまとめる条件に使う。設計書 5.1）。</param>
/// <param name="Version">中身が変わると変わる値（ページ・表紙を覚えておく鍵。ファイルのサイズと更新日時など）。</param>
public sealed record ShelfWork(
    string Id,
    string Title,
    string? Author,
    IReadOnlyList<string> Tags,
    string? Folder,
    int Pages,
    bool Rtl,
    DateTimeOffset AddedAt,
    string Version);

/// <summary>続きから。UpdatedAt は PC の時計に直した時刻。</summary>
public sealed record ShelfProgress(int Page, bool Finished, DateTimeOffset UpdatedAt);

/// <summary>シリーズの手直し（設計書 5.1 の「手で直す」。library.db の v40 の表に置く）。</summary>
/// <param name="SeriesId">手で作ったシリーズの ID（名前を変えても変えない）。null ならシリーズを決めない。</param>
/// <param name="Excluded">シリーズから外す（1 冊として出す）。</param>
public sealed record SeriesOverride(string WorkId, string? SeriesId, string? SeriesTitle, double? Volume, bool Excluded);

/// <summary>
/// 巻ごとの書庫をまとめた書庫（ADR 0010・0012）の中の 1 巻。First は書庫の全体での最初のページ、Count はページ数。
/// 2026-12-02 ユーザー「読む時に巻数でわけてほしい」：スマホのビューアは、PC のビューアと同じく 1 巻ずつ読む（続きから・しおりの番号は全体のまま）。
/// </summary>
public sealed record ShelfBookVolume(string Label, int First, int Count);

/// <summary>
/// PC のサイドバーの「メディア別」の 1 つ（2026-12-17）。Kind は開き方（manga・video・audio・image・game…）、
/// Folders は対象フォルダー（<see cref="ShelfWork.Folder"/> と同じ「ルートの番号/相対パス」）。
/// </summary>
public sealed record ShelfMedia(string Id, string Name, string Kind, IReadOnlyList<string> Folders);

/// <summary>「○年前の今日」の 1 枚（動画のこともある）。</summary>
/// <param name="TakenAt">撮った日時（撮った所の時計のまま）。</param>
/// <param name="Path">実際の場所。端末には送らない（仮の公開フォルダーの番号に替える）。</param>
public sealed record ShelfMemory(string Id, string Title, bool IsVideo, DateTime TakenAt, DateTimeOffset AddedAt, string Path, long Size, string Version);

/// <summary>ギャラリーのいちばん上の帯。Title は「1年前・3年前の今日」。</summary>
public sealed record ShelfMemories(string Title, IReadOnlyList<ShelfMemory> Items);

/// <summary>
/// MediaShelf の棚（library.db とファイル）を読むもの。MediaShelf.Server が MediaShelf.Data・Reading で実装して差し込む。
/// 外の端末に見せない作品（隠したメディア・年齢区分。設計書 9.3）は、ここで出さない。
/// シリーズのまとめ・並べ替え・JSON・続きからのそろえ方・保存の目録は MediaShelf.Remote が受け持つ。
/// </summary>
public interface IShelf
{
    /// <summary>棚が変わるたびに変わる値（一覧の ETag と、シリーズのまとめを覚えておく鍵）。</summary>
    string Revision { get; }

    /// <summary>PC のメディア別の並び（隠したメディアは入れない）。公開フォルダーに登録していなくても出す（2026-12-17）。</summary>
    IReadOnlyList<ShelfMedia> Media() => [];

    /// <summary>メディアのカードの絵（いちばん新しい作品のサムネイル）。なければ null。</summary>
    Task<byte[]?> MediaCoverAsync(string mediaId, CancellationToken ct) => Task.FromResult<byte[]?>(null);

    /// <summary>「○年前の今日」の写真。なければ（PC で「写真の流れ」を切っていても）null。</summary>
    ShelfMemories? Memories() => null;

    /// <summary><see cref="Memories"/> に出しているものの小さな絵。出していなければ null。</summary>
    byte[]? MemoryCover(string workId) => null;

    /// <summary>外の端末に見せる作品（漫画）。</summary>
    IReadOnlyList<ShelfWork> Works();

    IReadOnlyDictionary<string, ShelfProgress> AllProgress();
    void SaveProgress(string workId, ShelfProgress progress);

    IReadOnlyList<int> Bookmarks(string workId);
    void SetBookmark(string workId, int page, bool on);

    /// <summary>ページの名前（数が Pages）。</summary>
    IReadOnlyList<string> PageNames(string workId);

    /// <summary>ページごとの大きさ（バイト。分からなければ 0）。保存の目録の見積もりに使う。</summary>
    IReadOnlyList<long> PageSizes(string workId);

    /// <summary>見開きにしないページ（表紙など。MediaShelf の SpreadLayout）。</summary>
    IReadOnlyList<int> SinglePages(string workId);

    /// <summary>1 ページの画像（元のまま。PDF は描いた画像）。なければ null。</summary>
    Task<byte[]?> PageAsync(string workId, int index, CancellationToken ct);

    /// <summary>表紙（MediaShelf のサムネイル。なければ 1 ページ目）。</summary>
    Task<byte[]?> CoverAsync(string workId, CancellationToken ct);

    IReadOnlyList<SeriesOverride> SeriesOverrides();
    void SaveSeriesOverride(SeriesOverride o);

    /// <summary>
    /// 作品の Folder の頭（「ルートの番号/」の番号）に付ける名前（2026-11-30。Pocket の本で「どのフォルダーを読むか」を選ぶ一覧に出す）。
    /// 分からなければ番号のまま。
    /// </summary>
    string RootName(string rootId) => rootId;

    /// <summary>巻ごとの書庫をまとめた書庫なら、中の巻（2 巻以上のときだけ。ふつうの本は空）。</summary>
    IReadOnlyList<ShelfBookVolume> BookVolumes(string workId) => [];
}
