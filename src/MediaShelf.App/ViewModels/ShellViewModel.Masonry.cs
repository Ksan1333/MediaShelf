using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 段組みの表示（2026-12-15 ユーザー希望「こんな感じで画像や動画のサイズに合わせて並べるような機能も欲しい」）----
// カード表示の並べ方の 1 つ。幅のそろった列に、絵の縦横比のままの高さで詰めて並べる（名前は出さず、マウスを乗せると出す）。
// 大・中・小は列の幅。並べるのは Views/MasonryPanel。
public sealed partial class ShellViewModel
{
    /// <summary>段組みの絵どうしのあき。</summary>
    public const double MasonryGap = 4;

    /// <summary>段組みの列の基準の幅（余りは列を広げて横いっぱいにする）。</summary>
    public static double MasonryColumnWidthFor(CardSize size) => size switch
    {
        CardSize.Small => 120,
        CardSize.Large => 280,
        _ => 180,
    };

    /// <summary>
    /// 段の高さをそろえて幅いっぱいに並べ、絵の下に名前を出すか（作者のページの段組み。2026-12-16）。ほかの画面の段組みは、幅のそろった列に詰める。
    /// </summary>
    public bool IsWall => IsAuthorView;

    /// <summary>その並べ方の、段の高さの目安（0 なら列に詰める）。</summary>
    public double WallRowHeight => !IsWall ? 0 : CardSize switch
    {
        CardSize.Small => 150,
        CardSize.Large => 300,
        _ => 220,
    };

    /// <summary>絵の形にかかわらず、正方形に並べるか（写真の流れ）。</summary>
    public bool IsSquareWall => IsPhotosPage;

    private void RaiseWall()
    {
        OnPropertyChanged(nameof(IsSquareWall));
        OnPropertyChanged(nameof(IsWall));
        OnPropertyChanged(nameof(WallRowHeight));
    }

    /// <summary>カード表示を段組みにする（リスト表示の間は効かない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlainGrid), nameof(IsMasonryShown), nameof(ViewModeLabel))]
    public partial bool IsMasonry { get; set; }

    /// <summary>そろったカードで並べている（表示の切り替えのボタンの印）。</summary>
    public bool IsPlainGrid => IsGridView && !IsMasonry;

    /// <summary>段組みで並べている（同上）。</summary>
    public bool IsMasonryShown => IsGridView && IsMasonry;

    /// <summary>段組みの一覧を出すか（投稿の一覧のときは出さない）。</summary>
    public bool ShowMasonryList => IsMasonryShown && !IsPostView;

    /// <summary>段組みに並べるもの（見出しと項目）。</summary>
    [ObservableProperty]
    public partial MasonryItems MasonryItems { get; private set; } = MasonryItems.Empty;

    /// <summary>読んだサムネイルの縦横比。</summary>
    public ImageShapes ImageShapes { get; } = new();

    partial void OnIsMasonryChanged(bool value)
    {
        RaisePostView();
        SetCardLayout(_availableWidth);
        if (!_applyingView)
            BuildRows(); // 項目の切り替え中は、このあと一覧を作り直す
        RememberView();
        SaveSettings();
    }

    [RelayCommand]
    private void ShowMasonry()
    {
        IsMasonry = true;
        IsGridView = true;
    }

    /// <summary>サムネイルを行に渡し、段組みのために絵の形を覚える。</summary>
    private void ShowThumbnail(WorkRow row, ImageSource? image)
    {
        ImageShapes.Remember(row, image);
        row.SetThumbnail(image);
    }

    private void BuildMasonryItems(IReadOnlyList<GalleryRow> rows)
    {
        if (!IsMasonry)
        {
            MasonryItems = MasonryItems.Empty;
            return;
        }
        var scope = string.Join('|', ActiveTab?.GetHashCode(), ViewNav?.Label, ViewNav?.Media?.Id, _openGroup, _scopeFolder, IsFolderMode ? _location : null);
        var next = new MasonryItems(scope, rows.SelectMany(r => r is CardRow card ? card.Items : (IEnumerable<object>)[r]));
        if (next.Scope != MasonryItems.Scope || !next.SequenceEqual(MasonryItems))
            MasonryItems = next;
    }
}

/// <summary>
/// 段組みに並べるもの（GroupHeaderRow・GalleryItem）。Scope は見ている場所（変わったらいちばん上から見せ、同じなら見ていた位置を保つ）。
/// </summary>
public sealed class MasonryItems(string scope, IEnumerable<object> items) : List<object>(items)
{
    public static MasonryItems Empty { get; } = new("", []);

    public string Scope { get; } = scope;
}

/// <summary>
/// 読んだサムネイルの縦横比（幅を 1 としたときの高さ）。作品の Id ごとに覚え、一覧を作り直しても・絵を手放しても残す。
/// 極端に細長い絵は、列を占めすぎないように切って見せる。画面のスレッドから使う。
/// </summary>
public sealed class ImageShapes
{
    public const double Flattest = 0.4;
    public const double Tallest = 2.2;

    /// <summary>絵のないもの（アイコンと名前を出す）の形。</summary>
    private const double NoImage = 0.75;

    private readonly Dictionary<string, double> _ratios = new(StringComparer.Ordinal);

    public event Action? Changed;

    public void Remember(WorkRow row, ImageSource? image)
    {
        // アイコンを出すもの・絵のないものは、決まった形
        var ratio = image is BitmapSource { PixelWidth: > 0 } bitmap && !row.IsIconThumbnail
            ? Math.Clamp((double)bitmap.PixelHeight / bitmap.PixelWidth, Flattest, Tallest) : NoImage;
        var before = HeightRatio(row);
        _ratios[row.Work.Id] = ratio;
        if (Math.Abs(before - ratio) >= 0.005)
            Changed?.Invoke();
    }

    public double HeightRatio(WorkRow row) => _ratios.TryGetValue(row.Work.Id, out var ratio) ? ratio : Typical(row);

    /// <summary>まだ絵を読んでいないときの見込み。</summary>
    public static double Typical(WorkRow row) => row.IsIconThumbnail ? NoImage : row.Kind switch
    {
        MediaKind.Video => 9.0 / 16,
        MediaKind.Manga => 1.4,
        MediaKind.Audio => NoImage,
        _ => 1.0,
    };
}
