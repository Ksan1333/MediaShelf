using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>しおりの 1 件（メニューに出す）。</summary>
public sealed record BookmarkItem(int Page, string Label);

// スライドショーとしおり（v0.31.0）
public sealed partial class ViewerViewModel
{
    /// <summary>スライドショーの間隔（秒）の選択肢。</summary>
    public static readonly int[] SlideshowChoices = [3, 5, 10];

    private DispatcherTimer? _slideshowTimer;
    private IReadOnlyList<int> _bookmarks = [];

    /// <summary>しおりを付けた・外した（ページ, 付けたか）。保存はシェルがする。</summary>
    public event Action<int, bool>? BookmarkChanged;

    /// <summary>スライドショー中か。最後のページまで進むと止まる。</summary>
    [ObservableProperty]
    public partial bool IsSlideshow { get; private set; }

    /// <summary>スライドショーの間隔（3 / 5 / 10 秒。変えると設定に残す）。</summary>
    [ObservableProperty]
    public partial int SlideshowSeconds { get; set; } = 5;

    public string SlideshowText => IsSlideshow ? "スライドショーを止める（S）" : $"スライドショー（{SlideshowSeconds} 秒ごと。S。右クリックで間隔）";

    partial void OnIsSlideshowChanged(bool value) => OnPropertyChanged(nameof(SlideshowText));

    partial void OnSlideshowSecondsChanged(int value)
    {
        OnPropertyChanged(nameof(SlideshowText));
        if (_slideshowTimer is not null)
            _slideshowTimer.Interval = TimeSpan.FromSeconds(value);
        if (_spreads.Count > 0)
            OptionsChanged?.Invoke(Options);
    }

    [RelayCommand]
    public void ToggleSlideshow()
    {
        if (IsSlideshow)
        {
            StopSlideshow();
            return;
        }
        if (_spreads.Count < 2)
            return;
        if (SpreadIndex >= _spreads.Count - 1)
            GoTo(0); // 最後のページからなら最初から
        IsSlideshow = true;
        // 画面のあるスレッドでだけタイマーを動かす（テストでは AdvanceSlideshow を直接呼ぶ）
        if (Dispatcher.FromThread(Thread.CurrentThread) is { } dispatcher)
        {
            _slideshowTimer = new DispatcherTimer(TimeSpan.FromSeconds(SlideshowSeconds), DispatcherPriority.Normal, (_, _) => AdvanceSlideshow(), dispatcher);
            _slideshowTimer.Start();
        }
    }

    [RelayCommand]
    private void SetSlideshowSeconds(string? text)
    {
        if (int.TryParse(text, out var seconds) && SlideshowChoices.Contains(seconds))
            SlideshowSeconds = seconds;
    }

    /// <summary>スライドショーを 1 つ進める。最後まで来たら止める。</summary>
    public void AdvanceSlideshow()
    {
        if (!IsSlideshow || _disposed || IsPageLoading)
            return; // まだ映っていないページは飛ばさない（次の番で進む）
        if (SpreadIndex >= _spreads.Count - 1)
        {
            StopSlideshow();
            return;
        }
        GoTo(SpreadIndex + 1);
        if (SpreadIndex >= _spreads.Count - 1)
            StopSlideshow(); // 最後のページを出したら止める
    }

    public void StopSlideshow()
    {
        _slideshowTimer?.Stop();
        _slideshowTimer = null;
        IsSlideshow = false;
    }

    // ---- しおり（マンガだけ） ----

    /// <summary>しおりのページ（0 始まり、小さい順）。</summary>
    public IReadOnlyList<int> Bookmarks
    {
        get => _bookmarks;
        private set
        {
            _bookmarks = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BookmarkItems));
            OnPropertyChanged(nameof(HasBookmarks));
            OnPropertyChanged(nameof(IsBookmarked));
        }
    }

    public IReadOnlyList<BookmarkItem> BookmarkItems => [.. _bookmarks.Select(p => new BookmarkItem(p, $"{p + 1} ページ"))];

    public bool HasBookmarks => _bookmarks.Count > 0;

    /// <summary>出しているページにしおりがあるか（見開きならどちらかのページ）。</summary>
    public bool IsBookmarked => _spreads.Count > 0 && _spreads[SpreadIndex].Any(_bookmarks.Contains);

    /// <summary>保存してあるしおりを出す（開くときに 1 回）。</summary>
    public void LoadBookmarks(IEnumerable<int> pages) =>
        Bookmarks = [.. pages.Where(p => p >= 0 && p < PageCount).Distinct().Order()];

    /// <summary>出しているページにしおりを付ける・外す（B）。見開きでは外すときは両ページ、付けるときは左右の早いほうのページ。</summary>
    [RelayCommand]
    public void ToggleBookmark()
    {
        if (!IsBook || _spreads.Count == 0)
            return;
        var pages = _spreads[SpreadIndex];
        var marked = pages.Where(_bookmarks.Contains).ToList();
        if (marked.Count > 0)
        {
            Bookmarks = [.. _bookmarks.Except(marked)];
            foreach (var page in marked)
                BookmarkChanged?.Invoke(page, false);
        }
        else
        {
            Bookmarks = [.. _bookmarks.Append(pages[0]).Order()];
            BookmarkChanged?.Invoke(pages[0], true);
        }
    }

    [RelayCommand]
    private void GoToBookmark(int page) => ShowPage(page);
}
