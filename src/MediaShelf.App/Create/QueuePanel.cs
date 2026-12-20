using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>生成の予約の一覧（順番を変える・取り消す・止めておく）。</summary>
internal sealed class QueuePanel : StackPanel
{
    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly FormParts _parts;

    public QueuePanel(FrameworkElement owner, ShellViewModel shell, CreateHub hub)
    {
        (_shell, _hub, _parts) = (shell, hub, new FormParts(owner, () => { }));
        hub.QueueChanged += Show;
        Show();
    }

    public void Close() => _hub.QueueChanged -= Show;

    /// <summary>まだ始まっていない予約・終わったばかりの予約の数。</summary>
    public int Count { get; private set; }

    public event Action? Changed;

    private void Show()
    {
        List<KilnQueueItem> items = [];
        var paused = false;
        try { (items, paused) = _hub.IsReady ? (_hub.Store.Queue(5), _hub.Store.QueuePaused) : ([], false); }
        catch (SqliteException) { }
        Children.Clear();
        Count = items.Count;
        if (Count > 0)
        {
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(tools, Dock.Right);
            tools.Children.Add(_parts.Button(paused ? "予約を再開する" : "予約を止めておく", () => Ask("set_queue_paused", new { paused = !paused })));
            tools.Children.Add(_parts.Button("終わったものを片付ける", () => Ask("clear_finished_queue", new { })));
            head.Children.Add(tools);
            _parts.Text(head, "Section", paused ? "予約（止めています）" : "予約");
            Children.Add(head);
            var waiting = items.Where(i => i.Status == "pending").ToList();
            foreach (var item in items)
                Children.Add(Row(item, waiting));
        }
        Changed?.Invoke();
    }

    private Border Row(KilnQueueItem item, List<KilnQueueItem> waiting)
    {
        var row = new DockPanel();
        var at = waiting.IndexOf(item);
        if (at >= 0)
        {
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(tools, Dock.Right);
            if (at > 0)
                tools.Children.Add(_parts.Button("先にする", () => Ask("move_queued", new { id = item.Id, up = true })));
            if (at < waiting.Count - 1)
                tools.Children.Add(_parts.Button("後にする", () => Ask("move_queued", new { id = item.Id, up = false })));
            tools.Children.Add(_parts.Button("取り消す", () => Ask("cancel_queued", new { id = item.Id })));
            foreach (Button b in tools.Children)
                b.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(tools);
        }
        if (item.Status == "interrupted")
        {
            var resume = _parts.Button("続きを生成する", () => Ask("resume_queued", new { id = item.Id }));
            (resume.Margin, resume.ToolTip) = (new Thickness(8, 0, 0, 0), "残りの枚数を、もう一度予約に入れます");
            DockPanel.SetDock(resume, Dock.Right);
            row.Children.Add(resume);
        }
        var state = item.Status switch { "pending" => item.ScheduledAt is { } when ? $"{CreatePages.When(when)} から" : "待っています", "running" => "生成しています", "done" => "終わりました", "cancelled" => "取り消しました", "error" => "止まりました", "interrupted" => "途中で止まっています", var s => s };
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { FontSize = 14, Text = item.Label.Length > 0 ? item.Label : "生成", TextTrimming = TextTrimming.CharacterEllipsis });
        _parts.Text(words, "Sub", $"{state}・{item.Target:N0}{(item.Kind == "rokuro" ? "本" : "枚")}{(item.Message is { Length: > 0 } m ? "・" + m : "")}", 2);
        row.Children.Add(words);
        return new Border { Padding = new Thickness(0, 8, 0, 8), BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = _parts.Brush("BorderBrush"), Child = row };
    }

    private async void Ask(string command, object args)
    {
        // 押すと並びが変わるので、続けて押したものが次の予約に当たらないようにする
        if (_asking || Environment.TickCount64 - _answeredAt < 400)
            return;
        _asking = true;
        try
        {
            if (await _hub.TryAsync(() => _hub.CallAsync(command, args)) is { } error)
                _shell.StatusText = error;
            _hub.RefreshQueue();
        }
        finally { (_asking, _answeredAt) = (false, Environment.TickCount64); }
    }

    private bool _asking;
    private long _answeredAt = long.MinValue / 2;
}
