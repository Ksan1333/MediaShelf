using System.Globalization;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.App.ViewModels;

/// <summary>カード・リストに並ぶ 1 項目（作品またはフォルダー）。リストの列と同じ名前のプロパティを持つ。</summary>
public abstract partial class GalleryItem : ObservableObject
{
    public abstract string Title { get; }

    /// <summary>
    /// ギャラリー・ビュワーに出す名前（2026-11-23 ユーザー希望「ファイル名を勝手にいじるのやめてほしい。拡張子は常につけて」）。
    /// 作品は、名前の読み取りで頭の日付・作者などを除いた Title ではなく、ファイル・フォルダーの名前そのもの（拡張子つき）。ローマ字の名前だけは、日本語の題名があればそれ。
    /// </summary>
    public virtual string DisplayName => Title;
    public abstract string KindLabel { get; }
    public virtual string Author => "";
    public virtual string DateText => "";
    /// <summary>一覧（リスト）の日付の列（2026-11-27。ふだんは DateText）。</summary>
    public virtual string ListDateText => DateText;
    public abstract string SizeText { get; }
    public virtual string StateLabel => "";
    public virtual string Reason => "";
    public virtual bool IsFolder => false;

    /// <summary>フォルダー画面のファイル（PC のファイルそのもの。ライブラリの作品ではない）。</summary>
    public virtual bool IsDiskFile => false;
    public virtual string AgeLabel => "";
    public virtual string HandlingLabel => "";
    public virtual string FavoriteMark => "";

    /// <summary>リストの「評価」列（★の数。2026-11-22）。</summary>
    public virtual string RatingText => "";

    /// <summary>リストの「ラベル」列（色ラベルの名前。2026-11-22）。</summary>
    public virtual string ColorLabelText => "";
    public virtual string TagsText => "";

    /// <summary>リスト表示のグループ見出し（グループ化していなければ空）。フォルダー画面の日時・年齢区分では、フォルダーは「フォルダー」の見出し。</summary>
    public string GroupLabel { get; set; } = "";

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>ファイルをドラッグして、この項目（フォルダー）の上にあるとき（落とす先を目立たせる。2026-11-20）。</summary>
    [ObservableProperty]
    public partial bool IsDropTarget { get; set; }

    /// <summary>切り取ってクリップボードにある（カードの絵を半透明にする。2026-12-21）。</summary>
    [ObservableProperty]
    public partial bool IsCut { get; set; }

    /// <summary>印を決めるフルパスのキー（CatalogStore.PathKey。求めたら覚える）。</summary>
    internal string? MarkKey { get; set; }
}

