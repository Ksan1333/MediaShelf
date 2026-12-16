using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MediaShelf.App.Views;

// 初めて開いたときに作る画面（2026-12-16 ユーザー希望「Arke はエクスプローラーを軽量化するという思想でうごいてるが、MediaShelf もそれに則ろう」）。
// 設定・タグの一覧・作者のカード・バックアップ・重複は、起動とタブを別の窓に分けるたびに、使わなくても作っていた。
// 中身をひな型（DataTemplate）に入れたので、x:Name の部品はここで探す。前と同じ名前で使えるようにしている。
public partial class ShellView
{
    private ContentControl[] PageHosts => [SettingsHost, TagsHost, AuthorsHost, BackupHost, DuplicatesHost];

    private static ContentPresenter? PresenterOf(ContentControl host) =>
        VisualTreeHelper.GetChildrenCount(host) > 0 ? VisualTreeHelper.GetChild(host, 0) as ContentPresenter : null;

    /// <summary>その画面を、もう作ったか。</summary>
    internal static bool IsBuilt(ContentControl host) => PresenterOf(host) is { } presenter && VisualTreeHelper.GetChildrenCount(presenter) > 0;

    /// <summary>画面の部品（まだ作っていなければ null）。</summary>
    private static T? Built<T>(ContentControl host, string name) where T : class =>
        IsBuilt(host) ? host.ContentTemplate.FindName(name, PresenterOf(host)) as T : null;

    /// <summary>画面の部品（まだなら、ここで画面を作る）。</summary>
    private static T Part<T>(ContentControl host, string name) where T : class
    {
        if (!IsBuilt(host))
        {
            host.ApplyTemplate();
            PresenterOf(host)!.ApplyTemplate();
        }
        return Built<T>(host, name) ?? throw new InvalidOperationException("画面に部品がありません: " + name);
    }

    /// <summary>名前の部品（もう作った画面の中も探す。なければ null）。</summary>
    internal object? FindPart(string name) => FindName(name) ?? PageHosts.Select(h => Built<object>(h, name)).FirstOrDefault(p => p is not null);

    private ScrollViewer SettingsScroll => Part<ScrollViewer>(SettingsHost, nameof(SettingsScroll));
    private FrameworkElement SettingsColumn => SettingsPart(nameof(SettingsColumn));
    private ItemsControl MediaList => Part<ItemsControl>(SettingsHost, nameof(MediaList));
    private FrameworkElement MediaDropLine => Part<FrameworkElement>(SettingsHost, nameof(MediaDropLine));
    private ContentControl CollectSettingsHost => Part<ContentControl>(SettingsHost, nameof(CollectSettingsHost));
    private PageColumns CreateSettingsHost => Part<PageColumns>(SettingsHost, nameof(CreateSettingsHost));
    private TextBlock CollectSettingsEmpty => Part<TextBlock>(SettingsHost, nameof(CollectSettingsEmpty));
    private FrameworkElement SettingsPart(string name) => Part<FrameworkElement>(SettingsHost, name);

    private ScrollViewer BackupScroll => Part<ScrollViewer>(BackupHost, nameof(BackupScroll));
    private PageColumns BackupColumn => Part<PageColumns>(BackupHost, nameof(BackupColumn));
    private FrameworkElement BackupStatusCard => Part<FrameworkElement>(BackupHost, nameof(BackupStatusCard));
    private FrameworkElement InterruptedSection => Part<FrameworkElement>(BackupHost, nameof(InterruptedSection));
    private FrameworkElement MirrorSection => Part<FrameworkElement>(BackupHost, nameof(MirrorSection));
    private FrameworkElement MirrorProblemSection => Part<FrameworkElement>(BackupHost, nameof(MirrorProblemSection));
    private ItemsControl MirrorList => Part<ItemsControl>(BackupHost, nameof(MirrorList));
}
