using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// メディアのフォルダーを 1 か所に集める前の確認（2026-12-17）。フォルダーごとに、今の場所と移す先を見せて選ぶ。
/// 見つからないフォルダーは、今ある場所を選び直せる（ファイルは動かさず、記録だけを付け替える）。
/// </summary>
public partial class GatherDialog : Window
{
    private readonly Func<string?> _pickFolder;
    private readonly List<Row> _rows;

    public GatherDialog(string home, IReadOnlyList<GatherItem> items, Func<string?> pickFolder)
    {
        InitializeComponent();
        _pickFolder = pickFolder;
        Message.Text = $"置き場所：{home}\nチェックしたフォルダーを丸ごと移します。タグ・お気に入り・続きからはそのまま残り、アプリを閉じるまでは「元に戻す」で戻せます。";
        RowList.ItemsSource = _rows = [.. items.Select(i => new Row(i))];
        ShowCount();
    }

    /// <summary>選んだもの。</summary>
    public IReadOnlyList<GatherChoice> Choices =>
        [.. _rows.Where(r => r.IsChecked).Select(r => new GatherChoice(r.Item, r.Picked))];

    private void OnChecked(object sender, RoutedEventArgs e) => ShowCount();

    private void OnPick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Row row || _pickFolder() is not { } folder)
            return;
        row.Picked = folder;
        row.IsChecked = true;
        ShowCount();
    }

    private void ShowCount()
    {
        var (move, relink) = (_rows.Count(r => r.IsChecked && r.Picked is null), _rows.Count(r => r.IsChecked && r.Picked is not null));
        OkButton.IsEnabled = move + relink > 0;
        OkButton.Content = relink == 0 ? $"{move} 個を移す" : move == 0 ? $"{relink} 個の場所を直す" : $"{move} 個を移し、{relink} 個の場所を直す";
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    public sealed partial class Row : ObservableObject
    {
        public Row(GatherItem item)
        {
            Item = item;
            IsChecked = item.State == GatherState.Ready;
        }

        public GatherItem Item { get; }

        [ObservableProperty]
        public partial bool IsChecked { get; set; }

        /// <summary>選び直した今の場所（見つからないフォルダー）。</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanCheck), nameof(ToText), nameof(ToVisibility), nameof(Note), nameof(NoteVisibility))]
        public partial string? Picked { get; set; }

        public bool CanCheck => Item.State == GatherState.Ready || Picked is not null;

        public string Title => $"{Item.MediaNames}（{Item.Works:N0} 件）";

        public string From => Item.From;

        public string ToText => Picked is not null ? $"今の場所：{Picked}（ファイルは動かしません）" : $"→ {Item.To}";

        public Visibility ToVisibility => Picked is not null || Item.State == GatherState.Ready ? Visibility.Visible : Visibility.Collapsed;

        public string Note => Picked is not null ? "" : Item.Note;

        public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility PickVisibility => Item.State == GatherState.Missing ? Visibility.Visible : Visibility.Collapsed;
    }
}
