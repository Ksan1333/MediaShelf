using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using MediaShelf.Remote;

namespace MediaShelf.App.Remote;

/// <summary>
/// Windows に頼る操作（MediaShelf.Remote の IRemoteHost）。ネットワークの部分（Tailscale・Wake-on-LAN）は NetworkHost のまま、
/// 起動時の起動（HKCU の Run）・フォルダーを選ぶ窓・エクスプローラーで開くを足す。
/// </summary>
internal sealed class WindowsRemoteHost(Func<int> port, Dispatcher dispatcher, Func<Window?> owner) : NetworkHost(port), IRemoteHost
{
    public bool? Autostart() => ServerControl.AutostartEnabled();

    public bool SetAutostart(bool enabled) => ServerControl.SetAutostart(enabled);

    public bool CanPickFolder => true;

    public Task<string?> PickFolderAsync() => dispatcher.InvokeAsync<string?>(() =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "スマホに見せるフォルダーを選ぶ", Multiselect = false };
        var w = owner();
        var picked = w is not null ? dialog.ShowDialog(w) : dialog.ShowDialog();
        return picked == true ? dialog.FolderName : null;
    }).Task;

    public bool Open(string path) => Explorer(path);

    public bool Reveal(string path) => Explorer("/select," + path);

    private static bool Explorer(string argument)
    {
        try
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            start.ArgumentList.Add(argument);
            using var _ = Process.Start(start);
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
