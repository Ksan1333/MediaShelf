using System.IO;
using System.Net.Http;
using MediaShelf.App.Services;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>この PC にある催しと、そこに出る登録した作者。</summary>
/// <param name="SeenCount">前にカードを押したときの、その回の人数（回の Id ごと）。</param>
internal sealed record EventState(IReadOnlyList<ComikeEvent> Events, IReadOnlyList<EventLink> Links, IReadOnlyDictionary<string, int> SeenCount)
{
    public static EventState Empty { get; } = new([], [], new Dictionary<string, int>());
}

/// <summary>
/// 即売会の新しい回と一覧を調べ、登録した作者と結び付ける（2026-12-23 ユーザー希望「他のイベントを自動で紐づけたり」）。裏のスレッドで使う。
/// </summary>
internal sealed class EventWatcher(string dataDirectory, HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null)
{
    private const string SeenKey = "event_links_seen";

    /// <summary>これより前に終わった回は、結び付け直さない（前に結び付けたものは残る）。</summary>
    private const int OldDays = 400;

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private readonly Dictionary<string, string> _done = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public string Root { get; } = Path.Combine(CollectView.CollectFolder(dataDirectory), "comike");

    public EventFinder Finder => new(Root, handler, _now);

    private DateOnly Today => DateOnly.FromDateTime(_now().LocalDateTime);

    /// <summary>集めるを引き継いだあとだけ使える。</summary>
    private Store? OpenStore() => CollectTakeover.IsOwned(dataDirectory) ? new Store(Path.Combine(dataDirectory, CollectImport.FileName)) : null;

    /// <summary>主催者のページを見に行く。集めるを使っていなければ、何もしない。</summary>
    public async Task<EventCheck> CheckAsync(bool force, CancellationToken ct) => OpenStore() is null ? new([], []) : await Finder.CheckAsync(force, ct);

    /// <summary>すべての回と作者を結び付ける。一覧も作者も前と同じ回は、読み直さない。新しく結び付けたものも返す。</summary>
    public (EventState State, IReadOnlyList<EventLink> Fresh) Link()
    {
        lock (_gate)
        {
            if (OpenStore() is not { } store) return (EventState.Empty, []);
            var events = ComikeFiles.EventsIn(Root, Today);
            var creators = store.GetCreators();
            var people = new HashCode();
            foreach (var c in creators)
            {
                people.Add(c.Id);
                people.Add(c.Name);
                foreach (var text in c.Accounts.Select(a => a.Url).Concat(c.Circles).Concat(c.Aliases)) people.Add(text);
            }
            var who = people.ToHashCode().ToString("x");
            var fresh = new List<EventLink>();
            foreach (var info in events)
            {
                var files = new ComikeFiles(Root, info.Id);
                if (files.FetchedAt is not { } at || info.Days.Count > 0 && info.Days[^1].AddDays(OldDays) < Today) continue;
                var stamp = $"{at.Ticks:x}-{who}";
                if (_done.GetValueOrDefault(info.Id) == stamp) continue;
                fresh.AddRange(store.SaveEventLinks(info.Id, EventMatcher.Match(creators, files.LoadCircles()), c => ComikeCreators.EventTags(info.Id, c)));
                _done[info.Id] = stamp;
            }
            return (new(events, store.GetEventLinks(), Seen(store)), fresh);
        }
    }

    private static Dictionary<string, int> Seen(Store store)
    {
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (store.GetSetting(SeenKey) ?? "").Split('\n'))
            if (line.Split('\t') is [var id, var count] && int.TryParse(count, out var n)) seen[id] = n;
        return seen;
    }

    /// <summary>その回の作者を見た（ホームのカードを、目立たせなくする）。</summary>
    public void MarkSeen(string eventId, int count)
    {
        if (OpenStore() is not { } store) return;
        var seen = Seen(store);
        if (seen.GetValueOrDefault(eventId) == count) return;
        seen[eventId] = count;
        store.SetSetting(SeenKey, string.Join('\n', seen.Select(s => $"{s.Key}\t{s.Value}")));
    }

    /// <summary>「この人ではない」。</summary>
    public void Reject(EventLink link) => OpenStore()?.RejectEventLink(link, ComikeCreators.EventTags(link.Event, link.Circle));
}
