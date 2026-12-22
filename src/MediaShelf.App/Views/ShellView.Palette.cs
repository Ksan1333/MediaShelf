using System.Windows;
using System.Windows.Controls.Primitives;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// 新しいタブの窓（PaletteView）を、画面の真ん中の上寄りに出す・しまう（2026-12-16）。
// Popup は初めて出すときに作る（起動を重くしない）。ほかのところを押すと閉じる。
public partial class ShellView
{
    private Popup? _palette;

    private void ShowPalette(ShellViewModel shell)
    {
        if (!shell.IsPaletteOpen)
        {
            if (_palette is { IsOpen: true })
                _palette.IsOpen = false;
            return;
        }
        if (!IsLoaded)
            return; // 窓に載せていない画面（テスト・見本の絵）では出さない
        if (_palette is null)
        {
            var view = new PaletteView();
            _palette = new Popup
            {
                Child = view, PlacementTarget = this, AllowsTransparency = true, StaysOpen = false, PopupAnimation = PopupAnimation.None,
                Placement = PlacementMode.Custom,
                CustomPopupPlacementCallback = (popup, target, _) =>
                    [new CustomPopupPlacement(new Point((target.Width - popup.Width) / 2, target.Height * 0.1), PopupPrimaryAxis.None)],
            };
            _palette.Opened += (_, _) => view.Start();
            _palette.Closed += (_, _) =>
            {
                if (DataContext is ShellViewModel current)
                    current.IsPaletteOpen = false;
            };
        }
        ((PaletteView)_palette.Child).DataContext = shell;
        _palette.IsOpen = true;
    }

    /// <summary>新しいタブの窓の「>」で選んだ操作: その操作のキーを押したのと同じことをする。</summary>
    private void RunShortcut(Shortcut shortcut)
    {
        if (DataContext is ShellViewModel shell && shortcut.Default is { } keys && !HandleKey(shell, keys, keys, isRepeat: false, typing: false))
            shell.StatusText = $"「{shortcut.Text}」は、この画面では使えません";
    }

    /// <summary>新しいタブの窓に貼った作品のページを、サイトの画面で開く（X は URL の欄だと保存の予約になるので、ページとして開く）。</summary>
    private void OpenSitePage(string url)
    {
        if (DataContext is not ShellViewModel shell || EnsureCollect(shell) is not { } collect)
            return;
        shell.ShowNavPage(MediaShelf.App.Create.CreateSites.Of(url) is null ? ShellViewModel.SitesLabel : ShellViewModel.CreateSitesLabel);
        if (MediaShelf.Collecting.Sources.TryParseUrl(url, out var source, out _) && source == MediaShelf.Collecting.Sources.X)
            collect.OpenXPage(url);
        else
            collect.OpenTyped(url);
    }

    /// <summary>その画面の検索欄へ。</summary>
    private bool FocusSearch(ShellViewModel shell)
    {
        if (SearchBoxOf(shell) is not { } box)
            return false;
        box.Focus();
        box.SelectAll();
        return true;
    }
}
