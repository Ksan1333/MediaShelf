using System.Windows;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>プロパティ（2026-12-17）。閉じるのは、閉じる・×・Esc・Enter・札の外を押す。</summary>
public partial class PropertiesDialog : OverlayWindow
{
    private readonly CancellationTokenSource _closing = new();

    public PropertiesDialog(FilePropertiesViewModel properties)
    {
        InitializeComponent();
        DataContext = properties;
        Loaded += (_, _) => _ = properties.MeasureAsync(_closing.Token);
        Closed += (_, _) => _closing.Cancel();
    }

    /// <summary>「Windows のプロパティ…」を押して閉じたか。</summary>
    public bool WantsWindows { get; private set; }

    private void OnWindows(object sender, RoutedEventArgs e)
    {
        WantsWindows = true;
        Close();
    }
}
