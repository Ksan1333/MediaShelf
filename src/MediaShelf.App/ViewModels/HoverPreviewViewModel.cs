using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>小さいビューアに出すもの。Pages は写真・マンガ（ページをめくれる）、Video は無音の動画、Card はサムネイルだけ。</summary>
public enum HoverPreviewKind { Pages, Video, Card }

/// <summary>
/// 整理の画面（受信箱・要確認・整理・一括命名）で作品にマウスを乗せたときに出す小さいビューア（v0.29.0。2026-10-30 ユーザー希望）。
/// 写真は写真、マンガはページをめくれるビューア、動画は音を出さずに再生し小さいシークバーを付ける（PiP のように）。
/// ほかの作品（音声・ゲームなど）はサムネイルだけ。元のファイルは読むだけで変えない。
/// 年齢区分でぼかす作品は、マウスを乗せて外す設定でなければぼかしたまま出す（動画はぼかせないので再生せずサムネイル）。
/// </summary>
public sealed partial class HoverPreviewViewModel : ObservableObject, IDisposable
{
    private readonly IMediaPlayerFactory? _players;
    private readonly IReadOnlyList<PlaylistItem> _items = [];
    private bool _disposed;

    private HoverPreviewViewModel(WorkSummary work, string title, string detail, ImageSource? thumbnail, double blurRadius)
    {
        Work = work;
        Title = title;
        Detail = detail;
        Thumbnail = thumbnail;
        BlurRadius = blurRadius;
    }

    /// <summary>写真・マンガ: ページを 1 枚ずつ出す。</summary>
    public HoverPreviewViewModel(WorkSummary work, string title, string detail, ImageSource? thumbnail, double blurRadius, ViewerViewModel viewer)
        : this(work, title, detail, thumbnail, blurRadius)
    {
        Kind = HoverPreviewKind.Pages;
        Viewer = viewer;
    }

    /// <summary>動画: 映像のウィンドウができたら（StartVideo）、音を出さずに再生する。</summary>
    public HoverPreviewViewModel(WorkSummary work, string title, string detail, ImageSource? thumbnail, double blurRadius,
        IMediaPlayerFactory players, IReadOnlyList<PlaylistItem> items)
        : this(work, title, detail, thumbnail, blurRadius)
    {
        Kind = HoverPreviewKind.Video;
        _players = players;
        _items = items;
    }

    /// <summary>サムネイルだけ（音声・ゲーム・開けなかったもの）。</summary>
    public static HoverPreviewViewModel Card(WorkSummary work, string title, string detail, ImageSource? thumbnail, double blurRadius) =>
        new(work, title, detail, thumbnail, blurRadius) { Kind = HoverPreviewKind.Card };

    public WorkSummary Work { get; }

    public string Title { get; }

    /// <summary>「マンガ · 12.3 MB」など。</summary>
    public string Detail { get; }

    public ImageSource? Thumbnail { get; }

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>ぼかしの強さ（0 ならぼかさない）。</summary>
    public double BlurRadius { get; }

    public HoverPreviewKind Kind { get; private init; }

    public bool IsPages => Kind == HoverPreviewKind.Pages;

    public bool IsVideo => Kind == HoverPreviewKind.Video;

    public bool IsCard => Kind == HoverPreviewKind.Card;

    public ViewerViewModel? Viewer { get; }

    /// <summary>めくるページがある（写真 1 枚ならめくるボタンを出さない）。</summary>
    public bool CanTurnPages => Viewer?.PageCount > 1;

    /// <summary>動画のプレイヤー（映像のウィンドウができてから作る）。</summary>
    [ObservableProperty]
    public partial PlayerViewModel? Player { get; private set; }

    /// <summary>開けなかったときの理由。</summary>
    [ObservableProperty]
    public partial string? Error { get; private set; }

    /// <summary>映像を描くウィンドウができた: 音を出さずに再生を始める（1 回だけ）。</summary>
    public void StartVideo(nint window)
    {
        if (_disposed || Kind != HoverPreviewKind.Video || Player is not null || window == 0 || _items.Count == 0)
            return;
        try
        {
            UiActivity.Mark("HoverPreview.StartVideo"); // 2026-11-20 フリーズ対策の見張り（#7）
            var media = _players!.Create(new PlayerOptions(window, AudioOutput: false));
            Player = new PlayerViewModel(media, Title, _items, isVideo: true);
        }
        catch (PlaybackException ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    private void NextPage() => Viewer?.Next();

    [RelayCommand]
    private void PreviousPage() => Viewer?.Previous();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Viewer?.Dispose();
        Player?.Dispose();
    }
}
