using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ギャラリーと並べる（2026-11-22 ユーザー希望「ビュワーを開いてるときに画面半分をギャラリーの画面にして整理しやすくもしたい」）。
// ビューア・動画の上の帯の「ギャラリーと並べる」で、左にギャラリー、右にビューアを並べる。真ん中の区切りをドラッグして幅を変えられ、
// 並べるかどうかと幅は覚えておく（次に開いたときも並べる）。並べている間は、サイドバー（ビューアのメディアの一覧。左のギャラリーと同じ作品）を
// 出さず、画面をギャラリーとビューアで半分ずつにする（Ctrl+B・つまみも効かない）。
// 左のギャラリーはふだんの一覧と同じように使える（右クリック・ドラッグ・キー）。作品を選ぶと右のビューアがその作品に移り
// （エクスプローラーのプレビューと同じ）、ビューアで送ると左のギャラリーでもその作品を選ぶ。キーは最後に押した側に効く
// （開いた直後は右のビューア。左のギャラリーで Esc を押すと、右で押したのと同じくビューアを閉じる）。
// 左のギャラリーから移す・消す・名前を変えるときは、ビューアの帯と同じく、見ている作品なら先に次の作品を開いてから行う（開いているファイルを放す）。
public sealed partial class ShellViewModel
{
    public const double DefaultSplitRatio = 0.5;

    /// <summary>並べているとき、最後に押したのが左のギャラリーか（右のビューア・サイドバーを押すと false）。</summary>
    private bool _galleryActive;

    /// <summary>左のギャラリーで選び直した見ている作品（同じ作品で何度も選び直さない。ギャラリーで複数選んだのを崩さない）。</summary>
    private string? _followedViewedId;

    private bool _splitShown;

    /// <summary>設定: ビューア・動画を開いている間、左にギャラリーを並べる（既定は並べない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SplitToolTip))]
    public partial bool SplitWithGallery { get; set; }

    partial void OnSplitWithGalleryChanged(bool value) => SaveSettings();

    /// <summary>並べたときの右のビューアの幅の割合（区切りをドラッグして変える）。</summary>
    [ObservableProperty]
    public partial double SplitRatio { get; set; } = DefaultSplitRatio;

    partial void OnSplitRatioChanged(double value) => SaveSettings();

    /// <summary>覚えた割合を使える範囲にする（左右どちらも狭くなりすぎない）。</summary>
    public static double ClampSplitRatio(double ratio) => double.IsFinite(ratio) ? Math.Clamp(ratio, 0.2, 0.8) : DefaultSplitRatio;

    /// <summary>いま並べて出している（ビューア・動画を開いている。音声の画面は幅が要るので並べない。ビュワーだけのモードはライブラリの一覧がないので並べない）。</summary>
    public bool IsSplitShown => SplitWithGallery && IsMediaListVisible && !IsContentsOpen && !IsViewerOnly;

    /// <summary>帯に「ギャラリーと並べる」を出す（ビュワーだけのモードでは出さない）。</summary>
    public bool CanSplitWithGallery => !IsViewerOnly;

    public string SplitToolTip => SplitWithGallery
        ? "ギャラリーを閉じて、ビューアを広げる"
        : "左にギャラリーを並べる（整理しながら見る。真ん中の区切りをドラッグすると幅を変えられます）";

    /// <summary>ビューア・動画の上の帯の「ギャラリーと並べる」。</summary>
    [RelayCommand]
    private void ToggleSplitWithGallery() => SplitWithGallery = !SplitWithGallery;

    /// <summary>並べていて、最後に押したのが左のギャラリー（キーと帯の「探した先」は、左のギャラリーで選んだ作品が相手）。</summary>
    public bool IsGalleryActive => IsSplitShown && _galleryActive;

    /// <summary>画面から: 左のギャラリー（true）か、右のビューア・サイドバー（false）を押した。</summary>
    public void SetGalleryActive(bool active) => _galleryActive = active;

