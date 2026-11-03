using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 設定で足すサイドバーの項目（v0.47.0〜v0.55.0）は v0.55.1 でやめた（2026-11-04 ユーザー決定: メディアを足すのと重なるため、
/// 設定の「サイドバーの項目」を消す）。前の版で足した項目は表示しないが、設定ファイルからは消さずにそのまま書き戻す。
/// </summary>
public partial class ShellViewModel
{
    private List<SidebarEntry>? _keptSidebarItems;

    private void LoadSidebarItems(ViewSettings view) =>
        _keptSidebarItems = view.SidebarItems is { Count: > 0 } items ? [.. items] : null;
}
