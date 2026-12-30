using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

namespace MediaShelf.App.Services;

/// <summary>
/// コレクションと、その鍵（docs/design/features/collections.md）。鍵のかかったコレクションの作品は、<see cref="WithoutLocked"/> を通して一覧の元から外す。
/// </summary>
public sealed partial class LibraryService
{
    private ImmutableHashSet<string> _openedLocks = [];
    private ImmutableHashSet<string> _hiddenWorks = [];

    /// <summary>今、鍵を開けているコレクション（このアプリの中だけ。スマホには開けて見せない）。</summary>
    public IReadOnlySet<string> OpenedLocks => Volatile.Read(ref _openedLocks);

    /// <summary>鍵で一覧から外した作品（鍵を開けたら、この作品だけを読み直す）。</summary>
    public IReadOnlySet<string> HiddenWorks => Volatile.Read(ref _hiddenWorks);

    public IReadOnlyList<CollectionSummary> ListCollections() => store.ListCollections();

    public IReadOnlyList<CollectionItem> ListCollectionItems(string? collectionId = null) => store.ListCollectionItems(collectionId);

    public string CreateCollection(string name, CollectionRule? rule = null) => store.CreateCollection(name, rule);

    public void UpdateCollection(CollectionSummary to) => store.UpdateCollection(to.Id, to.Name, to.Description, to.Cover, to.From, to.To, to.Rule);

    /// <summary>作者の名前が変わったとき、条件に前の名前があるコレクションに、新しい名前も足す。</summary>
    public void AddAuthorToRules(string from, string to) => RetryWhileBusy(() => store.AddAuthorToRules(from, to));

    public void ReplaceMediaInRules(string fromId, string toId) => RetryWhileBusy(() => store.ReplaceMediaInRules(fromId, toId));

    /// <summary>消す。戻すための控えを返す（中の作品・ファイルはそのまま）。</summary>
    public CollectionBackup? DeleteCollection(string id)
    {
        var backup = store.ReadCollection(id);
        store.DeleteCollection(id);
        return backup;
    }

    public CollectionBackup? ReadCollection(string id) => store.ReadCollection(id);

    public void RestoreCollection(CollectionBackup backup) => store.RestoreCollection(backup);

    public int AddToCollection(string id, IReadOnlyCollection<string> workIds) => store.AddToCollection(id, workIds);

    /// <summary>ライブラリの外のファイルを入れる。場所はボリュームで覚えるので、ドライブ文字が変わっても追える。</summary>
    public int AddFilesToCollection(string id, IReadOnlyCollection<string> fullPaths) =>
        store.AddFilesToCollection(id, [.. fullPaths.Select(p => volumes.TryLocate(p, out var volume, out var relative) ? (volume.VolumeId, relative) : ("", p))]);

    public void RemoveFromCollection(IReadOnlyCollection<string> itemIds) => store.RemoveFromCollection(itemIds);

    public void ReorderCollection(IReadOnlyCollection<string> itemIds) => store.ReorderCollection(itemIds);

    public void ReorderCollections(IReadOnlyCollection<string> ids) => store.ReorderCollections(ids);

    public void SetCollectionNote(string itemId, string note) => store.SetCollectionNote(itemId, note);

    /// <summary>コレクションに入れたライブラリの外のファイルの、今のフルパス（ドライブがつながっていなければ null）。</summary>
    public Func<CollectionItem, string?> CollectionFilePaths()
    {
        var mounts = Mounts();
        return item => item.Path is { } path ? FullPathOf(mounts, item.VolumeGuid ?? "", path) : null;
    }

    private Dictionary<string, string> Mounts() =>
        volumes.GetMountedVolumes().ToDictionary(v => v.VolumeId, v => v.MountPath, StringComparer.OrdinalIgnoreCase);

    private static string? FullPathOf(Dictionary<string, string> mounts, string volume, string path) =>
        volume.Length == 0 ? path : mounts.TryGetValue(volume, out var mount) ? Path.Combine(mount, path) : null;

    private IReadOnlyList<string> FullPathsOf(IReadOnlyList<(string VolumeGuid, string Path)> files)
    {
        if (files.Count == 0)
            return [];
        var mounts = Mounts();
        return [.. files.Select(f => FullPathOf(mounts, f.VolumeGuid, f.Path)).OfType<string>()];
    }

    // ---- 鍵 ----

    public bool HasLockedCollections() => store.ListCollections().Any(c => c.IsLocked);

    /// <summary>鍵をかける。かけたコレクションは、すぐ閉じる。</summary>
    public void LockCollection(string id, string pin)
    {
        store.LockCollection(id, pin);
        ImmutableInterlocked.Update(ref _openedLocks, s => s.Remove(id));
    }

    public void RemoveCollectionLock(string id)
    {
        store.RemoveCollectionLock(id);
        ImmutableInterlocked.Update(ref _openedLocks, s => s.Remove(id));
    }

    /// <summary>PIN が合えば、アプリを閉じるか <see cref="CloseLocks"/> を呼ぶまで開けておく。</summary>
    public bool OpenLock(string id, string pin)
    {
        if (!store.CheckCollectionPin(id, pin))
            return false;
        ImmutableInterlocked.Update(ref _openedLocks, s => s.Add(id));
        return true;
    }

    /// <summary>開けている鍵を全部閉じる。開けていなければ false。</summary>
    public bool CloseLocks() => Interlocked.Exchange(ref _openedLocks, []).Count > 0;

