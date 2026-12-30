using System.Windows;
using MediaShelf.App.Themes;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// 画面のさし色（2026-12-30 ユーザー希望「全てのページにさし色を入れるのはどうかな？」）。サイドバーのアイコンの色を、その画面の強調の色にする。
// 1 つの画面だけを出す場所は、ShellView.xaml と NavBar.xaml に書いてある。ここでは、何枚もの画面を出す場所を、今の画面に合わせる。
public partial class ShellView
{
    private void TintPages(ShellViewModel shell)
    {
        if (shell.SelectedNav?.Label is not { } label)
            return;
        FrameworkElement[] places = shell.IsCollectPage ? [CollectHost, SiteAddressHost]
            : shell.IsCreatePage ? [CreateHost, CreateSearchHost, CreateToolsHost]
            : shell.IsCarePage || shell.IsCleanupPage || shell.IsWatchPage || shell.IsShrinkPage ? [CareHost]
            : [];
        foreach (var place in places)
            PageAccent.SetOf(place, label);
        // 作品の一覧と上の帯は、新着の整理（中の「要確認」も）と、ライブラリ（標準の青）で同じものを使う
        var inbox = shell.PageTitleNav is { IsInbox: true } host ? host.Label : null;
        PageAccent.SetOf(List, inbox);
        PageAccent.SetOf(Bar, inbox);
    }
}
