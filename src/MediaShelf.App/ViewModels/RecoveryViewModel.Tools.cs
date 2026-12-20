using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- 外部ツール（PhotoRec。docs/design/data-recovery.md の R7）: 同梱はせず、持ち主が入れたものを別の窓で開く ----
public sealed partial class RecoveryViewModel
{
    /// <summary>PhotoRec の書き出し先（開いたあとだけ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTool), nameof(ToolText))]
    public partial string? ToolFolder { get; private set; }

    public bool HasTool => ToolFolder is not null;

    public string ToolText => $"PhotoRec を別の窓で開きました。見つけたものは {ToolFolder} に入ります。";

    /// <summary>開けるのは複製だけ（PhotoRec は管理者でディスクを直に触れるので、元のディスクは渡さない）。</summary>
    private bool CanUseTool => IsOpened && _disk is null;

    private string ToolNote => !IsOpened ? "先に複製（.img）を開いてください" : _disk is not null ? "先に複製すると使えます" : "PhotoRec で複製を調べる";

    private async Task OpenToolAsync()
    {
        if (!CanUseTool || _source is not { } source)
            return;
        var image = source[ImageKey.Length..];
        var exe = host.PhotoRec();
        if (exe is null || !File.Exists(exe))
        {
            if (host.Dialogs.PickPhotoRec("PhotoRec（photorec_win.exe）を選ぶ。なければ cgsecurity.org から入れてください") is not { } picked)
                return;
            host.SavePhotoRec(exe = picked);
        }
        if (host.Dialogs.PickFolder("PhotoRec が見つけたものを置くフォルダーを選ぶ") is not { } folder)
            return;
        var output = Path.Combine(folder, "救出", MediaShelf.Recovery.Salvage.SalvageNames.Safe(Path.GetFileNameWithoutExtension(image)) + "_photorec");
        var start = PhotoRecStart(exe, image, output);
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(output);
                using var started = host.Start(start);
            });
            ToolFolder = output;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            host.Say($"PhotoRec を開けませんでした: {ex.Message}");
        }
    }

    /// <summary>PhotoRec は書き出し先の名前に .1・.2 を付けてフォルダーを作る。</summary>
    internal static ProcessStartInfo PhotoRecStart(string exe, string image, string output) =>
        new(exe) { UseShellExecute = true, WorkingDirectory = output, ArgumentList = { "/d", Path.Combine(output, "recup_dir"), image } };

    [RelayCommand]
    private void OpenToolFolder()
    {
        if (ToolFolder is { } folder)
            host.OpenFolder(folder);
    }

    [RelayCommand]
    private Task OpenToolInInbox() => ToolFolder is { } folder ? host.OpenInInbox(folder) : Task.CompletedTask;
}
