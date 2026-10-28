using Microsoft.Win32;

namespace MediaShelf.App.Services;

public interface IDialogService
{
    string? PickFolder(string title);
}

public sealed class WpfDialogService : IDialogService
{
    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }
}
