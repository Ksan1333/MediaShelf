namespace MediaShelf.Collecting;

/// <summary>新着レビューの表示区分（設計書§2）。</summary>
public enum ReviewFilter
{
    /// <summary>まだ確定していない候補。</summary>
    Unreviewed,
    /// <summary>確定済み（見送り・保存対象の両方）。</summary>
    Reviewed,
    /// <summary>確認済みで、保存も保存予定もないもの。</summary>
    Unsaved,
    /// <summary>保存対象にしたが、自動保存の経路がないため手動保存を待っているもの。</summary>
    ManualPending,
}

public enum SortKey { Newest, MostViewed, TopRated, Longest, Pages, Title, Random, OriginalRank }

public enum JobState { Queued, Running, Manual, Failed }

public sealed class Item
{
    public required string Source { get; init; }
    public required string ExternalId { get; init; }
    public string? Url { get; init; }
    public string? Title { get; init; }
    /// <summary>サイトに追加された日時。時差の根拠があるときだけ値を持つ。</summary>
    public DateTimeOffset? AddedAt { get; init; }
    /// <summary>時差が分からず変換しなかった元の日時文字列。</summary>
    public string? AddedAtRaw { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    /// <summary>アプリが初めて知った日時。</summary>
    public DateTimeOffset DiscoveredAt { get; init; }
    public long? Views { get; init; }
    public double? Rating { get; init; }
    public int? DurationSeconds { get; init; }
    public int? Pages { get; init; }
    /// <summary>取り込み時点の公式順位。</summary>
    public int? OriginalRank { get; init; }
    public string? RankContext { get; init; }
    public DateTimeOffset? ReviewedAt { get; init; }
    public JobState? Job { get; init; }
    public bool Saved { get; init; }
}

/// <summary>手入力・CSV・ブラウザから取り込む候補 1 件。</summary>
public sealed class CandidateInput
{
    public required string Source { get; init; }
    public required string ExternalId { get; init; }
    public string? Url { get; init; }
    public string? Title { get; init; }
    public DateTimeOffset? AddedAt { get; init; }
    public string? AddedAtRaw { get; init; }
    public long? Views { get; init; }
    public double? Rating { get; init; }
    public int? DurationSeconds { get; init; }
    public int? Pages { get; init; }
    public int? OriginalRank { get; init; }
}

public sealed record InputError(int Line, string Message)
{
    public override string ToString() => Line > 0 ? $"{Line}行目：{Message}" : Message;
}

public sealed record ParseResult(IReadOnlyList<CandidateInput> Items, IReadOnlyList<InputError> Errors);

public sealed record ImportResult(int Added, int Updated);

public sealed record ReviewQuery(string Source, ReviewFilter Filter, SortKey Sort, int PageSize = 24)
{
    public int Page { get; init; }
    public int Seed { get; init; }
    /// <summary>日本時間の対象日。null なら日付で絞り込まない。</summary>
    public DateOnly? Day { get; init; }
    /// <summary>true ならサイト追加日時が不明な作品だけを表示する。</summary>
    public bool UnknownDateOnly { get; init; }
}

public sealed record ReviewBatch(long Id, IReadOnlyList<Item> Items, int TotalMatching, int UnknownDateCount)
{
    public static readonly ReviewBatch Empty = new(0, [], 0, 0);
}

public sealed record ConfirmResult(int Reviewed, int Queued, int Manual, int AlreadyQueuedOrSaved);

/// <param name="DurationSec">動画の長さ（秒）。分からなければ null（2026-11-15）。</param>
public sealed record PlaylistEntry(string VideoId, string Title, int? Position, string Status, int? DurationSec = null)
{
    public bool IsAvailable => Status is "public" or "unlisted";
}

public sealed record PlaylistInfo(
    string Id, string Input, int Position, int? InitialCount, DateTimeOffset? LastSuccessAt,
    int? LastNewCount, int? LastSavableCount, string? LastError, DateTimeOffset? LastAttemptAt);

public sealed record YouTubeCandidate(string VideoId, string? Title, string Status, IReadOnlyList<string> Playlists, int? DurationSec = null)
{
    public bool IsAvailable => Status is "public" or "unlisted";

