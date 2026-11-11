using MediaShelf.Collecting;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SortKey = MediaShelf.Collecting.SortKey;

namespace MediaShelf.App.Collect;

/// <summary>新着レビュー：候補を開く → 欲しい項目にチェック → このページを確定（設計書§2）。</summary>
public partial class ReviewPanel : UserControl
{
    sealed record Choice<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    readonly Store store;
    readonly string source;
    readonly Action<string> status;
    readonly Action<string> open;
    readonly ObservableCollection<ReviewRow> rows = [];
    readonly bool loading;
    ReviewBatch batch = ReviewBatch.Empty;
    int page;
    int seed = Random.Shared.Next();

    public ReviewPanel(Store store, string source, Action<string> status, Action<string> open)
    {
        loading = true;
        InitializeComponent();
        this.store = store;
        this.source = source;
        this.status = status;
        this.open = open;

        var filters = new List<Choice<ReviewFilter>>
        {
            new("未確認", ReviewFilter.Unreviewed), new("確認済み", ReviewFilter.Reviewed),
            new("未保存", ReviewFilter.Unsaved), new("手動保存待ち", ReviewFilter.ManualPending),
        };
        FilterBox.ItemsSource = filters;
        FilterBox.SelectedIndex = 0;
        SortBox.ItemsSource = Sorting.OptionsFor(source).Select(o => new Choice<SortKey>(o.Label, o.Key)).ToList();
        SortBox.SelectedIndex = 0;
        PageSizeBox.ItemsSource = new[] { 24, 48, 96 };
        PageSizeBox.SelectedIndex = 0;

        bool hitomi = source == Sources.Hitomi;
        DayPanel.Visibility = hitomi ? Visibility.Visible : Visibility.Collapsed;
        DayPicker.SelectedDate = Jst.Today(TimeProvider.System).ToDateTime(TimeOnly.MinValue);
        DateColumn.Header = hitomi ? "サイト追加日時" : "日時";
        ViewsColumn.Visibility = RatingColumn.Visibility = LengthColumn.Visibility = RankColumn.Visibility =
            hitomi ? Visibility.Collapsed : Visibility.Visible;
        PagesColumn.Visibility = hitomi ? Visibility.Visible : Visibility.Collapsed;

        ItemsGrid.ItemsSource = rows;
        loading = false;
        Reload();
    }

    ReviewFilter Filter => ((Choice<ReviewFilter>)FilterBox.SelectedItem).Value;
    SortKey Sort => ((Choice<SortKey>)SortBox.SelectedItem).Value;
    int PageSize => (int)PageSizeBox.SelectedItem;

    /// <summary>現在の条件で1ページ分を読み直す。表示した順序とIDはこの時点で固定される。</summary>
    public void Reload()
    {
        if (loading) return;
        try
        {
            var q = new ReviewQuery(source, Filter, Sort, PageSize)
            {
                Page = page,
                Seed = seed,
                Day = source == Sources.Hitomi && DayPicker.SelectedDate is { } d ? DateOnly.FromDateTime(d) : null,
                UnknownDateOnly = source == Sources.Hitomi && UnknownToggle.IsChecked == true,
            };
            batch = store.OpenBatch(q);
            if (batch.Items.Count == 0 && page > 0 && batch.TotalMatching > 0)
            {
                page = (batch.TotalMatching - 1) / PageSize;
                batch = store.OpenBatch(q with { Page = page });
            }

            foreach (var r in rows) r.PropertyChanged -= OnRowChanged;
            rows.Clear();
            for (int i = 0; i < batch.Items.Count; i++)
            {
                var row = new ReviewRow(batch.Items[i], page * PageSize + i + 1);
                row.PropertyChanged += OnRowChanged;
                rows.Add(row);
            }

            int from = batch.Items.Count == 0 ? 0 : page * PageSize + 1;
            PageInfo.Text = $"{batch.TotalMatching}件中 {from}–{page * PageSize + batch.Items.Count}件目";
            PrevButton.IsEnabled = page > 0;
            NextButton.IsEnabled = (page + 1) * PageSize < batch.TotalMatching;
            UnknownToggle.Content = $"日時不明 {batch.UnknownDateCount}件";
            if (Sort == SortKey.OriginalRank && batch.Items.Count > 0 && batch.Items.All(i => i.OriginalRank is null))
                status("公式順位つきで取り込んだデータがありません。CSVの rank 列に順位を入れて取り込むと選べます。");
            UpdateButtons();
        }
        catch (Exception ex)
        {
            status("一覧を読み込めません：" + ex.Message);
        }
    }

