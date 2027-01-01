using System.Windows;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 再生の画面のホイール（2027-01-02 ユーザー希望「音声も動画と同じようにスクロールで１０秒送りなどしたい」）。
/// Seeks を付けた所では、動画の映像の上と同じく 1 目盛りで 10 秒（下へ回すと進む）。Volume を付けた所では音量（上へ回すと大きく）。
/// 中の文・一覧・画像が先に受け取ったホイールには、何もしない。
/// </summary>
public static class PlayerWheel
{
    public static readonly DependencyProperty SeeksProperty = DependencyProperty.RegisterAttached(
        "Seeks", typeof(bool), typeof(PlayerWheel), new PropertyMetadata(false, (d, e) => Attach(d, OnSeekWheel, e.NewValue is true)));

    public static readonly DependencyProperty VolumeProperty = DependencyProperty.RegisterAttached(
        "Volume", typeof(bool), typeof(PlayerWheel), new PropertyMetadata(false, (d, e) => Attach(d, OnVolumeWheel, e.NewValue is true)));

    private static readonly DependencyProperty RemainderProperty = DependencyProperty.RegisterAttached("Remainder", typeof(int), typeof(PlayerWheel), new PropertyMetadata(0));

    public static bool GetSeeks(DependencyObject element) => (bool)element.GetValue(SeeksProperty);

    public static void SetSeeks(DependencyObject element, bool value) => element.SetValue(SeeksProperty, value);

    public static bool GetVolume(DependencyObject element) => (bool)element.GetValue(VolumeProperty);

    public static void SetVolume(DependencyObject element, bool value) => element.SetValue(VolumeProperty, value);

    private static void Attach(DependencyObject d, MouseWheelEventHandler handler, bool on)
    {
        if (d is not UIElement element)
            return;
        element.MouseWheel -= handler;
        if (on)
            element.MouseWheel += handler;
    }

    private static void OnSeekWheel(object sender, MouseWheelEventArgs e)
    {
        if (PlayerOf(sender) is not { } player)
            return;
        player.SeekByWheel(-Notches((DependencyObject)sender, e));
        e.Handled = true;
    }

    private static void OnVolumeWheel(object sender, MouseWheelEventArgs e)
    {
        if (PlayerOf(sender) is not { } player)
            return;
        var notches = Notches((DependencyObject)sender, e);
        for (var i = 0; i < Math.Abs(notches); i++)
            (notches > 0 ? player.VolumeUpCommand : player.VolumeDownCommand).Execute(null);
        e.Handled = true;
    }

    /// <summary>回した目盛りの数。タッチパッドは細かく届くので、1 目盛り分たまってから動かす。</summary>
    private static int Notches(DependencyObject element, MouseWheelEventArgs e)
    {
        var total = (int)element.GetValue(RemainderProperty) + e.Delta;
        element.SetValue(RemainderProperty, total % Mouse.MouseWheelDeltaForOneLine);
        return total / Mouse.MouseWheelDeltaForOneLine;
    }

    private static PlayerViewModel? PlayerOf(object sender) => (sender as FrameworkElement)?.DataContext switch
    {
        PlayerViewModel player => player,
        WorkContentsViewModel contents => contents.NowPlaying,
        _ => null,
    };
}
