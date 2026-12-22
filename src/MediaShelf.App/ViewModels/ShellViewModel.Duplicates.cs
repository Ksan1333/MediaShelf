using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>重複の組の 1 ファイル（カード）。チェックすると「ごみ箱へ移す」に入る。</summary>
public sealed partial class DuplicateFileRow : ObservableObject
{
    private readonly Func<DuplicateFileRow, bool, bool> _canCheck;
    private readonly Action<DuplicateFileRow> _checkedChanged;
    private readonly Action<DuplicateFileRow> _requestThumbnail;
    private bool _thumbnailRequested;

    public DuplicateFileRow(DuplicateFile file, DuplicateGroupRow group, Func<DuplicateFileRow, bool, bool> canCheck, Action<DuplicateFileRow> checkedChanged,
        Action<DuplicateFileRow> requestThumbnail, string? folderText = null)
    {
        File = file;
        _checkedChanged = checkedChanged;
        Group = group;
        _canCheck = canCheck;
        _requestThumbnail = requestThumbnail;
        FolderText = folderText ?? FolderTextOf(file);
        FolderKey = (Path.GetDirectoryName(file.FullPath) ?? "").ToUpperInvariant();
        DateText = long.TryParse(file.Stamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            ? new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture)
            : "";
        Category = FileClassifier.Classify(Name);
    }

    public DuplicateFile File { get; }

    public DuplicateGroupRow Group { get; }

    // 似ている画像のカード（2026-11-24 ユーザー希望「サイズと日付とフォルダパスとかも見れるといいね」）

    /// <summary>大きさと縦横（「2.1 MB ・ 4,032×3,024」。縦横が分からなければ大きさだけ）。</summary>
    public string SimilarSizeText => File.PixelWidth > 0 && File.PixelHeight > 0
        ? $"{MoveExecutor.FormatBytes(File.Size)} ・ {File.PixelWidth:N0}×{File.PixelHeight:N0}"
        : MoveExecutor.FormatBytes(File.Size);

    /// <summary>ファイルの大きさ（行の列。2026-11-24 ユーザー指摘「サイズも出してほしい」）。</summary>
    public string FileSizeText => MoveExecutor.FormatBytes(File.Size);

    /// <summary>更新日時（「更新 2024/01/02 10:00」）。</summary>
    public string SimilarDateText => DateText.Length > 0 ? $"更新 {DateText}" : "更新 不明";

    /// <summary>絵の左上の札（「一致度 96%」。組のほかの画像との一致度のうち一番高いもの）。</summary>
    public string SimilarScoreText => $"一致度 {LibraryService.SimilarityText(File.Similarity)}";

    public string Name => Path.GetFileName(File.FullPath);

    /// <summary>ファイルのあるフォルダーのフルパス（「E:\写真\スマホ\100ANDRO」。画面書き出しでは差し替えた表記）。</summary>
    public string FolderText { get; }

    /// <summary>
    /// ファイルのあるフォルダーのフルパス（行と、ごみ箱へ移す確認の一覧で同じ表記）。2026-11-21 ユーザー指摘「ファイルパスが途中から始まってて
    /// どのフォルダか特定しにくい。E:\pixiv\2025ではなく2025みたいになってる」で、探したフォルダーの名前から見た表記（「2025\…」）をやめた。
    /// </summary>
    public static string FolderTextOf(DuplicateFile file) => Path.GetDirectoryName(file.FullPath) ?? file.FullPath;

    /// <summary>同じフォルダーかを見る鍵（「このフォルダーの重複をすべて選ぶ」）。</summary>
    public string FolderKey { get; }

    public string DateText { get; }

    public FileCategory Category { get; }

    public bool IsKept => File.IsKept;

    /// <summary>
    /// 「残す」の札（2026-11-20 重複画面の段階②。組の中にほかに選んだファイルがあり、自分は選ばれていない。保管のファイルは「保管」の札）。
    /// 選ばなかったファイルが残ることを、ほかのページの組でも見て分かるようにする。
    /// </summary>
    public bool ShowKeepBadge => !IsChecked && !IsKept && !IsKeepSide && Group.Files.Any(f => f != this && f.IsChecked);

    /// <summary>「残す側」の札（2026-11-20 重複画面の段階③。選んでいない残す側のファイル。「残す」の札より先に出す）。</summary>
    public bool ShowKeepSideBadge => IsKeepSide && !IsChecked && !IsKept;

    private bool _isKeepSide;

    /// <summary>
    /// 残す側のフォルダーの中のファイル（2026-11-20 重複画面の段階③。探すフォルダーのチップで決める）。自動で選ぶ・フォルダーでまとめて選ぶ操作では選ばない。
    /// 1 件ずつ手で選ぶのと「これだけ残す」では選べる（残す側どうしの重複を手で片付けられるように）。
    /// </summary>
    public bool IsKeepSide => _isKeepSide;

    internal void SetKeepSide(bool value)
    {
        if (_isKeepSide == value)
            return;
        _isKeepSide = value;
        OnPropertyChanged(nameof(IsKeepSide));
        RaiseBadges();
    }

    internal void RaiseBadges()
    {
        OnPropertyChanged(nameof(ShowKeepBadge));
        OnPropertyChanged(nameof(ShowKeepSideBadge));
    }

    /// <summary>
    /// 行のツールチップ: 場所と、更新日時・作成日時（秒まで。2026-11-20 重複画面の段階②: 自動で選ぶ「日時（作成）」で決めた理由を確かめられるように。
    /// 日時の列は今どおり更新日時）。
    /// </summary>
    public string ToolTipText =>
        $"{File.FullPath}\n更新 {Local(File.ModifiedUtc)}　作成 {Local(File.CreatedUtc)}";

    private static string Local(DateTime utc) =>
        utc == DateTime.MinValue ? "不明" : DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>サムネイルが作れないときの文字（種類）。</summary>
    public string KindText => Category switch
    {
        FileCategory.Image => "画像",
        FileCategory.Video => "動画",
        FileCategory.Audio => "音声",
        FileCategory.Archive => ArchiveFormats.Label(Name), // ZIP・RAR・7z
        FileCategory.Pdf => "PDF",
        _ => Path.GetExtension(Name).TrimStart('.').ToUpperInvariant(),
    };

    private bool _isChecked;

    /// <summary>ごみ箱へ移すものに選んだか。組の全部・保管フォルダーのファイルは選べない（選ぼうとしても戻す）。</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (value == _isChecked)
                return;
            if (!_canCheck(this, value))
            {
                OnPropertyChanged(); // チェックボックスを元に戻す
                return;
            }
            _isChecked = value;
            OnPropertyChanged();
            _checkedChanged(this);
        }
    }

    /// <summary>まとめて選ぶ・外すとき（確かめは呼ぶ側で済ませる）。</summary>
    internal void SetChecked(bool value)
    {
        if (value == _isChecked)
            return;
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
        RaiseBadges();
    }

    // 似ている動画のカード

    /// <summary>残す提案（自動では選ばない）。</summary>
    public bool IsSuggested => Group.SimilarVideo?.SuggestedPath == File.FullPath;

    /// <summary>「1920×1080・32 Mbps・H.264・12:04・3.2 GB」。分からないものは出さない。</summary>
    public string VideoText
    {
        get
        {
            List<string> parts = [];
            if (File.PixelWidth > 0)
                parts.Add($"{File.PixelWidth}×{File.PixelHeight}");
            if (File.Video is { } read && new VideoInfo(read.Seconds, read.Width, read.Height, read.BitRate, read.Codec) is var video)
            {
                if (video.BitRate > 0)
                    parts.Add(video.BitRateText);
                if (video.Codec.Length > 0)
                    parts.Add(video.CodecText);
                parts.Add(VideoCompareViewModel.Clock(video.Seconds));
            }
            parts.Add(MoveExecutor.FormatBytes(File.Size));
            return string.Join("・", parts);
        }
    }

    /// <summary>ほかの動画の一部なら、どこから始まるか。</summary>
    public string? PartText => File.PartAt is { } at ? $"一部だけ（長いほうの {VideoCompareViewModel.Clock(at)} から）" : null;

    internal Action<DuplicateFileRow>? RequestStrip { get; init; }

    private IReadOnlyList<System.Windows.Media.ImageSource?> _strip = [null, null, null, null, null];
    private bool _stripRequested;

    /// <summary>5 コマの帯（初めて読まれたときに作り始める）。</summary>
    public IReadOnlyList<System.Windows.Media.ImageSource?> Strip
    {
        get
        {
            if (!_stripRequested)
            {
                _stripRequested = true;
                RequestStrip?.Invoke(this);
            }
            return _strip;
        }
    }

    internal void SetStrip(IReadOnlyList<System.Windows.Media.ImageSource?> frames)
    {
        _strip = frames;
        OnPropertyChanged(nameof(Strip));
    }

    private BitmapSource? _thumbnail;

    /// <summary>初めて読まれたときに作り始める（今のページのカードだけ）。</summary>
    public BitmapSource? Thumbnail
    {
        get
        {
            if (!_thumbnailRequested)
            {
                _thumbnailRequested = true;
                _requestThumbnail(this);
            }
            return _thumbnail;
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    /// <summary>頼んだ絵を読まなかった（通り過ぎた）: 次に画面に出たとき、もう一度頼む。</summary>
    internal void AskThumbnailAgain() => _thumbnailRequested = false;

    internal void SetThumbnail(BitmapSource? image)
    {
        _thumbnail = image;
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnail));
    }
}

/// <summary>
/// 探すフォルダーのチップ。Text は画面に出す表記（画面書き出しでは架空のドライブに差し替える）。
/// IsBackupTarget は完全バックアップの先（かその中）で、探さない（2026-11-20 重複画面の段階①。前の設定から読んだフォルダーが
/// 先の側なら印を付けて探す対象から外す。チップは自動では消さず、利用者が × で外す）。
/// </summary>
public sealed record DuplicateFolderChip(string Path, string Text, bool IsBackupTarget = false, bool IsKeepSide = false, bool IsOn = true)
{
    /// <summary>左の切り替え（2026-11-20 重複画面の段階③）。</summary>
    public string KeepSideToolTip => IsKeepSide ? "残す側をやめる（この中のファイルも自動で選ぶ）" : "残す側にする: この中のファイルは自動では選ばない";

