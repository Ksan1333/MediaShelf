using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

// 整理の画面での小さいビューア（v0.29.0。2026-10-30 ユーザー希望）: 受信箱・要確認・整理で作品にマウスを乗せると、
// その上に小さいビューアを出す（画面は ShellView が出し入れする）。読み込みは裏で行い、あとから別の作品に乗せたら古い結果は捨てる。
public sealed partial class ShellViewModel
{
    /// <summary>小さいビューアに出している作品（なければ null）。</summary>
    [ObservableProperty]
    public partial HoverPreviewViewModel? HoverPreview { get; private set; }

    /// <summary>
    /// マウスを乗せただけで小さいビューアを出す画面か（整理の画面）。
    /// 2026-11-15 ユーザー希望「新着の整理のメディアにホバーしたらプレビューする機能消してほしい」: 新着の整理では出さない（要確認だけ）。
    /// </summary>
    public bool IsHoverPreviewPage => SelectedNav?.Label == "要確認";

    /// <summary>出している小さいビューアをこの画面で出したままにできるか（整理の画面か、一覧で単クリックで出したとき）。</summary>
    public bool CanKeepHoverPreview => IsHoverPreviewPage || (ClickToPreview && IsGalleryPage);

    private int _hoverOpen;

    /// <summary>作品にマウスを乗せた・単クリックした（clicked。v0.30.0 からどの一覧でも）: 小さいビューアを用意して出す（同じ作品なら何もしない）。</summary>
    public async Task ShowHoverPreviewAsync(WorkSummary work, bool clicked = false)
    {
        if (!(IsHoverPreviewPage || (clicked && IsGalleryPage)) || HoverPreview?.Work.Id == work.Id)
            return;
        var request = ++_hoverOpen;
        var row = RowFor(work);
        var title = row.DisplayName;
        var detail = string.Join(" · ", new[] { row.KindLabel, row.SizeText }.Where(s => s.Length > 0));
        // マウスを乗せて外す設定なら、乗せて見るものなのでぼかさない
        var blur = row.IsBlurred && !RevealOnHover ? row.BlurRadius : 0;
        var roots = _roots;
        HoverPreviewViewModel preview;
        if (work.Kind == MediaKind.Manga || IsImageFile(work) || IsImageSet(work))
        {
            var (source, error) = await Task.Run<(IPageSource?, string?)>(() =>
            {
                if (work.Kind == MediaKind.Manga || IsImageSet(work))
                    return _library.OpenBook(work, roots);
                return _library.FullPathOf(work, roots) is { } path && File.Exists(path)
                    ? (new FilePageSource([path], [title]), null)
                    : (null, "ファイルが見つかりません");
            });
            if (request != _hoverOpen)
            {
                source?.Dispose();
                return;
            }
            preview = source is null
                ? HoverPreviewViewModel.Card(work, title, detail + (error is null ? "" : $" · {error}"), row.Thumbnail, blur)
                // 小さいので見開きにしない
                : new HoverPreviewViewModel(work, title, detail, row.Thumbnail, blur,
                    new ViewerViewModel(title, source, isBook: work.Kind == MediaKind.Manga, _readerOptions with { Spread = false }));
        }
        else if (work.Kind == MediaKind.Video && CanPlay(work) && blur == 0)
        {
            var (items, error) = await Task.Run(() => _library.OpenPlaylist(work, roots));
            if (request != _hoverOpen)
                return;
            preview = items is null
                ? HoverPreviewViewModel.Card(work, title, detail + (error is null ? "" : $" · {error}"), row.Thumbnail, blur)
                : new HoverPreviewViewModel(work, title, detail, row.Thumbnail, blur, _players!, items);
        }
        else
        {
            preview = HoverPreviewViewModel.Card(work, title, detail, row.Thumbnail, blur);
        }
        HoverPreview?.Dispose();
        HoverPreview = preview;
    }

    /// <summary>作品からも小さいビューアからもマウスが離れた・画面を移った: 閉じる（動画は止める）。</summary>
    public void HideHoverPreview()
    {
        ++_hoverOpen;
        if (HoverPreview is not { } preview)
            return;
        preview.Dispose(); // 映像のウィンドウを閉じる前に再生を止める
        HoverPreview = null;
    }
}
