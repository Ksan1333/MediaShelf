using System.Data.Common;
using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;
using MediaShelf.Core.Features;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 即売会と作者の結び付け（2026-12-23。中身は <see cref="EventWatcher"/>）。起動して少したったら、この PC にある一覧と作者を結び付け、
/// 1 日に 1 回、コミケ・コミティアなど（<see cref="EventFinder.Series"/>）の新しい回を調べる。ホームのカード・作者のページの札・作者別の絞り込みが、ここの一覧を使う。
/// </summary>
public sealed partial class ShellViewModel
{
    /// <summary>ホームの「登録した作者が出る即売会」のカード。</summary>
    public const string EventNewsLabel = "作者が出る即売会";

    private EventWatcher? _eventWatcher;
    private Task? _eventLoop;
    private CancellationTokenSource? _eventStop;
    private bool _checkEvents = true, _canWatchEvents;

    internal EventState EventState { get; private set; } = EventState.Empty;

    /// <summary>即売会の新しい回を自動で調べる（設定）。</summary>
    public bool CheckEvents
    {
        get => _checkEvents;
        set
        {
            if (!SetProperty(ref _checkEvents, value))
                return;
            SaveSettings();
            RestartEvents();
        }
    }

    internal EventWatcher? Events => _eventWatcher ??= string.IsNullOrEmpty(_dataDirectory) ? null : new EventWatcher(_dataDirectory);

    /// <summary>一覧との結び付けと、新しい回の見張りを始める（ライブラリを読み終えたあと）。</summary>
    internal void StartEventWatch(TimeSpan? firstDelay = null, EventWatcher? watcher = null)
    {
        if (IsDetachedWindow || string.IsNullOrEmpty(_dataDirectory))
            return;
        _canWatchEvents = true;
        _eventStop?.Cancel();
        if (!IsFeatureOn(Feature.Comike))
            return; // 機能を入れたら始める
        _eventWatcher = watcher ?? Events;
        _eventStop = new CancellationTokenSource();
        _eventLoop = WatchEventsAsync(firstDelay ?? TimeSpan.FromSeconds(90), _eventStop.Token);
    }

    /// <summary>作者を登録した・催しを足した・設定を変えた・機能を入れた（切った）: すぐ結び付け直す（切ったときは止める）。</summary>
    internal void RestartEvents()
    {
        if (_canWatchEvents)
            StartEventWatch(TimeSpan.FromSeconds(20));
    }

    /// <summary>1 回りを終えるまで（テスト用）。</summary>
    internal Task EventRound { get; private set; } = Task.CompletedTask;

