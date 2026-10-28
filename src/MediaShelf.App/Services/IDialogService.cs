using System.Windows;
using MediaShelf.App.Views;
using Microsoft.Win32;

namespace MediaShelf.App.Services;

/// <summary>名前の変更ダイアログに出す検証結果と、変更内容の一覧（元 → 新）。</summary>
public sealed record RenamePreview(string? Error, IReadOnlyList<string> Lines);

public interface IDialogService
{
    string? PickFolder(string title);

    /// <summary>新しい名前を尋ねる。入力のたびに preview で検証し、エラーがあれば決定できない。キャンセルは null。</summary>
    string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview);

    /// <summary>確認する（削除など）。決定なら true。</summary>
    bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText);
}

public sealed class WpfDialogService : IDialogService
{
    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
    {
        var dialog = new RenameDialog(heading, currentName, extension, preview) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.NewName : null;
    }

    public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
    {
        var dialog = new ConfirmDialog(heading, message, details, confirmText) { Owner = Application.Current?.MainWindow };
        return dialog.ShowDialog() == true;
    }
}