    /// <summary>鍵のかかったコレクションの作品か。evenOpened なら、今開けているものも隠す（スマホ・起動のキャッシュ）。</summary>
    public Func<WorkSummary, bool> LockedWorks(Func<string, WorkSummary, bool>? isInMedia = null, bool evenOpened = false)
    {
        var (works, rules) = store.GetLocked(evenOpened ? null : OpenedLocks);
        if (rules.Count == 0)
            return works.Count == 0 ? static _ => false : work => works.Contains(work.Id);
        var matches = rules.Select(r => Recommender.Matcher(r, isInMedia ??= MediaContains())).ToList();
        return work => works.Contains(work.Id) || matches.Any(m => m(work));
    }

    /// <summary>鍵のかかったコレクションの作品の Id。works は、もう鍵の作品を外した一覧でよい（外した分も見る）。</summary>
    public HashSet<string> LockedIds(IReadOnlyList<WorkSummary> works, Func<string, WorkSummary, bool>? isInMedia = null)
    {
        var (locked, rules) = store.GetLocked(OpenedLocks);
        var ids = locked.ToHashSet(StringComparer.Ordinal);
        if (rules.Count > 0)
            ids.UnionWith(works.Concat(ListWorks(HiddenWorks)).Where(LockedWorks(isInMedia)).Select(w => w.Id));
        return ids;
    }

    private Func<string, WorkSummary, bool> MediaContains()
    {
        var media = GetMediaDefinitions().ToDictionary(m => m.Id, m => new MediaMatcher(m), StringComparer.Ordinal);
        return (id, work) => media.TryGetValue(id, out var matcher) && matcher.Contains(work);
    }

    /// <summary>鍵のかかったコレクションの作品と、ごみ箱へ移している途中の作品を外した一覧。鍵で外した作品は <see cref="HiddenWorks"/> に覚える。</summary>
    public IReadOnlyList<WorkSummary> WithoutLocked(IReadOnlyList<WorkSummary> works)
    {
        var locked = LockedWorks();
        var removing = Volatile.Read(ref _removing);
        var hidden = new List<string>();
        var shown = new List<WorkSummary>(works.Count);
        foreach (var work in works)
        {
            if (locked(work))
                hidden.Add(work.Id);
            else if (removing.Count == 0 || !removing.Contains(work.Id))
                shown.Add(work);
        }
        if (shown.Count == works.Count)
            return works;
        ImmutableInterlocked.Update(ref _hiddenWorks, s => s.Union(hidden));
        return shown;
    }

    /// <summary>鍵のかかったコレクションに入れた、ライブラリの外のファイル（フルパス）。</summary>
    public HashSet<string> LockedPaths(bool evenOpened = false) =>
        FullPathsOf(store.GetCollectedPaths(lockedOnly: true, evenOpened ? null : OpenedLocks)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private sealed record KnownLocks(string Stamp, DateTime At, LockedFiles Files);

    /// <summary>画面の分と、開けていても隠す分（スマホ）。別々のスレッドから来るので、1 つの参照で入れ替える。</summary>
    private readonly KnownLocks?[] _lockedFiles = new KnownLocks?[2];

    /// <summary>
    /// 鍵のかかったコレクションの作品のファイル・フォルダー（フォルダー画面・スマホの公開フォルダー・見張り・重複で、名前を出さないため）。裏で呼ぶ。
    /// 条件で作ったものは全部の作品に当てるので、一覧をまだ読んでいなければ時間がかかる。作り直すのは、作品か鍵が変わってから。
    /// </summary>
    public LockedFiles LockedFiles(bool evenOpened = false)
    {
        var (ids, rules) = store.GetLocked(evenOpened ? null : OpenedLocks);
        var loose = LockedPaths(evenOpened);
        if (ids.Count == 0 && rules.Count == 0)
            return loose.Count == 0 ? Services.LockedFiles.None : new(loose);
        var locks = LockStamp() + string.Join(',', OpenedLocks.Order(StringComparer.Ordinal));
        var stamp = $"{store.GetWorksToken() ?? store.BeginWorksSnapshot()}{locks}/{loose.Count}";
        if (Volatile.Read(ref _lockedFiles[evenOpened ? 1 : 0]) is { } known && (known.Stamp == stamp
            || (rules.Count > 0 && known.Stamp.EndsWith($"{locks}/{loose.Count}", StringComparison.Ordinal) && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(1))))
            return known.Files;
        var locked = LockedWorks(evenOpened: evenOpened);
        var hidden = HiddenWorks;
        var works = rules.Count == 0 ? ListWorks([.. ids]) : hidden.Count > 0 && !evenOpened ? ListWorks([.. ids.Union(hidden)]) : ListWorks();
        var roots = GetRoots();
        foreach (var work in works.Where(locked))
        {
            if (RootPathOf(work, roots) is not { } root)
                continue;
            if (work.Unit == WorkUnit.Group)
                loose.UnionWith(store.GetWorkAssets(work.Id).Select(a => Path.Combine(root, a.RelativePath)));
            else
                loose.Add(Path.Combine(root, work.SourcePath));
        }
        var files = new LockedFiles(loose);
        Volatile.Write(ref _lockedFiles[evenOpened ? 1 : 0], new(stamp, DateTime.UtcNow, files));
        return files;
    }

    /// <summary>鍵の中身が変わるたびに変わる印（鍵がなければ空）。作品の一覧の印に足して、鍵をかけた・外したあとに前の一覧を使わないようにする。</summary>
    private string LockStamp()
    {
        var (works, rules) = store.GetLocked();
        if (works.Count == 0 && rules.Count == 0)
            return "";
        var text = string.Join('\n', works.Order(StringComparer.Ordinal).Concat(rules.Select(r => JsonSerializer.Serialize(r)).Order(StringComparer.Ordinal)));
        return "+" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }
}
