using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class HoverPreviewView : UserControl
{
    public HoverPreviewView()
    {
        InitializeComponent();
        // 映像のウィンドウができたら（小さいビューアを開くたびに作り直される）、無音の再生を始める
        Video.HandleCreated += _ => Dispatcher.BeginInvoke(StartVideoIfReady);
        DataContextChanged += (_, _) => Dispatcher.BeginInvoke(StartVideoIfReady);
    }

    /// <summary>映像のウィンドウがもうあれば再生を始める（1 回だけ）。</summary>
    public void StartVideoIfReady()
    {
        if (DataContext is HoverPreviewViewModel { IsVideo: true } preview && Video.Handle != 0)
            preview.StartVideo(Video.Handle);
    }

    /// <summary>ホイールでめくる（下で次）。</summary>
    private void OnMediaWheel(object sender, MouseWheelEventArgs e)
    {
        if (DataContext is not HoverPreviewViewModel { IsPages: true } preview)
            return;
        (e.Delta < 0 ? preview.NextPageCommand : preview.PreviousPageCommand).Execute(null);
        e.Handled = true;
    }
}
