using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>生成の進み具合の欄（目標の枚数で区切った棒・採用した画像）。生成の画面の「生成結果」のカードに開く。</summary>
public partial class RunPanel : UserControl
{
    private readonly CreateHub _hub;
    private readonly ShotWall _shots;

    public RunPanel(ShellViewModel shell, CreateHub hub)
    {
        InitializeComponent();
        _hub = hub;
        ShotsHost.Content = _shots = new ShotWall(this, shell, 230);
        hub.Run.PropertyChanged += OnRun;
        hub.Run.Shots.CollectionChanged += OnShots;
        Show();
        ShowShots();
    }

    internal Task Loading => _shots.Loading;

    public void Close()
    {
        _hub.Run.PropertyChanged -= OnRun;
        _hub.Run.Shots.CollectionChanged -= OnShots;
    }

    private void OnRun(object? sender, PropertyChangedEventArgs e) => Show();

    private void OnShots(object? sender, NotifyCollectionChangedEventArgs e) => ShowShots();

    private void Show()
    {
        var run = _hub.Run;
        (TitleText.Text, StepText.Text, CountText.Text, MessageText.Text) = (run.Title, run.StepText, run.Phase == RunPhase.Preparing ? "" : run.CountText, run.Message);
        CloseButton.Visibility = run.IsActive ? Visibility.Collapsed : Visibility.Visible;
        StepText.Visibility = run.StepText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSegments(run);
    }

    /// <summary>目標の枚数で区切った棒（採用は緑、今の 1 枚は青、まだのものは灰）。多いときは 1 本の棒。</summary>
    private void ShowSegments(RunProgress run)
    {
        Brush Find(string key) => (Brush)FindResource(key);
        var split = run.Target is > 0 and <= 24 && !run.IsExplore;
        var count = split ? run.Target : 1;
        if (Segments.Children.Count != count)
        {
            Segments.Children.Clear();
            Segments.ColumnDefinitions.Clear();
            for (var i = 0; i < count; i++)
            {
                Segments.ColumnDefinitions.Add(new ColumnDefinition());
                var bar = new ProgressBar { Style = (Style)FindResource("ThinProgressBar"), Height = 8, Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0), Maximum = 100 };
                AutomationProperties.SetName(bar, split ? $"{i + 1}枚目" : "進み具合");
                Grid.SetColumn(bar, i);
                Segments.Children.Add(bar);
            }
        }
        for (var i = 0; i < count; i++)
        {
            var bar = (ProgressBar)Segments.Children[i];
            var done = split ? i < run.Adopted : run.Phase == RunPhase.Done;
            bar.Value = done ? 100 : !split ? run.Fraction : i == run.Adopted && run.IsActive ? run.StepFraction * 100 : 0;
            bar.Foreground = Find(done ? "SuccessBrush" : "AccentBrush");
        }
    }

    private void ShowShots() => _shots.Show(_hub.Run.Shots.Take(24).Select(s => new Shot(s.Path, s.Path, 0, "採用した画像")));

    /// <summary>終わった生成の欄を閉じる（できた絵は「生成結果」の画面にある）。</summary>
    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (!_hub.Run.IsActive)
            _hub.Run.Phase = RunPhase.None;
    }
}