    public string ToolTip => IsBackupTarget ? $"{Text}\n完全バックアップの先なので探しません。× で外し、元のフォルダーで探してください"
        : IsKeepSide ? $"{Text}\n残す側: この中のファイルは自動では選びません（1 件ずつ手で選ぶことはできます）"
        : Text;
}

/// <summary>重複の画面の種類の絞り込みの 1 つ。</summary>
public sealed record DuplicateKindOption(string Label, bool IsSelected, int Count)
{
    public string Text => $"{Label} {Count:N0}";
}

/// <summary>
/// 組の決め方（2026-11-20 重複画面の段階②）。Open は未定、Auto は「自動で選ぶ」で決めた、Manual は手で選んだ（行を押す・右クリックの操作）。
/// 自動で選ぶは手で選んだ組を上書きしない。「選択を外す」で全部を未定に戻す。
/// </summary>
public enum DuplicateDecision
{
    Open,
    Auto,
    Manual,
}

/// <summary>中身がまったく同じファイルの組（1 段）。</summary>
public sealed class DuplicateGroupRow : ObservableObject
{
    public DuplicateGroupRow(DuplicateSet set) => Set = set;

    /// <summary>似ている画像の組（2026-11-24）。Set の Hash は組の鍵、Size は一番大きいファイル。</summary>
    public DuplicateGroupRow(SimilarImageSet similar)
        : this(new DuplicateSet("similar:" + similar.Key, similar.Files.Max(f => f.Size), similar.Files)) => Similar = similar;

    /// <summary>似ている動画の組。</summary>
    public DuplicateGroupRow(SimilarVideoSet video)
        : this(new DuplicateSet("similar-video:" + video.Key, video.Files.Max(f => f.Size), video.Files)) => SimilarVideo = video;

    public DuplicateSet Set { get; }

    /// <summary>似ている動画の組なら、その組。</summary>
    public SimilarVideoSet? SimilarVideo { get; }

    public bool IsSimilarVideo => SimilarVideo is not null;

    /// <summary>似ている動画の組の題（残す提案の動画の名前）。</summary>
    public string TitleText => SimilarVideo is { } video ? Path.GetFileNameWithoutExtension(video.SuggestedPath) : "";

    /// <summary>左のツリーの 2 行目（「2 本・4.1 GB・一部が同じ」）。</summary>
    public string VideoSummaryText => $"{Files.Count:N0} 本・{MoveExecutor.FormatBytes(Files.Sum(f => f.File.Size))}{(SimilarVideo?.HasPart == true ? "・一部が同じ" : "")}";

    /// <summary>似ている画像の組なら、その組（中身は違う。自動で選ぶ・フォルダーでまとめて選ぶ・無視の対象にしない）。</summary>
    public SimilarImageSet? Similar { get; }

    public bool IsSimilar => Similar is not null || SimilarVideo is not null;

    /// <summary>中身が同じ組（似ている画像の組ではない）。</summary>
    public bool IsExact => !IsSimilar;

    /// <summary>
    /// ファイルごとに絵のカードを並べる（2026-11-24 ユーザー指摘「重複画面では両方のサムネイルを表示してほしい。また、サイズも出してほしい」）。
    /// 似ている画像の組に加えて、中身が同じ画像・動画の組も。前は見本の絵を 1 つとファイルの行だった（2026-11-10「一つの要素で幅を取りすぎ」）。
    /// 絵のないファイル（音声・書庫など）の組は、今までどおり行で並べる（行にも大きさを出す）。
    /// </summary>
    public bool UsesCards => IsSimilar || Files.Any(f => f.Category is FileCategory.Image or FileCategory.Video);

    public ObservableCollection<DuplicateFileRow> Files { get; } = [];

    /// <summary>
    /// 組の見本（最初のファイル）。中身が同じなのでサムネイルは組に 1 つだけ出す
    /// （2026-11-10 ユーザー指摘「重複ファイルは一つの要素で幅を取りすぎ」: ファイルごとのカードをやめ、1 行ずつにした）。
    /// </summary>
    public DuplicateFileRow? Cover => Files.Count == 0 ? null : Files[0];

    public string HeaderText => IsBusy ? $"{SizeText} ・ ごみ箱へ移しています"
        : DecisionText is { Length: > 0 } decision ? $"{SizeText} ・ {decision}"
        : SizeText;

    /// <summary>無視した組（2026-11-21 ユーザー希望「重複で無視する組みを選べるようにしたい」。覚えておき、次に探しても出さない）。</summary>
    public bool IsIgnored { get; private set; }

    /// <summary>右クリックの「この組を無視する」を出すか（似ている画像の組は無視の対象にしない）。</summary>
    public bool CanIgnore => !IsIgnored; // 2026-11-24: 似ている画像の組も無視できる

    private bool _isBusy;

    /// <summary>
    /// ごみ箱へ移している（順番を待っている）組（2026-11-21 ユーザー指摘「重複削除中に新たな重複削除ができない」: 移している間もほかの組は選べるようにしたので、
    /// 移している組だけは選びを変えさせない）。
    /// </summary>
    public bool IsBusy
    {
        get => _isBusy;
        internal set
        {
            if (SetProperty(ref _isBusy, value))
                OnPropertyChanged(nameof(HeaderText));
        }
    }

    internal void SetIgnored(bool ignored)
    {
        IsIgnored = ignored;
        OnPropertyChanged(nameof(IsIgnored));
        OnPropertyChanged(nameof(CanIgnore));
        Refresh();
    }

    private string SizeText => SimilarVideo is { } video
        ? $"一致 {RangeText(video.MinScore, video.MaxScore)}・{VideoLengthText()}"
        : Similar is { } similar
        ? $"似ている画像 {Files.Count:N0} 件 ・ 一致度 {RangeText(similar.MinScore, similar.MaxScore)} ・ 中身は違います（自動では選びません）"
        : $"{Files.Count:N0} 件 ・ 1 件 {MoveExecutor.FormatBytes(Set.Size)} ・ 1 件だけ残すと {MoveExecutor.FormatBytes(Set.Size * (Files.Count - 1))} 空く";

    private string VideoLengthText()
    {
        if (Files.Any(f => f.File.PartAt is not null))
            return "一部が同じ";
        var seconds = Files.Select(f => f.File.Video?.Seconds ?? 0).DefaultIfEmpty().ToList();
        return $"長さの差 {seconds.Max() - seconds.Min():0.0} 秒";
    }

    private static string RangeText(float min, float max)
    {
        var (low, high) = (LibraryService.SimilarityText(min), LibraryService.SimilarityText(max));
        return low == high ? high : $"{low}〜{high}";
    }

    /// <summary>決め方（2026-11-20 重複画面の段階②）。</summary>
    public DuplicateDecision Decision { get; private set; }

    /// <summary>自動で選んだときの理由（決まったならその規則、決まっていなければその訳）。</summary>
    public string? Reason { get; private set; }

    /// <summary>「この組は全部残す」にした（わざと 2 件以上持ちたい組を、決まっていない組から外す）。</summary>
    public bool KeepAll { get; private set; }

    /// <summary>
    /// 決まった組: 選ばれていないファイル（保管を除く）が 1 件以下の組、または「この組は全部残す」にした組。
    /// 選びの状態から求めるので、別に持つのは「全部残す」の印だけ（2026-11-20 重複画面の段階②）。
    /// </summary>
    public bool IsDecided => KeepAll || IsDecidedBySelection;

    /// <summary>選ばれていないファイル（保管を除く）が 1 件以下（「全部残す」の印は見ない）。</summary>
    internal bool IsDecidedBySelection => Files.Count(f => !f.IsChecked && !f.IsKept) <= 1;

    /// <summary>
    /// 見出しのうしろの決め方（「理由: ライブラリ（整理対象）」「決まっていない: 同じ日時」「手で選んだ」など）。行を押して決めた組は「手で選んだ」
    /// （2026-11-21 まで「手で決めた」。ユーザー指摘「手で決めたとかいう謎の理由」で、まとめて選ぶ操作・「これだけ残す」は操作の名前を理由に出すようにした）。
    /// </summary>
    public string DecisionText => IsIgnored ? "無視している" : Decision switch
    {
        DuplicateDecision.Auto => IsDecided ? $"理由: {Reason}" : $"決まっていない: {Reason}",
        DuplicateDecision.Manual => KeepAll ? "全部残す"
            : IsDecided ? (Reason is null ? "手で選んだ" : $"理由: {Reason}")
            : Reason is null ? "手で選んだ（まだ決まっていない）" : $"決まっていない: {Reason}",
        _ => "",
    };

    private bool _isDimmed;

    /// <summary>今の絞り込み（決まっていない・決まった）に合わなくなった組。ページを送るか絞り込みを選び直すまで、消さずに薄く出す（押し間違えないように）。</summary>
    public bool IsDimmed
    {
        get => _isDimmed;
        set => SetProperty(ref _isDimmed, value);
    }

    internal void SetDecision(DuplicateDecision decision, string? reason = null, bool keepAll = false)
    {
        (Decision, Reason, KeepAll) = (decision, reason, keepAll);
        Refresh();
    }

    /// <summary>見出しと「残す」の札を出し直す（選びが変わったとき）。</summary>
    internal void Refresh()
    {
        OnPropertyChanged(nameof(HeaderText));
        OnPropertyChanged(nameof(DecisionText));
        OnPropertyChanged(nameof(IsDecided));
        foreach (var file in Files)
            file.RaiseBadges();
    }

