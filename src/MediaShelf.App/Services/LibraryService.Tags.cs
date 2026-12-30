using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Games;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>お気に入り・評価・タグと、AI が付けたタグ（ライブラリの外のファイルも）。</summary>
public sealed partial class LibraryService
{
    /// <summary>
    /// AI が読み取ったタグを付ける（v0.51.0。v0.68.0 から「AI:」なし・信頼率つき）。作品ごとに覚え、手で外したものは付け直さない。付けた数を返す。
    /// ratings は AI が決めた年齢区分（2026-11-21）。
    /// </summary>
    public int ApplyAiTags(IReadOnlyDictionary<string, IReadOnlyList<(string Name, double Score)>> tagsByWork,
        IReadOnlyDictionary<string, AgeRating>? ratings = null) => store.ApplyAiTags(tagsByWork, ratings);

    /// <summary>作品の AI のタグの信頼率（タグのキー → 0〜1。前の版で付けた分は null）。v0.68.0</summary>
    public IReadOnlyDictionary<string, double?> GetAiTagScores(string workId) => store.GetAiTagScores(workId);

    /// <summary>AI が足したタグと、AI が決めた年齢区分をまとめて外す（ids が null ならすべての作品）。覚えも消すので、もう一度付ければ付く。</summary>
    public int RemoveAiTags(IReadOnlyCollection<string>? ids = null) => store.RemoveAiTags(ids);

    /// <summary>AI で読んで年齢区分を決めた作品（2026-11-21。AI で読み直さない。「AI のタグと年齢区分を外す」で消える）。</summary>
    public IReadOnlySet<string> GetAiRatedWorkIds() => store.GetAiRatedWorkIds();

    /// <summary>AI のタグを付けた作品（付けた覚えのある作品。手で外しても残る。「AI のタグを外す」で消える）。v0.54.0</summary>
    public IReadOnlySet<string> GetAiTaggedWorkIds() => store.GetAiTaggedWorkIds();

    // ---- ライブラリの外のファイルの AI の結果（2026-11-22 ユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」）----
    // DB にはボリューム GUID ＋ マウント先からの相対パスで残す（ドライブ文字が変わっても使える。ルートと同じ）。ここではフルパスで受け渡す。
    // ドライブに問い合わせるので、どれも裏のスレッドで呼ぶ。

    /// <summary>フルパスの、結果を引く場所を求める関数（同じフォルダーのファイルは 1 回だけ問い合わせる。ボリュームが分からなければ "" とフルパス）。</summary>
    private Func<string, (string VolumeId, string Path)> FileAiPlaces() => PlacesOn(volumes);

    private static Func<string, (string VolumeId, string Path)> PlacesOn(IVolumeCatalog volumes)
    {
        var folders = new Dictionary<string, (string VolumeId, string Path)>(StringComparer.OrdinalIgnoreCase);
        return fullPath =>
        {
            var full = Path.TrimEndingDirectorySeparator(fullPath);
            if (Path.GetDirectoryName(full) is not { } folder)
                return PlaceOn(volumes, full);
            if (!folders.TryGetValue(folder, out var place))
                folders[folder] = place = PlaceOn(volumes, folder);
            var name = Path.GetFileName(full);
            return (place.VolumeId, place.Path.Length == 0 ? name : place.Path.TrimEnd('\\') + "\\" + name);
        };
    }

    private (string VolumeId, string Path) FileAiPlace(string fullPath) => PlaceOn(volumes, fullPath);

    private static (string VolumeId, string Path) PlaceOn(IVolumeCatalog volumes, string fullPath) =>
        volumes.TryLocate(fullPath, out var volume, out var relative) ? (volume.VolumeId, relative) : ("", Path.TrimEndingDirectorySeparator(fullPath));

