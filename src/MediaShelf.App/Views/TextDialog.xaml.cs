using System.Windows;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>テキストのファイルを読む（2026-12-19）。閉じるのは、閉じる・×・Esc・札の外を押す。</summary>
public partial class TextDialog : OverlayWindow
{
    public TextDialog(TextFile file)
    {
        InitializeComponent();
        DataContext = file;
        Loaded += (_, _) => Body.Focus(); // そのまま矢印・PageDown・Ctrl+A で読める
    }

    /// <summary>「既定のアプリで開く」を押して閉じたか。</summary>
    public bool WantsOutside { get; private set; }

    private void OnOutside(object sender, RoutedEventArgs e)
    {
        WantsOutside = true;
        Close();
    }
}
