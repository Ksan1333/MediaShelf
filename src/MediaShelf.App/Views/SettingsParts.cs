using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MediaShelf.App.Views;

// 設定の画面の部品（2026-12-16 ユーザー「設定画面が見にくいように思うがどうか？」「設定は直して」）。見た目は Themes/SettingsParts.xaml。
// 1 項目を 1 行にして、左に名前と短い説明、右にスイッチやボタンを置く。長い説明（Help）は、名前の横の「?」にマウスを乗せると出す。

/// <summary>名前の横の「?」。長い説明がなければ出さない。</summary>
public sealed class SettingsHelp : Control
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(SettingsHelp), new PropertyMetadata(""));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
}

/// <summary>関係する項目のまとまり（見出しと、1 枚の枠）。</summary>
public sealed class SettingsGroup : HeaderedContentControl
{
    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(nameof(Note), typeof(string), typeof(SettingsGroup), new PropertyMetadata(""));
    public static readonly DependencyProperty HelpProperty = DependencyProperty.Register(nameof(Help), typeof(string), typeof(SettingsGroup), new PropertyMetadata("", SettingsSearch.OnHelpChanged));
    public static readonly DependencyProperty WordsProperty = DependencyProperty.Register(nameof(Words), typeof(string), typeof(SettingsGroup), new PropertyMetadata(""));
    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(nameof(Actions), typeof(object), typeof(SettingsGroup), new PropertyMetadata(null, OnActionsChanged));

    /// <summary>見出しの下の短い説明。</summary>
    public string Note { get => (string)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }

    /// <summary>「?」で出す長い説明。</summary>
    public string Help { get => (string)GetValue(HelpProperty); set => SetValue(HelpProperty, value); }

    /// <summary>検索で当てる言葉（見出し・説明に出てこないもの）。</summary>
    public string Words { get => (string)GetValue(WordsProperty); set => SetValue(WordsProperty, value); }

    /// <summary>見出しの右のボタン。</summary>
    public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }

    private static void OnActionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // 中のボタンの Binding が画面の DataContext を受け継ぐように、論理ツリーにつなぐ
        var group = (SettingsGroup)d;
        if (e.OldValue is not null)
            group.RemoveLogicalChild(e.OldValue);
        if (e.NewValue is not null)
            group.AddLogicalChild(e.NewValue);
    }
}

/// <summary>1 項目の行。Header が名前、Content が右に置く操作。</summary>
public sealed class SettingsRow : HeaderedContentControl
{
    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(nameof(Note), typeof(string), typeof(SettingsRow), new PropertyMetadata(""));
    public static readonly DependencyProperty HelpProperty = DependencyProperty.Register(nameof(Help), typeof(string), typeof(SettingsRow), new PropertyMetadata("", SettingsSearch.OnHelpChanged));
    public static readonly DependencyProperty IsFieldProperty = DependencyProperty.Register(nameof(IsField), typeof(bool), typeof(SettingsRow), new PropertyMetadata(false));

    public string Note { get => (string)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }

    public string Help { get => (string)GetValue(HelpProperty); set => SetValue(HelpProperty, value); }

    /// <summary>右が場所などの入力欄（名前の幅をそろえ、残りを欄に使う）。</summary>
    public bool IsField { get => (bool)GetValue(IsFieldProperty); set => SetValue(IsFieldProperty, value); }
}

/// <summary>入・切の行。行のどこを押しても切り替わる。Content が名前。</summary>
public sealed class SettingsSwitch : CheckBox
{
    public static readonly DependencyProperty NoteProperty = DependencyProperty.Register(nameof(Note), typeof(string), typeof(SettingsSwitch), new PropertyMetadata(""));
    public static readonly DependencyProperty HelpProperty = DependencyProperty.Register(nameof(Help), typeof(string), typeof(SettingsSwitch), new PropertyMetadata("", SettingsSearch.OnHelpChanged));

    public string Note { get => (string)GetValue(NoteProperty); set => SetValue(NoteProperty, value); }

    public string Help { get => (string)GetValue(HelpProperty); set => SetValue(HelpProperty, value); }
}

/// <summary>行を積み、見えている行の間にだけ線を引く（検索で行が減っても、線が余らない）。</summary>
public sealed class SettingsRows : StackPanel
{
    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(nameof(LineBrush), typeof(Brush), typeof(SettingsRows),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? LineBrush { get => (Brush?)GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        InvalidateVisual(); // 行の高さ・数が変わったら、線も引き直す
        return base.ArrangeOverride(arrangeSize);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (LineBrush is null)
            return;
        var top = 0.0;
        foreach (var row in InternalChildren.OfType<FrameworkElement>().Where(c => c.Visibility == Visibility.Visible))
        {
            if (top > 0)
                dc.DrawRectangle(LineBrush, null, new Rect(0, Math.Round(top), ActualWidth, 1));
            top += row.DesiredSize.Height;
        }
    }
}

/// <summary>入・切を逆にする（切っている間だけ隠す行に使う）。</summary>
public sealed class NotConverter : IValueConverter
{
    public static readonly NotConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) => value is not true;
}

