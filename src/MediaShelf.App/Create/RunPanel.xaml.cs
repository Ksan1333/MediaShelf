using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>生成の進み具合の欄（目標の枚数で区切った棒・採用した画像・言葉で直す）。生成の画面の下の帯の上に開く。</summary>
public partial class RunPanel : UserControl
{
    private static readonly string[] Fixes = ["背景を夜に", "もっと笑顔に", "引きの構図に", "全身が入るように", "明るい色に"];

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly Func<string, Task<string?>> _fix;

    /// <param name="fix">言葉で直して、もう一度生成する（できなければ理由を返す）。</param>
    public RunPanel(ShellViewModel shell, CreateHub hub, Func<string, Task<string?>> fix)
    {
        InitializeComponent();
        (_shell, _hub, _fix) = (shell, hub, fix);
        foreach (var text in Fixes)
        {
            var chip = new Button { Style = (Style)FindResource("SmallButton"), Content = text };
            chip.Click += (_, _) => FixBox.Text = FixBox.Text.Trim().Length > 0 ? $"{FixBox.Text.Trim()}、{text}" : text;
            FixChips.Children.Add(chip);
        }
        hub.Run.PropertyChanged += OnRun;
        hub.Run.Shots.CollectionChanged += OnShots;
        Show();
        ShowShots();
    }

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
        StepText.Visibility = run.StepText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSegments(run);
        // 言葉で直せるのは、この画面の画像の生成が終わってから（組み合わせ探索・動画は、プロンプトを 1 つ直しても意味がない）
        Fix.Visibility = run.IsClip || run.IsExplore ? Visibility.Collapsed : Visibility.Visible;
        var ready = !run.IsActive && _hub.HasLlm && !_fixing;
        (FixButton.IsEnabled, FixBox.IsEnabled) = (ready, ready);
        if (!_fixing)
            FixNote.Text = !_hub.HasLlm ? "ローカルLLMを設定すると使えます。" : run.IsActive ? "生成が終わると使えます。" : FixNote.Text.StartsWith("生成が", StringComparison.Ordinal) ? "" : FixNote.Text;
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

    private int _turn;

    private async void ShowShots()
    {
        var turn = ++_turn;
        Shots.Children.Clear();
        var shots = _hub.Run.Shots.Take(24).ToList();
        foreach (var shot in shots)
        {
            var tile = new Button { Style = (Style)FindResource("Tile"), Width = 84, Height = 104, Margin = new Thickness(0, 0, 8, 4), ToolTip = "大きく見る" };
            AutomationProperties.SetName(tile, "採用した画像を大きく見る");
            tile.Click += (_, _) => _ = _shell.OpenArrivalsAsync(shot.Path, [.. shots.Select(s => s.Path)], "生成結果", showInfo: true);
            Shots.Children.Add(tile);
            var picture = await Task.Run(() => CreatePages.Picture(_shell, shot.Path));
            if (turn != _turn)
                return;
            if (picture is not null)
                (tile.Background, tile.Effect) = (new ImageBrush(picture) { Stretch = Stretch.UniformToFill }, CreatePages.Blur(_shell));
        }
        if (shots.Count > 0)
        {
            var more = new Button { Style = (Style)FindResource("SmallButton"), Content = "生成結果で見る", VerticalAlignment = VerticalAlignment.Center };
            more.Click += (_, _) => _shell.OpenCreatePage(ShellViewModel.ResultsLabel);
            Shots.Children.Add(more);
        }
    }

    private bool _fixing;

    private async void OnFix(object sender, RoutedEventArgs e)
    {
        var text = FixBox.Text.Trim();
        if (text.Length == 0 || _fixing)
            return;
        _fixing = true;
        Show();
        FixNote.Text = "プロンプトを直しています…";
        var error = await _fix(text);
        _fixing = false;
        FixNote.Text = error ?? "";
        if (error is null)
            FixBox.Text = "";
        Show();
    }

    private void OnFixKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnFix(sender, e);
        }
    }
}
