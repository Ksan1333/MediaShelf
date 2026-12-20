using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>動画の右の欄の「文字」。今の文が変わったら、見える所まで送る（マウスで読んでいる間は送らない）。</summary>
public partial class TranscriptPanel : UserControl
{
    public TranscriptPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is TranscriptViewModel old)
                old.CurrentChanged -= Follow;
            if (e.NewValue is TranscriptViewModel shown)
                shown.CurrentChanged += Follow;
        };
    }

    private void Follow(SpokenRow row)
    {
        if (IsVisible && !Lines.IsMouseOver)
            Lines.ScrollIntoView(row);
    }
}
