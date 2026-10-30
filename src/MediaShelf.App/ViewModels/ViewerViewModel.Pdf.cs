using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

/// <summary>目次の 1 件（メニューに出す）。CanGo が false の項目（飛び先がページでない）は押せない。</summary>
public sealed record OutlineEntry(int Page, string Label, string PageLabel, bool CanGo);

// PDF の目次と、拡大したときの描き直し（v0.36.0）
public sealed partial class ViewerViewModel
{
    /// <summary>拡大したときに描き直す長辺の上限（1 ページ約 100 MB まで）。</summary>
    public const int MaxDetailLongSide = 6000;

    /// <summary>拡大率を変えてから描き直すまでの待ち（ホイールで続けて変えたとき、途中の倍率では描かない）。</summary>
    public static TimeSpan DetailDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    private int _detailSide = RenderLongSide;
    private int _detailVersion;

    /// <summary>目次（PDF に付いているもの。無ければ空）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutline))]
    public partial IReadOnlyList<OutlineEntry> OutlineItems { get; private set; } = [];

    public bool HasOutline => OutlineItems.Count > 0;

    /// <summary>目次の読み込み（テストで待つ）。</summary>
    public Task OutlineTask { get; private set; } = Task.CompletedTask;

    /// <summary>拡大したときの描き直し（テストで待つ）。</summary>
    public Task DetailTask { get; private set; } = Task.CompletedTask;

    /// <summary>出しているページを描いた長辺（PDF。拡大すると大きくなり、ページを移ると戻る）。</summary>
    public int DetailLongSide => _detailSide;

    /// <summary>目次を裏のスレッドで読む（コンストラクターから 1 回）。</summary>
    private void LoadOutline()
    {
        if (_source is IRenderedPageSource rendered)
            OutlineTask = LoadOutlineAsync(rendered);
    }

    private async Task LoadOutlineAsync(IRenderedPageSource rendered)
    {
        IReadOnlyList<PdfOutlineItem> items;
        try
        {
            items = await Task.Run(() => rendered.Outline);
        }
        catch (Exception ex) when (ex is ReadingException or ObjectDisposedException)
        {
            return; // 目次が読めなくてもページは読める
        }
        if (_disposed)
            return;
        OutlineItems = [.. items.Select(i => new OutlineEntry(i.Page, new string('　', Math.Min(i.Depth, 8)) + i.Title,
            i.Page >= 0 ? $"{i.Page + 1}" : "", i.Page >= 0))];
    }

    [RelayCommand]
    private void GoToOutline(int page)
    {
        if (page >= 0 && page < PageCount)
            ShowPage(page);
    }

    /// <summary>ページを移ったら、拡大の描き直しを取り消す（出すのは元の大きさのページ）。</summary>
    private void ResetDetail()
    {
        _detailSide = RenderLongSide;
        _detailVersion++;
    }

    partial void OnZoomChanged(double value)
    {
        if (_source is not IRenderedPageSource rendered || _disposed)
            return;
        var side = Math.Min(MaxDetailLongSide, (int)Math.Ceiling(RenderLongSide * value));
        if (side <= _detailSide)
            return; // いま出しているもので足りる（縮めたときは描き直さない）
        DetailTask = RenderDetailAsync(rendered, side, _version, ++_detailVersion);
    }

    /// <summary>出しているページを、拡大率に合った大きさで描き直して差し替える。</summary>
    private async Task RenderDetailAsync(IRenderedPageSource rendered, int side, int version, int detail)
    {
        await LoadTask;
        await Task.Delay(DetailDelay);
        if (version != _version || detail != _detailVersion || _disposed)
            return;
        var shown = DisplayedPages;
        var views = await Task.Run(() => shown.Select(page => page.Image is null ? page : Render(page)).ToList());
        if (version != _version || detail != _detailVersion || _disposed)
            return;
        DisplayedPages = views;
        _detailSide = side;
        OnPropertyChanged(nameof(DetailLongSide));

        PageView Render(PageView page)
        {
            try
            {
                return page with { Image = ToImage(rendered.RenderPage(page.Index, side)) };
            }
            catch (Exception ex) when (ex is ReadingException or ObjectDisposedException or OutOfMemoryException)
            {
                return page; // 大きすぎる・読めない: 元の大きさのまま
            }
        }
    }
}
