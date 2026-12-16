using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>新しいタブの窓の中身（ShellView が Popup で出す。動画やブラウザーの上にも出るように、別の窓にしている）。</summary>
public partial class PaletteView : UserControl
{
    public PaletteView()
    {
        InitializeComponent();
        Input.PreviewKeyDown += (_, e) => e.Handled = OnKey(e.Key, Keyboard.Modifiers);
        Rows.SelectionChanged += (_, _) =>
        {
            if (Rows.SelectedItem is { } row)
                Rows.ScrollIntoView(row);
        };
    }

    /// <summary>出したとき: 入力欄に打てるようにし、カーソルを入っている文字のうしろに置く。</summary>
    internal void Start()
    {
        Input.Focus();
        Keyboard.Focus(Input);
        Input.CaretIndex = Input.Text.Length;
    }

    internal bool OnKey(Key key, ModifierKeys modifiers)
    {
        if (DataContext is not ShellViewModel shell)
            return false;
        switch (key)
        {
            case Key.Down:
                shell.MovePalette(1);
                return true;
            case Key.Up:
                shell.MovePalette(-1);
                return true;
            case Key.PageDown or Key.PageUp:
                shell.PaletteIndex = Math.Clamp(shell.PaletteIndex + (key == Key.PageDown ? 8 : -8), 0, Math.Max(0, shell.PaletteRows.Count - 1));
                return true;
            case Key.Enter:
                shell.RunPalette(other: modifiers.HasFlag(ModifierKeys.Shift));
                return true;
            case Key.Tab:
                shell.CompletePalette();
                Input.CaretIndex = Input.Text.Length;
                return true;
            case Key.Escape:
                shell.IsPaletteOpen = false;
                return true;
            default:
                return false;
        }
    }

    private void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: PaletteRow row } || DataContext is not ShellViewModel shell)
            return;
        e.Handled = true;
        shell.PaletteIndex = shell.PaletteRows.ToList().IndexOf(row);
        shell.RunPalette(other: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }
}
