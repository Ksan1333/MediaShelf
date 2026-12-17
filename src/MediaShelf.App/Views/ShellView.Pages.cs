using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MediaShelf.App.Views;

// 初めて開いたときに作る画面（2026-12-16 ユーザー希望「Arke はエクスプローラーを軽量化するという思想でうごいてるが、MediaShelf もそれに則ろう」）。
// 設定・タグの一覧・作者のカード・バックアップ・重複は、起動とタブを別の窓に分けるたびに、使わなくても作っていた。
// 中身はそれぞれのファイル（SettingsPage など。土台は ShellPage）にあり、ここはひな型（DataTemplate）から作る・探すだけ。
public partial class ShellView
{
    private ContentControl[] PageHosts => [SettingsHost, TagsHost, AuthorsHost, BackupHost, DuplicatesHost];

    private static ContentPresenter? PresenterOf(ContentControl host) =>
        VisualTreeHelper.GetChildrenCount(host) > 0 ? VisualTreeHelper.GetChild(host, 0) as ContentPresenter : null;

    /// <summary>その画面を、もう作ったか。</summary>
    internal static bool IsBuilt(ContentControl host) => PresenterOf(host) is { } presenter && VisualTreeHelper.GetChildrenCount(presenter) > 0;

    /// <summary>ひな型から作った画面（SettingsPage など。まだ作っていなければ null）。</summary>
    private static FrameworkElement? PageOf(ContentControl host) => IsBuilt(host) ? VisualTreeHelper.GetChild(PresenterOf(host)!, 0) as FrameworkElement : null;

    /// <summary>画面の部品（まだ作っていなければ null）。</summary>
    private static T? Built<T>(ContentControl host, string name) where T : class => PageOf(host)?.FindName(name) as T;

    /// <summary>ひな型から作る画面（まだなら、ここで作る）。</summary>
    private static T Page<T>(ContentControl host) where T : ShellPage
    {
        if (!IsBuilt(host))
        {
            host.ApplyTemplate();
            PresenterOf(host)!.ApplyTemplate();
        }
        return (T)PageOf(host)!;
    }

    /// <summary>名前の部品（もう作った画面の中も探す。なければ null）。</summary>
    internal object? FindPart(string name) => FindName(name) ?? Home.FindName(name) ?? Parts.Select(p => p.FindName(name)).FirstOrDefault(p => p is not null) ?? PageHosts.Select(h => Built<object>(h, name)).FirstOrDefault(p => p is not null);
}
