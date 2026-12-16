using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>サイドバーの下のカード（温度・10 個の目盛り・生成エンジンのようす）。押すと「GPUの温度」を開く。</summary>
public partial class HeatCard : UserControl
{
    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;

    public HeatCard(ShellViewModel shell, CreateHub hub)
    {
        InitializeComponent();
        (_shell, _hub) = (shell, hub);
        for (var i = 0; i < 10; i++)
            Steps.Children.Add(new Rectangle { RadiusX = 2, RadiusY = 2, Margin = new Thickness(0, 0, 3, 0) });
        _hub.PropertyChanged += OnHub;
        Update();
    }

    public void Close() => _hub.PropertyChanged -= OnHub;

    private void OnHub(object? sender, PropertyChangedEventArgs e) => Update();

    private void Update()
    {
        (Temp.Text, Level.Text) = (_hub.HeatText, _hub.HeatLevel);
        (EngineLine.Text, Detail.Text) = (_hub.EngineText, _hub.EngineDetail);
        Light.Fill = Brush(_hub.EngineLight switch { "on" => "SuccessBrush", "wait" => "WarningBrush", "bad" => "DangerBrush", _ => "MutedBrush" });
        for (var i = 0; i < 10; i++)
            ((Rectangle)Steps.Children[i]).Fill = Brush(i >= _hub.HeatSteps ? "Surface3Brush" : i >= 9 ? "DangerBrush" : i >= 7 ? "WarningBrush" : "SuccessBrush");
    }

    private Brush Brush(string key) => (Brush)FindResource(key);

    private void OnOpen(object sender, RoutedEventArgs e) => _shell.OpenCreatePage(ShellViewModel.HeatLabel);
}