    /// <summary>残すファイルを上にする（自動で選んだときだけ。手で選びを変えたときは並べ替えない。行が動くと押し間違えるため）。</summary>
    internal void MoveKeptFirst()
    {
        var oldCover = Cover;
        var order = Files.OrderBy(f => f.IsChecked ? 1 : 0).ToList(); // 同じ札の中は今の順のまま
        for (var i = 0; i < order.Count; i++)
        {
            var at = Files.IndexOf(order[i]);
            if (at != i)
                Files.Move(at, i);
        }
        if (!IsSimilar && Cover is { HasThumbnail: false } cover && oldCover is { HasThumbnail: true } && cover != oldCover)
            cover.SetThumbnail(oldCover.Thumbnail); // 中身が同じなので見本の絵も同じ（読み直さない）
        OnPropertyChanged(nameof(Cover));
    }

    /// <summary>絞り込みの種類（組のファイルは中身が同じなので、最初のファイルで決める）。</summary>
    public string KindLabel => IsSimilarVideo ? ShellViewModel.SimilarVideoKind : IsSimilar ? ShellViewModel.SimilarKind : Files.Count == 0 ? "そのほか" : ShellViewModel.DuplicateKindOf(Files[0].Category);
}

/// <summary>
/// 重複ファイルの画面（v1.12.0。2026-11-10 ユーザー希望「重複ファイルがないか探して一覧に出す機能が欲しい。作ってもらった html みたいな UI で、
/// その UI 上で削除することができるようにしたい」）。組ごとにカードを横に並べ、チェックしたものを確認のあとでごみ箱へ移す。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>1 ページに出す組の数（サムネイルを作るのは今のページだけ）。</summary>
    public const int DuplicatePageSize = 30;

    /// <summary>似ている画像の組の種類（2026-11-24。「すべて」には入れず、左のツリーで別に選ぶ）。</summary>
    public const string SimilarKind = "似ている画像";

    public static readonly IReadOnlyList<string> DuplicateKinds = ["すべて", "画像", "動画", "音声", "そのほか", SimilarKind, SimilarVideoKind];

    /// <summary>
    /// 似ている画像の組（2026-11-24 ユーザー希望「Pocket 版のベクトル分析で一致度 90% 以上のも候補に出してほしい」）。中身が同じ組（_duplicateRows）とは
    /// 別に持ち、自動で選ぶ・フォルダーの組・無視はこちらにかけない（中身が違うものを規則で消さないように。1 件ずつ手で選ぶ）。
    /// </summary>
    private readonly List<DuplicateGroupRow> _similarRows = [];

    /// <summary>似ている画像も探すか（設定に覚える。既定は探す）。</summary>
    [ObservableProperty]
    public partial bool FindSimilarImages { get; set; } = true;

    partial void OnFindSimilarImagesChanged(bool value) => SaveSettings();

    /// <summary>今探している手順の数（似ている画像も探すときは 4）。</summary>
    private int _duplicateSteps = DuplicateProgress.Steps;

    public bool IsDuplicatesPage => SelectedNav?.IsDuplicates == true;

    private DuplicateScan? _duplicateScan;
    private readonly List<DuplicateGroupRow> _duplicateRows = [];
    private List<DuplicateGroupRow> _duplicateShown = [];
    private int _duplicatePage;
    private BackgroundJob? _duplicateJob;

    /// <summary>
    /// 重複を探すフォルダー（2026-11-10 ユーザー希望「任意のフォルダだけを選んで探すようにしてほしい」）。
    /// ライブラリに登録していないフォルダーでもよい。設定に覚える。
    /// </summary>
    private readonly List<string> _duplicateFolders = [];

    /// <summary>探すフォルダー（画面のチップ）。完全バックアップの先の側には印を付ける。</summary>
    public IReadOnlyList<DuplicateFolderChip> DuplicateFolders =>
        [.. _duplicateFolders.Select(f => new DuplicateFolderChip(f, DuplicateFolderDisplay?.Invoke(f) ?? f, IsDuplicateBackupTarget(f), IsDuplicateKeepFolder(f), !_duplicateOffFolders.Contains(f)))];

    /// <summary>
    /// 完全バックアップの先の今の場所（2026-11-20 重複画面の段階①。重複の画面に入ったとき・フォルダーを足すときに裏で読み直す。まだ読んでいなければ null）。
    /// 先の側は元と全部同じなのですべてが重複に出て、間違えて元の側を消すと、次のバックアップで先の側も消える。そのため探す範囲から外す。
    /// </summary>
    private IReadOnlyList<string>? _duplicateBackupTargets;

    /// <summary>探すフォルダーが完全バックアップの先（かその中）か（読んだ先の場所か、前に探したときに外した場所）。</summary>
    private bool IsDuplicateBackupTarget(string folder) =>
        LibraryService.IsInsideAny(folder, _duplicateBackupTargets ?? [])
        || _duplicateScan?.BackupTargets.Contains(folder, StringComparer.OrdinalIgnoreCase) == true;

    /// <summary>
    /// 完全バックアップの先の場所を裏で読み直し、チップの印を直す（ドライブへの問い合わせは画面のスレッドでしない。フリーズ対策 #3 と同じ）。読んだ場所を返す。
    /// </summary>
    public async Task<IReadOnlyList<string>> LoadDuplicateBackupTargetsAsync()
    {
        var load = ++_duplicateBackupTargetsLoad;
        var targets = await Task.Run(_library.MirrorTargetFolders);
        if (load == _duplicateBackupTargetsLoad) // あとから始めた読み直しがあれば、そちらを使う（ドライブの問い合わせが遅いと、前の結果があとに届くことがある）
        {
            _duplicateBackupTargets = targets;
            OnPropertyChanged(nameof(DuplicateFolders));
        }
        return targets;
    }

    private int _duplicateBackupTargetsLoad;

    /// <summary>画面書き出し用: チップの表記を差し替える（利用者のフォルダー名を画像に写さない）。</summary>
    internal Func<string, string>? DuplicateFolderDisplay { get; set; }

    public bool HasDuplicateFolders => _duplicateFolders.Count > 0;

    public bool CanFindDuplicates => CanChangeDuplicateFolders && ChosenDuplicateFolders.Count > 0;

    /// <summary>探している・移している間はフォルダーを変えられない。</summary>
    public bool CanChangeDuplicateFolders => !IsFindingDuplicates && !IsRecyclingDuplicates && !IsAutoSelectingDuplicates;

    /// <summary>
    /// 選ぶ操作（自動で選ぶ・「『A』を残す」・右クリックのまとめて選ぶ操作・無視する・ごみ箱へ移す）ができるか。2026-11-21 ユーザー指摘「重複削除中に新たな重複削除が
    /// できない気がする。〇〇を残すボタンを推せない」: ごみ箱へ移している間もできる（移している組は IsBusy で触らせない。次に移す分は前の分のあとで移す）。
    /// </summary>
    public bool CanSelectDuplicates => !IsFindingDuplicates && !IsAutoSelectingDuplicates;

    [RelayCommand]
    private async Task AddDuplicateFolder()
    {
        if (!CanChangeDuplicateFolders)
            return;
        var picked = _dialogs.PickFolders("重複を探すフォルダー"); // 2026-11-21: 複数選べる
        if (picked.Count == 0)
            return;
        var targets = await LoadDuplicateBackupTargetsAsync(); // 完全バックアップの先かを、今の場所で確かめる
        foreach (var path in picked)
            AddDuplicateFolderPath(path, targets);
    }

    /// <summary>
    /// 探すフォルダーを足す（テスト・画面書き出し用にも使う）。同じフォルダーは足さない。
    /// 完全バックアップの先かその中は足さない（2026-11-20 重複画面の段階①。backupTargets は今読んだ先の場所。渡さず、まだ読んでいなければここで読む）。
    /// </summary>
    public void AddDuplicateFolderPath(string path, IReadOnlyList<string>? backupTargets = null)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (_duplicateFolders.Any(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)))
        {
            SetDuplicateFolderOn(full, true); // もうあるフォルダーを選び直した: チェックを外してあれば付ける
            return;
        }
        if (LibraryService.IsInsideAny(full, backupTargets ?? (_duplicateBackupTargets ??= _library.MirrorTargetFolders())))
        {
            StatusText = "完全バックアップの先なので探しません。元のフォルダーで探してください";
            return;
        }
        _duplicateFolders.Add(full);
        _duplicateExcludedFolders.RemoveAll(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase)); // わざわざ探すフォルダーにしたので、除外はやめる
        OnDuplicateFoldersChanged();
    }

    [RelayCommand]
    private void RemoveDuplicateFolder(string? path)
    {
        if (path is null || !CanChangeDuplicateFolders)
            return;
        _duplicateOffFolders.Remove(path);
        _duplicateKeepFolders.RemoveAll(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase)); // チップを外したら残す側の印も消す（2026-11-20 段階③）
        if (_duplicateFolders.RemoveAll(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) > 0)
            OnDuplicateFoldersChanged();
    }

    /// <summary>フォルダーを変えたら前の結果は消す（別の範囲の結果を残すと紛らわしいので）。</summary>
    private void OnDuplicateFoldersChanged()
    {
        DropDuplicateExcludedOutsideFolders(); // 外した探すフォルダーの中の除外は、もう要らない（2026-11-21）
        _duplicateScan = null;
        ClearSimilarVideos();
        _duplicateRows.Clear();
        _duplicateIgnoredRows.Clear();
        _duplicatePage = 0;
        ResetDuplicatePairs();
        OnPropertyChanged(nameof(DuplicateFolders));
        OnPropertyChanged(nameof(HasDuplicateFolders));
        OnPropertyChanged(nameof(DuplicateExcludedFolders));
        OnPropertyChanged(nameof(HasDuplicateExcludedFolders));
        ShowDuplicates();
        SaveSettings();
    }

    /// <summary>今のページの組。</summary>
    public ObservableCollection<DuplicateGroupRow> DuplicateGroups { get; } = [];

    [ObservableProperty]
    public partial bool IsFindingDuplicates { get; private set; }

    [ObservableProperty]
    public partial string DuplicateProgressText { get; private set; } = "";

    [ObservableProperty]
    public partial double DuplicateProgressPercent { get; private set; }

    [ObservableProperty]
    public partial bool IsDuplicateProgressIndeterminate { get; private set; }

    [ObservableProperty]
    public partial string DuplicateProgressCurrent { get; private set; } = "";

    /// <summary>進み具合の 2 行目（件数・大きさ・残り時間）。</summary>
    [ObservableProperty]
    public partial string DuplicateProgressDetail { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeDuplicateFolders), nameof(CanFindDuplicates))]
    public partial bool IsRecyclingDuplicates { get; private set; }

    [ObservableProperty]
    public partial string DuplicateKind { get; set; } = "すべて";

    partial void OnDuplicateKindChanged(string value)
    {
        if (!_settingDuplicateDir)
            _duplicateDirKey = null; // 2026-11-24: 種類を選んだらフォルダーの絞り込みは外す
        _similarVideoKey = null;
        if (value != "すべて")
            _duplicatePairKey = null; // ツリーで選べるのは 1 つだけ: 種類を選んだらフォルダーの組の絞り込みは外す（2026-11-20 段階③）
        _duplicatePage = 0;
        ShowDuplicates();
    }

    /// <summary>種類の絞り込みのボタン（数つき。0 組の種類は出さない。「すべて」は常に出す）。</summary>
    public IReadOnlyList<DuplicateKindOption> DuplicateKindOptions => DuplicateKinds
        .Select(k => new DuplicateKindOption(k, k == DuplicateKind, k switch
        {
            "すべて" => _duplicateRows.Count,
            SimilarKind => _similarRows.Count,
            SimilarVideoKind => _similarVideoRows.Count,
            _ => _duplicateRows.Count(g => g.KindLabel == k),
        }))
        .Where(o => o.Label == "すべて" || o.Count > 0 || o.IsSelected)
        .ToList();

    [RelayCommand]
    private void SetDuplicateKind(string? kind)
    {
        if (kind is null || !DuplicateKinds.Contains(kind))
            return;
        if (kind == DuplicateKind && (_duplicatePairKey is not null || _duplicateDirKey is not null || _similarVideoKey is not null))
        {
            _similarVideoKey = null;
            _duplicateDirKey = null;
            // フォルダーの組で絞っている間に「すべての種類」を選んだ: 組み合わせの絞り込みを外す
            _duplicatePairKey = null;
            _duplicatePage = 0;
            ShowDuplicates();
            return;
        }
        DuplicateKind = kind;
    }

    public bool HasDuplicateResult => _duplicateScan is not null;

    public bool HasDuplicateGroups => _duplicateShown.Count > 0;

    /// <summary>探したが、今の絞り込みでは 1 組もない。</summary>
    public bool IsDuplicateEmpty => _duplicateScan is not null && !IsFindingDuplicates && _duplicateShown.Count == 0;

    public string DuplicateFindButtonText => _duplicateScan is null ? "重複を探す" : "探し直す";

    /// <summary>上のカードの見出し。</summary>
    public string DuplicateTitle
    {
        get
        {
            if (IsFindingDuplicates)
                return "重複を探しています…";
            if (_duplicateScan is not { } scan)
                return "重複ファイルを探す";
            if (scan.Cancelled)
                return "探すのを中止しました";
            if (_duplicateRows.Count == 0 && _similarRows.Count == 0 && _similarVideoRows.Count == 0)
                return "重複はありません" + LockedDuplicateText;
            var files = _duplicateRows.Sum(g => g.Files.Count);
            var title = $"重複 {_duplicateRows.Count:N0} 組（{files:N0} 件）";
            if (_similarRows.Count > 0)
                title += $" ・ {SimilarKind} {_similarRows.Count:N0} 組";
            return (_similarVideoRows.Count > 0 ? $"{title} ・ {SimilarVideoKind} {_similarVideoRows.Count:N0} 組" : title) + LockedDuplicateText;
        }
    }

    private string LockedDuplicateText => _lockedDuplicates > 0 ? $"（ほかに、鍵付きのコレクションの作品を含む {_lockedDuplicates:N0} 組）" : "";

    /// <summary>上のカードの説明。</summary>
    public string DuplicateDetail
    {
        get
        {
            if (IsFindingDuplicates)
                return "大きさが同じファイルだけを読み比べます。" + (_duplicateSteps > DuplicateProgress.Steps ? "そのあと、画像を AI で調べて似ている画像を探します。" : "")
                    + "中止しても、読んだ分は覚えておき次は続きから探します。";
            if (_duplicateScan is not { } scan)
                return _duplicateFolders.Count == 0
                    ? "「＋ フォルダーを足す…」で探すフォルダーを選んでください。2 つ以上選ぶと、フォルダーをまたいだ重複も探します。ファイルは読むだけで、探すときは何も変えません。"
                    : ChosenDuplicateFolders.Count == 0 ? "探すフォルダーにチェックを入れてください。"
                    : "選んだフォルダーの中から、中身がまったく同じファイルを探します。ファイルは読むだけで、探すときは何も変えません。";
            if (scan.Cancelled)
                return "読んだ分は覚えたので、次は続きから探します。";
            var parts = new List<string>();
            if (_duplicateRows.Count > 0)
                parts.Add($"1 件ずつ残すと {MoveExecutor.FormatBytes(_duplicateRows.Sum(g => g.Set.Size * (g.Files.Count - 1)))} 空きます。ごみ箱へ移すものを選んでください");
            else
                parts.Add($"ファイル {scan.Files:N0} 件を比べ、中身が同じものはありませんでした");
            if (scan.Unreadable.Count > 0)
                parts.Add($"読めなかったファイル {scan.Unreadable.Count:N0} 件は比べていません");
            if (scan.SimilarProblem is { } problem)
                parts.Add(problem);
            else if (scan.SearchedSimilar)
                parts.Add(_similarRows.Count > 0
                    ? $"画像 {scan.SimilarImages:N0} 枚を AI で比べ、一致度 90% 以上の{SimilarKind}が {_similarRows.Count:N0} 組ありました（左の「{SimilarKind}」）"
                    : $"画像 {scan.SimilarImages:N0} 枚を AI で比べ、一致度 90% 以上の{SimilarKind}はありませんでした");
            if (scan.SimilarUnreadable > 0)
                parts.Add($"読めなかった画像 {scan.SimilarUnreadable:N0} 枚は似ているかを比べていません");
            parts.AddRange(SimilarVideoDetails(scan));
            if (scan.MissingFolders.Count > 0)
                parts.Add($"見つからないフォルダー {scan.MissingFolders.Count:N0} 件は探していません（{scan.MissingFolders[0]}）");
            if (scan.BackupTargets.Count > 0)
                parts.Add($"完全バックアップの先 {scan.BackupTargets.Count:N0} か所は探していません（元と同じ中身なので、元のフォルダーで探してください）");
            if (_duplicateScannedFolders is { } scanned && _duplicateFolders.Except(scanned, StringComparer.OrdinalIgnoreCase).Count() is > 0 and var off)
                parts.Add($"チェックを外していたフォルダー {off:N0} か所は探していません");
            if (_duplicateExcludedFolders.Count > 0)
                parts.Add($"除外したフォルダー {_duplicateExcludedFolders.Count:N0} か所の中は探していません");
            if (_duplicateIgnoredRows.Count > 0)
                parts.Add($"無視した {_duplicateIgnoredRows.Count:N0} 組は出していません（「{DuplicateIgnoredFilter}」で見られます）");
            return string.Join("。", parts) + "。";
        }
    }

    public string DuplicatePageText
    {
        get
        {
            var pages = Math.Max(1, (int)Math.Ceiling(_duplicateShown.Count / (double)DuplicatePageSize));
            return $"{_duplicatePage + 1} / {pages} ページ（{_duplicateShown.Count:N0} 組）";
        }
    }

    public bool CanPrevDuplicatePage => _duplicatePage > 0;

    /// <summary>ページ送りを出すか（2026-11-14: 1 ページだけなら出さない）。</summary>
    public bool HasDuplicatePages => _duplicateShown.Count > DuplicatePageSize;

    public bool CanNextDuplicatePage => (_duplicatePage + 1) * DuplicatePageSize < _duplicateShown.Count;

    /// <summary>選んだファイル（ごみ箱へ移している組のものは除く。2026-11-21）。</summary>
    private IEnumerable<DuplicateFileRow> CheckedDuplicates => AllDuplicateRows.Where(g => !g.IsBusy).SelectMany(g => g.Files).Where(f => f.IsChecked);

    /// <summary>中身が同じ組と、似ている画像の組（2026-11-24）。</summary>
    private IEnumerable<DuplicateGroupRow> AllDuplicateRows => _duplicateRows.Concat(_similarRows).Concat(_similarVideoRows);

    public bool HasDuplicateSelection => CheckedDuplicates.Any();

    public string DuplicateSelectionText
    {
        get
        {
            var selected = CheckedDuplicates.ToList();
            return selected.Count == 0
                ? "ごみ箱へ移すファイルを選んでください"
                : $"選んだ {selected.Count:N0} 件（{MoveExecutor.FormatBytes(selected.Sum(f => f.File.Size))}）";
        }
    }

    public string DuplicateRecycleButtonText
    {
        get
        {
            var count = CheckedDuplicates.Count();
            return count == 0 ? "ごみ箱へ移す…" : $"{count:N0} 件をごみ箱へ移す…";
        }
    }

    internal static string DuplicateKindOf(FileCategory category) => category switch
    {
        FileCategory.Image => "画像",
        FileCategory.Video => "動画",
        FileCategory.Audio => "音声",
        _ => "そのほか",
    };

    [RelayCommand]
    private async Task FindDuplicatesAsync()
    {
        if (!CanChangeDuplicateFolders)
            return;
        if (_duplicateFolders.Count == 0)
        {
            StatusText = "探すフォルダーを足してください";
            return;
        }
        var folders = ChosenDuplicateFolders;
        if (folders.Count == 0)
        {
            StatusText = "探すフォルダーにチェックを入れてください";
            return;
        }
        await RunDuplicateSearchAsync(new(folders, DuplicateFoldersToSkip(folders), FindSimilarImages));
    }

    private const string DuplicateJobs = "duplicates";

    /// <summary>探す範囲（閉じても続けられるように、裏の作業の列に残す。読んだ結果は DB が覚えているので、続きは読んでいないものから）。</summary>
    private sealed record DuplicateSearch(IReadOnlyList<string> Folders, IReadOnlyList<string> Excluded, bool FindSimilar);

    /// <summary>前に閉じたときに途中だった「重複を探す」を、続きから探す（最後に始めたものだけ）。</summary>
    private async Task ResumeDuplicatesAsync()
    {
        if (Jobs.Queue.TakeUnfinished(DuplicateJobs) is [.., { Mark: { } mark }] && CanChangeDuplicateFolders
            && JsonSerializer.Deserialize<DuplicateSearch>(mark) is { Folders.Count: > 0 } search)
            await RunDuplicateSearchAsync(search);
    }

    private async Task RunDuplicateSearchAsync(DuplicateSearch search)
    {
        var (folders, excluded, findSimilar) = search;
        ClearSimilarVideos();
        DuplicateScan? found = null;
        _duplicateSteps = findSimilar ? LibraryService.SimilarStep : DuplicateProgress.Steps;
        IsFindingDuplicates = true;
        IsDuplicateProgressIndeterminate = true;
        DuplicateProgressText = $"手順 1 / {_duplicateSteps}　ファイルを数える";
        DuplicateProgressDetail = "";
        DuplicateProgressCurrent = "";
        _duplicateStepStart = null;
        DuplicateProgressPercent = 0;
        RaiseDuplicateState();
        var activity = BeginActivity("重複を探しています…", CancelDuplicatesCommand);
        JobTurns? running = null;
        try
        {
            var progress = new ThrottledProgress<DuplicateProgress>(p =>
            {
                ShowDuplicateProgress(p);
                // 右下のパネル: 手順・割合・件数と残り時間（重複の画面と同じ内容）
                activity.Text = $"重複を探しています（手順 {p.Step} / {_duplicateSteps} {p.Phase}）";
                activity.Percent = p.TotalFiles == 0 ? null : Percent(p);
                activity.Detail = DuplicateProgressDetail;
                running?.Report(activity.Percent, $"手順 {p.Step} / {_duplicateSteps} {p.Phase}");
            });
            // 裏の作業の列に乗せる（1 ファイルごとに順番をもらう。同じディスクを読むほかの作業とは、かわりばんこにならない）
            DuplicateScan? scan = null;
            ExceptionDispatchInfo? thrown = null;
            var job = _duplicateJob = Jobs.Queue.AddOnce("重複を探す", JobPriority.Started, turns =>
            {
                running = turns;
                try
                {
                    JobDisks.Forget(); // 外付けのディスクは、つなぎ直すと番号が変わる
                    scan = _library.FindDuplicates(folders, excluded, findSimilar, progress, turns.Cancel, new JobReads(turns));
                }
                catch (Exception ex)
                {
                    thrown = ExceptionDispatchInfo.Capture(ex);
                    throw new JobFailedException(ex.Message);
                }
                return Task.CompletedTask;
            }, DuplicateJobs, JsonSerializer.Serialize(search));
            activity.Job = job;
            await job.Completion;
            thrown?.Throw();
            // 始まる前に止めたときは、結果がない
            scan ??= new DuplicateScan([], 0, [], true, [], []);
            _duplicateScannedFolders = folders;
            _duplicateLocked = await Task.Run(() => _library.LockedFiles());
            ApplyDuplicateScan(found = scan);
            RememberDuplicates();
            StatusText = scan.Cancelled ? "重複を探すのを中止しました（次は続きから探します）" : DuplicateTitle;
        }
        finally
        {
            EndActivity(activity);
            IsFindingDuplicates = false;
            _duplicateJob = null;
            RaiseDuplicateState();
        }
        if (SearchesVideos && found is { Cancelled: false })
            SimilarVideosFound = RunSimilarVideosAsync(search, found); // 待たない（この間も、探し直す・選ぶはできる）
    }

    /// <summary>テスト・画面書き出し用: その場で探す。</summary>
    public void FindDuplicates()
    {
        var folders = _duplicateScannedFolders = ChosenDuplicateFolders;
        _duplicateLocked = _library.LockedFiles();
        ApplyDuplicateScan(_library.FindDuplicates(folders, DuplicateFoldersToSkip(folders), FindSimilarImages));
        if (SearchesVideos)
            ApplySimilarVideos(_library.FindSimilarVideos(_duplicateScan!));
        RaiseDuplicateState();
    }

    [RelayCommand]
    private void CancelDuplicates()
    {
        if (_duplicateJob is { } job)
            Jobs.Queue.Stop(job);
    }

    private static double Percent(DuplicateProgress p) =>
        p.TotalBytes > 0 ? 100.0 * p.DoneBytes / p.TotalBytes : p.TotalFiles > 0 ? 100.0 * p.DoneFiles / p.TotalFiles : 0;

    /// <summary>今の手順を始めた時刻と、そのときの量（残り時間の見込みに使う）。</summary>
    private (int Step, DateTime At, double Done)? _duplicateStepStart;

    /// <summary>
    /// 進み具合を出す（2026-11-10 ユーザー指摘「進捗率が分からないの不便」）。
    /// 手順の番号（1 / 3 …）と、その手順の割合を数字で出し、読む手順では残り時間の見込みも出す。数える手順は全体の数が分からないので数だけ。
    /// </summary>
    private void ShowDuplicateProgress(DuplicateProgress p) => ShowDuplicateProgress(p, DateTime.UtcNow);

    public void ShowDuplicateProgress(DuplicateProgress p, DateTime now)
    {
        var step = p.Step > 0 ? $"手順 {p.Step} / {Math.Max(_duplicateSteps, p.Step)}　" : "";
        if (p.TotalFiles == 0)
        {
            IsDuplicateProgressIndeterminate = true;
            DuplicateProgressPercent = 0;
            DuplicateProgressText = $"{step}{p.Phase}";
            DuplicateProgressDetail = p.DoneFiles > 0 ? $"{p.DoneFiles:N0} 件見つけました（数え終わるまで割合は出せません）" : "";
            DuplicateProgressCurrent = p.Current;
            return;
        }
        var percent = Percent(p);
        IsDuplicateProgressIndeterminate = false;
        DuplicateProgressPercent = percent;
        DuplicateProgressText = $"{step}{p.Phase}　{Math.Floor(percent):0}%";
        var parts = new List<string> { $"{p.DoneFiles:N0} / {p.TotalFiles:N0} 件" };
        if (p.TotalBytes > 0)
            parts.Add($"{MoveExecutor.FormatBytes(p.DoneBytes)} / {MoveExecutor.FormatBytes(p.TotalBytes)}");
        if (RemainingText(p, percent, now) is { } remaining)
            parts.Add(remaining);
        DuplicateProgressDetail = string.Join("  ・  ", parts);
        DuplicateProgressCurrent = p.Current;
    }

    /// <summary>画面書き出し用: 探している途中の画面（架空の進み具合。2 回出して残り時間まで出す）。</summary>
    public void ShowFindingForSnapshot()
    {
        IsFindingDuplicates = true;
        RaiseDuplicateState();
        var t0 = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
        ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 1_200, 4_800, 150L << 20, 600L << 20, @"E:\架空の写真\2024\IMG_0001.jpg", 2), t0);
        ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 2_400, 4_800, 300L << 20, 600L << 20, @"E:\架空の写真\2024\IMG_2400.jpg", 2), t0.AddMinutes(3));
    }

    /// <summary>残り時間の見込み（その手順を始めてから 3 秒たち、少しでも進んでから）。</summary>
    private string? RemainingText(DuplicateProgress p, double percent, DateTime now)
    {
        if (_duplicateStepStart is not { } start || start.Step != p.Step)
        {
            _duplicateStepStart = (p.Step, now, percent);
            return null;
        }
        var elapsed = now - start.At;
        var progressed = percent - start.Done;
        if (elapsed < TimeSpan.FromSeconds(3) || progressed <= 0)
            return "残り時間を計っています";
        var left = TimeSpan.FromSeconds(elapsed.TotalSeconds * (100 - percent) / progressed);
        return "残り " + FormatRemaining(left);
    }

    public static string FormatRemaining(TimeSpan left) => left.TotalSeconds switch
    {
        < 60 => "1 分以内",
        < 3600 => $"約 {Math.Ceiling(left.TotalMinutes):0} 分",
        _ => $"約 {(int)left.TotalHours} 時間 {left.Minutes} 分",
    };

    /// <summary>鍵付きのコレクションの作品のファイル（探し終えたときに裏で読む）と、それを含むので出さなかった組の数。</summary>
    private LockedFiles _duplicateLocked = LockedFiles.None;
    private int _lockedDuplicates;

    private bool IsLockedDuplicate(IEnumerable<DuplicateFile> files)
    {
        if (!files.Any(f => _duplicateLocked.Contains(f.FullPath)))
            return false;
        _lockedDuplicates++;
        return true;
    }

    private void ApplyDuplicateScan(DuplicateScan scan)
    {
        _duplicateScan = scan;
        _duplicateRows.Clear();
        _duplicateIgnoredRows.Clear();
        _lockedDuplicates = 0;
        foreach (var set in scan.Sets)
        {
            if (IsLockedDuplicate(set.Files))
                continue;
            var group = new DuplicateGroupRow(set);
            foreach (var file in set.Files)
            {
                var row = new DuplicateFileRow(file, group, CanCheckDuplicate, OnDuplicateRowToggled, RequestDuplicateThumbnail,
                    DuplicateFolderText(DuplicateFileRow.FolderTextOf(file)));
                row.SetKeepSide(IsInDuplicateKeepFolder(file.FullPath));
                group.Files.Add(row);
            }
            if (IsIgnoredDuplicate(set)) // 2026-11-21: 無視した組は「無視した」でだけ出す
            {
                group.SetIgnored(true);
                _duplicateIgnoredRows.Add(group);
            }
            else
                _duplicateRows.Add(group);
        }
        _similarRows.Clear();
        foreach (var similar in scan.SimilarSets)
        {
            if (IsLockedDuplicate(similar.Files))
                continue;
            var group = new DuplicateGroupRow(similar);
            foreach (var file in similar.Files)
            {
                var row = new DuplicateFileRow(file, group, CanCheckDuplicate, OnDuplicateRowToggled, RequestDuplicateThumbnail,
                    DuplicateFolderText(DuplicateFileRow.FolderTextOf(file)));
                row.SetKeepSide(IsInDuplicateKeepFolder(file.FullPath));
                group.Files.Add(row);
            }
            if (IsIgnoredDuplicate(group.Set)) // 2026-11-24: 似ている画像の組も無視できる
            {
                group.SetIgnored(true);
                _duplicateIgnoredRows.Add(group);
            }
            else
                _similarRows.Add(group);
        }
        _similarVideoRows.Clear();
        if ((DuplicateKind == SimilarKind && _similarRows.Count == 0) || DuplicateKind == SimilarVideoKind)
            DuplicateKind = "すべて";
        _duplicatePage = 0;
        ResetDuplicatePairs();
        ShowDuplicates();
    }

    /// <summary>
    /// 絞り込み（種類・決まっていない／決まった）とページを今の組に当てはめる。anchorFrom を渡すと、その中で今の絞り込みに残る最初の組があるページを出す
    /// （2026-11-20 重複画面の段階②: 「決まっていない」で絞っている間に決めた組はページを送るときに外すので、まだ見ていない組を飛ばさないように）。
    /// </summary>
    private void ShowDuplicates(IReadOnlyList<DuplicateGroupRow>? anchorFrom = null)
    {
        _duplicateShown = DuplicateDecisionFilter == DuplicateIgnoredFilter
            ? [.. DuplicateIgnoredKindRows()] // 無視した組（フォルダーの組の絞り込みはかけない）
            : [.. DuplicateFilteredRows().Where(MatchesDuplicateDecisionFilter)];
        if (anchorFrom is not null)
        {
            var position = new Dictionary<DuplicateGroupRow, int>(_duplicateShown.Count);
            for (var i = 0; i < _duplicateShown.Count; i++)
                position[_duplicateShown[i]] = i;
            if (anchorFrom.Select(g => position.GetValueOrDefault(g, -1)).FirstOrDefault(i => i >= 0, -1) is var index and >= 0)
                _duplicatePage = index / DuplicatePageSize;
        }
        var pages = Math.Max(1, (int)Math.Ceiling(_duplicateShown.Count / (double)DuplicatePageSize));
        _duplicatePage = Math.Clamp(_duplicatePage, 0, pages - 1);
        DuplicateGroups.Clear();
        foreach (var group in _duplicateShown.Skip(_duplicatePage * DuplicatePageSize).Take(DuplicatePageSize))
            DuplicateGroups.Add(group);
        RaiseDuplicateState();
    }

    /// <summary>種類の絞り込みに合う組（「すべて」なら全部）。</summary>
    private IEnumerable<DuplicateGroupRow> DuplicateKindRows() => DuplicateKind switch
    {
        "すべて" => _duplicateRows,
        SimilarKind => _similarRows, // 2026-11-24
        SimilarVideoKind => SimilarVideoKindRows(),
        _ => _duplicateRows.Where(g => g.KindLabel == DuplicateKind),
    };

    /// <summary>無視した組のうち、種類の絞り込みに合うもの（2026-11-21）。</summary>
    private IEnumerable<DuplicateGroupRow> DuplicateIgnoredKindRows() =>
        DuplicateKind == "すべて" ? _duplicateIgnoredRows : _duplicateIgnoredRows.Where(g => g.KindLabel == DuplicateKind);

    /// <summary>今「似ている画像」か「似ている動画」を出しているか（自動で選ぶ・フォルダーの組の帯を隠す。2026-11-24）。</summary>
    public bool IsSimilarKindShown => DuplicateKind is SimilarKind or SimilarVideoKind;

    /// <summary>左のツリーの絞り込み（種類か、フォルダーの組。2026-11-20 段階③）に合う組。</summary>
    private IEnumerable<DuplicateGroupRow> DuplicateFilteredRows() => DuplicateKindRows().Where(g => MatchesDuplicatePair(g) && MatchesDuplicateDir(g));

    private bool MatchesDuplicateDecisionFilter(DuplicateGroupRow group) => group.IsIgnored ? DuplicateDecisionFilter == DuplicateIgnoredFilter : DuplicateDecisionFilter switch
    {
        DuplicateIgnoredFilter => false,
        "決まっていない" => !group.IsDecided,
        "決まった" => group.IsDecided,
        _ => true,
    };

    private void RaiseDuplicateState()
    {
        OnPropertyChanged(nameof(HasDuplicateResult));
        OnPropertyChanged(nameof(HasDuplicateGroups));
        OnPropertyChanged(nameof(IsDuplicateEmpty));
        OnPropertyChanged(nameof(DuplicateFindButtonText));
        OnPropertyChanged(nameof(DuplicateTitle));
        OnPropertyChanged(nameof(DuplicateDetail));
        OnPropertyChanged(nameof(DuplicatePageText));
        OnPropertyChanged(nameof(HasDuplicatePages));
        OnPropertyChanged(nameof(CanPrevDuplicatePage));
        OnPropertyChanged(nameof(CanNextDuplicatePage));
        OnPropertyChanged(nameof(DuplicateKindOptions));
        OnPropertyChanged(nameof(IsSimilarKindShown));
        OnPropertyChanged(nameof(IsSimilarVideoKindShown));
        OnPropertyChanged(nameof(IsFindingSimilarVideos));
        OnPropertyChanged(nameof(CanFindDuplicates));
        OnPropertyChanged(nameof(CanChangeDuplicateFolders));
        OnPropertyChanged(nameof(CanSelectDuplicates));
        OnPropertyChanged(nameof(DuplicateCrumbText));
        OnPropertyChanged(nameof(HasDuplicatePairSides));
        OnPropertyChanged(nameof(DuplicatePairText));
        OnPropertyChanged(nameof(DuplicatePairActions));
        RaiseDuplicateTree();
        RaiseDuplicateSelection();
    }

    private void RaiseDuplicateSelection()
    {
        OnPropertyChanged(nameof(HasDuplicateSelection));
        OnPropertyChanged(nameof(DuplicateSelectionText));
        OnPropertyChanged(nameof(DuplicateRecycleButtonText));
        OnPropertyChanged(nameof(DuplicateDecisionOptions));
        // 今の絞り込みに合わなくなった組は、消さずに薄く出す（ページを送るか絞り込みを選び直したときに外す）
        foreach (var group in DuplicateGroups)
            group.IsDimmed = !MatchesDuplicateDecisionFilter(group);
    }

    /// <summary>行を押して選びを変えた: その組は手で選んだ組にする（自動で選ぶで上書きしない。2026-11-20 重複画面の段階②）。</summary>
    private void OnDuplicateRowToggled(DuplicateFileRow row)
    {
        row.Group.SetDecision(DuplicateDecision.Manual);
        RaiseDuplicateSelection();
    }

    /// <summary>チェックを付けてよいか。保管フォルダーのファイルと、組の最後の 1 件は選べない。</summary>
    private bool CanCheckDuplicate(DuplicateFileRow row, bool value)
    {
        if (IsAutoSelectingDuplicates)
        {
            StatusText = "自動で選んでいます。終わってから選んでください";
            return false;
        }
        if (row.Group.IsBusy)
        {
            StatusText = "この組はごみ箱へ移しています。終わってから選んでください";
            return false;
        }
        if (value && row.Group.IsIgnored)
        {
            StatusText = "無視した組です。右クリックの「無視をやめる」で戻してから選んでください";
            return false;
        }
        if (value && row.IsKept)
        {
            StatusText = "保管フォルダーのファイルはごみ箱へ移しません";
            return false;
        }
        if (value && row.Group.Files.All(f => f == row || f.IsChecked))
        {
            StatusText = "組の全部は選べません。1 件は残してください";
            return false;
        }
        return true;
    }

    [RelayCommand]
    private void PrevDuplicatePage()
    {
        if (!CanPrevDuplicatePage)
            return;
        _duplicatePage--;
        ShowDuplicates([.. _duplicateShown.Skip(_duplicatePage * DuplicatePageSize)]);
    }

    [RelayCommand]
    private void NextDuplicatePage()
    {
        if (!CanNextDuplicatePage)
            return;
        _duplicatePage++;
        ShowDuplicates([.. _duplicateShown.Skip(_duplicatePage * DuplicatePageSize)]);
    }

    /// <summary>右クリック「これだけ残す」: 組のほかのファイルを選ぶ（保管フォルダーのものは選ばない）。</summary>
    [RelayCommand]
    private void KeepOnlyDuplicate(DuplicateFileRow? row)
    {
        if (row is null || IsAutoSelectingDuplicates || RefuseUntouchable(row.Group))
            return;
        foreach (var file in row.Group.Files)
            file.SetChecked(file != row && !file.IsKept);
        row.Group.SetDecision(DuplicateDecision.Manual, DuplicateKeepOnlyReason); // 見出しは「理由: これだけ残す」（2026-11-21）
        RaiseDuplicateSelection();
    }

    /// <summary>右クリック「これだけ残す」で決めた組の理由（2026-11-21。前は「手で決めた」）。</summary>
    public const string DuplicateKeepOnlyReason = "これだけ残す";

    /// <summary>
    /// 右クリック「この組は全部残す」（2026-11-20 重複画面の段階②）: 組の選びを全部外し、決まった組にする（わざと 2 件以上持ちたい組を、
    /// 決まっていない組の一覧から外す）。手で決めた組なので、自動で選ぶで上書きしない。
    /// </summary>
    [RelayCommand]
    private void KeepAllDuplicates(DuplicateFileRow? row)
    {
        if (row is null || IsAutoSelectingDuplicates || RefuseUntouchable(row.Group))
            return;
        foreach (var file in row.Group.Files)
            file.SetChecked(false);
        row.Group.SetDecision(DuplicateDecision.Manual, keepAll: true);
        StatusText = "この組は全部残します";
        RaiseDuplicateSelection();
    }

    /// <summary>
    /// 右クリック「このフォルダーの重複をすべて選ぶ」: すべての組から、このフォルダーにあるファイルを選ぶ。
    /// 組のファイルが全部このフォルダーにあるときは、その組は選ばない（どれを残すか決められないため）。ほかの場所のファイルを全部選んでいた組は、
    /// そのはじめの 1 件を外して選ぶ（2026-11-21。前は飛ばしていた）。
    /// まとめて選ぶ操作なので、残す側のファイルは選ばず、安全の確かめを通す（2026-11-20 重複画面の段階③）。決めた組の理由は「フォルダーの重複を選ぶ」
    /// （2026-11-21。前は「手で決めた」で、何で決めたか分からなかった）。
    /// </summary>
    [RelayCommand]
    private async Task SelectDuplicateFolderAsync(DuplicateFileRow? row)
    {
        if (row is null || !CanSelectDuplicates)
            return;
        if (row.IsKeepSide)
        {
            StatusText = "残す側のフォルダーのファイルは、まとめては選びません（1 件ずつなら選べます）";
            return;
        }
        int skipped = 0, keptAll = 0;
        var picks = new List<DuplicatePick>();
        foreach (var group in _duplicateRows.Where(g => !IsUntouchable(g)))
        {
            var inFolder = group.Files.Where(f => f.FolderKey == row.FolderKey && !f.IsKept && !f.IsKeepSide).ToList();
            if (inFolder.Count == 0)
                continue;
            if (group.KeepAll)
            {
                keptAll++;
                continue;
            }
            var keeping = group.Files.Where(f => !inFolder.Contains(f)).ToList(); // ほかの場所（このフォルダーの保管・残す側のファイルも残る）
            if (keeping.Count == 0)
            {
                skipped++;
                continue;
            }
            if (DuplicatePick.Of(group, [.. inFolder.Where(f => !f.IsChecked)], keeping) is { } pick)
                picks.Add(pick);
        }
        if (await SelectDuplicatesInBulkAsync(picks, DuplicatePickFolderReason, DuplicatePickManyReason) is not { } result)
            return;
        StatusText = $"「{row.FolderText}」の重複を {result.Selected:N0} 件選びました"
            + Notes(skipped > 0 ? $"組のファイルが全部このフォルダーにある {skipped:N0} 組は選んでいません" : null,
                RestoredNote(result.Restored), result.RejectedNote, KeptAllNote(keptAll));
    }

    /// <summary>右クリック「このフォルダーの選択を外す」。</summary>
    [RelayCommand]
    private void UnselectDuplicateFolder(DuplicateFileRow? row)
    {
        if (row is null || IsAutoSelectingDuplicates)
            return;
        foreach (var group in _duplicateRows.Where(g => !g.IsBusy && g.Files.Any(f => f.FolderKey == row.FolderKey && f.IsChecked)))
        {
            foreach (var file in group.Files.Where(f => f.FolderKey == row.FolderKey))
                file.SetChecked(false);
            group.SetDecision(DuplicateDecision.Manual);
        }
        RaiseDuplicateSelection();
    }

    /// <summary>「選択を外す」: 全部の組の選びを外し、決め方を未定に戻す（「全部残す」も外す。2026-11-20 重複画面の段階②）。</summary>
    [RelayCommand]
    private void ClearDuplicateSelection()
    {
        if (IsAutoSelectingDuplicates)
            return;
        foreach (var group in AllDuplicateRows.Where(g => !g.IsBusy)) // ごみ箱へ移している組はそのまま（2026-11-21）。似ている画像の組も（2026-11-24）
        {
            foreach (var file in group.Files)
                file.SetChecked(false);
            group.SetDecision(DuplicateDecision.Open);
        }
        RaiseDuplicateSelection();
    }

    /// <summary>
    /// 重複の行を押したとき（チェックボックスの外。2026-11-10 ユーザー希望「どこをタップしても選択されるようにしたい」）。
    /// 押すたびにチェックを切り替える（続けて押しても同じ）。開くのは左のサムネイル（2026-11-10 ユーザー「ダブルタップでファイル開くのは要らないかも。その代わりサムネクリックで開いて」）。
    /// </summary>
    public void ClickDuplicateRow(DuplicateFileRow row) => row.IsChecked = !row.IsChecked;

    [RelayCommand]
    private void OpenDuplicateFile(DuplicateFileRow? row)
    {
        if (row is null)
            return;
        var (name, path) = (row.Name, row.File.FullPath);
        OpenInBackground(() => _opener.Open(path), result => result switch // 2026-11-20 フリーズ対策 #3: 確かめと起動は裏で
        {
            OpenResult.Opened => $"「{name}」を開きました",
            OpenResult.NotFound => $"見つかりません: {path}",
            _ => $"開けませんでした: {path}",
        });
    }

    [RelayCommand]
    private void RevealDuplicateFile(DuplicateFileRow? row)
    {
        if (row is null)
            return;
        ShowPlaceOf(row.File.FullPath, row.Name);
    }

    /// <summary>ごみ箱へ移している（順番を待っている）ファイル（2026-11-21。あとから移す分の確認で、作品ごと消えるかの数に入れる）。</summary>
    private readonly HashSet<string> _duplicateRecyclingPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>確認・順番待ち・移している最中のごみ箱へ移す操作の数。</summary>
    private int _duplicateRecycleBatches;

    /// <summary>
    /// 「N 件をごみ箱へ移す…」: 確認のあとで、残すファイルと読み比べてから 1 件ずつごみ箱へ移す。
    /// 2026-11-21 ユーザー指摘「重複削除中に新たな重複削除ができない気がする。〇〇を残すボタンを推せない」: 移している間もほかの組を選べ、もう一度押せる
    /// （移している組は IsBusy にして選びを変えさせない。あとから押した分は確認を出し、前の分が終わってから移す。探し直し・フォルダーの変更は全部終わるまでできない）。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RecycleDuplicatesAsync()
    {
        if (!CanSelectDuplicates)
            return;
        var batch = AllDuplicateRows.Where(g => !g.IsBusy && g.Files.Any(f => f.IsChecked && !f.IsKept)).ToList();
        var removals = batch
            .SelectMany(g => g.Files.Where(f => f.IsChecked && !f.IsKept)
                .Select(f => new DuplicateRemoval(f.File, g.Files.Where(k => !k.IsChecked).Select(k => k.File).ToList(), g.IsSimilar)))
            .Where(r => r.Keep.Count > 0)
            .ToList();
        if (removals.Count == 0)
        {
            StatusText = "ごみ箱へ移すファイルを選んでください";
            return;
        }

        var earlier = _duplicateRecyclingPaths.ToList(); // 先に押して、まだ移し終えていない分
        var paths = removals.Select(r => r.File.FullPath).ToList();
        foreach (var group in batch)
            group.IsBusy = true; // 作品への影響を数えている間・確認の間も、この組の選びは変えさせない
        _duplicateRecyclingPaths.UnionWith(paths);
        _duplicateRecycleBatches++;
        IsRecyclingDuplicates = true; // 探し直し・フォルダーの変更をさせない
        RaiseDuplicateSelection();
        DuplicateRecycleResult? result = null;
        try
        {
            // 2026-11-20 重複画面の段階①: 確認画面には、先頭 40 件のパスではなく、フォルダーごとの件数と作品への影響を出す（まとめて選ぶと数千件になるため）。
            // 作品とのつながりは、画面のスレッドの外で DB をまとめて 1 回読む（2026-11-21: 先に押して移している分も読み、同じ作品の残りを両方で移すと作品ごと消えることも出す）
            DuplicateWorkLinks links;
            try
            {
                links = await Task.Run(() => _library.ReadDuplicateWorkLinks(paths.Concat(earlier)));
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                // 作品が作品ごと消えるかを確かめられないときは移さない（手で付けた情報が黙って消えないように）
                StatusText = $"作品とのつながりを読めなかったので、ごみ箱へ移していません: {ex.Message}";
                return;
            }
            var effect = DuplicateRemovalEffect.Of(paths, links, earlier);
            var similarCount = removals.Count(r => r.Similar);
            if (!_dialogs.Confirm("重複ファイルをごみ箱へ移す",
                    $"選んだ {removals.Count:N0} 件（{MoveExecutor.FormatBytes(removals.Sum(r => r.File.Size))}）を、それぞれのドライブのごみ箱へ移します。"
                    + (similarCount == removals.Count ? ""
                        : "移す直前に残すファイルと中身を読み比べ、同じと確かめられたものだけを移します。")
                    // 2026-11-24: 似ている画像は中身が違うので読み比べない（残す画像があることと、探したあと変わっていないことだけを確かめる）
                    + (similarCount > 0 ? $"{(batch.Any(g => g.IsSimilarVideo) ? "似ている画像・動画" : SimilarKind)} {similarCount:N0} 件は中身が違うファイルです。残すほうがあることと、探したあとで変わっていないことだけを確かめて移します。" : "")
                    + "ごみ箱から戻せます。",
                    DuplicateConfirmDetails(removals, effect, DuplicateFolderDisplay),
                    // 手で付けた情報のある作品が作品ごと消えるときは、ボタンでも分かるようにする（ごみ箱から戻しても作品の情報は戻らない）
                    effect.RemovesManualInfo ? "作品ごとごみ箱へ移す" : "ごみ箱へ移す"))
                return;

            // 2026-11-20 重複画面の段階①: 右下のパネルの「中止」で途中でやめられる（移し終えたものはそのまま。ごみ箱から戻せる）。
            // 2026-11-21: 中止は操作ごと（順番を待っている分は、待っている間に中止すると 1 件も移さない）
            // 2026-12-22 ユーザー指摘「ゴミ箱へ移す動作が裏の作業に入っておらず、外側に出てる」: 裏の作業の列に乗せる（前の分が終わるまでは、列で待つ）
            var cancel = new CancellationTokenSource(); // 列に入れてすぐ（job を受け取る前）の「中止」も効くように
            var waiting = _duplicateRecycleBatches > 1;
            var activity = BeginActivity(waiting ? $"重複ファイル {removals.Count:N0} 件をごみ箱へ移す順番を待っています（前の分のあとで移します）" : "重複ファイルをごみ箱へ移しています…",
                new RelayCommand(cancel.Cancel));
            try
            {
                JobTurns? running = null;
                ExceptionDispatchInfo? thrown = null;
                var progress = new ThrottledProgress<(int Done, int Total, string Current)>(p =>
                {
                    activity.Text = $"重複ファイルをごみ箱へ移しています（{p.Done:N0} / {p.Total:N0} 件）";
                    activity.Detail = p.Current;
                    activity.Percent = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
                    running?.Report(activity.Percent, $"{p.Done:N0} / {p.Total:N0} 件");
                });
                var job = Jobs.Queue.AddOnce($"重複ファイル {removals.Count:N0} 件をごみ箱へ移す", JobPriority.Started, turns =>
                {
                    running = turns;
                    try
                    {
                        using var either = CancellationTokenSource.CreateLinkedTokenSource(turns.Cancel, cancel.Token);
                        result = _library.RecycleDuplicates(removals, progress, either.Token, new JobReads(turns));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        thrown = ExceptionDispatchInfo.Capture(ex); // 列のやり直しに任せない（移したものを、もう一度移そうとする）
                        throw new JobFailedException(ex.Message);
                    }
                    return Task.CompletedTask;
                });
                activity.Job = job;
                using (cancel.Token.Register(() => Jobs.Queue.Stop(job)))
                    await job.Completion;
                thrown?.Throw();
                if (result is null)
                    StatusText = $"ごみ箱へ移すのをやめました（順番を待っていた {removals.Count:N0} 件は移していません）";
            }
            finally
            {
                EndActivity(activity);
            }
        }
        finally
        {
            foreach (var group in batch)
                group.IsBusy = false;
            _duplicateRecyclingPaths.ExceptWith(paths);
            IsRecyclingDuplicates = --_duplicateRecycleBatches > 0;
            RaiseDuplicateSelection();
        }
        if (result is null)
            return;
        ApplyRecycleResult(result);
        RememberDuplicates();
        // 2026-11-22: DB が使用中でライブラリから外せなかった分は、あとで試し直す（書けたなら、前に外せなかった分も今試す）
        AfterRecycleBatch(result);
        // 作品の一覧からも除く。2026-11-17: 除いた作品だけを入れ替える（前はライブラリ全体を読み直していた。
        // ファイルが減っただけの作品は、DB の作品の内容（大きさなど）が変わらないので読み直さなくてよい）
        if (result.Recycled.Count > 0)
            await MergeWorksAsync(result.RemovedWorkIds);
    }

    /// <summary>
    /// ごみ箱へ移す確認の一覧（2026-11-20 重複画面の段階①。前は先頭 40 件のパスだけだった）。フォルダーごとの件数と大きさ（多い順に 15 フォルダーまで）、
    /// 残る作品から外れるファイル、作品ごと消える作品（手で付けた情報のある作品は名前を 10 件まで、消える情報を添えて）、作品に入っていないファイル。
    /// 件数が 0 の行は出さない。
    /// </summary>
    public static List<string> DuplicateConfirmDetails(IReadOnlyList<DuplicateRemoval> removals, DuplicateRemovalEffect effect,
        Func<string, string>? folderDisplay = null)
    {
        const int MaxFolders = 15, MaxWorks = 10;
        var folders = removals
            .GroupBy(r => DuplicateFileRow.FolderTextOf(r.File) is var folder && folderDisplay is not null ? folderDisplay(folder) : folder,
                StringComparer.OrdinalIgnoreCase)
            .Select(g => (Folder: g.Key, Count: g.Count(), Size: g.Sum(r => r.File.Size)))
            .OrderByDescending(f => f.Count).ThenByDescending(f => f.Size).ThenBy(f => f.Folder, ExplorerOrder.Instance)
            .ToList();
        List<string> details = ["フォルダーごと（多い順）", .. folders.Take(MaxFolders).Select(f => $"　－ {f.Folder}　{f.Count:N0} 件（{MoveExecutor.FormatBytes(f.Size)}）")];
        if (folders.Count > MaxFolders)
            details.Add($"　ほか {folders.Count - MaxFolders:N0} フォルダー {folders.Skip(MaxFolders).Sum(f => f.Count):N0} 件");
        if (effect.FilesLeavingWorks > 0)
            details.Add($"作品から外れるファイル: {effect.FilesLeavingWorks:N0} 件（{effect.WorksLosingFiles:N0} 作品。作品は残ります）");
        if (effect.RemovedWorks.Count > 0)
        {
            details.Add($"作品ごと消える作品: {effect.RemovedWorks.Count:N0} 作品");
            var manual = effect.RemovedWorks.Where(w => w.Manual != ManualWorkInfo.None).ToList();
            details.AddRange(manual.Take(MaxWorks).Select(w => $"　－ {w.Title}（{ManualInfoText(w.Manual)}が消えます）"));
            if (manual.Count > MaxWorks)
                details.Add($"　ほか手で付けた情報のある作品 {manual.Count - MaxWorks:N0} 作品");
        }
        if (effect.FilesOutsideWorks > 0)
            details.Add($"作品に入っていないファイル（ライブラリの外など）: {effect.FilesOutsideWorks:N0} 件");
        return details;
    }

    /// <summary>手で付けた情報の名前（「タグ・続きから」）。</summary>
    public static string ManualInfoText(ManualWorkInfo manual) => string.Join("・", new (ManualWorkInfo Flag, string Text)[]
    {
        (ManualWorkInfo.Tags, "タグ"), (ManualWorkInfo.EditedFields, "手で直した項目"), (ManualWorkInfo.Progress, "続きから"),
        (ManualWorkInfo.Bookmarks, "しおり"), (ManualWorkInfo.PlayTime, "遊んだ時間"), (ManualWorkInfo.PlaySettings, "再生の別版"),
        (ManualWorkInfo.GameSettings, "起動の設定"), (ManualWorkInfo.Favorite, "お気に入り"),
    }.Where(k => manual.HasFlag(k.Flag)).Select(k => k.Text));

    private void ApplyRecycleResult(DuplicateRecycleResult result)
    {
        var gone = result.Recycled.Select(f => f.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rows in new[] { _duplicateRows, _similarRows, _similarVideoRows }) // 2026-11-24: 似ている画像の組も（移したファイルはどちらの組からも外す）
        {
            foreach (var group in rows.ToList())
            {
                foreach (var file in group.Files.Where(f => gone.Contains(f.File.FullPath)).ToList())
                    group.Files.Remove(file);
                if (group.Files.Count < 2)
                {
                    foreach (var file in group.Files)
                        file.SetChecked(false);
                    rows.Remove(group);
                }
                else
                    group.Refresh(); // 件数の見出しと「残す」の札（決め方の理由はそのまま）
            }
        }
        InvalidateDuplicatePairs(); // 移したファイルの分、フォルダーの組を数え直す（選んでいた組み合わせがなくなったら外す）
        ShowDuplicates();
        var text = $"ごみ箱へ移しました: {result.Recycled.Count:N0} 件（{MoveExecutor.FormatBytes(result.Recycled.Sum(f => f.Size))}）";
        if (result.Failed.Count > 0)
            text += $"。移さなかったもの {result.Failed.Count:N0} 件（{result.Failed[0].Reason}: {result.Failed[0].File.FullPath}）";
        if (result.Cancelled)
            text += "。途中でやめました";
        if (result.DatabaseError is { } error)
            text += "。" + error;
        StatusText = text;
    }


    private void RequestDuplicateThumbnail(DuplicateFileRow row)
    {
        if (_thumbnails is null)
            return;
        _ = LoadDuplicateThumbnailAsync(row);
    }

    private async Task LoadDuplicateThumbnailAsync(DuplicateFileRow row)
    {
        try
        {
            row.SetThumbnail(await ReadThumbnailAsync(() => _thumbnails!.LoadCachedFile(row.File.FullPath, row.File.Stamp),
                () => _thumbnails!.MakeFile(row.File.FullPath, row.File.Stamp)));
        }
        catch (OperationCanceledException)
        {
            row.AskThumbnailAgain();
        }
    }

    /// <summary>画面書き出し用: 今のページのサムネイルをその場で作る。</summary>
    public void LoadDuplicateThumbnails()
    {
        if (_thumbnails is null)
            return;
        // 似ている画像の組はファイルごとに絵を出す（2026-11-24）
        foreach (var file in DuplicateGroups.SelectMany(g => g.UsesCards ? g.Files : g.Cover is { } cover ? [cover] : []))
            file.SetThumbnail(_thumbnails.LoadFile(file.File.FullPath, file.File.Stamp));
    }
}
