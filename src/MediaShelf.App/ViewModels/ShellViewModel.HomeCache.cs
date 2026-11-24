using System.IO;
using System.Text.Json;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- ホームのキャッシュ（2026-11-24 ユーザー希望「ホーム画面がどうしても重いのでキャッシュしたものを出すようにして、裏で更新するとかどうすか」）----
// 前は、開くたびに使った記録を DB から読み終えるまで段が空（読み込み中の印）で、上の数も全作品を数え終えるまで「…」だった。
// 前回出したホームの段（作品の ID・続きからの位置）と上の数をデータのフォルダーの home.cache.json に覚え、
// 次に開いたときはまずそれを出し、裏で使った記録を読み直して作り直す（中身が同じなら差し替えない。ApplyHome）。
// 作品の中身（名前・絵）は一覧（works.cache から先に出したもの）の今の作品を使う。消えた作品は出さない。
public sealed partial class ShellViewModel
{
    public const string HomeCacheFileName = "home.cache.json";

    private sealed record HomeCacheResume(string Id, int? Page, long? PositionMs);

    private sealed record HomeCacheFile(List<string> Favorites, int FavoriteCount, List<HomeCacheResume> Resume, List<string> Recent, int[]? Stats);

    /// <summary>使った記録を DB から読み終えた（それまでは前回のホームを出したままにする）。</summary>
    private bool _activityLoaded;

    /// <summary>今のホームの段は、キャッシュから出したもの。</summary>
    private bool _homeFromCache;

    /// <summary>前回数えたホームの上の数（作品・新着の整理・要確認・お気に入り）。数え終えるまで出す。</summary>
    private int[]? _cachedHomeStats;

    /// <summary>最後に書いたキャッシュ（同じなら書かない）。</summary>
    private HomeCacheFile? _homeCache;

    private static readonly object HomeCacheGate = new();

    private string? HomeCachePath => _dataDirectory is { Length: > 0 } directory ? Path.Combine(directory, HomeCacheFileName) : null;

    /// <summary>前回のホームを出す（一覧の作品が読めていなければ何もしない）。</summary>
    private async Task ShowCachedHomeAsync()
    {
        if (HomeCachePath is not { } path || _allWorks.Count == 0)
            return;
        var works = _allWorks;
        var matchers = _matchers;
        var picks = await Task.Run<(HomeCacheFile File, HomePicks Picks)?>(() =>
        {
            HomeCacheFile? file;
            try
            {
                file = File.Exists(path) ? JsonSerializer.Deserialize<HomeCacheFile>(File.ReadAllText(path)) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                return null; // 読めなければ、ふつうに読み込む
            }
            return file is null ? null : (File: file, Picks: ResolveHomeCache(file, works, matchers));
        });
        if (picks is not { } cached)
            return;
        _cachedHomeStats ??= cached.File.Stats is { Length: 4 } stats ? stats : null;
        _homeCache = cached.File;
        if (_activityLoaded || HomeSections.Count > 0 || !IsHomePage)
            return;
        _homeFromCache = true;
        ApplyHome(cached.Picks);
    }

    /// <summary>キャッシュの作品の ID を、今の一覧の作品に置き換える（なくなった作品・隠したメディアだけの作品は出さない）。</summary>
    private static HomePicks ResolveHomeCache(HomeCacheFile file, IReadOnlyList<WorkSummary> works, IReadOnlyList<MediaMatcher> matchers)
    {
        var wanted = file.Favorites.Concat(file.Recent).Concat(file.Resume.Select(r => r.Id)).ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, WorkSummary>(wanted.Count, StringComparer.Ordinal);
        foreach (var work in works)
        {
            if (wanted.Contains(work.Id))
                found[work.Id] = work;
        }
        WorkSummary? Find(string id) => found.TryGetValue(id, out var work) && IsInShownMedia(matchers, work) ? work : null;
        return new(
            [.. file.Favorites.Select(Find).OfType<WorkSummary>()],
            file.FavoriteCount,
            [.. file.Resume.Select(r => (Activity: new WorkActivity(r.Id, r.Page, r.PositionMs, default), Work: Find(r.Id)))
                .Where(p => p.Work is not null).Select(p => (p.Activity, p.Work!))],
            [.. file.Recent.Select(Find).OfType<WorkSummary>()]);
    }

    /// <summary>ホームの段（picks。null なら前に書いた段のまま）と上の数を、裏でキャッシュに書く（前と同じなら書かない）。</summary>
    private void SaveHomeCache(HomePicks? picks)
    {
        if (HomeCachePath is not { } path || IsDetachedWindow || !_activityLoaded)
            return; // 使った記録を読む前の段（続きからが空）は覚えない
        if (picks is not null)
            _homeFromCache = false;
        var previous = _homeCache;
        var file = picks is null
            ? previous is null ? null : previous with { Stats = _cachedHomeStats }
            : new HomeCacheFile(
                [.. picks.Favorites.Select(w => w.Id)], picks.FavoriteCount,
                [.. picks.Resume.Select(p => new HomeCacheResume(p.Work.Id, p.Activity.Page, p.Activity.PositionMs))],
                [.. picks.Recent.Select(w => w.Id)], _cachedHomeStats);
        if (file is null || (previous is not null && SameCache(previous, file)))
            return;
        _homeCache = file;
        _ = Task.Run(() =>
        {
            try
            {
                // 続けて書いたときに古い中身が最後に残らないよう、1 つずつ、書くときの最新の中身を書く
                lock (HomeCacheGate)
                {
                    var latest = Volatile.Read(ref _homeCache);
                    var temp = path + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(latest));
                    File.Move(temp, path, overwrite: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 書けなくてもホームは出ている（次に開くときはふつうに読み込む）
            }
        });
    }

    private static bool SameCache(HomeCacheFile a, HomeCacheFile b) =>
        a.FavoriteCount == b.FavoriteCount && a.Favorites.SequenceEqual(b.Favorites) && a.Recent.SequenceEqual(b.Recent)
        && a.Resume.SequenceEqual(b.Resume) && (a.Stats ?? []).SequenceEqual(b.Stats ?? []);
}
