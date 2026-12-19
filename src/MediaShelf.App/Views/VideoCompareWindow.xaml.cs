using System.Windows;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>似ている動画の 2 本を並べて見る窓。</summary>
public partial class VideoCompareWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    public VideoCompareWindow(VideoCompareViewModel compare)
    {
        InitializeComponent();
        DataContext = compare;
        _timer.Tick += (_, _) => compare.Tick();
        Loaded += (_, _) =>
        {
            compare.Open(LeftVideo.Handle, RightVideo.Handle);
            _timer.Start();
        };
        Closing += (_, _) =>
        {
            _timer.Stop();
            compare.Dispose(); // 映像の窓がなくなる前に、描くのをやめる
        };
    }
}
