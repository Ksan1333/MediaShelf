using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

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

    /// <summary>カード一覧の幅に合わせて列数とカード幅を決める（ScrollViewer の余白とスクロールバー分を除く）。</summary>
    private void OnCardListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            shell.SetCardLayout(e.NewSize.Width - 32 - 16 - 10);
    }
}