    /// <summary>サムネイルの右下に出す長さ（1:23・12:34・1:02:03）。分からなければ空。</summary>
    public static string FormatDuration(int? seconds) => seconds is not > 0 ? ""
        : TimeSpan.FromSeconds(seconds.Value) is var t && t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
}

public sealed record ItemState(bool Reviewed, bool Saved, JobState? Job);

public static class SettingKeys
{
    /// <summary>作者の一覧の並べ方（CreatorSort の名前）。</summary>
    public const string CreatorSort = "creator_sort";
    /// <summary>作者の一覧の絞り込み（CreatorReviewFilter の名前）。</summary>
    public const string CreatorReview = "creator_review";
    /// <summary>共通の保存先。</summary>
    public const string SaveFolder = "save_folder";
    /// <summary>true なら保存のたびに保存先を選ぶ。</summary>
    public const string AskSavePath = "ask_save_path";
    /// <summary>true なら、hitomi.la・nhentai の作品と Pawchive の投稿を 1 つの PDF にまとめて保存する（既定はしない。2026-12-16）。</summary>
    public const string SaveAsPdf = "save_as_pdf";
    /// <summary>提供元ごとの保存先（空なら共通の保存先）。</summary>
    public static string SaveFolderFor(string source) => "save_folder_" + source;
    /// <summary>
    /// 提供元ごとの入れるメディア（メディアの ID。<see cref="AutoMedia"/> なら MediaShelf が選ぶ。2026-12-17 ユーザー希望「保存先のフォルダ指定も
    /// こちらで一切考慮せずやりたい。ただ例外的に指定することもできる」）。場所を指定した <see cref="SaveFolderFor"/> があれば、そちらが先。
    /// </summary>
    public static string SaveMediaFor(string source) => "save_media_" + source;
    /// <summary>入れるメディアを MediaShelf に任せる印。</summary>
    public const string AutoMedia = "auto";
    /// <summary>メディアのフォルダーと同じ場所を指定していた保存先を、入れるメディアに読み替えた印（1 回だけ）。</summary>
    public const string SaveMediaMigrated = "save_media_migrated";
    public const string YtDlpPath = "ytdlp_path";
    public const string FfmpegPath = "ffmpeg_path";
    public const string ArchivePath = "archive_path";
    /// <summary>YouTube を保存するときのファイル名（yt-dlp の出力テンプレート）。</summary>
    public const string YouTubeTemplate = "youtube_filename_template";
    /// <summary>YouTube で同じ名前のファイルがあるとき："number" なら番号を付けて保存、それ以外（既定）はダウンロードしない。</summary>
    public const string YouTubeOnExisting = "youtube_on_existing";
    /// <summary>YouTube の cookie の読み込み元：ブラウザ名（firefox など）か "file"。空なら使わない。</summary>
    public const string YouTubeCookies = "youtube_cookies";
    /// <summary>YouTube の cookies.txt（Netscape 形式）の場所。</summary>
    public const string YouTubeCookiesFile = "youtube_cookies_file";
    /// <summary>YouTube で日本語の音声トラック（吹き替え・副音声）があればそれを使う。"false" 以外（既定）はオン。</summary>
    public const string YouTubeJapaneseAudio = "youtube_japanese_audio";
    /// <summary>一時停止中の提供元（カンマ区切り）。</summary>
    public const string PausedSources = "paused_sources";
    /// <summary>自動で一時停止した理由・時刻・自動で再開する時刻（JSON。提供元ごと）。</summary>
    public const string PauseReasons = "pause_reasons";
    public const string LegacyMigrated = "legacy_migrated";
    /// <summary>YouTube 画面の再生リスト入力欄の内容（入力したそのままを保存）。</summary>
    public const string PlaylistInput = "playlist_input";
    /// <summary>サイトを巡る順（提供元のカンマ区切り。2026-12-16）。</summary>
    public const string RouteOrder = "route_order";
    /// <summary>見終わったサイトと、その時刻（「提供元=UNIX 秒」のカンマ区切り）。</summary>
    public const string RouteDone = "route_done";
    /// <summary>サイトの一覧で、もう見た作品を隠すか。"false" 以外（既定）は隠す。</summary>
    public const string HideSeen = "hide_seen";
    /// <summary>作品を隠せないサイトの一覧で、もう見た作品を薄くするか。"false" 以外（既定）は薄くする。</summary>
    public const string DimSeen = "dim_seen";
    /// <summary>作品を並べずに、サイトのページをそのまま見せるサイト（提供元のカンマ区切り。2026-12-17）。</summary>
    public const string PlainSites = "plain_sites";
    /// <summary>アプリの中のブラウザーで使う Chrome の拡張機能（JSON。<see cref="UsedExtension"/>）。</summary>
    public const string Extensions = "browser_extensions";
    /// <summary>この前ブラウザーを始めたときに、拡張機能を使える形にしていたか（"true"）。</summary>
    public const string ExtensionsWereOn = "browser_extensions_on";
    /// <summary>X の投稿をまとめて集めると、制限されることがあると伝えたか（"true"）。</summary>
    public const string CollectXAgreed = "collect_x_agreed";
    /// <summary>Misskey だと分かったサーバー（「,」区切り。<see cref="Store.KnowMisskey(string)"/>）。</summary>
    public const string MisskeyHosts = "misskey_hosts";
    /// <summary>「いつもこの条件で開く」で決めた、サイトの最初のページ（提供元ごと。2026-12-30）。</summary>
    public static string SiteHome(string source) => "site_home_" + source;
    /// <summary>hitomi.la の絞り込みで、最後に選んだ言語（なければ日本語）。作品のページから作者の作品を全部保存するときに使う。</summary>
    public const string HitomiLanguage = "hitomi_language";
    /// <summary>そのサイトの絞り込みで、最後に選んだ言語（なければ日本語）。nhentai は作者のページに言語の分け方がないので、「全部保存」はいつもこの言語。</summary>
    public static string LanguageOf(string source) => source == Sources.Nhentai ? "nhentai_language" : HitomiLanguage;
    /// <summary>ダウンロードの画面の絵の大きさ（large・medium〈既定〉・small。2026-12-16）。</summary>
    public const string ArrivalSize = "arrival_size";

