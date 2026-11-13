using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MediaShelf.App.Views;

/// <summary>
/// 右クリックのメニューを、使うときに作る（v1.4.2。2026-11-07 ユーザー「画面の要素の表示が遅い」）。
/// カードのテンプレートで ContextMenu="{StaticResource WorkMenu}"（x:Shared="False"）とすると、カードを 1 枚並べるたびに
/// 数十の項目のあるメニューを丸ごと作っていた。Key に資源の名前を入れておくと、右ボタンを押したとき・キーボードの選択が来たときに
/// はじめて FindResource でメニューを作って ContextMenu に入れる（そのあとは今までどおり）。
/// </summary>
public static class LazyMenu
{
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key", typeof(string), typeof(LazyMenu), new PropertyMetadata(null, OnKeyChanged));

    public static string? GetKey(DependencyObject element) => (string?)element.GetValue(KeyProperty);

    public static void SetKey(DependencyObject element, string? value) => element.SetValue(KeyProperty, value);

    /// <summary>作ったメニューの資源の名前（Key が変わったら作り直す）。</summary>
    private static readonly DependencyProperty MadeProperty = DependencyProperty.RegisterAttached(
        "Made", typeof(string), typeof(LazyMenu), new PropertyMetadata(null));

    private static void OnKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        if (e.OldValue is null)
        {
            element.PreviewMouseRightButtonDown += (_, _) => Ensure(element);
            element.PreviewKeyDown += (_, args) =>
            {
                if (args.Key == Key.Apps || (args.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
                    Ensure(element);
            };
            element.GotKeyboardFocus += (_, _) => Ensure(element);
        }
        // 使い回された項目（リスト表示の行など）で種類が変わったら、次に使うときに作り直す
        if (element.GetValue(MadeProperty) is string made && made != (string?)e.NewValue)
        {
            element.ClearValue(FrameworkElement.ContextMenuProperty);
            element.ClearValue(MadeProperty);
        }
    }

    /// <summary>まだ作っていなければ、今の Key のメニューを作って付ける（テスト・画面書き出しからも呼ぶ）。</summary>
    public static void Ensure(FrameworkElement element)
    {
        if (GetKey(element) is not { } requested)
            return;
        // 2026-11-13: フォルダー画面のファイル（PC のファイルそのもの）は、ファイルの操作だけのメニュー
        var key = requested == "WorkMenu" && element.DataContext is ViewModels.GalleryItem { IsDiskFile: true } ? "DiskFileMenu" : requested;
        if (element.GetValue(MadeProperty) as string == key)
            return;
        if (element.TryFindResource(key) is ContextMenu menu)
        {
            element.ContextMenu = menu;
            element.SetValue(MadeProperty, key);
        }
    }
}