    /// <summary>
    /// ビューア・動画を開いている間に、ギャラリーの操作（右クリック・キー・ドラッグ）が呼ばれた。並べた左のギャラリーから押したときだけ起きる
    /// （帯から相手を決めてギャラリーの手順を呼ぶ WithTargets は除く）。
    /// </summary>
    private bool IsBesideViewer => IsMediaListVisible && _targetsOverride is null;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsViewerOnly))
            OnPropertyChanged(nameof(CanSplitWithGallery));
        if (e.PropertyName is nameof(IsMediaListVisible) or nameof(IsViewerOnly) or nameof(SplitWithGallery))
            UpdateSplitShown();
        if (e.PropertyName == nameof(IsMediaListVisible) && Jobs is not null)
            RaiseActivity();
        if (AffectsCare(e.PropertyName))
            RefreshCare();
        if (e.PropertyName == nameof(BackupProgress))
            RefreshHome();
        if (AffectsPageArrows(e.PropertyName))
            RaisePageArrows();
        if (AffectsNavBar(e.PropertyName))
            RaiseNavBar();
        if (e.PropertyName is nameof(HasActiveFilter) or nameof(HasWorkFilter) or nameof(ShowGalleryFilterBar))
            RaiseTopBar();
        RaiseAll(GalleryToolsAfter(e.PropertyName));
    }

    private void UpdateSplitShown()
    {
        var shown = IsSplitShown;
        if (shown == _splitShown)
            return;
        _splitShown = shown;
        _followedViewedId = null;
        if (shown)
            ClearPicks(); // サイドバー（メディアの一覧）を隠すので、そこで選んだ作品を帯の相手に残さない
        OnPropertyChanged(nameof(IsSplitShown));
        OnPropertyChanged(nameof(ShowInnerTree)); // 2026-11-27
        OnPropertyChanged(nameof(ShowTopTabs)); // 2026-12-16: サイドバーがない間は、タブを上に出す
        OnPropertyChanged(nameof(SideTabsIconOnly));
        OnPropertyChanged(nameof(ShowSideTabs));
        if (shown)
            FollowViewedInGallery();
    }

    /// <summary>
    /// 見ている作品が変わった（並べ始めた）: 左のギャラリーに出ていれば、その作品を選ぶ（見えるところまで送る）。
    /// グループ・フォルダーには自分では入らない（入るとビューアで送る一覧もそのグループだけになるため）。
    /// </summary>
    private void FollowViewedInGallery()
    {
        if (!IsSplitShown || ActionWork is not { } viewed || _followedViewedId == viewed.Work.Id)
            return;
        _followedViewedId = viewed.Work.Id;
        FocusViewedWork(viewed);
    }

    /// <summary>
    /// 左のギャラリーで作品を選んだ: 右のビューアをその作品に移す（アプリの中で見られる作品だけ。サイドバーの一覧で選んだのと同じ）。
    /// ギャラリーで別のグループ・フォルダーに移ってから選んだときは、ビューアの一覧（サイドバー）もいまのギャラリーの一覧にする。
    /// </summary>
    private void ShowInSplitViewer(WorkRow row)
    {
        var id = (IsFolderMode ? LibraryRowOf(row) ?? row : row).Work.Id;
        if (id == ActionWork?.Work.Id)
            return;
        if (!ViewerItems.Any(r => r.Work.Id == id))
            UpdateViewerItems();
        if (ViewerItems.FirstOrDefault(r => r.Work.Id == id) is not { } target)
            return;
        _followedViewedId = id;
        ViewerCurrent = target;
    }

    /// <summary>左のギャラリーから消す: ビューアの帯と同じく、見ている作品が入っていれば先に次の作品を開いてから行う（開いているファイルを放す）。</summary>
    private async Task ChangeBesideViewerAsync(IReadOnlyList<WorkRow> targets, Func<IReadOnlyList<WorkRow>, Task<PreparedChange?>> prepare)
    {
        await PrepareAndRunViewedChangeAsync(targets, prepare);
        RebindViewedRows();
    }

    /// <summary>フォルダーを変える前: 見ているファイルがその中にあれば、ビューア・動画を閉じる（開いているファイルを放す）。</summary>
    private void CloseViewedInside(string folder)
    {
        if (!IsMediaListVisible || ActionWork is not { } viewed || ImagePathOf(viewed) is not { } path)
            return;
        var inside = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        if (path.StartsWith(inside, StringComparison.OrdinalIgnoreCase))
            CloseViewed();
    }
}