/// <summary>
/// フォルダー画面の 1 フォルダー（ルートの一覧ではルート自体）。ダブルクリックで中に入る。
/// policy は受け継ぎを解決した設定、own はこのフォルダーに直接付けた設定（右クリックのチェックに使う）。
/// </summary>
public sealed class FolderItem(FolderLocation location, string name, int count, long sizeBytes,
    FolderPolicy? policy = null, FolderSetting? own = null) : GalleryItem
{
    public FolderLocation Location { get; } = location;
    public FolderPolicy Policy { get; } = policy ?? FolderPolicy.Default;
    public override string Title => name;
    public override string KindLabel => "フォルダー";
    public override bool IsFolder => true;
    public int Count => count;
    public long SizeBytes => sizeBytes;
    public override string Reason => Detail ?? $"{count:N0} 件";

    public override string DateText => Detail ?? "";

    /// <summary>
    /// PC のフォルダー（2026-11-13）: 件数・容量の代わりに出す説明（ドライブの空き・更新日時）。null なら件数・容量を出す。
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>PC のフォルダーの更新日時（並べ替えの追加日・更新日に使う。ファイルの行と同じ。2026-11-20）。</summary>
    public DateTime ModifiedUtc { get; init; }

    /// <summary>
    /// PC のフォルダーが登録したフォルダー（ルート）の中にあるときの、ライブラリでの場所。扱い・年齢区分などのフォルダーの設定はここに付ける。
    /// </summary>
    public FolderLocation? LibraryLocation { get; init; }

    /// <summary>フォルダーの設定（扱い・年齢区分・音楽・形式）を付ける場所（付けられなければ null）。</summary>
    public FolderLocation? SettingLocation => Location.IsDisk ? LibraryLocation : Location.RootId is null ? null : Location;

    /// <summary>右クリックにフォルダーの設定を出すか。</summary>
    public bool HasSettings => SettingLocation is not null;

    public override string SizeText => Detail is null ? WorkRow.FormatSize(sizeBytes) : IsDrive ? Detail.Split(" / ")[0] : "";

    private IReadOnlyList<WorkRow>? _covers;
    private bool _coversAsked;

    /// <summary>中の絵を集めてもらう先（カードが画面に出て Covers を読んだとき、1 回だけ呼ぶ）。</summary>
    public Action<FolderItem>? CoversRequested { get; init; }

    /// <summary>カードのフォルダーの絵にのぞかせる、中の作品（2026-12-16。集め終わるまでは空）。</summary>
    public IReadOnlyList<WorkRow>? Covers
    {
        get
        {
            if (!_coversAsked && !IsDrive)
            {
                _coversAsked = true;
                CoversRequested?.Invoke(this);
            }
            return _covers;
        }
        set => SetProperty(ref _covers, value);
    }

    /// <summary>集めなかった（通り過ぎた）: 次に画面に出たとき、もう一度頼む。</summary>
    internal void AskCoversAgain() => _coversAsked = false;

    /// <summary>ドライブの使っている割合（0〜1。ドライブでなければ null）。</summary>
    public double? UsedRatio { get; init; }

    /// <summary>ドライブの一覧の行（更新日時がなく、説明は空きと全体の大きさ）。</summary>
    public bool IsDrive => Detail is not null && ModifiedUtc == DateTime.MinValue;

    /// <summary>
    /// 一覧（リスト）の日付の列: PC のフォルダーは更新日、ドライブとライブラリのフォルダーは空
    /// （2026-11-27 ユーザー指摘「ギャラリーで一覧にしたら、日時のとこに容量の情報が記載される」: 前はドライブの空きをここに出していた。空きは容量の列へ）。
    /// </summary>
    public override string ListDateText => ModifiedUtc > DateTime.MinValue ? ModifiedUtc.ToLocalTime().ToString("yyyy/MM/dd", CultureInfo.InvariantCulture) : "";

    /// <summary>件数・容量に、保管と年齢区分（未分類以外）を添える。</summary>
    public string Subtitle => string.Join(" · ", (Detail is null ? new[] { $"{count:N0} 件", SizeText, PolicyText } : [Detail, PolicyText]).Where(s => s.Length > 0));

    public string PolicyText => string.Join(" · ", new[]
    {
        Policy.Handling == FolderHandling.Organize ? "" : HandlingText(Policy.Handling),
        Policy.AgeRating == AgeRating.Unrated ? "" : AgeLabels.For(Policy.AgeRating),
        Policy.IsMusic ? "音楽" : "",
        FormatName(Policy.FormatId) ?? "",
    }.Where(s => s.Length > 0));

    public override string StateLabel => PolicyText;

    // 右クリックの「扱い」「既定の年齢区分」で、このフォルダーに直接付けた値にチェックを付ける
    public bool IsHandlingInherited => own?.Handling is null;
    public bool IsHandlingOrganize => own?.Handling == FolderHandling.Organize;
    public bool IsHandlingKeep => own?.Handling == FolderHandling.Keep;
    public bool IsHandlingInbox => own?.Handling == FolderHandling.Inbox;
    public bool IsAgeInherited => own?.AgeRating is null;
    /// <summary>音楽フォルダーの中（自分か親に付けた設定）。</summary>
    public bool IsMusic => Policy.IsMusic;
    /// <summary>このフォルダーに「音楽フォルダー」を直接付けている（外せる）。</summary>
    public bool IsMusicOwn => own?.IsMusic == true;
    public bool CanMakeMusic => !Policy.IsMusic && HasSettings;
    /// <summary>このフォルダーに「巻を 1 つの zip にまとめる」を付けている（2026-12-01。ADR 0015。受け継がない）。</summary>
    public bool IsMergeVolumesOwn => own?.MergeVolumes == true;
    public bool IsAgeUnrated => own?.AgeRating == AgeRating.Unrated;
    public bool IsAgeGeneral => own?.AgeRating == AgeRating.General;
    public bool IsAgeR15 => own?.AgeRating == AgeRating.R15;
    public bool IsAgeR18 => own?.AgeRating == AgeRating.R18;

    /// <summary>「親に従う」の後ろに出す、受け継いだ今の値。</summary>
    public string InheritedHandlingText => $"親フォルダーに従う（{HandlingText(InheritedPolicy.Handling)}）";

    public static string HandlingText(FolderHandling handling) => handling switch
    {
        FolderHandling.Keep => "保管",
        FolderHandling.Inbox => "新着の整理",
        _ => "整理対象",
    };
    public string InheritedAgeText => $"親フォルダーに従う（{AgeLabels.For(InheritedPolicy.AgeRating)}）";

    /// <summary>このフォルダー自身の設定を除いた、親から受け継ぐ値。</summary>
    public FolderPolicy InheritedPolicy { get; init; } = FolderPolicy.Default;

    /// <summary>選べるフォルダーの形式（v0.44.0。用意した形式 → 自分で作った形式）。</summary>
    public IReadOnlyList<FolderFormat> Formats { get; init; } = FolderFormats.BuiltIn;

    private string? FormatName(string? id) => id is null ? null : Formats.FirstOrDefault(f => f.Id == id)?.Name ?? "消えた形式";

    /// <summary>
    /// 右クリックの「形式」の項目: 親に従う → 形式なし → 各形式。このフォルダーに直接付けた値にチェックを付ける。
    /// Id は inherit / none / 形式の ID。
    /// </summary>
    public IReadOnlyList<FormatChoice> FormatChoices =>
    [
        new("inherit", $"親フォルダーに従う（{FormatName(InheritedPolicy.FormatId) ?? "形式なし"}）", own?.FormatId is null),
        new(FolderFormats.NoneId, "形式なし（ふだんの判定）", own?.FormatId == FolderFormats.NoneId),
        .. Formats.Select(f => new FormatChoice(f.Id, f.Name, own?.FormatId == f.Id)),
    ];
}

/// <summary>
/// フォルダー画面の場所。RootId が null なら一番上（PC のドライブの一覧）。
/// 2026-11-13 から、フォルダー画面は PC のフォルダーをそのまま見る（RootId が <see cref="Disk"/>、Path は絶対パス）。
/// ライブラリでの場所（RootId がルートの Id、Path はルートからの相対パス）は、フォルダーの設定に使う。
/// </summary>
public sealed record FolderLocation(string? RootId, string Path)
{
    public static FolderLocation Top { get; } = new(null, "");

    /// <summary>PC のフォルダーの RootId。</summary>
    public const string Disk = "disk:";

    public bool IsDisk => RootId == Disk;

    /// <summary>PC のフォルダー（絶対パス）。</summary>
    public static FolderLocation OnDisk(string path) => new(Disk, path);

    public FolderLocation? Parent => RootId is null ? null
        : IsDisk ? System.IO.Path.GetDirectoryName(Path) is { Length: > 0 } up ? OnDisk(up) : Top // ドライブの一番上の上は一覧
        : Path.Length == 0 ? Top
        : new FolderLocation(RootId, System.IO.Path.GetDirectoryName(Path) ?? "");
}

/// <summary>アドレスバー（パンくず）の 1 区切り。</summary>
public sealed record Breadcrumb(string Label, FolderLocation Location);

