using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>直近 3 分の温度の折れ線と、しきい値の線。</summary>
public sealed class HeatGraph : FrameworkElement
{
    private const double Left = 44, Right = 118, Top = 8, Bottom = 24;

    private IReadOnlyList<HeatPoint> _points = [];
    private HeatLimits _limits = HeatLimits.Of(null);
    private DateTime _now;

    public void Show(IReadOnlyList<HeatPoint> points, HeatLimits limits, DateTime now)
    {
        (_points, _limits, _now) = (points, limits, now);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth - Left - Right, height = ActualHeight - Top - Bottom;
        if (width < 50 || height < 50)
            return;
        Brush Find(string key) => (Brush)FindResource(key);
        double low = 30, high = Math.Max(100, _limits.Emergency + 4);
        double Y(double temp) => Math.Round(Top + height * (1 - (Math.Clamp(temp, low, high) - low) / (high - low))) + 0.5;
        double X(DateTime at) => Left + width * (1 - Math.Clamp((_now - at).TotalSeconds / 180, 0, 1));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Words(string text, Brush brush) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Yu Gothic UI"), 12, brush, dpi);

        var grid = new Pen(Find("BorderBrush"), 1);
        for (var t = 40; t < high; t += 20)
        {
            dc.DrawLine(grid, new Point(Left, Y(t)), new Point(Left + width, Y(t)));
            var label = Words($"{t}°", Find("SubtleTextBrush"));
            dc.DrawText(label, new Point(Left - label.Width - 8, Y(t) - label.Height / 2));
        }
        var below = double.MinValue; // 右の札が重ならないように、上から順に下げて置く
        foreach (var (name, temp, key) in new[] { ("緊急停止", _limits.Emergency, "DangerTextBrush"), ("一時停止", _limits.Pause, "FolderBrush"), ("注意", _limits.Warn, "WarningBrush"), ("再開", _limits.Resume, "SuccessBrush") })
        {
            var y = Y(temp);
            dc.DrawLine(new Pen(Find(key), 1) { DashStyle = new DashStyle([4, 4], 0) }, new Point(Left, y), new Point(Left + width, y));
            var label = Words($"{name} {temp}°C", Find(key));
            var at = Math.Max(y - label.Height / 2, below);
            dc.DrawText(label, new Point(Left + width + 8, at));
            below = at + label.Height;
        }
        foreach (var (text, seconds) in new[] { ("3分前", 180), ("2分前", 120), ("1分前", 60), ("いま", 0) })
        {
            var label = Words(text, Find("SubtleTextBrush"));
            dc.DrawText(label, new Point(Left + width * (1 - seconds / 180.0) - label.Width / 2, Top + height + 6));
        }
        if (_points.Count == 0)
            return;
        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(new Point(X(_points[0].At), Y(_points[0].TempC)), false, false);
            g.PolyLineTo([.. _points.Skip(1).Select(p => new Point(X(p.At), Y(p.TempC)))], true, true);
        }
        line.Freeze();
        dc.DrawGeometry(null, new Pen(Find("Accent2Brush"), 2) { LineJoin = PenLineJoin.Round }, line);
        dc.DrawEllipse(Find("Accent2Brush"), null, new Point(X(_points[^1].At), Y(_points[^1].TempC)), 4, 4);
    }
}

/// <summary>GPU の温度（2026-12-16）。生成エンジンが止まっていても、GPU のドライバーから直接読む。</summary>
public partial class HeatPage : UserControl, ICreatePage
{
    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;

    public HeatPage(ShellViewModel shell, CreateHub hub)
    {
        InitializeComponent();
        (_shell, _hub) = (shell, hub);
        hub.HeatRead += Update;
        hub.PropertyChanged += OnHub;
        Update();
    }

    public void OnShown()
    {
        _shell.CreateCountText = "";
        Update();
    }

    public void Close()
    {
        _hub.HeatRead -= Update;
        _hub.PropertyChanged -= OnHub;
    }

    private void OnHub(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CreateHub.EngineState) or nameof(CreateHub.ComfyState))
            Update();
    }

    private void Update()
    {
        var limits = _hub.Limits;
        static string Gb(long n) => (n / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture);
        if (_hub.Reading is { } r)
        {
            (Temp.Text, Level.Text) = (_hub.HeatText, r.TempC < limits.Pause ? $"{_hub.HeatLevel}（一時停止まであと {limits.Pause - r.TempC}°C）" : _hub.HeatLevel);
            (Load.Text, LoadBar.Value) = ($"{r.Utilization}%", r.Utilization);
            (Vram.Text, VramBar.Value) = ($"{Gb(r.VramUsed)} / {Gb(r.VramTotal)} GB", r.VramTotal > 0 ? r.VramUsed * 100.0 / r.VramTotal : 0);
            Device.Text = r.Name;
        }
        else
        {
            (Temp.Text, Level.Text, Load.Text, Vram.Text, Device.Text) = ("—", "GPUの温度を読めません（NVIDIAのGPUとドライバーが必要です）", "—", "—", "");
            (LoadBar.Value, VramBar.Value) = (0, 0);
        }
        Graph.Show(_hub.HeatPoints, limits, _hub.HeatPoints is [.., var last] ? last.At : DateTime.Now);
        LimitText.Text = $"{limits.Pause}°C になったら生成を一時停止し、{limits.Resume}°C まで冷めたら続けます。{limits.Emergency}°C で緊急停止します。{limits.Warn}°C からは注意の色で知らせます。";
        Owners.Text = _hub.EngineState switch
        {
            Creating.EngineState.Running => $"ComfyUI（画像・動画）：{_hub.ComfyText}\nローカルLLM：生成中は降ろします",
            _ => "生成エンジンは止まっているので、MediaShelfは使っていません。",
        } + "\n同時に載せるのは1つだけです。";
    }

    private void OnSettings(object sender, RoutedEventArgs e) => _shell.OpenCreateSettings();
}
