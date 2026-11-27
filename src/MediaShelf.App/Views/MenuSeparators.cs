using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MediaShelf.App.Views;

/// <summary>
/// 右クリックメニューの区切り線を、開くたびに整える（2026-11-27 ユーザー希望「右クリックメニューの並びはエクスプローラーとほぼ同じにして」で
/// メニューを並べ直したとき）。項目は画面・選んだものによって隠れるので、先頭・最後の区切りと、項目のない区切りの続きを隠す。
/// 区切りの見え隠れはここで決める（区切りに Visibility のバインディングを付けなくてよい）。
/// </summary>
public static class MenuSeparators
{
    private static bool _registered;

    /// <summary>すべての ContextMenu と下の段のメニューで、開いたときに区切りを整える（アプリの起動で 1 回）。</summary>
    public static void Register()
    {
        if (_registered)
            return;
        _registered = true;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(OnOpened));
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.SubmenuOpenedEvent, new RoutedEventHandler(OnOpened));
    }

    private static void OnOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource) || sender is not ItemsControl menu)
            return;
        Tidy(menu);
        // 項目の見え隠れ（PlacementTarget をたどるバインディング）が開いた直後に決まることがあるので、描く前にもう一度
        menu.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Tidy(menu));
    }

    /// <summary>区切りを整える。項目が要素でないメニュー（ItemsSource で作る入れる先など）はそのまま。</summary>
    public static void Tidy(ItemsControl menu)
    {
        var elements = menu.Items.OfType<UIElement>().ToList();
        if (elements.Count != menu.Items.Count)
            return;
        for (var i = 0; i < elements.Count; i++)
        {
            if (elements[i] is not Separator separator)
                continue;
            var show = HasItemBefore(elements, i) && HasItemAfter(elements, i);
            separator.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>前の出ている区切り（または先頭）から i までに、出ている項目があるか。</summary>
    private static bool HasItemBefore(List<UIElement> elements, int i)
    {
        for (var j = i - 1; j >= 0; j--)
        {
            if (elements[j] is Separator)
            {
                if (elements[j].Visibility == Visibility.Visible)
                    return false;
                continue;
            }
            if (elements[j].Visibility == Visibility.Visible)
                return true;
        }
        return false;
    }

    /// <summary>i から次の区切り（または最後）までに、出ている項目があるか。</summary>
    private static bool HasItemAfter(List<UIElement> elements, int i)
    {
        for (var j = i + 1; j < elements.Count; j++)
        {
            if (elements[j] is Separator)
                return false;
            if (elements[j].Visibility == Visibility.Visible)
                return true;
        }
        return false;
    }
}