/// <summary>グループの帯（作者別 › まとまり › 作者 › フォルダーなど）の 1 区切りの行き先。</summary>
public enum GroupCrumbTarget
{
    /// <summary>今いるところ（押しても動かない）。</summary>
    Current,
    /// <summary>まとめたグループのカードの一覧へ（グループから出る）。</summary>
    GroupCards,
    /// <summary>メディアのカードの一覧へ（メディアのカードから出る）。</summary>
    MediaCards,
    /// <summary>作者別のカードへ（Key のまとまり）。</summary>
    Authors,
    /// <summary>タグ別のカードへ（Key のまとまり）。</summary>
    Tags,
    /// <summary>コレクションの一覧へ（2026-12-20）。</summary>
    Collections,
    /// <summary>フォルダーの階層のフォルダーへ（Key のフォルダー。null ならいちばん上。2026-11-22）。</summary>
    TreeFolder,
}

/// <summary>グループの帯の 1 区切り（2026-11-14 ユーザー希望「パンくずリストの各地点をタップして戻れるように」）。</summary>
public sealed record GroupCrumb(string Label, GroupCrumbTarget Target, string? Key = null)
{
    public bool IsCurrent => Target == GroupCrumbTarget.Current;
}

/// <summary>一覧の 1 作品。サムネイルは初めて表示されたとき（Thumbnail を読まれたとき）に読み込みを依頼する。</summary>
public sealed partial class WorkRow(WorkSummary work, string rootName, RootState rootState, Action<WorkRow>? requestThumbnail = null,
    ThumbnailBudget? thumbnailBudget = null)
    : GalleryItem
{
    private ImageSource? _thumbnail;
    private bool _thumbnailRequested;

    /// <summary>ビューアの左の一覧で選んでいる（見ている作品とは別。一括操作の相手）。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    public partial bool IsPicked { get; set; }

    /// <summary>1 曲ずつの音声の作品が並ぶフォルダーを、左の一覧で 1 行にしたときの、フォルダーの名前と中の曲（ふつうの行は null）。</summary>
    internal (string Title, IReadOnlyList<WorkRow> Tracks)? Album { get; init; }

    /// <summary>この行が出している作品か（1 行にしたフォルダーは、中のどの曲でも）。</summary>
    internal bool Shows(string workId) => Work.Id == workId || Album is { } album && album.Tracks.Any(t => t.Work.Id == workId);

    /// <summary>文字起こしの印（動画と音声だけ。2026-12-21）。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    [CommunityToolkit.Mvvm.ComponentModel.NotifyPropertyChangedFor(nameof(HasSpeechMark), nameof(SpeechLabel), nameof(SpeechToolTip))]
    public partial SpeechMark Speech { get; set; }

    public bool HasSpeechMark => Speech != SpeechMark.None;

    public string SpeechLabel => Speech == SpeechMark.Working ? "起こし中" : "文字";

    public string SpeechToolTip => Speech == SpeechMark.Working ? "文字に起こしています（順番待ちを含む）"
        : Work.Unit == WorkUnit.File ? "文字に起こしてあります。開いて右の「文字」で読めます"
        : "中の動画・音声を文字に起こしてあります（一部だけのこともあります）";

    /// <summary>今開いているコレクションでのメモ（絵の下に出す。2026-12-20）。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    public partial string CollectionNote { get; set; } = "";

    public WorkSummary Work { get; private set; } = work;

    /// <summary>
    /// 同じ作品（同じルートの同じファイル）の新しい内容に差し替える（お気に入り・タグ・年齢区分・名前の値などを変えたとき。2026-11-20 フリーズ対策 #2）。
    /// 行はそのまま使うので、一覧を作り直さずに済む（カードもサムネイルも作り直さない）。作品から求めて覚えていた値は捨て、表示はすべて読み直してもらう。
    /// </summary>
    internal void Replace(WorkSummary work)
    {
        Work = work;
        _displayName = null;
        _seriesKey = null;
        _groupFolder = null;
        _sortDate = null;
        _searchKey = null;
        _tagKeys = null;
        _locationLabel = null;
        _topFolder = default;
        _treePlace = default;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>この行に差し替えられる作品か（同じ作品で、場所・大きさ・サムネイルの元が同じ。違えば行を作り直す）。</summary>
    internal bool CanReplaceWith(WorkSummary work) =>
        work.Id == Work.Id && work.RootId == Work.RootId && work.SourcePath == Work.SourcePath && work.Unit == Work.Unit
        && work.Kind == Work.Kind && work.SizeBytes == Work.SizeBytes && work.ModifiedAt == Work.ModifiedAt
        && work.ThumbnailPath == Work.ThumbnailPath && work.ThumbnailMode == Work.ThumbnailMode && work.Reason == Work.Reason;

    private (object? Key, string Label) _topFolder;

    /// <summary>
    /// 親フォルダーごとにまとめるときの見出しを覚えていれば返す（2026-11-20 フリーズ対策 #2: 求めるのに 6 万件で 100 ms かかっていたので、
    /// 同じメディアのあいだは覚えておく）。key は見出しが変わる元（今のメディアの対象フォルダーの一覧）で、違う key なら覚えていない扱い。
    /// </summary>
    internal bool TryGetTopFolderLabel(object key, out string label)
    {
        label = _topFolder.Label;
        return ReferenceEquals(_topFolder.Key, key);
    }

    internal void SetTopFolderLabel(object key, string label) => _topFolder = (key, label);

    private (object? Key, string Folder, string Base) _treePlace;

    /// <summary>
    /// フォルダーの階層（2026-11-22）での、作品の入っているフォルダーと、いちばん上のフォルダー（メディアの対象フォルダー・ルート）を覚えていれば返す。
    /// key は TryGetTopFolderLabel と同じく、今のメディアの対象フォルダーの一覧（違う key なら覚えていない扱い）。
    /// </summary>
    internal bool TryGetTreePlace(object key, out (string Folder, string Base) place)
    {
        place = (_treePlace.Folder, _treePlace.Base);
        return ReferenceEquals(_treePlace.Key, key);
    }

    internal void SetTreePlace(object key, (string Folder, string Base) place) => _treePlace = (key, place.Folder, place.Base);

    public override string Title => Work.Title;

    /// <summary>ファイル・フォルダーの名前そのもの（拡張子つき）。ローマ字の名前に日本語の題名があれば、その題名（<see cref="WorkOrdering.NameOf"/>）。</summary>
    public override string DisplayName => _displayName ??= Album is { } album ? album.Title : WorkOrdering.NameOf(Work).ToString();

    /// <summary>題名を出しているときの、元のファイル・フォルダーの名前（名前をそのまま出していれば null）。</summary>
    internal string? HiddenFileName => Album is null && WorkOrdering.FileNameOf(Work) is { IsEmpty: false } name && !name.SequenceEqual(DisplayName) ? name.ToString() : null;

    private string? _displayName;

    /// <summary>カードのヒント: 名前（題名を出しているときは元の名前も）と、漫画なら巻の印（v01s など）の見方。</summary>
    public string NameToolTip => string.Join('\n', new[]
    {
        DisplayName, HiddenFileName, Work.Kind == MediaKind.Manga ? MediaShelf.Organizing.VolumeMarks.Describe(HiddenFileName ?? DisplayName) : null,
    }.OfType<string>());

    private string? _seriesKey;
    private string? _groupFolder;

    /// <summary>おまかせのシリーズの名前（v1.4.2: 作品は変わらないので 1 度だけ求める）。</summary>
    internal string SeriesKey => _seriesKey ??= AutoGrouping.SeriesKey(Title);

    /// <summary>おまかせの見出しにするフォルダー（v1.4.2: 1 度だけ求める）。</summary>
    internal string GroupFolder => _groupFolder ??= AutoGrouping.GroupFolder(Work.SourcePath);
    public MediaKind Kind => Work.Kind;
    public override string KindLabel => IsDiskFile && Work.Kind == MediaKind.Mixed ? "ファイル" : IsMusicTrack(Work) ? "音楽" : KindLabels.For(Work.Kind);

    public override bool IsDiskFile => Work.RootId == ViewModels.ShellViewModel.LooseRootId;

    /// <summary>音楽フォルダーの曲か（走査で「音楽フォルダーの曲」と判定したもの）。</summary>
    public static bool IsMusicTrack(WorkSummary work) =>
        work.Kind == MediaShelf.Core.Model.MediaKind.Audio && work.Reason == MediaShelf.Scanning.WorkDetector.MusicTrackReason;

    public string UnitLabel => Work.Unit switch { WorkUnit.Folder => "フォルダー", WorkUnit.Group => "ファイルの束", _ => "ファイル" };
    public string RootName { get; } = rootName;
    public override string SizeText => FormatSize(Work.SizeBytes);
    /// <summary>判定根拠と、値を読み取ったパターン（例「動画ファイル ／ P5 P8」）。</summary>
    public override string Reason
    {
        get
        {
            // P2 P8 P11 の順（ユーザー定義は後ろ）
            var patterns = Work.Facts.Select(f => f.Pattern).Where(p => p != NameFields.ManualPattern).Distinct()
                .OrderBy(p => p.StartsWith('P') && int.TryParse(p[1..], out var n) ? n : int.MaxValue)
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToList();
            return (Work.Reason ?? "") + (patterns.Count > 0 ? " ／ " + string.Join(" ", patterns) : "");
        }
    }

    /// <summary>作者（なければサークル）。</summary>
    public override string Author => string.Join("、", AuthorTags.NamesOf(Work));

    /// <summary>投稿日・発行日（なければ撮影日の日付部分）。</summary>
    public override string DateText => IsDiskFile ? Work.UpdatedAt.ToLocalTime().ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)
        : FactDateOf(Work);

    private static string FactDateOf(WorkSummary work) => work.FirstFact(NameFields.Date) ?? work.FirstFact(NameFields.ShotAt)?.Split('T')[0] ?? "";

    /// <summary>
    /// 一覧（リスト）の日付の列: 名前の日付がなければファイルの更新日（2026-11-27 ユーザー指摘「日付が出てない」）。
    /// 2026-12-16: 名前の日付は、日付で並べるときと同じもの（前は名前の頭の日付を見ていなくて、日付で並べても列の日付が順になっていなかった）。
    /// </summary>
    public override string ListDateText => SortDateText is { Length: > 0 } date ? date.Replace('-', '/') : LatestDate([this]); // 日付の書き方は yyyy/MM/dd にそろえる

    /// <summary>作品の中でいちばん新しい更新日（なければ追加日）。</summary>
    internal static string LatestDate(IEnumerable<WorkRow> rows)
    {
        var latest = DateTime.MinValue;
        foreach (var row in rows)
        {
            var at = row.Work.ModifiedAt ?? row.Work.CreatedAt;
            if (at > latest)
                latest = at;
        }
        return latest == DateTime.MinValue ? "" : latest.ToLocalTime().ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
    }

    // ---- ファンサイトの投稿の行（v1.15.0） ----

    /// <summary>投稿のファイル名（並べたときに裏で読む。まだなら null）。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    [CommunityToolkit.Mvvm.ComponentModel.NotifyPropertyChangedFor(nameof(PostFileChips), nameof(PostFilesMore), nameof(PostInfoText))]
    public partial IReadOnlyList<string>? PostFiles { get; set; }

    /// <summary>行に並べるファイル名（最初の 12 件）。</summary>
    public IReadOnlyList<string> PostFileChips => PostFiles?.Take(PostChipLimit).ToList() ?? [];

    /// <summary>並べきれなかったファイルの数（「ほか N 件」。なければ空）。</summary>
    public string PostFilesMore => PostFiles is { Count: > PostChipLimit } files ? $"ほか {files.Count - PostChipLimit:N0} 件" : "";

    private const int PostChipLimit = 12;

    /// <summary>投稿の日付（「2024/08/11」。名前に日付がなければ空）。</summary>
    public string PostDateText => SortDateText.Replace('-', '/');

    /// <summary>日付で並べるときの日付: 読み取った日付、なければ名前の頭の日付（ファンサイトの投稿「2024-08-11_題」。2026-11-11 ユーザー希望「並び順は日付順」）。</summary>
    public string SortDateText => _sortDate ??= DateText.Length > 0 ? DateText : FolderFormats.DateOf(Path.GetFileName(Work.SourcePath)) ?? "";

    private string? _sortDate;

    /// <summary>行を作らずに、作品から同じ日付を読む（<see cref="SortDateText"/>。作者のカードの絵を選ぶとき）。</summary>
    internal static string SortDateOf(WorkSummary work) => FactDateOf(work) is { Length: > 0 } date ? date : FolderFormats.DateOf(Path.GetFileName(work.SourcePath)) ?? "";

    /// <summary>投稿の 2 行目: 日付・ファイルの数・容量。</summary>
    public string PostInfoText => string.Join(" · ", new[] { PostDateText, PostFiles is { Count: > 0 } files ? $"{files.Count:N0} ファイル" : "", SizeText }.Where(s => s.Length > 0));

    /// <summary>カードの 2 行目。遊んだことのあるゲームは、フォルダー/ファイル・版数・容量の代わりに遊んだ時間を出す（カードの幅に収める）。</summary>
    public string Subtitle => Work.PlayTime > TimeSpan.Zero
        ? string.Join(" · ", new[] { Author, "プレイ " + Games.PlayTimeText.Format(Work.PlayTime).Replace(" ", "") }.Where(s => s.Length > 0))
        : (Author.Length > 0 ? $"{Author} · " : $"{SubtitleFallback} · ") + (EditionText is { Length: > 0 } edition ? $"{edition} · " : "") + SizeText;

    /// <summary>
    /// v0.60.0: 作者がないときのカードの 2 行目の頭。どれも「ファイル」になって見分けがつかなかったので、
    /// 日付があれば日付、1 つのファイルなら拡張子（MP4 など）、フォルダーは「フォルダー」を出す。
    /// </summary>
    private string SubtitleFallback => DateText is { Length: > 0 } date ? date
        : Work.Unit == WorkUnit.File && Path.GetExtension(Work.SourcePath) is { Length: > 1 } ext ? ext[1..].ToUpperInvariant()
        : UnitLabel;

    /// <summary>ゲームを遊んだ時間（v0.37.0。例「遊んだ時間 3 時間 12 分」）。遊んでいなければ空。</summary>
    public string PlayTimeText => Work.PlayTime > TimeSpan.Zero ? "遊んだ時間 " + Games.PlayTimeText.Format(Work.PlayTime) : "";

    /// <summary>ゲームの版数と体験版/製品版（§5.8・P15。例「v1.2 体験版」）。ゲーム以外は空。</summary>
    public string EditionText => Work.Kind != MediaKind.Game ? "" : string.Join(" ", new[]
    {
        Work.FirstFact(NameFields.Version) is { } version ? "v" + version.TrimStart('v', 'V') : null,
        Work.FirstFact(NameFields.Edition) switch { "trial" => "体験版", "full" => "製品版", _ => null },
    }.OfType<string>());

    /// <summary>検索（§5.3）: タイトル・ファイル名・作者/サークル・タグ・外部 ID などの値に含まれるか。全角/半角・大文字/小文字は区別しない。</summary>
    public bool Matches(string text) => MatchesKey(SearchKeys.Normalize(text));

    /// <summary>SearchKeys.Normalize 済みの検索語で調べる（一覧の絞り込みでは検索語を 1 回だけ整える）。</summary>
    public bool MatchesKey(string key) => SearchKey.Contains(key, StringComparison.Ordinal);

    /// <summary>検索の対象をつないで整えた文字列（初めて検索したときに作る）。</summary>
    private string SearchKey => _searchKey ??= SearchKeys.Normalize(string.Join("\n",
        [Work.Title, Path.GetFileName(Work.SourcePath), .. Work.Facts.Select(f => f.Value), .. Work.Tags]));
    private string? _searchKey;

    /// <summary>付けたタグのキー（絞り込み用。表記の揺れをそろえたもの）。</summary>
    public IReadOnlySet<string> TagKeys => _tagKeys ??= Work.Tags.Select(TagNames.Key).ToHashSet(StringComparer.Ordinal);
    private HashSet<string>? _tagKeys;

    public bool IsManga => Work.Kind == MediaKind.Manga;

    public bool IsAudio => Work.Kind == MediaKind.Audio;

    public bool IsFavorite => Work.IsFavorite;

    // ---- ★評価・色ラベル（2026-11-22 ユーザー希望「★評価・色ラベル」）----
    public int Rating => Work.Rating;
    public bool HasRating => Work.Rating > 0;

    /// <summary>カードの左下の札（「★3」）。</summary>
    public string RatingBadge => Work.Rating > 0 ? $"★{Work.Rating}" : "";

    public override string RatingText => Work.Rating > 0 ? new string('★', Work.Rating) + new string('☆', 5 - Work.Rating) : "";

    /// <summary>右クリックの評価のチェック（"0"〜"5"）。</summary>
    public string RatingKey => Work.Rating.ToString(CultureInfo.InvariantCulture);

    public ColorLabel ColorLabel => Work.ColorLabel;
    public bool HasColorLabel => Work.ColorLabel != ColorLabel.None;
    public override string ColorLabelText => HasColorLabel ? Views.ColorLabelVisuals.NameOf(Work.ColorLabel) : "";

    /// <summary>右クリックの色ラベルのチェック（"none"・"red" など）。</summary>
    public string ColorLabelKey => EnumText.ToText(Work.ColorLabel);
    public override string FavoriteMark => Work.IsFavorite ? "★" : "";
    public string FavoriteMenuText => Work.IsFavorite ? "お気に入りから外す" : "お気に入りに追加";

    /// <summary>リストの「タグ」列とカードのツールチップ。</summary>
    public override string TagsText => string.Join("、", AuthorTags.First(Work.Tags));
    public bool HasTags => Work.Tags.Count > 0;
    public bool IsIconThumbnail => Work.ThumbnailMode == ThumbnailMode.Icon;

    /// <summary>右クリックの先頭の項目（ゲームは「起動」、ZIP のままのゲームは「展開する…」、RAR・7z のゲーム・音声は「開く（既定のアプリ）」）。</summary>
    public string OpenMenuText => IsZipGame ? "展開する…" : IsHtmlGame ? "ブラウザで開く"
        : MediaExtensions.IsExternalFile(Work) || OpensArchiveExternally ? "開く（既定のアプリ）"
        : Work.Kind == MediaKind.Game ? "起動" : "開く";

    /// <summary>アプリでは開かない RAR・7z（ゲームは展開しない・音声は再生しない。既定のアプリで開く。2026-11-28。ADR 0009）。</summary>
    private bool OpensArchiveExternally => Work.Kind is MediaKind.Game or MediaKind.Audio && Work.Unit == WorkUnit.File
        && FileClassifier.Classify(Work.SourcePath) == FileCategory.Archive && !ArchiveFormats.IsZip(Work.SourcePath);

    /// <summary>HTML5 ゲーム（v0.56.0。index.html を既定のブラウザで開く）。</summary>
    public bool IsHtmlGame => Work.Reason == WorkDetector.HtmlGameReason;

    /// <summary>フォルダーのゲーム（右クリックに「起動する EXE を選ぶ…」を出す）。</summary>
    public bool IsGameFolder => Work.Kind == MediaKind.Game && Work.Unit == WorkUnit.Folder && !IsHtmlGame;

    /// <summary>ZIP のままのゲーム（右クリックに「展開する…」を出す。v0.38.0）。</summary>
    public bool IsZipGame => LibraryService.IsZipGame(Work);

    /// <summary>ブラウザで開く形式の作品（右クリックに「ブラウザで開く」を出す）。</summary>
    /// <summary>右クリックの「中身を表示」を出す（音声の作品）。</summary>
    public bool HasContents => ShellViewModel.HasContents(Work);

    /// <summary>アプリ内のビューアで開く作品（右クリックの「新しいタブで開く」を出す。2026-11-12）。</summary>
    public bool OpensInViewer => ShellViewModel.CanOpenInApp(Work);

    /// <summary>右クリックに「編集…」を出す（ファイル 1 つの画像か動画）。</summary>
    public bool CanEditContent => ShellViewModel.CanEditContent(Work);

    public bool IsBrowserWork =>Work.Unit == WorkUnit.Folder && Work.Reason == WorkDetector.BrowserWorkReason;

    /// <summary>作品のある場所（ルート名＋親フォルダー。グループの見出し）。日本語フォントでは \ が ¥ に見えるので › でつなぐ。</summary>
    public string LocationLabel => _locationLabel ??=
        Path.GetDirectoryName(Work.SourcePath) is { Length: > 0 } parent
            ? RootName + " › " + parent.Replace(@"\", " › ")
            : RootName;
    private string? _locationLabel;

    /// <summary>
    /// v0.60.0: 要確認の作品で、なぜ確認が要るか（カードの 3 行目）。要確認でなければ空。
    /// 種類が決まらない作品は「種類が決まりません」、それ以外は走査の判定根拠を出す。
    /// </summary>
    public string ReviewReason => !(Work.NeedsReview || Work.Kind == MediaKind.Mixed) ? ""
        : Work.Kind == MediaKind.Mixed ? "種類が決まりません" + (Work.Reason is { Length: > 0 } r ? $"（{r}）" : "")
        : Work.Reason is { Length: > 0 } reason ? reason : "判定に迷いました";

    public override string StateLabel => rootState switch
    {
        RootState.Offline => "オフライン",
        RootState.Missing => "見つからない",
        _ when Work.Availability == Availability.Missing => "見つからない",
        _ when Work.NeedsReview => "要確認",
        // ZIP のままのゲームは起動しない（開くと展開を確かめる。v0.38.0）。RAR・7z のゲームも未展開（既定のアプリで開く）
        _ when LibraryService.IsArchiveGame(Work) => "未展開",
        _ => "",
    };

    public bool HasState => StateLabel.Length > 0;

    /// <summary>
    /// 実際に使う年齢区分（作品に手で決めた値 → AI が決めた値 → フォルダーの既定）。AI が決めた値・フォルダーから受け継いだ値には印を付ける（AI は 2026-11-21 から）。
    /// </summary>
    public override string AgeLabel =>
        Work.AgeRatingIsManual ? AgeLabels.For(Work.AgeRating)
        : Work.SiteAgeRating is { } site ? AgeLabels.For(site) + "（DLsite）"
        : Work.AiAgeRating is { } ai ? AgeLabels.For(ai) + "（AI）"
        : Work.Policy.AgeRating == AgeRating.Unrated ? IsDiskFile ? "" : AgeLabels.For(AgeRating.Unrated)
        : AgeLabels.For(Work.Policy.AgeRating) + "（フォルダー）";

    /// <summary>保管フォルダーの作品は、名前の変更・削除をしない。</summary>
    public bool CanEditFiles => !Work.IsKept;

    /// <summary>リストの「扱い」列（整理対象は空欄）。</summary>
    public override string HandlingLabel => Work.Policy.Handling == FolderHandling.Organize ? "" : FolderItem.HandlingText(Work.Policy.Handling);

    /// <summary>受信箱の「残す」（前の版）・「確認済みにする」で確認済みにした作品（右クリックで受信箱に戻せる）。</summary>
    public bool CanReturnToInbox => (Work.Policy.Handling == FolderHandling.Inbox || Work.AwaitsReview) && Work.ReviewedAt is not null;

    /// <summary>「確認済みにする」ができる: 新着の整理に出ている作品（新着のフォルダーの作品と、集めるで保存した音声作品〔ADR 0013〕）。</summary>
    public bool CanMarkReviewed => Work.IsInInbox;

    public bool IsInInbox => Work.IsInInbox;

    // 右クリックの「年齢区分」で、作品に直接付けた値にチェックを付ける
    public bool IsAgeInherited => !Work.AgeRatingIsManual;
    public bool IsAgeUnrated => Work.AgeRatingIsManual && Work.AgeRating == AgeRating.Unrated;
    public bool IsAgeGeneral => Work.AgeRatingIsManual && Work.AgeRating == AgeRating.General;
    public bool IsAgeR15 => Work.AgeRatingIsManual && Work.AgeRating == AgeRating.R15;
    public bool IsAgeR18 => Work.AgeRatingIsManual && Work.AgeRating == AgeRating.R18;
    /// <summary>手で決めた区分をやめる項目。AI が区分を決めていればそれを、なければフォルダーの既定を使う（2026-11-21 から AI が先）。</summary>
    public string InheritedAgeText => Work.SiteAgeRating is { } site
        ? $"DLsite の区分に従う（{AgeLabels.For(site)}）"
        : Work.AiAgeRating is { } ai
        ? $"AI の判定に従う（{AgeLabels.For(ai)}）"
        : $"フォルダーに従う（{AgeLabels.For(Work.Policy.AgeRating)}）";

    /// <summary>年齢区分によるぼかし（§5.9）。設定に合わせて一覧側が切り替える。</summary>
    [ObservableProperty]
    public partial bool IsBlurred { get; set; }

    /// <summary>動画のカードのスクラブで出すコマ（null ならサムネイル。2026-11-22）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScrubFrame))]
    public partial ImageSource? ScrubFrame { get; set; }

    public bool HasScrubFrame => ScrubFrame is not null;

    /// <summary>スクラブのマウスの位置（0〜1。カードの下の細い棒）。</summary>
    [ObservableProperty]
    public partial double ScrubPosition { get; set; }

    /// <summary>出しているコマの番号（-1 はなし）。</summary>
    public int ScrubIndex { get; set; } = -1;

    /// <summary>ぼかしの強さ（設定の弱・中・強）。</summary>
    [ObservableProperty]
    public partial double BlurRadius { get; set; }

    /// <summary>カードの右上の札に出す区分（R18 など）。</summary>
    public string AgeShortLabel => AgeLabels.For(Work.EffectiveAgeRating);

    /// <summary>札の色を決める区分（手で決めた値 → AI → フォルダーの既定）。</summary>
    public AgeRating EffectiveAgeRating => Work.EffectiveAgeRating;

    /// <summary>年齢区分の札を出せるか（未分類には出さない。2026-11-22）。出すかは設定（ShellViewModel.ShowAgeBadges）とぼかしで決める。</summary>
    public bool HasAgeBadge => Work.EffectiveAgeRating != AgeRating.Unrated;

    /// <summary>札にマウスを乗せたときに出す、どこで決まった区分か（「年齢区分: R18（AI）」）。</summary>
    public string AgeBadgeToolTip => $"年齢区分: {AgeLabel}";

    public ImageSource? Thumbnail
    {
        get
        {
            if (_thumbnail is null && !_thumbnailRequested && requestThumbnail is not null)
            {
                _thumbnailRequested = true;
                requestThumbnail(this);
            }
            else if (_thumbnail is not null)
                thumbnailBudget?.Touch(this); // 見えている（描くたびに読まれる）ものは手放さない
            return _thumbnail;
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    /// <summary>頼んだ絵を読まなかった（通り過ぎた）: 次に画面に出たとき、もう一度頼む。</summary>
    internal void AskThumbnailAgain() => _thumbnailRequested = false;

    /// <summary>読み込み済みのサムネイル（まだ読んでいない・なければ null。読み込みは頼まない）。</summary>
    internal ImageSource? LoadedThumbnail => _thumbnail;

    /// <summary>読み込み結果を設定する（null は「サムネイルなし」で、再依頼しない）。</summary>
    public void SetThumbnail(ImageSource? image)
    {
        _thumbnailRequested = true;
        _thumbnail = image;
        if (image is not null)
            thumbnailBudget?.Touch(this);
        else
            thumbnailBudget?.Forget(this);
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnail));
    }

    /// <summary>
    /// 持っているサムネイルを手放す（ThumbnailBudget が上限を超えたとき。2026-11-19）。画面には知らせない:
    /// 今描いている絵はそのまま残り、カードが作り直されて Thumbnail を読み直したときに、ディスクのキャッシュから読み直す。
    /// </summary>
    internal void ReleaseThumbnail()
    {
        if (_thumbnail is null || requestThumbnail is null)
            return; // 読み直せない行（ライブラリの外など）は手放さない
        _thumbnail = null;
        _thumbnailRequested = false;
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= (unit == 0 ? 1024 : 1023.95) && unit < units.Length - 1) // 小数 1 桁に丸めて「1024.0 KB」にしない
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : value.ToString("0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}

/// <summary>
/// 読み込んだサムネイルを持っておく数の上限（2026-11-19）。前は一度出した作品のサムネイル（横 400px）を、画面の外に出ても
/// 一覧を読み直すまで持ち続けていて、スクロールするほどメモリが増えていた。最近出したものから Capacity 個だけを持ち、古いものは手放す
/// （ディスクのキャッシュがあるので、また出たときにすぐ読み直せる）。どのスレッドから呼んでもよい。
/// </summary>
public sealed class ThumbnailBudget(int capacity)
{
    /// <summary>アプリで使う上限（画面いっぱいの小さいカードより多く、横 400px の絵で数百 MB を超えない数）。</summary>
    public const int DefaultCapacity = 300;

    private readonly LinkedList<WorkRow> _order = new();
    private readonly Dictionary<WorkRow, LinkedListNode<WorkRow>> _nodes = new(ReferenceEqualityComparer.Instance);
    private readonly object _gate = new();

    public int Capacity { get; } = capacity;

    /// <summary>今持っているサムネイルの数。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _nodes.Count;
        }
    }

    /// <summary>row のサムネイルを使った（いちばん新しくする）。上限を超えたら古いものを手放す。</summary>
    internal void Touch(WorkRow row)
    {
        List<WorkRow>? released = null;
        lock (_gate)
        {
            if (_nodes.TryGetValue(row, out var node))
            {
                if (node != _order.Last)
                {
                    _order.Remove(node);
                    _order.AddLast(node);
                }
                return;
            }
            _nodes[row] = _order.AddLast(row);
            while (_nodes.Count > Capacity && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                _nodes.Remove(oldest.Value);
                (released ??= []).Add(oldest.Value);
            }
        }
        if (released is not null)
            foreach (var old in released)
                old.ReleaseThumbnail();
    }

    /// <summary>row を数えない（サムネイルがなくなった）。</summary>
    internal void Forget(WorkRow row)
    {
        lock (_gate)
        {
            if (_nodes.Remove(row, out var node))
                _order.Remove(node);
        }
    }

    /// <summary>全部を数えなくする（一覧を作り直したとき。古い行の絵は呼ぶ側が引き継ぐ）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _nodes.Clear();
            _order.Clear();
        }
    }
}

