using MediaShelf.Collecting;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.App.Collect;

public partial class DownloadsPage : UserControl
{
    readonly Store store;
    readonly DownloadService downloads;
    readonly Action<string> status;

    /// <summary>サイト1つ分の要約カード（Source が null なら全サイト）。</summary>
    public sealed class SiteSummary(string? source, string name, string color) : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public string? Source { get; } = source;
        public string Name { get; } = name;
        public string Color { get; } = color;
        public int Remaining { get; private set; }
        public string CountsText { get; private set; } = "";
        public List<DownloadJob> Active { get; private set; } = [];
        public bool IsIdle => Active.Count == 0;
        /// <summary>
        /// 2 行目のひとこと。何もしていないだけのとき（「いまはダウンロードしていません」）は、下の大きな「ダウンロードはありません」と
        /// 二重になるので出さない（2026-11-13）。一時停止中・まもなく開始などのときだけ出す。
        /// </summary>
        public bool ShowIdleText => IsIdle && (reason != null || IsPaused || anyPaused || Remaining > 0);
        public string IdleText => reason != null ? reason
            : IsPaused ? (Remaining > 0 ? "一時停止中です。再開すると残りを順に始めます" : "一時停止中です")
            : anyPaused ? "一時停止中のサイトがあります"
            : Remaining > 0 ? "まもなく開始します" : "いまはダウンロードしていません";
        bool anyPaused;
        /// <summary>自動で一時停止した理由（容量不足など）。</summary>
        string? reason;
        bool paused;
        public bool IsPaused { get => paused; private set { if (paused != value) { paused = value; Notify(nameof(IsPaused), nameof(IdleText), nameof(PauseLabel), nameof(PauseIcon)); } } }
        public string PauseLabel => IsPaused ? "再開" : (Source is null ? "すべて一時停止" : "一時停止");
        public MediaShelf.App.Collect.Ui.SymbolRegular PauseIcon => IsPaused ? MediaShelf.App.Collect.Ui.SymbolRegular.Play24 : MediaShelf.App.Collect.Ui.SymbolRegular.Pause24;
        bool selected;
        public bool IsSelected { get => selected; set { selected = value; Notify(nameof(IsSelected)); } }

        public void Update(IEnumerable<DownloadJob> jobs, DownloadService service)
        {
            IsPaused = Source is null ? Sources.Downloadable.All(service.IsPaused) : service.IsPaused(Source);
            var any = Source is null && Sources.Downloadable.Any(service.IsPaused);
            if (any != anyPaused) { anyPaused = any; Notify(nameof(IdleText)); }
            var why = Source is null ? Sources.Downloadable.Select(service.PauseReason).FirstOrDefault(r => r != null) : service.PauseReason(Source);
            if (why != reason) { reason = why; Notify(nameof(IdleText)); }
            var mine = jobs.Where(j => Source is null || j.Source == Source).ToList();
            var active = mine.Where(j => j.State is DownloadState.Preparing or DownloadState.Downloading).Reverse().Take(3).ToList();
            var remaining = mine.Count(j => j.State == DownloadState.Waiting);
            var counts = $"ダウンロード中 {mine.Count(j => j.State is DownloadState.Preparing or DownloadState.Downloading)}"
                + $"　完了 {mine.Count(j => j.State == DownloadState.Completed)}"
                + (mine.Count(j => j.State == DownloadState.Unavailable) is var u and > 0 ? $"　失敗 {u}" : "")
                + (mine.Count(j => j.State == DownloadState.Failed) is var f and > 0 ? $"　エラー {f}" : "");
            if (remaining != Remaining) { Remaining = remaining; Notify(nameof(Remaining), nameof(IdleText)); }
            if (counts != CountsText) { CountsText = counts; Notify(nameof(CountsText)); }
            if (!active.SequenceEqual(Active)) { Active = active; Notify(nameof(Active), nameof(IsIdle)); }
        }

