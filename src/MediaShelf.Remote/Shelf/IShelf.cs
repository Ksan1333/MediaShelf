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

/// <summary>
/// MediaShelf の棚（library.db とファイル）を読むもの。MediaShelf.Server が MediaShelf.Data・Reading で実装して差し込む。
/// 外の端末に見せない作品（隠したメディア・年齢区分。設計書 9.3）は、ここで出さない。
/// シリーズのまとめ・並べ替え・JSON・続きからのそろえ方・保存の目録は MediaShelf.Remote が受け持つ。
/// </summary>
public interface IShelf
{
    /// <summary>棚が変わるたびに変わる値（一覧の ETag と、シリーズのまとめを覚えておく鍵）。</summary>
    string Revision { get; }

    /// <summary>スマホから作品を変えたあと: 次に聞かれたら、間を空けずに読み直す（変えたものが一覧に残らないように）。</summary>
    void Refresh() { }

    /// <summary>PC のメディア別の並び（隠したメディアは入れない）。公開フォルダーに登録していなくても出す（2026-12-17）。</summary>
    IReadOnlyList<ShelfMedia> Media() => [];

    /// <summary>メディアのカードの絵（いちばん新しい作品のサムネイル）。なければ null。</summary>
    Task<byte[]?> MediaCoverAsync(string mediaId, CancellationToken ct) => Task.FromResult<byte[]?>(null);

    /// <summary>外の端末に見せる作品（漫画）。</summary>
    IReadOnlyList<ShelfWork> Works();

    IReadOnlyDictionary<string, ShelfProgress> AllProgress();
    void SaveProgress(string workId, ShelfProgress progress);

    /// <summary>作品の中のファイル（path は作品の場所から。作品が 1 つのファイルなら空）のフルパス。端末に見せない作品・ないファイルなら null。</summary>
    string? FileOfWork(string workId, string path) => null;

    /// <summary>動画・音声のファイルの続きから。作品になっていない・そのファイルの記録がなければ null。</summary>
    ShelfPlayback? PlaybackOf(string path) => null;

    /// <summary>動画・音声のファイルの続きからを残す（PC の記録のほうが新しければ、そのまま）。finished は最後まで見た。作品になっていなければ false。</summary>
    bool SavePlayback(string path, ShelfPlayback playback, bool finished) => false;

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

    /// <summary>PC で文字に起こした動画・音声の文（2026-12-21 ユーザー「この字幕ごとスマホで見れたら良いな」）。起こしていなければ空。</summary>
    IReadOnlyList<ShelfSpokenLine> Transcript(string path) => [];

    /// <summary>音声のファイルが入っている作品のフォルダー（フォルダーの作品でなければ null）。</summary>
    string? AlbumFolder(string path) => null;

    /// <summary>曲の字幕の元（<see cref="ShelfWords"/>）。</summary>
    string WordsOf(string path) => ShelfWords.None;

    /// <summary>台本を、曲の再生に合わせて送れるようにする（text は script の中身）。</summary>
    ShelfScript? FollowScript(string track, string script, string text) => null;

    /// <summary>曲の終わりまでずっと片側からしか音が出ていなければ、その側（left・right）。</summary>
    string? OnlySide(string path, CancellationToken ct) => null;

    /// <summary>片側だけの音を、両方から出す作品か。</summary>
    bool BothSides(string path) => false;

    /// <summary>両方から出すかを作品ごとに覚える。作品になっていないファイルなら false（覚えない）。</summary>
    bool SetBothSides(string path, bool on) => false;

    /// <summary>フォルダーの下で、起こした文に言葉が全部入った行（most 行まで）。</summary>
    IReadOnlyList<ShelfSpokenHit> FindSpoken(string folder, IReadOnlyList<string> words, int most) => [];
}

/// <summary>台本の行と、その行を読み始める時刻（ミリ秒。合わなかった行は null）。合わせられなければ Starts が null で、わけが Why（no_words: 字幕も文字起こしもない・no_match: 言葉が合わない・other_track: ほかの曲の字幕）。Covered は、曲の言葉のうち台本にあった割合（0〜1。どの台本がいちばん合うかを比べる）。</summary>
public sealed record ShelfScript(IReadOnlyList<string> Lines, IReadOnlyList<int?>? Starts, string? Why = null, double Covered = 0);

/// <summary>動画・音声の続きから（ミリ秒）と、そこまで見た時刻。</summary>
public sealed record ShelfPlayback(long PositionMs, DateTimeOffset UpdatedAt);

/// <summary>起こした文で見つかった所。</summary>
public sealed record ShelfSpokenHit(string Path, int StartMs, string Text);

/// <summary>起こした文の 1 行（ミリ秒）。</summary>
public sealed record ShelfSpokenLine(int StartMs, int EndMs, string Text);

/// <summary>曲の字幕の元。端末は、None と Rough のとき PC に聞き取りを頼める（/api/audio/hear）。</summary>
public static class ShelfWords
{
    /// <summary>なし（字幕のファイルも、聞き取ったものもない）。</summary>
    public const string None = "none";

    /// <summary>曲と同じ名前の字幕のファイル。</summary>
    public const string File = "file";

    /// <summary>聞き取ったもの。</summary>
    public const string Heard = "heard";

    /// <summary>言葉ごとの時刻を残す前に聞き取ったもの（声より早く出ることがある）。</summary>
    public const string Rough = "rough";

    /// <summary>聞き取ったが、言葉がなかった。</summary>
    public const string Silent = "silent";
}
