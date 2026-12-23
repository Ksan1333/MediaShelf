using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;
using MediaShelf.Platform;

namespace MediaShelf.App.Views;

/// <summary>
/// 操作の結果の知らせ（ShellView の部品）。前は左下にずっと出していた
/// （2026-12-23 ユーザー「左下のメッセージが気になる。トースト通知にして一定時間で消えるようにするのはどう？」）。
/// 見ていない間に終わった作業の結果は、窓に戻るまで残す。窓を使っている間に出たもの（自分で押した結果など）は、ほかのアプリへ移っても消える。
/// </summary>
public partial class Toast : ShellPage
{
    internal static readonly TimeSpan Step = TimeSpan.FromMilliseconds(250);

    /// <summary>これより長く何も触っていなければ、席を外しているとみなす。</summary>
    private static readonly TimeSpan Away = TimeSpan.FromSeconds(60);

    private readonly DispatcherTimer _clock;
    private TimeSpan _seen;

    /// <summary>出したときに見ていなかったので、窓に戻るのを待っている。</summary>
    private bool _waits;

    public Toast()
    {
        InitializeComponent();
        _clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = Step };
        _clock.Tick += (_, _) => Tick(IsHere(), Body.IsMouseOver || Body.IsKeyboardFocusWithin);
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ShellViewModel old)
                old.StatusSaid -= OnSaid;
            if (e.NewValue is not ShellViewModel shell)
                return;
            shell.StatusSaid += OnSaid;
            if (shell.TakeWaitingStatus() is { Length: > 0 } waiting)
                Show(waiting);
        };
    }

    /// <summary>札（出す知らせがないときは隠れている）。</summary>
    internal FrameworkElement Card => Body;

    internal string Text => Body.Visibility == Visibility.Visible ? Words.Text : "";

    /// <summary>出しておく長さ。長い文と、うまくいかなかった知らせは長くする。</summary>
    internal static TimeSpan TimeFor(string text, bool details) =>
        TimeSpan.FromSeconds(Math.Clamp(3.5 + text.Length * 0.06, details || Trouble().IsMatch(text) ? 10 : 4, 14));

    [GeneratedRegex("ません|失敗|見つからない|エラー|問題が起きた")]
    private static partial Regex Trouble();

    private void OnSaid(string text)
    {
        if (Dispatcher.CheckAccess())
            Show(text);
        else
            Dispatcher.BeginInvoke(() => Show(text));
    }

    private void Show(string text)
    {
        if (text.Length == 0)
        {
            Hide();
            return;
        }
        _seen = TimeSpan.Zero;
        _waits = !IsHere();
        (Words.Text, Words.ToolTip) = (text, text);
        ToastUndo.Visibility = text.Contains("Ctrl+Z", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        if (Body.Visibility != Visibility.Visible)
        {
            Body.Visibility = Visibility.Visible;
            Fade(0, 1);
        }
        else
            Body.BeginAnimation(OpacityProperty, null); // 消えかけていたら、戻す
        _clock.Start();
        UIElementAutomationPeer.FromElement(Words)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>時計の 1 刻み。here は窓を使っているか、held は知らせに触っているか（読んでいる・ボタンを押そうとしている）。</summary>
    internal void Tick(bool here, bool held)
    {
        _waits &= !here;
        Count(!_waits && !held);
    }

    /// <summary>1 刻み進める（見ている間だけ数える）。</summary>
    internal void Count(bool watched)
    {
        if (!watched)
            return;
        _seen += Step;
        if (_seen >= TimeFor(Words.Text, (DataContext as ShellViewModel)?.HasStatusDetails == true))
            Hide();
    }

    /// <summary>この窓を使っているか（テストで替える）。</summary>
    internal Func<bool>? Here { get; set; }

    private bool IsHere() => Here?.Invoke() ?? (Window.GetWindow(this) is { IsActive: true } && UserIdle.Time() < Away);

    private void Hide()
    {
        _clock.Stop();
        if (Body.Visibility != Visibility.Visible)
            return;
        var text = Words.Text;
        Fade(1, 0, () =>
        {
            if (!_clock.IsEnabled && Words.Text == text) // 消している間に、次の知らせが出ていなければ
                Body.Visibility = Visibility.Collapsed;
        });
    }

    private void Fade(double from, double to, Action? then = null)
    {
        if (PresentationSource.FromVisual(this) is null || !SystemParameters.ClientAreaAnimation)
        {
            then?.Invoke();
            return;
        }
        var fade = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(160)) { FillBehavior = to == 1 ? FillBehavior.Stop : FillBehavior.HoldEnd };
        fade.Completed += (_, _) =>
        {
            then?.Invoke();
            if (Body.Visibility != Visibility.Visible)
                Body.BeginAnimation(OpacityProperty, null);
        };
        Body.BeginAnimation(OpacityProperty, fade);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Hide();
}
