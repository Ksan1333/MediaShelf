using System.Reflection;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

public partial class ShellView : UserControl
{
    public ShellView()
    {
        InitializeComponent();
        var version = typeof(ShellView).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        // ビルドメタデータ（+コミットハッシュ）は表示しない
        VersionText.Text = "v" + version.Split('+')[0];
    }
}