/// <summary>カード表示の 1 行（仮想化のため、行単位で並べる）。</summary>
public abstract record GalleryRow;

public sealed record CardRow(IReadOnlyList<GalleryItem> Items) : GalleryRow;

/// <summary>グループの見出し行。Kind は種類でまとめたときだけ設定する（色の点に使う）。Age は年齢区分でまとめたときだけ（札と同じ色の点。2026-11-22）。</summary>
public sealed record GroupHeaderRow(string Label, int Count, bool IsCollapsed, MediaKind? Kind, AgeRating? Age = null) : GalleryRow
{
    public string CountText => $"{Count:N0}";
}

/// <summary>一覧の最後の「さらに表示」（v0.58.0）。下までスクロールしても足す。</summary>
public sealed record MoreRow(int Remaining) : GalleryRow
{
    public string Text => $"さらに表示（残り {Remaining:N0} 件）";
}

/// <summary>
/// 「フォルダーにまとめる」のグループ 1 つ（v0.58.0）。ダブルクリックで中に入る。
/// 表紙はグループの最初の作品のサムネイル（ぼかしも作品と同じ）。v0.72.0: 2 件以上なら最初の 4 件を 2×2 に並べる。
/// </summary>
public sealed partial class GroupCard(string label, int count, long sizeBytes, MediaKind? kind, WorkRow? cover) : GalleryItem
{
    public string Label { get; } = label;
    public int Count { get; } = count;
    public MediaKind? Kind { get; } = kind;
    /// <summary>表紙の作品（2026-11-23: 作品のないフォルダーの階層のカードは null で、フォルダーの絵を出す）。</summary>
    [ObservableProperty]
    public partial WorkRow? Cover { get; set; } = cover;
    /// <summary>表紙に並べる作品（v0.72.0。最初の 4 件まで）。2 件以上なら 2×2 に並べる。</summary>
    public IReadOnlyList<WorkRow> Covers { get; init; } = cover is null ? [] : [cover];
    public bool IsMosaic => Covers.Count >= 2;
    /// <summary>「すべて」のメディアのカード（v0.69.0）ならメディアの Id（その他は空）。グループのカードなら null。</summary>
    public string? MediaId { get; init; }
    public bool IsMediaCard => MediaId is not null;
    /// <summary>メディアのカードのメディア（色と絵を設定の一覧と同じにする）。「その他」は null。</summary>
    public NavItem? MediaNav { get; init; }
    /// <summary>メディアの色が変わった（色は変換で決まるので、読み直してもらう）。</summary>
    internal void RaiseMediaColor() => OnPropertyChanged(nameof(MediaNav));
    /// <summary>メディアのカードの絵（メディアのアイコン。「その他」はフォルダー）。</summary>
    public string MediaGlyph => MediaNav?.Glyph ?? "\uE8B7";
    /// <summary>
    /// フォルダーの階層（2026-11-22）のフォルダーのカードなら、そのフォルダー（「ルートの Id|ルートからの相対パス」）。ほかのカードは null。
    /// 名前（Label）は同じでも、違うフォルダーなら見分ける（入る・選び直すときはこちらを使う）。
    /// </summary>
    public string? FolderKey { get; init; }
    public bool IsTreeFolder => FolderKey is not null;
    /// <summary>カードを見分ける値（フォルダーの階層のカードはフォルダー、ほかは見出し）。</summary>
    public string GroupKey => FolderKey ?? Label;
    public long SizeBytes => sizeBytes;
    public override string Title => Label.Length > 0 ? Label : "（なし）";
    /// <summary>1 曲ずつの音声の作品が並ぶフォルダー（開くと、中の曲を並べた音声の画面。ShellViewModel.AudioAlbums）。</summary>
    public bool IsAlbum { get; init; }
    public string BadgeGlyph => IsAlbum ? "\uE8D6" : "\uE8B7";
    public override string KindLabel => IsAlbum ? "音声" : IsMediaCard ? "メディア" : IsTreeFolder ? "フォルダー" : "グループ"; // v0.69.0: 「すべて」のメディアのカードは「メディア」
    public override bool IsFolder => true;
    public override string SizeText => WorkRow.FormatSize(sizeBytes);
    public override string Reason => IsAlbum ? $"{Count:N0} 曲" : $"{Count:N0} 件";
    public string Subtitle => $"{Reason} · {SizeText}";

    /// <summary>中の作品（一覧の日付の列に、いちばん新しい作品の日付を出す。2026-11-27）。</summary>
    public IReadOnlyList<WorkRow> Rows { get; init; } = [];
    private string? _listDate;
    public override string ListDateText => _listDate ??= WorkRow.LatestDate(Rows);
}

/// <summary>年齢区分の表示名（§5.9）。</summary>
public static class AgeLabels
{
    public static string For(AgeRating rating) => rating switch
    {
        AgeRating.General => "一般",
        AgeRating.R15 => "R15",
        AgeRating.R18 => "R18",
        _ => "未分類",
    };
}

public static class KindLabels
{
    public static string For(MediaKind kind) => kind switch
    {
        MediaKind.Video => "動画",
        MediaKind.Audio => "音声",
        MediaKind.Manga => "ドキュメント", // v0.54.0: D2
        MediaKind.Game => "ゲーム",
        MediaKind.Image => "画像",
        _ => "混在",
    };
}

/// <summary>フォルダーの右クリックの「形式」の 1 項目（v0.44.0）。</summary>
public sealed record FormatChoice(string Id, string Name, bool IsChecked);
