using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace MediaShelf.App.Create;

/// <summary>モデルのダウンロード・参考画像の保存の 1 行（サイトの右の欄と、ダウンロードの画面）。</summary>
internal sealed class CreateDownloadRow : Border
{
    public CreateDownloadRow(FrameworkElement owner, CreateHub hub, CreateDownload item, Action<string> status)
    {
        var parts = new FormParts(owner, () => { });
        (Style, Padding, Margin, DataContext) = (parts.Style("Card"), new Thickness(12, 10, 12, 10), new Thickness(0, 0, 0, 8), item);
        Binding While() => new(nameof(CreateDownload.IsActive)) { Converter = new BooleanToVisibilityConverter() };

        var stop = parts.Button("やめる", async () =>
        {
            if (await hub.CancelDownloadAsync(item) is { } error)
                status(error);
        });
        (stop.Margin, stop.VerticalAlignment) = (new Thickness(10, 0, 0, 0), VerticalAlignment.Center);
        stop.SetBinding(VisibilityProperty, While());
        DockPanel.SetDock(stop, Dock.Right);

        var body = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = parts.Text(body, "Sub");
        name.Foreground = parts.Brush("TextBrush");
        name.SetBinding(TextBlock.TextProperty, nameof(CreateDownload.Name));
        parts.Text(body, "Sub", top: 3).SetBinding(TextBlock.TextProperty, nameof(CreateDownload.Detail));
        var bar = new ProgressBar { Style = parts.Style("ThinProgressBar"), Height = 5, Maximum = 100, Margin = new Thickness(0, 7, 0, 0) };
        bar.SetBinding(RangeBase.ValueProperty, new Binding(nameof(CreateDownload.Percent)) { Mode = BindingMode.OneWay });
        bar.SetBinding(VisibilityProperty, While());
        body.Children.Add(bar);
        Child = new DockPanel { Children = { stop, body } };
    }
}