        void Notify(params string[] names)
        {
            foreach (var n in names) PropertyChanged?.Invoke(this, new(n));
            if (names.Contains(nameof(IdleText)) || names.Contains(nameof(IsIdle))) PropertyChanged?.Invoke(this, new(nameof(ShowIdleText)));
        }
    }

    readonly List<SiteSummary> sites =
    [
        new(null, "すべてのサイト", "#4A4136"),
        new(Sources.Rule34Video, "Rule34Video", "#B5412D"),
        new(Sources.Hitomi, "hitomi.la", "#2E4A62"),
        new(Sources.Pawchive, "Pawchive", "#8A6528"),
        new(Sources.X, "X", "#1F1B16"),
        new(Sources.Pixiv, "pixiv", "#3A7CA5"),
        new(Sources.Dlsite, "DLsite", "#2C6E8F"),
        new(Sources.AsmrOne, "ASMR Online", "#5B6E3A"),
        new(Sources.YouTube, "YouTube", "#7A4E8C"),
        new(Sources.Web, "その他のサイト", "#6B5A42"),
    ];
    readonly System.Windows.Data.ListCollectionView view;
    readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    SiteSummary current;

    public DownloadsPage(Store store, DownloadService downloads, Action<string> status)
    {
        InitializeComponent();
        this.store = store;
        this.downloads = downloads;
        this.status = status;
        view = new System.Windows.Data.ListCollectionView(downloads.Jobs) { CustomSort = new JobOrder() };
        JobList.ItemsSource = view;
        CollectingList.ItemsSource = downloads.Collecting;
        SitePicker.ItemsSource = sites;
        current = sites[0];
        Select(sites[0]);
        SitePicker.SelectedItem = sites[0];
        // まとめて予約したときなどに何百回も数え直さないよう、変化は1回の更新にまとめる（見えていないときは表示時に更新）
        downloads.Jobs.CollectionChanged += (_, _) => ScheduleRefresh();
        downloads.Collecting.CollectionChanged += (_, _) => ScheduleRefresh();
        downloads.Changed += (_, _) => ScheduleRefresh();
        // 公式リンクを直接押したダウンロードなど、通知のない状態変化も拾うため、表示中は1秒ごとに数え直す
        timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) => { if (IsVisible) { Refresh(); timer.Start(); } else timer.Stop(); };
        Refresh();
    }

    string orderKey = "";
    bool refreshPending;

    void ScheduleRefresh()
    {
        if (refreshPending || !IsVisible) return;
        refreshPending = true;
        Dispatcher.BeginInvoke(() => { refreshPending = false; Refresh(); }, System.Windows.Threading.DispatcherPriority.Background);
    }

    void Refresh()
    {
        Services.UiActivity.Mark("DownloadsPage.Refresh"); // 2026-11-20 フリーズ対策の見張り（1 秒ごとに全件を数え直す。#7）
        foreach (var s in sites) s.Update(downloads.Jobs, downloads);
        // 状態が変わったときだけ並べ直す（毎秒並べ直すとスクロール位置がずれるため）
        var key = string.Join(",", downloads.Jobs.Select(j => (int)j.State));
        if (key != orderKey) { orderKey = key; view.Refresh(); }
        var mine = downloads.Jobs.Where(j => current.Source is null || j.Source == current.Source).ToList();
        int Count(ListTab t) => mine.Count(j => TabOf(j.State) == t);
        ActiveTab.Content = $"ダウンロード中  {Count(ListTab.Active)}";
        DoneTab.Content = $"完了  {Count(ListTab.Done)}";
        UnavailableTab.Content = $"失敗  {Count(ListTab.Unavailable)}";
        ErrorTab.Content = $"エラー  {Count(ListTab.Error)}";
        ClearUnavailableButton.Visibility = tab == ListTab.Unavailable && Count(ListTab.Unavailable) > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearErrorsButton.Visibility = RetryErrorsButton.Visibility = tab == ListTab.Error && Count(ListTab.Error) > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearHistoryButton.Visibility = tab == ListTab.Done && Count(ListTab.Done) > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateEmpty();
    }

    /// <summary>上のタブ（ダウンロード中＝待機中も含む、完了、失敗＝取得できない、エラー＝途中で止まった・キャンセル）。</summary>
    public enum ListTab { Active, Done, Unavailable, Error }

    ListTab tab = ListTab.Active;

    public static ListTab TabOf(DownloadState state) => state switch
    {
        DownloadState.Completed => ListTab.Done,
        DownloadState.Unavailable => ListTab.Unavailable,
        DownloadState.Failed or DownloadState.Canceled => ListTab.Error,
        _ => ListTab.Active,
    };

    /// <summary>タブを選ぶ（見本の画面・テスト用にも使う）。</summary>
    public void ShowTab(ListTab value)
    {
        (value switch { ListTab.Done => DoneTab, ListTab.Unavailable => UnavailableTab, ListTab.Error => ErrorTab, _ => ActiveTab }).IsChecked = true;
    }

    void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string name } || !Enum.TryParse<ListTab>(name, out var value) || view is null) return;
        tab = value;
        Select(current);
        Refresh();
    }

    void OnClearUnavailable(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this),
            "「失敗」の記録をすべて消去しますか？\n消した動画は未保存に戻り、再生リストの「すべて保存」でまた保存を試みます。",
            "MediaShelf", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        downloads.ClearUnavailable();
        Refresh();
    }

    /// <summary>ダウンロード中 → 待機中（次に始まる順）→ 失敗 → キャンセル → 完了（新しい順）。</summary>
    sealed class JobOrder : System.Collections.IComparer
    {
        static int Rank(DownloadJob j) => j.State switch
        {
            DownloadState.Downloading or DownloadState.Preparing => 0,
            DownloadState.Waiting => 1,
            DownloadState.Failed => 2,
            DownloadState.Canceled => 3,
            _ => 4,
        };

        public int Compare(object? x, object? y)
        {
            if (x is not DownloadJob a || y is not DownloadJob b) return 0;
            var r = Rank(a).CompareTo(Rank(b));
            if (r != 0) return r;
            return a.State switch
            {
                DownloadState.Waiting => a.AddedAt.CompareTo(b.AddedAt),
                DownloadState.Completed or DownloadState.Unavailable => (b.CompletedAt ?? b.AddedAt).CompareTo(a.CompletedAt ?? a.AddedAt),
                _ => b.AddedAt.CompareTo(a.AddedAt),
            };
        }
    }

    /// <summary>サイトごとの一時停止／再開。「すべて」はまとめて切り替える。</summary>
    void OnPause(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SiteSummary s) return;
        var pause = !s.IsPaused;
        foreach (var src in s.Source is null ? Sources.Downloadable : new[] { s.Source }) downloads.SetPaused(src, pause);
        status(pause ? $"{s.Name}のダウンロードを一時停止しました。処理中だったものは、再開すると最初からやり直します。" : $"{s.Name}のダウンロードを再開しました。");
        Refresh();
    }

    void OnSitePicked(object sender, SelectionChangedEventArgs e)
    {
        if (SitePicker.SelectedItem is SiteSummary s && s != current) Select(s);
    }

    void Select(SiteSummary s)
    {
        current.IsSelected = false;
        current = s;
        s.IsSelected = true;
        // 1行目の要約・一時停止ボタンと、2行目のダウンロード中の作品は、選んだサイトのものを出す
        Summary.DataContext = s;
        ActiveRow.DataContext = s;
        // 選んだタブの作品だけを出す。いまダウンロード中の作品と、集めている途中のものは「ダウンロード中」のタブだけに出す
        var shown = tab;
        view.Filter = o => o is DownloadJob j && (s.Source is null || j.Source == s.Source) && TabOf(j.State) == shown;
        ActiveRow.Visibility = CollectingList.Visibility = shown == ListTab.Active ? Visibility.Visible : Visibility.Collapsed;
        (EmptyTitle.Text, EmptyHint.Text) = shown switch
        {
            ListTab.Done => ("完了したダウンロードはありません", "保存が終わった作品がここに並びます。"),
            ListTab.Unavailable => ("失敗はありません", "削除・非公開・地域制限などで取得できなかった作品がここに並びます。"),
            ListTab.Error => ("エラーはありません", "途中で止まった・キャンセルした作品がここに並びます。もう一度試せます。"),
            _ => ("ダウンロードはありません", "サイトの一覧でサムネイルにマウスを乗せ、右上の保存ボタンを押してください。"),
        };
        UpdateEmpty();
    }

    void UpdateEmpty() => EmptyState.Visibility = view.Count == 0 && (tab != ListTab.Active || downloads.Collecting.Count == 0) ? Visibility.Visible : Visibility.Collapsed;

    void OnCancelCollect(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectTask task }) task.Cancel();
    }

    static DownloadJob? JobOf(object sender) => (sender as FrameworkElement)?.DataContext as DownloadJob;

    /// <summary>保存した作品を MediaShelf のビューアで開く（集めるの画面を置いた側が渡す。統合の段階3）。</summary>
    public Action<string>? OpenSaved { get; set; }

    void OpenInShelf(string? path)
    {
        if (string.IsNullOrEmpty(path) || !(File.Exists(path) || Directory.Exists(path))) { status("保存したファイルが見つかりません。"); return; }
        OpenSaved?.Invoke(path);
    }

    /// <summary>保存した作品のサムネイルをクリックしたら、MediaShelf で開く。</summary>
    void OnThumbnailClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (JobOf(sender) is not { State: DownloadState.Completed } j) return;
        e.Handled = true;
        OpenInShelf(j.Path);
    }

    /// <summary>保存した作品の行をダブルクリックしたら、MediaShelf で開く。ボタンとサムネイルの上は除く。</summary>
    void OnJobRowDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || JobOf(sender) is not { State: DownloadState.Completed } j) return;
        for (var d = e.OriginalSource as DependencyObject; d != null && d != sender; d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.Primitives.ButtonBase or FrameworkElement { Tag: "MediaShelf" }) return;
        e.Handled = true;
        OpenInShelf(j.Path);
    }

    void OnCancel(object sender, RoutedEventArgs e) { if (JobOf(sender) is { } j) downloads.Cancel(j); }
    void OnRetry(object sender, RoutedEventArgs e) { if (JobOf(sender) is { } j) downloads.Retry(j); }
    void OnClear(object sender, RoutedEventArgs e) => downloads.ClearFinished();

    /// <summary>エラーのタブの作品（表示中のサイトの分）をまとめてもう一度試す。</summary>
    void OnRetryErrors(object sender, RoutedEventArgs e)
    {
        var n = downloads.RetryErrors(current.Source);
        if (n == 0) return;
        var paused = current.Source is null ? Sources.Downloadable.Any(downloads.IsPaused) : downloads.IsPaused(current.Source);
        status($"{current.Name}のエラー {n} 件をもう一度ダウンロードします。" + (paused ? "一時停止中のサイトの分は、再開すると始まります。" : ""));
        Refresh();
    }

    void OnClearHistory(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this), "完了したダウンロードの履歴を消去しますか？\n保存したファイルと「保存済み」の記録（二重保存の防止）はそのまま残ります。",
            "MediaShelf", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) downloads.ClearHistory();
    }

    void OnOpenPage(object sender, RoutedEventArgs e)
    {
        if (JobOf(sender) is { } j && Uri.TryCreate(j.Url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http")
            Process.Start(new ProcessStartInfo(u.ToString()) { UseShellExecute = true });
    }

    void OnReveal(object sender, RoutedEventArgs e)
    {
        if (JobOf(sender) is not { } j) return;
        if (j.Path != null && File.Exists(j.Path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{j.Path}\"") { UseShellExecute = true });
        else
            Open(FileNames.ResolveSaveFolder(store, j.Source) is { } site && Directory.Exists(site) ? site : FileNames.ResolveFolder(store, j.Source));
    }

    void OnOpenFolder(object sender, RoutedEventArgs e) => Open(store.GetSetting(SettingKeys.SaveFolder)
        ?? FileNames.ResolveFolder(store, Sources.Rule34Video) ?? FileNames.ResolveFolder(store, Sources.Hitomi));

    void Open(string? folder)
    {
        if (folder is null || !Directory.Exists(folder)) { status("保存先が未設定か、フォルダが見つかりません。"); return; }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }
}
