using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>「作る › 生成の記録」。採用になりやすい設定の集計で、計算は生成エンジンに頼む（2027-01-02 まではプロンプトの画面の「傾向」のタブ）。</summary>
public partial class TrendsPage : UserControl, ICreatePage
{
    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;

    public TrendsPage(ShellViewModel shell, CreateHub hub)
    {
        InitializeComponent();
        (_shell, _hub) = (shell, hub);
    }

    internal Task Loading { get; private set; } = Task.CompletedTask;

    public void OnShown() => Loading = LoadTrendsAsync();

    private sealed record TrendGroup(string Key, int Count, int Fired, int High, double? AvgRating);

    private sealed record LikedTag(string Tag, int High, int All, double Lift);

    private sealed record TrendsResult(int Total, int Kept, int Rated, int High, TrendGroup[] Checkpoints, TrendGroup[] Loras, TrendGroup[] Samplers, TrendGroup[] Sizes, TrendGroup[] StepGroups, TrendGroup[] CfgGroups, LikedTag[] LikedTags);

    private int _trendTurn;

    private async Task LoadTrendsAsync()
    {
        var turn = ++_trendTurn;
        Trend.Children.Clear();
        void Note(string text) => Trend.Children.Add(new TextBlock { Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 20, 0, 0), Text = text });
        _shell.CreateCountText = "";
        if (!_hub.HasEngine || !_hub.IsReady)
        {
            Note("傾向の集計には生成エンジンが必要です。「生成」の準備の画面から追加できます。");
            return;
        }
        Note("集計しています…");
        TrendsResult trends;
        try { trends = await _hub.CallAsync<TrendsResult>("trends", TrendArgs); }
        catch (EngineException e)
        {
            if (turn != _trendTurn)
                return;
            Trend.Children.Clear();
            Note(e.Message);
            return;
        }
        if (turn != _trendTurn)
            return;
        ShowTrends(trends);
    }

    private sealed record TrendSummary(string[] Points, string[] Next);

    /// <summary>傾向の要点と次に試すことを、ローカルLLMに書いてもらう欄。</summary>
    private FrameworkElement SummaryCard()
    {
        var body = new StackPanel();
        var go = new Button { Style = (Style)FindResource("SmallButton"), Content = "LLMにまとめてもらう", HorizontalAlignment = HorizontalAlignment.Left, Margin = default, IsEnabled = _hub.HasLlm };
        go.ToolTip = _hub.HasLlm ? "傾向の要点と、次に試すとよいことを書いてもらいます" : "設定の「作る」でローカルLLMを選ぶと使えます";
        ToolTipService.SetShowOnDisabled(go, true);
        body.Children.Add(go);
        go.Click += async (_, _) =>
        {
            (go.IsEnabled, go.Content) = (false, "まとめています…");
            while (body.Children.Count > 1)
                body.Children.RemoveAt(1);
            try
            {
                var summary = await _hub.CallAsync<TrendSummary>("trend_summary", TrendArgs);
                Lines("分かったこと", summary.Points);
                Lines("次に試すこと", summary.Next);
            }
            catch (EngineException e) { Lines("まとめられませんでした", [e.Message]); }
            (go.IsEnabled, go.Content) = (true, "もう一度まとめてもらう");
        };
        return new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 0, 12), Child = body };

        void Lines(string title, string[] lines)
        {
            if (lines.Length == 0)
                return;
            body.Children.Add(new TextBlock { Style = (Style)FindResource("Section"), FontSize = 14, Text = title, Margin = new Thickness(0, 12, 0, 4) });
            foreach (var line in lines)
                body.Children.Add(new TextBlock { Text = "・" + line, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        }
    }

    /// <summary>見本の画面: 架空の傾向（本物は生成エンジンが数える）。</summary>
    internal void Pose() => ShowTrends(new(240, 168, 60, 22, [new("架空の絵柄モデル.safetensors", 150, 112, 16, 3.9), new("架空の写実モデル.safetensors", 90, 56, 6, 3.4)],
        [new("架空の水彩.safetensors", 80, 64, 11, 4.1)], [new("euler_ancestral", 200, 144, 20, 3.8)], [new("832x1216", 190, 140, 18, 3.8)], [new("28", 220, 158, 21, 3.8)], [new("5.5", 180, 133, 17, 3.8)],
        [new("sunset", 9, 24, 2.1), new("window", 6, 20, 1.6)]));

    private static object TrendArgs => new { threshold = 4, model = (string?)null, tzOffset = (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes };

    private void ShowTrends(TrendsResult t)
    {
        Trend.Children.Clear();
        if (t.Total == 0)
        {
            Trend.Children.Add(new TextBlock { Style = (Style)FindResource("Sub"), Text = "生成した画像がたまると、残りやすい設定がここに出ます。" });
            return;
        }
        Trend.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 0, 0, 12),
            Text = $"生成した {t.Total:N0} 枚のうち、採用 {t.Kept:N0} 枚（{Share(t.Kept, t.Total)}）。★を付けた {t.Rated:N0} 枚のうち、★4以上は {t.High:N0} 枚です。棒は採用になった割合です。",
        });
        Trend.Children.Add(SummaryCard());
        var grid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, -12, 0) };
        Trend.Children.Add(grid);
        void Card(string title, IEnumerable<(string Name, double Share, string Text)> rows)
        {
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Style = (Style)FindResource("Section"), FontSize = 14, Text = title, Margin = new Thickness(0, 0, 0, 10) });
            foreach (var (name, share, text) in rows)
            {
                var head = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                var side = new TextBlock { Text = text, FontSize = 13, Foreground = (Brush)FindResource("SubtleTextBrush") };
                DockPanel.SetDock(side, Dock.Right);
                head.Children.Add(side);
                head.Children.Add(new TextBlock { Text = name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name, Margin = new Thickness(0, 0, 10, 0) });
                body.Children.Add(head);
                body.Children.Add(new ProgressBar { Style = (Style)FindResource("ThinProgressBar"), Value = share * 100, Margin = new Thickness(0, 0, 0, 10) });
            }
            if (body.Children.Count > 1)
                grid.Children.Add(new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 12, 12), Child = body });
        }
        static string Share(int part, int all) => all == 0 ? "—" : $"{part * 100.0 / all:0}%";
        static IEnumerable<(string, double, string)> Groups(TrendGroup[] groups, bool file = false) => groups.Where(g => g.Count >= 3).Take(10)
            .Select(g => (file ? CreatePages.Short(g.Key) : g.Key, (double)g.Fired / g.Count, $"{Share(g.Fired, g.Count)}・{g.Count:N0} 枚" + (g.AvgRating is { } avg ? $"・★{avg:0.0}" : "")));
        Card("モデル", Groups(t.Checkpoints, file: true));
        Card("LoRA", Groups(t.Loras, file: true));
        Card("サンプラー", Groups(t.Samplers));
        Card("大きさ", Groups(t.Sizes));
        Card("ステップ数", Groups(t.StepGroups));
        Card("CFG", Groups(t.CfgGroups));
        Card("★4以上の画像に多いタグ", t.LikedTags.Take(12).Select(g => (g.Tag, g.All == 0 ? 0 : (double)g.High / g.All, $"{g.High:N0} / {g.All:N0} 枚")));
    }
}
