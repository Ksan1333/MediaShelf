using System.IO;
using MediaShelf.App.Services;
using Microsoft.Win32;

namespace MediaShelf.App.ViewModels;

// ---- エクスプローラーの代わりに使う（2026-12-16 ユーザー希望「エクスプローラー化したい。（フォルダをMediaShelfで開く、Win＋EでMediaShelfを開く）」）----
// 設定の「その他」のチェックを入れたときだけ登録する。外すと、前の登録（ほかのアプリのものも）にそのまま戻る。
public sealed partial class ShellViewModel
{
    /// <summary>Win+E の設定が変わった（App がキーボードフックを入れる・外す）。</summary>
    public event Action? WinEChanged;

    /// <summary>フォルダーを MediaShelf で開く。</summary>
    public bool OpensFolders
    {
        get => ReadAssociation(FolderHandler.OpensFolders);
        set => ChangeFolderHandler(value, FolderHandler.SetFolders, value ? "フォルダーを MediaShelf で開くようにしました" : "フォルダーの登録を、前の状態に戻しました");
    }

    /// <summary>Win+E で MediaShelf を開く。</summary>
    public bool OpensWinE
    {
        get => ReadAssociation(FolderHandler.OpensWinE);
        set
        {
            ChangeFolderHandler(value, FolderHandler.SetWinE, value ? "Win+E で MediaShelf を開くようにしました" : "Win+E の登録を、前の状態に戻しました");
            WinEChanged?.Invoke();
        }
    }

    /// <summary>今どのアプリが受け持っているか（ほかのアプリのときだけ）。</summary>
    public string FolderHandlerText
    {
        get
        {
            var folder = ReadAssociation(FolderHandler.OtherFolderApp);
            var winE = ReadAssociation(FolderHandler.OtherWinEApp);
            return (folder, winE) switch
            {
                (null, null) => "",
                _ when folder == winE => $"今は「{folder}」が、フォルダーと Win+E を受け持っています。チェックを入れると MediaShelf に替わり、外すとそちらに戻ります。{OtherAppNote}",
                (_, null) => $"今は「{folder}」が、フォルダーを受け持っています。チェックを入れると MediaShelf に替わり、外すとそちらに戻ります。",
                (null, _) => $"今は「{winE}」が、Win+E を受け持っています。チェックを入れると MediaShelf に替わり、外すとそちらに戻ります。{OtherAppNote}",
                _ => $"今は「{folder}」がフォルダーを、「{winE}」が Win+E を受け持っています。チェックを入れると MediaShelf に替わり、外すとそちらに戻ります。{OtherAppNote}",
            };
        }
    }

    private const string OtherAppNote = "Win+E を替えるときは、そのアプリの Win+E の設定も切ってください（両方が入っていると、どちらが開くか決まりません）。";

    private T? ReadAssociation<T>(Func<RegistryKey, T> read)
    {
        try
        {
            using var root = AssociationRoot();
            return root is null ? default : read(root);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return default;
        }
    }

    private void ChangeFolderHandler(bool on, Action<RegistryKey, string, bool> set, string done)
    {
        if (AssociationExe is not { } exe)
            return;
        try
        {
            using (var root = AssociationRoot())
            {
                if (root is null)
                    return;
                set(root, exe, on);
            }
            FileAssociation.NotifyShell();
            StatusText = done;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            StatusText = "登録を変えられませんでした: " + ex.Message;
        }
        OnPropertyChanged(nameof(OpensFolders));
        OnPropertyChanged(nameof(OpensWinE));
        OnPropertyChanged(nameof(FolderHandlerText));
    }

    /// <summary>
    /// Windows から頼まれたものを開く（<see cref="FolderArgument"/> の知らせ）。inPlace は起動したばかり（今のタブに開く）。扱ったら true。
    /// </summary>
    public bool OpenFromWindows(string message, bool inPlace)
    {
        if (message == FolderArgument.HomeMessage)
        {
            OpenHomeTab();
            return true;
        }
        if (FolderArgument.FolderOf(message) is not { } path)
            return false;
        if (path.Length > 3)
            path = path.TrimEnd('\\');
        OpenFolderTab(path.Length == 0 ? FolderLocation.Top : FolderLocation.OnDisk(path), inPlace);
        return true;
    }

    /// <summary>フォルダーを、フォルダー画面のタブで開く（inPlace なら今のタブ）。</summary>
    private void OpenFolderTab(FolderLocation location, bool inPlace)
    {
        // 同じフォルダーのタブがあれば、そちらへ（同じものを何度開いても、タブを増やさない）
        if (!IsMediaListVisible && IsFolderMode && IsSamePlace(_location, location))
            return;
        var folders = _nav.First(n => n.IsFolderBrowser).Label;
        if (ScreenTabs.FirstOrDefault(t => t != _activeTab && t.Viewer is null && t.NavLabel == folders && IsSamePlace(t.Location, location)) is { } open)
            ActiveTab = open;
        else if (inPlace)
            OpenDiskNodeFromSidebar(location);
        else
            AddTab(new ScreenTab { NavLabel = folders, Location = location });
    }

    private static bool IsSamePlace(FolderLocation a, FolderLocation b) =>
        a.RootId == b.RootId && string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>ホームのタブへ（なければ新しく開く）。</summary>
    private void OpenHomeTab()
    {
        if (IsHomePage && !IsMediaListVisible)
            return;
        var home = _nav.First(n => n.IsHome).Label;
        if (ScreenTabs.FirstOrDefault(t => t != _activeTab && t.Viewer is null && t.NavLabel == home) is { } open)
            ActiveTab = open;
        else
            NewTab();
    }
}
