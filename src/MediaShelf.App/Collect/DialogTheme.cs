using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Collect;

/// <summary>
/// 集めるの別の窓（作者の登録・保存先にある動画・文字の入力）を、MediaShelf の暗い見た目にそろえる。
/// 2026-11-13 ユーザー指摘「作者登録画面が変（ダークモードだと文字が消える）」: 窓は MediaShelf のテーマを読まず、
/// チェックボックスが黒い文字のまま黒い地に描かれて見えなかった（ほかの 2 つの窓は白い地のままだった）。
/// </summary>
static class DialogTheme
{
    public static void Apply(Window window)
    {
        // チェックボックス・ラジオボタン・スクロールバーの形と色は MediaShelf のテーマから
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) });
        window.SetResourceReference(Control.BackgroundProperty, "SurfaceBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        window.SetResourceReference(Control.FontFamilyProperty, "UiFont");
    }
}
