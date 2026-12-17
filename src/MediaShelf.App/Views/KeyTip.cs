using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 右クリックのメニューとツールチップに、今のキー（設定の「キーボード」で変えた割り当て）を書く。メニューは Id="file.rename"、
/// ツールチップは Text="新しいタブ（[tab.new]）" のように、操作の Id を [ ] で囲む。キーを外した操作は、かっこごと出さない。
/// 割り当てを変えてもすぐ合うように、出すたびに書き直す。決まったキー（Space・I・T など）は、文字のまま書いてよい。
/// </summary>
public static partial class KeyTip
{
    /// <summary>今の割り当て（どの窓も同じもの。ShellView が入れる）。</summary>
    public static KeyMap Map { get; set; } = new();

    public static readonly DependencyProperty IdProperty = DependencyProperty.RegisterAttached("Id", typeof(string), typeof(KeyTip), new(null, OnIdChanged));

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached("Text", typeof(string), typeof(KeyTip), new(null, OnTextChanged));

    public static string? GetId(DependencyObject item) => (string?)item.GetValue(IdProperty);

    public static void SetId(DependencyObject item, string? value) => item.SetValue(IdProperty, value);

    public static string? GetText(DependencyObject item) => (string?)item.GetValue(TextProperty);

    public static void SetText(DependencyObject item, string? value) => item.SetValue(TextProperty, value);

    /// <summary>[ ] の中の操作の Id を、今のキーに替える。</summary>
    public static string Fill(string text, KeyMap map) => Token().Replace(text, m =>
    {
        var keys = map.KeysOf(m.Groups["id"].Value);
        return keys.Length == 0 ? m.Groups["open"].Success && m.Groups["close"].Success ? "" : m.Groups["open"].Value + m.Groups["close"].Value
            : m.Groups["open"].Value + keys + m.Groups["close"].Value;
    });

    [GeneratedRegex(@"(?<open>（)?\[(?<id>[a-z.-]+)\](?<close>）)?")]
    private static partial Regex Token();

    private static void OnIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MenuItem item)
            return;
        item.IsVisibleChanged -= OnMenuShown;
        item.IsVisibleChanged += OnMenuShown;
        Write(item);
    }

    private static void OnMenuShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            Write((MenuItem)sender);
    }

    private static void Write(MenuItem item) => item.InputGestureText = GetId(item) is { } id ? Map.KeysOf(id) : "";

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        element.ToolTipOpening -= OnToolTipOpening;
        element.ToolTipOpening += OnToolTipOpening;
        Write(element);
    }

    private static void OnToolTipOpening(object sender, ToolTipEventArgs e) => Write((FrameworkElement)sender);

    private static void Write(FrameworkElement element) => element.ToolTip = GetText(element) is { } text ? Fill(text, Map) : null;
}