    /// <summary>サイトの右のダウンロードの欄を出しているか（"1"）と、その幅。</summary>
    public const string ArrivalPanel = "arrival_panel", ArrivalPanelWidth = "arrival_panel_width";
    /// <summary>作者別のカードの大きさ（large・medium〈既定〉・small。2026-12-16）。</summary>
    public const string CreatorCardSize = "creator_card_size";
    /// <summary>新着の整理でよく消す作者の作品を、保存しないか。"false" 以外（既定）は保存しない。</summary>
    public const string StopOftenDeleted = "stop_often_deleted";
    /// <summary>これまでの整理を、操作の記録から数えた印（1 度だけ数える）。</summary>
    public const string PastSortingCounted = "past_sorting_counted";
    /// <summary>「何度も保存しているのに、まだ登録していない」の知らせを閉じたときに出ていた人（作者のキーを改行で区切る）。新しい人が増えたら、また知らせる。</summary>
    public const string CreatorFoundClosed = "creator_found_closed";
}

/// <summary>完了したダウンロードの履歴 1 件。</summary>
public sealed record DownloadLogEntry(long Id, string Source, string? ExternalId, string? Title, string? Url, string? Path, DateTimeOffset CompletedAt);

/// <summary>届いたもの 1 件（履歴と、分かっていれば動画の長さ・ページ数）。ダウンロードの画面に日ごとに並べる（2026-12-16）。</summary>
public sealed record Arrival(DownloadLogEntry Log, int? DurationSeconds, int? Pages);

/// <summary>取得できなかった作品 1 件（権利者のブロックなど。完了扱いにして別に管理する）。</summary>
public sealed record UnavailableEntry(string Source, string ExternalId, string? Title, string? Url, string? Folder, string Error, DateTimeOffset FailedAt);

/// <summary>保存待ちの作品 1 件（再起動後に続きから処理する）。</summary>
/// <param name="Error">エラーで止まった作品なら、その理由（2026-11-14: 再起動してもエラーの作品を一覧に残す）。保存待ちなら null。</param>
/// <param name="Options">保存のしかた（<see cref="DownloadOptions"/>）。再起動しても保つ。</param>
public sealed record QueuedDownload(string Source, string ExternalId, string Url, string? Title, string? Folder = null,
    string? Error = null, DateTimeOffset? FailedAt = null, DownloadOptions Options = DownloadOptions.None);

/// <summary>保存のしかた（2026-11-15）。</summary>
[Flags]
public enum DownloadOptions
{
    None = 0,
    /// <summary>保存済みの作品をもう一度ダウンロードする（ほかのサイトでは、手元のものを残して別のファイルにする。YouTube：保存履歴で飛ばさず、同じ名前の前のファイルはごみ箱へ移して置き換える）。</summary>
    Redownload = 1,
    /// <summary>YouTube の音声だけを、YouTube が出している最高音質のまま（再エンコードせずに）保存する。</summary>
    AudioOnly = 2,
    /// <summary>整理でよく消す作者の作品でも、止めずに保存する（止めたあとで、それでも保存すると決めたもの）。</summary>
    EvenIfStopped = 4,
}

/// <summary>再生リストの表示用の情報（YouTube Data API playlists.list）。</summary>
public sealed record PlaylistMeta(string Id, string? Title, string? Channel, string? Thumbnail, int? ItemCount);