/// <summary>設定の検索: 当たった行と、そのまとまりだけを出す。</summary>
public static class SettingsSearch
{
    /// <summary>
    /// ふだんは出さず、検索で当たったときだけ出す（2026-12-17 ユーザー希望「他にもこういう感じで簡略化できる設定とかないだろうか」）。
    /// 使っていない設定・ほかの場所で変えられる設定のまとまりと行に付ける。
    /// </summary>
    public static readonly DependencyProperty OnlyWhenSearchedProperty = DependencyProperty.RegisterAttached("OnlyWhenSearched", typeof(bool), typeof(SettingsSearch),
        new PropertyMetadata(false, (d, e) =>
        {
            ((UIElement)d).Visibility = (bool)e.NewValue ? Visibility.Collapsed : Visibility.Visible;
            OnShownChanged(d, e);
        }));

    public static bool GetOnlyWhenSearched(DependencyObject d) => (bool)d.GetValue(OnlyWhenSearchedProperty);

    public static void SetOnlyWhenSearched(DependencyObject d, bool value) => d.SetValue(OnlyWhenSearchedProperty, value);

    /// <summary>設定の「機能」で切った機能の行（検索でも出さない。2026-12-19）。</summary>
    public static readonly DependencyProperty SwitchedOffProperty = DependencyProperty.RegisterAttached("SwitchedOff", typeof(bool), typeof(SettingsSearch), new PropertyMetadata(false, OnShownChanged));

    public static bool GetSwitchedOff(DependencyObject d) => (bool)d.GetValue(SwitchedOffProperty);

    public static void SetSwitchedOff(DependencyObject d, bool value) => d.SetValue(SwitchedOffProperty, value);

    /// <summary>
    /// 節の下の「詳しい設定を出す」を押すまで出さない（2027-01-02 ユーザー「設定が複雑になってるのを簡略化したい」）。
    /// 初めのままで使える項目の、まとまりと行に付ける。検索では、押さなくても当たる。
    /// </summary>
    public static readonly DependencyProperty DetailProperty = DependencyProperty.RegisterAttached("Detail", typeof(bool), typeof(SettingsSearch), new PropertyMetadata(false, OnShownChanged));

    public static bool GetDetail(DependencyObject d) => (bool)d.GetValue(DetailProperty);

    public static void SetDetail(DependencyObject d, bool value) => d.SetValue(DetailProperty, value);

    /// <summary>切った機能の行か、詳しい設定かが変わった（置いてある画面が、出すものを決め直す）。</summary>
    internal static readonly RoutedEvent ShownChangedEvent = EventManager.RegisterRoutedEvent("ShownChanged", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(SettingsSearch));

    private static void OnShownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => (d as UIElement)?.RaiseEvent(new RoutedEventArgs(ShownChangedEvent, d));

    internal static void OnHelpChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        AutomationProperties.SetHelpText(d, e.NewValue as string ?? "");

    /// <summary>中のまとまりを絞り込む。何か残れば true（matches が null なら、詳しい設定は details のときだけ出して、残りを全部出す）。</summary>
    internal static bool Filter(DependencyObject root, Func<string, bool>? matches, bool details = false) => Filter(root, matches, details, out _);

    /// <param name="detailCount">詳しい設定の項目の数（出していなくても数える）。</param>
    internal static bool Filter(DependencyObject root, Func<string, bool>? matches, bool details, out int detailCount)
    {
        var any = false;
        detailCount = 0;
        foreach (var group in Find<SettingsGroup>(root))
        {
            var title = $"{group.Header} {group.Note} {group.Help} {group.Words}";
            var all = matches is null || matches(title);
            var usual = !GetSwitchedOff(group) && !GetOnlyWhenSearched(group);
            var detail = GetDetail(group);
            var shown = !GetSwitchedOff(group) && all && (matches is not null || usual && (details || !detail));
            var rows = Find<SettingsRows>(group).SelectMany(r => r.Children.OfType<FrameworkElement>()).ToList();
            if (usual && detail && rows.Count == 0)
                detailCount++;
            var left = 0;
            foreach (var row in rows)
            {
                var named = row is SettingsRow or SettingsSwitch; // ほかは、上の行で選んだフォルダーの一覧
                var rare = detail || GetDetail(row);
                if (named && usual && rare && !GetSwitchedOff(row) && !GetOnlyWhenSearched(row))
                    detailCount++;
                var hit = !GetSwitchedOff(row) && (matches is null ? !GetOnlyWhenSearched(row) && (details || !rare) : all || matches($"{title} {TextOf(row)}"));
                row.Visibility = hit ? Visibility.Visible : Visibility.Collapsed;
                shown |= hit && matches is not null && !GetSwitchedOff(group);
                left += hit && named ? 1 : 0;
            }
            if (left == 0 && group.Content is SettingsRows)
                shown = false; // 行が 1 つも残らないまとまりは、見出しと空の枠だけになるので出さない
            group.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            any |= shown;
        }
        return any;
    }

    private static string TextOf(FrameworkElement row) => row switch
    {
        SettingsRow r => $"{r.Header} {r.Note} {r.Help}",
        SettingsSwitch s => $"{s.Content} {s.Note} {s.Help}",
        _ => "",
    };

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found)
                yield return found;
            else
                foreach (var inner in Find<T>(child))
                    yield return inner;
        }
    }
}
