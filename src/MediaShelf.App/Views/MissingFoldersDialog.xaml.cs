using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// 見つからないフォルダーの直し方を選ぶ窓（2026-12-17）。今の場所が見つかっているものは、はじめから「直す」を選んでおく。
/// 記録を消すほうは、はじめから選ぶことはない。
/// </summary>
public partial class MissingFoldersDialog : Window
{
    private readonly Func<string?> _pickFolder;
    private readonly List<Row> _rows;

    public MissingFoldersDialog(IReadOnlyList<MissingFolder> folders, Func<string?> pickFolder)
    {
        InitializeComponent();
        _pickFolder = pickFolder;
        RowList.ItemsSource = _rows = [.. folders.Select(f => new Row(f))];
        ShowCount();
    }

    /// <summary>決めたもの（「そのまま」は入らない）。</summary>
    public IReadOnlyList<MissingFolderChoice> Choices =>
        [.. _rows.Where(r => !r.IsKept).Select(r => new MissingFolderChoice(r.Folder, r.IsRemoved ? null : r.Place))];

    private void OnChosen(object sender, RoutedEventArgs e) => ShowCount();

    private void OnPick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Row row || _pickFolder() is not { } folder)
            return;
        row.Place = folder;
        row.Choose(moved: true);
        ShowCount();
    }

    private void ShowCount()
    {
        var (move, remove) = (_rows.Count(r => r.IsMoved), _rows.Count(r => r.IsRemoved));
        OkButton.IsEnabled = move + remove > 0;
        OkButton.Content = remove == 0 ? $"{move} 個の場所を直す" : move == 0 ? $"{remove} 個の記録を消す" : $"{move} 個の場所を直し、{remove} 個の記録を消す";
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    public sealed partial class Row : ObservableObject
    {
        public Row(MissingFolder folder)
        {
            Folder = folder;
            Place = folder.Candidate;
            Choose(moved: Place is not null);
        }

        public MissingFolder Folder { get; }

        [ObservableProperty]
        public partial bool IsKept { get; set; }

        [ObservableProperty]
        public partial bool IsMoved { get; set; }

        [ObservableProperty]
        public partial bool IsRemoved { get; set; }

        // 選べるのは 1 つだけ（「今の場所に直す」はボタンと並べた別の入れ物にあるので、RadioButton 同士では外れない）
        partial void OnIsKeptChanged(bool value)
        {
            if (value)
                (IsMoved, IsRemoved) = (false, false);
        }

        partial void OnIsMovedChanged(bool value)
        {
            if (value)
                (IsKept, IsRemoved) = (false, false);
        }

        partial void OnIsRemovedChanged(bool value)
        {
            if (value)
                (IsKept, IsMoved) = (false, false);
        }

        /// <summary>今の場所（見つけたものか、選んだもの）。</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasPlace), nameof(PlaceText))]
        public partial string? Place { get; set; }

        public bool HasPlace => Place is not null;

        public string Title => $"{Folder.Name}（{Folder.Works:N0} 件）";

        public string From => "前の場所：" + Folder.Path;

        public string PlaceText => Place is null ? "今の場所に直す（右のボタンで選んでください）"
            : Place == Folder.Candidate ? $"今の場所に直す：{Place}（同じファイルが見つかりました）" : $"今の場所に直す：{Place}";

        /// <summary>消すと何がなくなるか。</summary>
        public string RemoveText
        {
            get
            {
                List<string> lost = [];
                if (Folder.Favorites > 0)
                    lost.Add($"お気に入り {Folder.Favorites:N0} 件");
                if (Folder.Tagged > 0)
                    lost.Add($"タグの付いた作品 {Folder.Tagged:N0} 件");
                return $"記録を消す（{string.Join("・", [.. lost, "続きからなど"])}も消え、元に戻せません）";
            }
        }

        public void Choose(bool moved)
        {
            if (moved)
                IsMoved = true;
            else
                IsKept = true;
        }
    }
}