    private async Task WatchEventsAsync(TimeSpan firstDelay, CancellationToken ct)
    {
        try
        {
            EventRound = LinkEventsAsync(null, ct);
            await EventRound;
            await Task.Delay(firstDelay, ct);
            while (!ct.IsCancellationRequested)
            {
                if (CheckEvents)
                {
                    EventRound = LookForEventsAsync(force: false, ct);
                    await EventRound;
                }
                await Task.Delay(TimeSpan.FromHours(1), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 結び付け直す・アプリを閉じる
        }
    }

    /// <summary>新しい回と一覧を調べて、作者と結び付ける（即売会の画面の「今すぐ調べる」も使う）。</summary>
    internal async Task<EventCheck> LookForEventsAsync(bool force, CancellationToken ct)
    {
        if (Events is not { } watcher)
            return new([], []);
        try
        {
            var check = await Task.Run(() => watcher.CheckAsync(force, ct), ct);
            await LinkEventsAsync(check, ct);
            return check;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) // 1 回の失敗で、次に起動するまで止めない
        {
            CrashLog.Write($"即売会の新しい回を調べられなかった: {ex.Message}");
            return new([], ["即売会"]);
        }
    }

    private async Task LinkEventsAsync(EventCheck? check, CancellationToken ct)
    {
        if (_eventWatcher is not { } watcher)
            return;
        try
        {
            var (state, fresh) = await Task.Run(watcher.Link, ct);
            if (ct.IsCancellationRequested)
                return;
            PutEvents(state);
            if (fresh.Count > 0)
                Creators?.AccountsChanged(); // 回のタグが付いた
            var today = DateOnly.FromDateTime(DateTime.Today);
            foreach (var listed in check?.Listed.Where(e => !e.IsOver(today)) ?? [])
                if (fresh.Where(l => l.Event == listed.Id).Select(l => l.CreatorId).Distinct().Count() is > 0 and var people)
                    StatusText = $"{listed.Title}のサークルの一覧が公開されました。登録した作者 {people:N0} 人が出ます。";
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or FormatException or AggregateException)
        {
            CrashLog.Write($"即売会と作者を結び付けられなかった: {ex.Message}");
        }
    }

    internal void PutEvents(EventState state)
    {
        EventState = state;
        OnPropertyChanged(nameof(EventState));
        if (IsHomePage)
            Home.Show();
    }

    /// <summary>作者の、催しの札（これから開かれるもの → 終わったもの）。</summary>
    internal IReadOnlyList<(ComikeEvent Event, EventLink Link)> EventsOf(long creatorId)
    {
        var order = EventState.Events.Select((e, i) => (e.Id, i)).ToDictionary(e => e.Id, e => e.i, StringComparer.OrdinalIgnoreCase);
        return [.. EventState.Links.Where(l => l.CreatorId == creatorId && order.ContainsKey(l.Event)).OrderBy(l => order[l.Event]).ThenBy(l => l.Circle, ComikeCircleOrder.Instance)
            .Select(l => (EventState.Events[order[l.Event]], l))];
    }

    /// <summary>「この人ではない」。</summary>
    internal async Task RejectEventAsync(EventLink link)
    {
        if (Events is not { } watcher)
            return;
        await Task.Run(() => watcher.Reject(link));
        PutEvents(EventState with { Links = [.. EventState.Links.Where(l => (l.Event, l.Circle.Id, l.CreatorId) != (link.Event, link.Circle.Id, link.CreatorId))] });
        Creators?.AccountsChanged();
        StatusText = $"「{link.Circle.Name}」を、この作者から外しました。次からも結び付けません。";
    }

    // ───────────── 即売会の画面を開く ─────────────

    /// <summary>即売会の画面で見せる回とサークル（画面が受け取ったら空にする）。</summary>
    internal (string Event, long? Circle)? WantedEvent { get; private set; }

    internal (string Event, long? Circle)? TakeWantedEvent()
    {
        var wanted = WantedEvent;
        WantedEvent = null;
        return wanted;
    }

    /// <summary>即売会の画面で、その回（と、そのサークルの机）を開く。</summary>
    internal void OpenEvent(string eventId, long? circleId = null)
    {
        WantedEvent = (eventId, circleId);
        ShowNavPage(ComikeLabel);
        OnPropertyChanged(nameof(WantedEvent)); // もう出しているとき
    }

    /// <summary>ホームのカードに出す回: これから開かれる、登録した作者が出るもののうち、いちばん近いもの。</summary>
    internal static (ComikeEvent Event, int People, bool IsNew)? NextEvent(EventState state, DateOnly today)
    {
        foreach (var e in state.Events.Where(e => !e.IsOver(today)))
            if (state.Links.Where(l => l.Event.Equals(e.Id, StringComparison.OrdinalIgnoreCase)).Select(l => l.CreatorId).Distinct().Count() is > 0 and var people)
                return (e, people, people > state.SeenCount.GetValueOrDefault(e.Id));
        return null;
    }

    private void OpenNextEvent()
    {
        if (NextEvent(EventState, DateOnly.FromDateTime(DateTime.Today)) is not var (next, people, isNew))
            return;
        if (isNew && Events is { } watcher)
        {
            PutEvents(EventState with { SeenCount = new Dictionary<string, int>(EventState.SeenCount, StringComparer.OrdinalIgnoreCase) { [next.Id] = people } });
            _ = Task.Run(() =>
            {
                try { watcher.MarkSeen(next.Id, people); }
                catch (Exception ex) when (ex is DbException or IOException) { CrashLog.Write($"即売会の「見た」を書けなかった: {ex.Message}"); }
            });
        }
        OpenEvent(next.Id);
    }
}
