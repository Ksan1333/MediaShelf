using System.Windows;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// メディアを足す窓（2026-11-12 から中身は MediaEditor。設定の行で開くのと同じ）。
/// 「足す」で DialogResult = true、Value に決めた値。
/// </summary>
public partial class MediaDialog : Window
{
    public MediaDialog(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate,
        MediaEditOptions? options = null, string okText = "決める")
    {
        InitializeComponent();
        Heading.Text = heading;
        Editor = new MediaEditor(initial, defaults, validate, options, okText);
        Editor.Saved += value =>
        {
            Value = value;
            DialogResult = true;
        };
        Editor.Cancelled += () => DialogResult = false;
        EditorHost.Content = Editor;
        Value = initial;
        Loaded += (_, _) => Editor.FocusName();
    }

    public MediaEditor Editor { get; }

    public MediaEditRequest Value { get; private set; }
}
