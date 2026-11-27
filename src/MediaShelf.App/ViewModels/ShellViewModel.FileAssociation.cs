using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using Microsoft.Win32;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 設定の「エクスプローラーから開く」（v1.13.0。2026-11-11 ユーザー希望「エクスプローラーで画像を開いたらMediaShelfが開くようにしたい」）。
/// 押したときだけ利用者ごとの登録を書き、Windows の既定のアプリの設定を開いて MediaShelf を選んでもらう。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>登録を書く場所（既定は HKCU\Software。テストでは別の場所にする）。</summary>
    public Func<RegistryKey?> AssociationRoot { get; set; } = () => Registry.CurrentUser.CreateSubKey("Software");

    /// <summary>登録に書く exe（KsanHub で入れたものは更新しても変わらない起動用の exe）。</summary>
    public string? AssociationExe { get; set; } = Environment.ProcessPath is { } path ? FileAssociation.PreferredExe(path) : null;

    /// <summary>Windows の設定などを開く（テストでは開かない）。</summary>
    public Action<string> OpenUri { get; set; } = uri => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();

    public bool IsImageOpenerRegistered
    {
        get
        {
            if (AssociationExe is not { } exe)
                return false;
            try
            {
                using var root = AssociationRoot();
                return root is not null && FileAssociation.IsRegistered(root, exe);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                return false;
            }
        }
    }

    /// <summary>前の版で登録したまま（あとから足した RAR・7z などが入っていない。2026-11-28）。</summary>
    public bool IsImageOpenerOutdated
    {
        get
        {
            if (AssociationExe is not { } exe)
                return false;
            try
            {
                using var root = AssociationRoot();
                return root is not null && FileAssociation.IsOutdated(root, exe);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                return false;
            }
        }
    }

    /// <summary>「登録を外す」を出す（登録済み・前の版の登録のまま）。</summary>
    public bool HasImageOpenerRegistration => IsImageOpenerRegistered || IsImageOpenerOutdated;

    public string ImageOpenerText => (IsImageOpenerRegistered
        ? "登録済みです。ファイルを右クリック →「プログラムから開く」に MediaShelf が出ます。いつも MediaShelf で開くには、Windows の設定の「既定のアプリ」→ MediaShelf で、種類（.jpg・.pdf・.mp4 など）ごとに選んでください。"
        : IsImageOpenerOutdated
        ? "前の版で登録したままです。もう一度「MediaShelf で開けるようにする…」を押すと、RAR・7z（.rar・.cbr・.7z・.cb7）も「プログラムから開く」と Windows の設定の「既定のアプリ」に出ます。"
        : "まだ登録していません。登録すると、画像・ドキュメント・動画を右クリック →「プログラムから開く」と、Windows の設定の「既定のアプリ」に MediaShelf が出ます（既定のアプリは Windows の決まりで、ご自身で選びます）。")
        + (AssociationExe is { } exe ? "\n開くのに使う MediaShelf: " + exe : "");

    /// <summary>登録して、Windows の既定のアプリの設定（MediaShelf のページ）を開く。</summary>
    [RelayCommand]
    private void RegisterImageOpener()
    {
        if (AssociationExe is not { } exe)
            return;
        try
        {
            using (var root = AssociationRoot())
            {
                if (root is null)
                    return;
                FileAssociation.Register(root, exe);
            }
            FileAssociation.NotifyShell();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            StatusText = "登録できませんでした: " + ex.Message;
            return;
        }
        OnPropertyChanged(nameof(IsImageOpenerRegistered));
        OnPropertyChanged(nameof(IsImageOpenerOutdated));
        OnPropertyChanged(nameof(HasImageOpenerRegistration));
        OnPropertyChanged(nameof(ImageOpenerText));
        StatusText = "登録しました。開いた Windows の設定で、種類（.jpg・.pdf・.mp4 など）ごとに MediaShelf を選ぶと、エクスプローラーで開いたときに MediaShelf で開きます";
        try
        {
            OpenUri("ms-settings:defaultapps?registeredAppUser=" + FileAssociation.AppName);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 設定を開けなくても登録はできている
        }
    }

    /// <summary>登録を外す（既定のアプリに選んでいた種類は、Windows が別のアプリに戻す）。</summary>
    [RelayCommand]
    private void UnregisterImageOpener()
    {
        try
        {
            using (var root = AssociationRoot())
            {
                if (root is null)
                    return;
                FileAssociation.Unregister(root, AssociationExe is { } exe ? Path.GetFileName(exe) : "MediaShelf.exe");
            }
            FileAssociation.NotifyShell();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            StatusText = "登録を外せませんでした: " + ex.Message;
            return;
        }
        OnPropertyChanged(nameof(IsImageOpenerRegistered));
        OnPropertyChanged(nameof(IsImageOpenerOutdated));
        OnPropertyChanged(nameof(HasImageOpenerRegistration));
        OnPropertyChanged(nameof(ImageOpenerText));
        StatusText = "エクスプローラーから開く登録を外しました";
    }
}
