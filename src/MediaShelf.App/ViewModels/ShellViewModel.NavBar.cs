using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- タブの下の 2 段（NavBar。2026-12-17 ユーザー希望「こんな感じで画面上部のレイアウトを変更してくれますか。できれば全ての画面で統一してほしいな」）----
// 切り取り・コピー・貼り付け・名前の変更・ごみ箱へのボタンは、キー（Ctrl+X・F2・Delete など）と同じ操作を呼ぶ。選んでいないとき・使えない画面では淡色。
public sealed partial class ShellViewModel
{
    /// <summary>選んだものの名前の変更（F2 とボタン）。2 つ以上なら、まとめて変える。変えられるものを選んでいなければ null。</summary>
    internal ICommand? RenameSelectionAction =>
        !IsGalleryPage ? null
        : IsMultiSelected ? BulkRenameCommand
        : IsFolderMode ? IsDiskSingle ? new ParameterCommand(DiskFileActionCommand, "rename") : null
        : SelectedWork is not null ? RenameCommand : null;

    /// <summary>選んだものをごみ箱へ（Delete とボタン）。消せるものを選んでいなければ null。</summary>
    internal ICommand? DeleteSelectionAction =>
        !IsGalleryPage ? null
        : IsFolderMode ? HasDiskFolderSelection ? DeleteSelectedFoldersCommand
            : IsDiskSingle || IsMultiSelected ? new ParameterCommand(DiskFileActionCommand, "delete") : null
        : SelectedWork is not null ? DeleteCommand
        : SelectedItem is GroupCard ? DeleteSelectedGroupsCommand : null;

    public bool CanCopySelection => GalleryPage is { } page ? page.HasSelection : IsGalleryPage && (SelectedItem is not null || SelectionCount > 0);

    public bool CanCutSelection => GalleryPage is null && CanCopySelection;

    public bool CanRenameSelection => RenameSelectionAction?.CanExecute(null) == true;

    public bool CanDeleteSelection => GalleryPage is { } page ? page.HasSelection : DeleteSelectionAction?.CanExecute(null) == true;

    [RelayCommand]
    private void RenameSelection() => Run(RenameSelectionAction);

    [RelayCommand]
    private void DeleteSelection()
    {
        if (!IsNewListDelete())
            return;
        if (GalleryPage is { } page)
            page.DeleteSelection();
        else
            Run(DeleteSelectionAction);
    }

    /// <summary>一覧の削除も、連打で次の作品まで消さない（消すと次の作品が選ばれる）。</summary>
    internal bool IsNewListDelete() => IsNewPress("list-delete", DeletePressGap);

    private static void Run(ICommand? command)
    {
        if (command?.CanExecute(null) == true)
            command.Execute(null);
    }

    private static bool AffectsNavBar(string? name) => name is nameof(SelectionCount) or nameof(SelectedItem) or nameof(IsGalleryPage) or nameof(IsScanning);

    private void RaiseNavBar()
    {
        OnPropertyChanged(nameof(CanCopySelection));
        OnPropertyChanged(nameof(CanCutSelection));
        OnPropertyChanged(nameof(CanRenameSelection));
        OnPropertyChanged(nameof(CanDeleteSelection));
    }
}
