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

    /// <summary>クイックルック（2026-12-16）: 画面の 8 割ほどの大きさで出す。</summary>
    public void ShowLarge(double screenWidth, double screenHeight)
    {
        Frame.Width = Math.Clamp(screenWidth * 0.8, 400, 1500);
        Media.Height = Math.Clamp(screenHeight * 0.8 - 90, 216, 1100);
        Keys.Visibility = System.Windows.Visibility.Visible;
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
