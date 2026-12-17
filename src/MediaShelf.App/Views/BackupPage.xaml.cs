using System.Windows;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>バックアップの画面。途中で止まった操作・完全バックアップの組・照合で見つかったもの。</summary>
public partial class BackupPage : ShellPage
{
    public BackupPage() => InitializeComponent();

    /// <summary>バックアップの左のツリー・帯で選んだ節まで送る（2026-11-14）。今の状態なら一番上へ。</summary>
    internal void ScrollTo(string section)
    {
        FrameworkElement? target = section switch
        {
            ShellViewModel.BackupInterruptedSection => InterruptedSection,
            ShellViewModel.BackupMirrorSection => MirrorSection,
            ShellViewModel.BackupProblemSection => MirrorProblemSection,
            _ => null,
        };
        // 2026-11-14 ユーザー指摘（組を押しても節の頭へ行くだけ）: ツリーで組を押したら、その組の行へ
        if (section.StartsWith(ShellViewModel.MirrorKeyPrefix, StringComparison.Ordinal) && DataContext is ShellViewModel shell
            && shell.MirrorIndexOf(section) is >= 0 and var index)
        {
            MirrorList.UpdateLayout();
            target = MirrorList.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement ?? MirrorSection;
        }
        if (target is null || !target.IsVisible)
        {
            BackupScroll.ScrollToTop();
            Flash(BackupStatusCard);
            return;
        }
        var top = target.TransformToAncestor(BackupColumn).Transform(new Point(0, 0)).Y;
        BackupScroll.ScrollToVerticalOffset(Math.Max(0, top - 8));
        Flash(target);
    }
}