    /// <summary>AI で読んだ結果を残す（FullPath・大きさ・更新日時は読んだファイルの値）。</summary>
    public void SaveFileAiResults(IReadOnlyCollection<(string FullPath, long SizeBytes, DateTime ModifiedUtc, AgeRating Rating,
        IReadOnlyList<(string Name, double Score)> Tags)> results)
    {
        var place = FileAiPlaces();
        store.SaveFileAiResults([.. results.Select(r =>
        {
            var (volume, path) = place(r.FullPath);
            return new FileAiResult(volume, path, r.SizeBytes, r.ModifiedUtc, r.Rating, r.Tags);
        })]);
    }

    /// <summary>フォルダーの直下のファイルの結果（フルパス → 結果）。</summary>
    public IReadOnlyDictionary<string, FileAiResult> GetFileAiResultsIn(string folderFullPath)
    {
        var (volume, folder) = FileAiPlace(folderFullPath);
        var results = new Dictionary<string, FileAiResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in store.GetFileAiResultsIn(volume, folder))
            results[Path.Combine(folderFullPath, Path.GetFileName(result.Path))] = result;
        return results;
    }

    /// <summary>ファイルの結果（渡したフルパス → 結果。結果のないファイルは入れない）。</summary>
    public IReadOnlyDictionary<string, FileAiResult> GetFileAiResults(IEnumerable<string> fullPaths)
    {
        var place = FileAiPlaces();
        var byPlace = new Dictionary<(string, string), string>();
        foreach (var fullPath in fullPaths)
        {
            var (volume, path) = place(fullPath);
            byPlace[(volume, CatalogStore.PathKey(path))] = fullPath;
        }
        var results = new Dictionary<string, FileAiResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in store.GetFileAiResults([.. byPlace.Keys.Select(k => (k.Item1, k.Item2))]))
        {
            if (byPlace.TryGetValue((result.VolumeId, CatalogStore.PathKey(result.Path)), out var fullPath))
                results[fullPath] = result;
        }
        return results;
    }

    /// <summary>ファイルの結果を消す（消した数）。</summary>
    public int RemoveFileAiResults(IEnumerable<string> fullPaths)
    {
        var place = FileAiPlaces();
        return store.RemoveFileAiResults([.. fullPaths.Select(p => place(p))]);
    }

    /// <summary>フォルダーの中（下のフォルダーも）の結果を消す（消した数）。</summary>
    public int RemoveFileAiResultsUnder(string folderFullPath)
    {
        var (volume, folder) = FileAiPlace(folderFullPath);
        return store.RemoveFileAiResultsUnder(volume, folder);
    }

    /// <summary>すべての結果を消す（消した数）。</summary>
    public int RemoveAllFileAiResults() => store.RemoveAllFileAiResults();

    /// <summary>結果が 1 つでもあるか。</summary>
    public bool HasFileAiResults() => store.HasFileAiResults();

    /// <summary>
    /// 結果のあるファイルが入っているフォルダー（今つながっているドライブの上のフルパス。上のフォルダーもすべて。末尾の \ はドライブのいちばん上だけ）。
    /// フォルダー画面のフォルダー（一覧のカード・左のツリー）の右クリックに「AI のタグと年齢区分を外す」を出すかに使う。
    /// </summary>
    public IReadOnlySet<string> GetFileAiFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = store.GetFileAiPaths();
        if (paths.Count == 0)
            return folders;
        var mounts = volumes.GetMountedVolumes().ToDictionary(v => v.VolumeId, v => v.MountPath, StringComparer.OrdinalIgnoreCase);
        foreach (var (volume, path) in paths)
        {
            var full = volume.Length == 0 ? path : mounts.TryGetValue(volume, out var mount) ? Path.Combine(mount, path) : null;
            for (var folder = full is null ? null : Path.GetDirectoryName(full); folder is not null && folders.Add(folder); folder = Path.GetDirectoryName(folder))
            {
            }
        }
        return folders;
    }

    /// <summary>
    /// フォルダー（ルートからの相対パス。"" はルート全体）の中（下も）で、ライブラリの作品に入っているファイル（ルートからの相対パス。2026-11-22）。
    /// </summary>
    public IReadOnlySet<string> GetWorkFilePathsUnder(string rootId, string folder) => store.GetWorkFilePathsUnder(rootId, folder);

    /// <summary>
    /// 走査でライブラリに入った作品（1 つのファイルの作品）に、ライブラリの外だったときに AI で読んだ結果があれば、作品へ移して結果を消す
    /// （タグと年齢区分。読み直さない。大きさと更新日時が読んだときと同じファイルだけ。2026-11-22）。移した作品の ID を返す。
    /// </summary>
    public IReadOnlySet<string> CarryFileAiResultsToWorks(IReadOnlyCollection<WorkSummary> works)
    {
        var carried = new HashSet<string>(StringComparer.Ordinal);
        var roots = store.GetRoots().ToDictionary(r => r.Id);
        var places = new Dictionary<(string Volume, string Key), WorkSummary>();
        foreach (var work in works)
        {
            if (work.Unit == WorkUnit.File && roots.TryGetValue(work.RootId, out var root))
                places[(root.VolumeId, CatalogStore.PathKey(Path.Combine(root.RelativeRoot, work.SourcePath)))] = work;
        }
        if (places.Count == 0)
            return carried;
        var found = store.GetFileAiResults([.. places.Keys.Select(k => (k.Volume, k.Key))]);
        var tags = new Dictionary<string, IReadOnlyList<(string Name, double Score)>>(StringComparer.Ordinal);
        var ratings = new Dictionary<string, AgeRating>(StringComparer.Ordinal);
        var used = new List<(string VolumeId, string Path)>();
        foreach (var result in found)
        {
            if (!places.TryGetValue((result.VolumeId, CatalogStore.PathKey(result.Path)), out var work))
                continue;
            used.Add((result.VolumeId, result.Path)); // 移せない（ファイルが変わった）結果も、作品になったので消す（作品として読み直す）
            // 走査が残す更新日時はミリ秒までなので、1 秒の違いまでは同じファイルとみなす
            if (result.SizeBytes != work.SizeBytes || work.ModifiedAt is not { } modified
                || Math.Abs((modified.ToUniversalTime() - result.ModifiedUtc).TotalSeconds) >= 1)
                continue;
            tags[work.Id] = result.Tags;
            ratings[work.Id] = result.Rating;
            carried.Add(work.Id);
        }
        if (tags.Count > 0)
            store.ApplyAiTags(tags, ratings);
        store.RemoveFileAiResults(used);
        return carried;
    }

    // ---- お気に入り・タグ（§5.3） ----

    /// <summary>★評価（2026-11-22。0 で外す）。</summary>
    public void SetRating(IReadOnlyCollection<WorkSummary> works, int rating) => store.SetRating(works.Select(w => w.Id).ToList(), rating);

    /// <summary>色ラベル（2026-11-22。None で外す）。</summary>
    public void SetColorLabel(IReadOnlyCollection<WorkSummary> works, ColorLabel label) => store.SetColorLabel(works.Select(w => w.Id).ToList(), label);

    public void SetFavorite(IReadOnlyCollection<WorkSummary> works, bool favorite) =>
        store.SetFavorite(works.Select(w => w.Id).ToList(), favorite);

    /// <summary>受信箱の「残す」: 確認した日時を記録する（null で受信箱に戻す）。ファイルは変えない。</summary>
    public void SetReviewed(IReadOnlyCollection<WorkSummary> works, DateTime? reviewedAt, IReadOnlyList<RootStatus>? roots = null)
    {
        store.SetReviewed(works.Select(w => w.Id).ToList(), reviewedAt);
        if (roots is not null)
            Sorting?.Add([.. works.SelectMany(w => SomeFilesOf(w, roots))], kept: reviewedAt is null ? null : true);
    }

    /// <summary>作品のタグを置き換える。使えない名前があれば、何も変えずに理由を返す。</summary>
    public string? SetWorkTags(WorkSummary work, IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            if (TagNames.Validate(name) is { } error)
                return $"「{name}」: {error}";
        }
        store.SetWorkTags(work.Id, names);
        return null;
    }

    /// <summary>
    /// 複数の作品のタグをまとめて変える（§5.3 一括編集）。各作品のタグ = all ＋（その作品のタグのうち keepPartial にあるもの）。
    /// 使えない名前があれば、何も変えずに理由を返す。
    /// </summary>
    public string? SetTagsForWorks(IReadOnlyCollection<WorkSummary> works, IReadOnlyList<string> all, IReadOnlyList<string> keepPartial)
    {
        foreach (var name in all)
        {
            if (TagNames.Validate(name) is { } error)
                return $"「{name}」: {error}";
        }
        var keep = keepPartial.Select(TagNames.Key).ToHashSet(StringComparer.Ordinal);
        store.SetWorkTags(works.ToDictionary(
            w => w.Id,
            w => (IReadOnlyList<string>)all.Concat(w.Tags.Where(t => keep.Contains(TagNames.Key(t)))).ToList()));
        return null;
    }

    public IReadOnlyList<(string Name, int Count)> GetTags() => store.GetTags();

    public IReadOnlyList<TagInfo> GetTagInfos() => store.GetTagInfos();

    /// <summary>タグの付け方ごとの数（タグ別に出すタグを選ぶ）。</summary>
    public TagOriginCounts GetTagOriginCounts() => store.GetTagOriginCounts();

    /// <summary>フォルダー名・ファイル名から自動で付けたタグを、作品からすべて外す（2026-11-24。CatalogStore.RemoveAutoTags）。</summary>
    public int RemoveAutoTags() => store.RemoveAutoTags();

    /// <summary>
    /// タグの一覧の件数を、DB で数えずに手元の作品から数える（起動のキャッシュから出すとき。2026-11-12）。
    /// 並びは DB で数えたときと同じ（件数の多い順、同じなら名前の順）。
    /// </summary>
    public IReadOnlyList<TagInfo> GetTagInfos(IReadOnlyDictionary<string, int> countsByKey) =>
        WithCounts(store.GetTagInfos(withCounts: false), countsByKey);

    /// <summary>タグの一覧（件数なし。名前の順）。件数は WithCounts で手元の作品から付ける。</summary>
    public IReadOnlyList<TagInfo> GetTagInfosWithoutCounts() => store.GetTagInfos(withCounts: false);

    /// <summary>タグに件数を付けて、件数の多い順（同じなら名前の順）に並べる。</summary>
    public static IReadOnlyList<TagInfo> WithCounts(IEnumerable<TagInfo> tags, IReadOnlyDictionary<string, int> countsByKey) =>
        [.. tags.Select(t => t with { Count = countsByKey.GetValueOrDefault(TagNames.Key(t.Name)) })
            .OrderByDescending(t => t.Count).ThenBy(t => t.Name, StringComparer.Ordinal)];

    /// <summary>タグの名前を変える。ほかのタグ（とその別名）と同じ名前になるときは、統合を使うよう理由を返す。</summary>
    public string? RenameTag(TagInfo tag, string newName)
    {
        if (TagNames.Validate(newName) is { } error)
            return error;
        var key = TagNames.Key(newName);
        if (store.GetTagInfos(withCounts: false).FirstOrDefault(t => t.Id != tag.Id
                && (TagNames.Key(t.Name) == key || t.Aliases.Any(a => TagNames.Key(a) == key))) is { } other)
            return $"「{other.Name}」と同じ名前になります。まとめるときは「統合」を使ってください";
        store.RenameTag(tag.Id, newName);
        return null;
    }

    /// <summary>タグ source を、名前 targetName の既存のタグに統合する。統合先がなければ理由を返す。</summary>
    public string? MergeTag(TagInfo source, string targetName)
    {
        var key = TagNames.Key(targetName);
        var target = store.GetTagInfos(withCounts: false).FirstOrDefault(t => TagNames.Key(t.Name) == key);
        if (target is null)
            return "統合先には、今あるタグの名前を入力してください";
        if (target.Id == source.Id)
            return "同じタグには統合できません";
        store.MergeTag(source.Id, target.Id);
        return null;
    }

    public void DeleteTag(TagInfo tag) => store.DeleteTag(tag.Id);

    public void RemoveTagAliases(TagInfo tag) => store.RemoveTagAliases(tag.Id);
}