    void UpdateButtons()
    {
        int selected = rows.Count(r => r.Selected), shown = rows.Count;
        bool manual = Filter == ReviewFilter.ManualPending;
        ManualActions.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        ConfirmButton.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
        if (Filter == ReviewFilter.Unreviewed)
        {
            ConfirmButton.IsEnabled = shown > 0;
            ConfirmButton.Content = shown == 0 ? "未確認の候補はありません"
                : selected == 0 ? $"このページを見送り（表示{shown}件を確認済みにする）"
                : $"{selected}件を保存対象にして、表示{shown}件を確認済みにする";
        }
        else
        {
            ConfirmButton.IsEnabled = selected > 0;
            ConfirmButton.Content = $"選択した{selected}件を保存対象にする";
        }
    }

    void OnRowChanged(object? sender, PropertyChangedEventArgs e) => UpdateButtons();

    void OnQueryChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        page = 0;
        seed = Random.Shared.Next();
        Reload();
    }

    void OnReload(object sender, RoutedEventArgs e)
    {
        seed = Random.Shared.Next();
        Reload();
    }

    void OnPrev(object sender, RoutedEventArgs e) { page = Math.Max(0, page - 1); Reload(); }
    void OnNext(object sender, RoutedEventArgs e) { page++; Reload(); }
    void OnSelectAll(object sender, RoutedEventArgs e) { foreach (var r in rows) r.Selected = true; }
    void OnSelectNone(object sender, RoutedEventArgs e) { foreach (var r in rows) r.Selected = false; }

    void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (batch.Id == 0) return;
        ConfirmButton.IsEnabled = false; // 二重クリック防止（DB側でもバッチ単位で拒否する）
        try
        {
            var r = store.Confirm(batch.Id, rows.Where(x => x.Selected).Select(x => x.Item.ExternalId).ToList());
            var msg = new StringBuilder();
            if (Filter == ReviewFilter.Unreviewed) msg.Append($"{r.Reviewed}件を確認済みにしました。");
            msg.Append($"保存対象 {r.Queued + r.Manual}件");
            if (r.Manual > 0) msg.Append($"（手動保存待ち {r.Manual}件：「手動保存待ち」から公式ページを開いて保存してください）");
            if (r.AlreadyQueuedOrSaved > 0) msg.Append($"。{r.AlreadyQueuedOrSaved}件は登録済みのため変更なし");
            status(msg.ToString());
        }
        catch (Exception ex)
        {
            status(ex.Message);
        }
        Reload();
    }

    void OnMarkSaved(object sender, RoutedEventArgs e) => WithSelection(ids =>
        status($"{store.MarkSaved(source, ids)}件を保存済みにしました。"));

    void OnCancelJobs(object sender, RoutedEventArgs e) => WithSelection(ids =>
        status($"{store.CancelJobs(source, ids)}件を保存対象から外しました（確認済みのまま残ります）。"));

    void WithSelection(Action<List<string>> action)
    {
        var ids = rows.Where(r => r.Selected).Select(r => r.Item.ExternalId).ToList();
        if (ids.Count == 0) { status("作品を選択してください。"); return; }
        try { action(ids); }
        catch (Exception ex) { status(ex.Message); }
        Reload();
    }

    void OnOpenRow(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ReviewRow row)
            open(row.Item.Url ?? Sources.CanonicalUrl(row.Item.Source, row.Item.ExternalId));
    }

    void OnPasteUrls(object sender, RoutedEventArgs e)
    {
        var text = TextInputDialog.Show(Window.GetWindow(this), "URLを貼り付けて追加",
            "作品の個別ページURLを1行に1件ずつ貼り付けてください。");
        if (text is null) return;
        Report(CandidateParser.ParseUrls(text), null);
    }

    void OnImportCsv(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "CSVファイル (*.csv)|*.csv|すべてのファイル (*.*)|*.*" };
        if (d.ShowDialog() != true) return;
        try
        {
            var parsed = CandidateParser.ParseCsv(CandidateParser.DecodeText(File.ReadAllBytes(d.FileName)));
            var context = $"{Path.GetFileName(d.FileName)}（{Jst.Format(DateTimeOffset.Now)} 取込）";
            Report(parsed, context);
        }
        catch (IOException ex)
        {
            status("CSVを読み込めません：" + ex.Message);
        }
    }

    void Report(ParseResult parsed, string? rankContext)
    {
        var result = store.Import(parsed.Items, rankContext);
        int here = parsed.Items.Count(i => i.Source == source), other = parsed.Items.Count - here;
        var msg = $"新規 {result.Added}件、更新 {result.Updated}件";
        if (other > 0) msg += $"（うち {other}件はほかのタブの提供元）";
        if (parsed.Errors.Count > 0)
        {
            msg += $"。読み込めなかった行 {parsed.Errors.Count}件";
            MessageBox.Show(Window.GetWindow(this),
                string.Join("\n", parsed.Errors.Take(20)) + (parsed.Errors.Count > 20 ? $"\n…ほか {parsed.Errors.Count - 20}件" : ""),
                "読み込めなかった行", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        status(msg);
        Reload();
    }

    void OnSaveTemplate(object sender, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { FileName = "mediadesk-候補.csv", Filter = "CSVファイル (*.csv)|*.csv" };
        if (d.ShowDialog() != true) return;
        File.WriteAllText(d.FileName, CandidateParser.CsvTemplate, new UTF8Encoding(true));
        status("ひな形を保存しました。url は必須、ほかの列は空欄でも構いません。日時は 2026-11-05T21:30:00+09:00 のように時差つきで書いてください。");
    }
}

public sealed class ReviewRow(Item item, int position) : INotifyPropertyChanged
{
    bool selected;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Item Item { get; } = item;
    public int Position { get; } = position;

    public bool Selected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            selected = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    }

    public string Title => Item.Title ?? $"（タイトル不明）ID {Item.ExternalId}";

    public string DateText => Item.AddedAt is { } t ? Jst.Format(t)
        : Item.AddedAtRaw is { } raw ? $"{raw}（時差不明）" : "不明";

    public string ViewsText => Item.Views?.ToString("N0", CultureInfo.InvariantCulture) ?? "不明";
    public string RatingText => Item.Rating?.ToString("0.##", CultureInfo.InvariantCulture) ?? "不明";
    public string PagesText => Item.Pages?.ToString(CultureInfo.InvariantCulture) ?? "不明";
    public string RankText => Item.OriginalRank?.ToString(CultureInfo.InvariantCulture) ?? "—";

    public string LengthText => Item.DurationSeconds is { } s
        ? TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture)
        : "不明";

    public string StateText
    {
        get
        {
            var state = Item.ReviewedAt is null ? "未確認" : "確認済み";
            var job = Item.Job switch
            {
                JobState.Manual => "手動保存待ち",
                JobState.Queued => "保存待ち",
                JobState.Running => "保存中",
                JobState.Failed => "保存失敗",
                _ => Item.Saved ? "保存済み" : null,
            };
            return job is null ? state : $"{state}・{job}";
        }
    }
}
