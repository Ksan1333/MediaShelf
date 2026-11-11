using MediaShelf.Collecting;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.App.Collect;

/// <summary>
/// メイン画面の右に常に出しておく、ダウンロードの小さな一覧。
/// 保存中・待機中の作品だけを並べ、全体の一覧（失敗・完了の記録や操作）はホームの「ダウンロード」で見る。
/// サイトの画面（ブラウザ）の上には重ねられないので、窓の右端に列として置く。
/// </summary>
public partial class DownloadDock : UserControl
{
    readonly DownloadService downloads;
    readonly Action openAll;

    public DownloadDock(DownloadService downloads, Action openAll)
    {
        InitializeComponent();
        this.downloads = downloads;
        this.openAll = openAll;

        // 保存中・待機中だけを、状態が変わるたびに出し入れする
        var view = new ListCollectionView(downloads.Jobs)
        {
            Filter = o => o is DownloadJob { IsActive: true },
            IsLiveFiltering = true,
        };
        view.LiveFilteringProperties.Add(nameof(DownloadJob.State));
        Jobs.ItemsSource = view;
        CollectingList.ItemsSource = downloads.Collecting;
        downloads.Collecting.CollectionChanged += (_, _) => UpdateCounts();

        // 起動したときはいつも閉じておく（開けば右に一覧が出る）
        SetCollapsed(true);
        UpdateCounts();
    }

    /// <summary>件数の表示を今の状態に合わせる（ダウンロードの状態が変わるたびに MainWindow から呼ぶ）。</summary>
    public void UpdateCounts()
    {
        int running = 0, waiting = 0, collecting = downloads.Collecting.Count;
        foreach (var job in downloads.Jobs)
        {
            if (job.State is DownloadState.Preparing or DownloadState.Downloading) running++;
            else if (job.State == DownloadState.Waiting) waiting++;
        }
        var all = running + waiting + collecting;
        CountsText.Text = all == 0 ? "いまは何も保存していません"
            : (collecting > 0 ? $"作品集め {collecting}・" : "") + $"保存中 {running}・待機 {waiting}";
        EmptyState.Visibility = all == 0 ? Visibility.Visible : Visibility.Collapsed;
        CollapsedCount.Text = all.ToString();
        CollapsedBadge.Visibility = all == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void SetCollapsed(bool collapsed)
    {
        ExpandedPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapsedBar.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnCancelCollect(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectTask task }) task.Cancel();
    }

    void OnCollapse(object sender, RoutedEventArgs e) => SetCollapsed(true);
    void OnExpand(object sender, RoutedEventArgs e) => SetCollapsed(false);
    void OnOpenAll(object sender, RoutedEventArgs e) => openAll();
}
