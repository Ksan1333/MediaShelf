namespace MediaShelf.App.Views;

/// <summary>右下の進み具合（ShellView の部品）。</summary>
public partial class ActivityPanel : ShellPage
{
    public ActivityPanel() => InitializeComponent();

    private void OnRestAll(object sender, System.Windows.RoutedEventArgs e)
    {
        var menu = RestAllButton.ContextMenu!;
        (menu.DataContext, menu.PlacementTarget, menu.Placement) = (DataContext, RestAllButton, System.Windows.Controls.Primitives.PlacementMode.Top);
        menu.IsOpen = true;
    }

    // ---- 見出しをつかんで動かす ----

    /// <summary>これより動かすまでは、押しただけとみなす。</summary>
    private const double Slack = 4;

    private (System.Windows.Point Mouse, System.Windows.Point Corner)? _grab;
    private bool _moved;

    private void OnGripDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            _grab = null;
            Place(() => (Spot.X, Spot.Y) = (1, 1));
            return;
        }
        (_grab, _moved) = ((e.GetPosition(Spot), Spot.Corner), false);
        Grip.CaptureMouse();
    }

    private void OnGripMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_grab is { } grab)
            Drag(e.GetPosition(Spot) - grab.Mouse);
    }

    /// <summary>つかんだ所から、これだけ動かした。</summary>
    internal void Drag(System.Windows.Vector by)
    {
        if (_grab is not { } grab || (!_moved && by.Length < Slack))
            return;
        _moved = true;
        Spot.MoveTo(grab.Corner + by);
    }

    /// <summary>今の場所からつかむ（テスト）。</summary>
    internal void Grab() => (_grab, _moved) = ((default, Spot.Corner), false);

    private void OnGripUp(object sender, System.Windows.Input.MouseButtonEventArgs e) => Grip.ReleaseMouseCapture();

    private void OnGripLost(object sender, System.Windows.Input.MouseEventArgs e) => LetGo();

    internal void LetGo()
    {
        if (_moved)
            Place(() => { });
        (_grab, _moved) = (null, false);
    }

    private void Place(System.Action move)
    {
        move();
        (DataContext as ViewModels.ShellViewModel)?.Jobs.KeepPlace();
    }

    /// <summary>札（出す作業がないときは隠れている）。</summary>
    internal System.Windows.FrameworkElement Card => Body;
}
