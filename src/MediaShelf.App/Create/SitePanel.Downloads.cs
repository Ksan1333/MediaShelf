using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Create;

/// <summary>右の欄の「ダウンロード」（2026-12-22）: モデルのダウンロードと、参考画像の保存の進み具合。前は集めるのダウンロードの画面にまとめていた。</summary>
internal sealed partial class SitePanel
{
    private const string DownloadsTab = "downloads";

    private List<CreateDownload>? _drawnDownloads;
    private object? _downloadsBody;

    /// <summary>タブを替えたとき（帯のボタンの色を合わせる）。</summary>
    public event Action? TabChanged;

    /// <summary>「ダウンロード」を選んでいるか。</summary>
    public bool IsDownloadsTab => _tab == DownloadsTab;

    public void ShowDownloadsTab() => _tabs.Children.OfType<RadioButton>().First(b => b.Uid == DownloadsTab).IsChecked = true;

    /// <summary>一覧を描く。進み具合は行が自分で変えるので、並べ直すのは増えた・減った・終わったときだけ。</summary>
    private void DrawDownloads()
    {
        var items = _hub.Downloads.ToList();
        var canClear = items.Any(d => !d.IsActive);
        if (_scroll.Content is not null && _scroll.Content == _downloadsBody && _drawnDownloads is { } drawn && drawn.SequenceEqual(items) && _drawnClear == canClear)
            return;
        var top = _scroll.Content == _downloadsBody ? _scroll.VerticalOffset : 0;
        (_drawnDownloads, _drawnClear, _drawn) = (items, canClear, (_item, _tab));
        var body = new StackPanel { Margin = new Thickness(0, 0, 10, 20) };
        if (items.Count == 0)
        {
            _parts.Text(body, "Sub").Text = _site.IsCivitai ? "ダウンロードはありません。モデルの「DL」か画像の「保存」を押すと、ここに進み具合が出ます。" : "ダウンロードはありません。「ComfyUIに置く」を押すと、ここに進み具合が出ます。";
        }
        foreach (var item in items)
            body.Children.Add(new CreateDownloadRow(_owner, _hub, item, _status));
        if (canClear)
        {
            var clear = Press("終わったものを消す", _hub.ClearFinishedDownloads);
            clear.ToolTip = "この一覧から消します（置いたファイルは消えません）";
            body.Children.Add(Left(clear));
        }
        _scroll.Content = _downloadsBody = body;
        _scroll.ScrollToVerticalOffset(top);
    }

    private bool _drawnClear;
}
