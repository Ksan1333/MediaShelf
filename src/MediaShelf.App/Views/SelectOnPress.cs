using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MediaShelf.App.Views;

/// <summary>
/// 左の一覧・画面のタブ: 押した項目だけを選ぶ（v1.12.0。2026-11-10 ユーザー指摘「ゴーストタッチが起こって違う画面に行ったりする」）。
/// ListBox は押すとマウスを捕まえ、押したまま動かすと通った項目を次々に選ぶ。捕まえたらすぐ放す（選ぶのは押したときに済んでいる）。
/// 文字のキーで項目へ飛ぶ機能（TextSearch）も切る。
/// </summary>
public static class SelectOnPress
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SelectOnPress), new PropertyMetadata(false, OnChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
            return;
        list.GotMouseCapture -= Release;
        if (e.NewValue is true)
        {
            list.GotMouseCapture += Release;
            list.IsTextSearchEnabled = false;
        }
    }

    private static void Release(object sender, MouseEventArgs e)
    {
        if (sender is ListBox list && ReferenceEquals(Mouse.Captured, list))
            list.ReleaseMouseCapture();
    }
}
