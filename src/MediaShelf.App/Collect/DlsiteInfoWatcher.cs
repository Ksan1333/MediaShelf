using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect;

internal enum DlsiteSubjectKind
{
    /// <summary>フォルダーか書庫で 1 作品。</summary>
    Work,
    /// <summary>1 曲ずつの作品が入っているフォルダー。</summary>
    Folder,
    /// <summary>1 曲だけの作品。</summary>
    Track,
}

/// <summary>DLsite で調べるもの 1 つ。</summary>
/// <param name="Id">保存したときの記録で分かっている作品番号。</param>
/// <param name="Circle">名前から読んだサークル（同じ題名がいくつもあるときに見分ける）。</param>
/// <param name="Folder">フォルダーの場所（ルートからの相対パス。<see cref="DlsiteSubjectKind.Folder"/> だけ）。</param>
internal sealed record DlsiteSubject(string Key, string Name, DlsiteSubjectKind Kind, IReadOnlyList<WorkSummary> Works, string? Id = null, string? Circle = null, string? Folder = null);

/// <summary>
/// 手元の音声作品を DLsite で調べて、データのフォルダーの dlsite-info.json に覚える（docs/spec/authors-collect.md）。
/// 送るのは作品の名前か作品番号だけ。決まったものは調べ直さない。
/// </summary>
internal sealed class DlsiteInfoWatcher(string dataDirectory, ShopNewsWatcher shops, Func<DateTimeOffset>? now = null)
{
    public const string FileName = "dlsite-info.json";

    /// <summary>表紙を置くフォルダー（「集める」のデータの中）。</summary>
    public const string CoverFolder = "dlsite-covers";

    /// <summary>1 曲だけの作品の名前で調べる、いちばん短い長さ（「おまけ」「耳かき」などを送らない）。</summary>
    private const int ShortestTrack = 8;

    private readonly DlsiteInfoStore _store = new(Path.Combine(dataDirectory, FileName));
    private readonly string _covers = Path.Combine(CollectView.CollectFolder(dataDirectory), CoverFolder);
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);

    public DlsiteInfo? Get(string key) => _store.Get(key);

    public void Put(DlsiteInfo info) => _store.Put(info);

    public bool IsResting => shops.Reader.IsResting(Shops.Dlsite);

    // ---- 何を調べるか ----

    private static bool IsTrack(string path, WorkUnit unit) => unit == WorkUnit.File && FileClassifier.Classify(path) != FileCategory.Archive;

    /// <summary>作品の場所から、題名の入っている名前を選ぶ（「作品名\mp3」なら「作品名」）。</summary>
    private static string NameAt(string path, WorkUnit unit)
    {
        var name = unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
        if (IsTrack(path, unit))
            return name;
        for (var at = path; DlsiteLookup.IsPartName(name) && Path.GetDirectoryName(at) is { Length: > 0 } parent; at = parent)
            name = Path.GetFileName(parent);
        return name;
    }

    /// <summary>作品の場所から、覚えておく鍵を作る。調べられない名前は null。</summary>
    private static string? KeyAt(string path, WorkUnit unit)
    {
        var name = NameAt(path, unit);
        return DlsiteLookup.KeyOf(name) is not { } key || IsTrack(path, unit) && DlsiteLookup.IdIn(name) is null && (key.Length < ShortestTrack || char.IsAsciiDigit(key[0])) ? null : key;
    }

    /// <summary>
    /// 調べるもの（作品・1 曲ずつの作品が入っているフォルダー・1 曲だけの作品の順）。音楽フォルダーの中は、音声作品ではないので除く。
    /// </summary>
    /// <param name="savedIds">「集める」で保存したファイルの場所と、その作品番号。</param>
    public static IReadOnlyList<DlsiteSubject> SubjectsOf(IEnumerable<WorkSummary> works, IReadOnlyList<(string Path, string Id)>? savedIds = null, Func<WorkSummary, string?>? fullPath = null)
    {
        var ids = FoldersOf(savedIds ?? []);
        string? SavedId(WorkSummary w, string? folder = null)
        {
            var full = fullPath?.Invoke(w);
            if (full is not null && folder is not null && full.EndsWith(w.SourcePath, StringComparison.OrdinalIgnoreCase))
                full = full[..^w.SourcePath.Length] + folder;
            return full is null ? null : ids.GetValueOrDefault(full);
        }

        var own = new List<DlsiteSubject>();
        var folders = new Dictionary<(string Root, string Folder), List<WorkSummary>>();
        foreach (var work in works.Where(w => w is { Kind: MediaKind.Audio, Availability: Availability.Online, Policy.IsMusic: false } && w.Unit != WorkUnit.Group))
        {
            var isTrack = IsTrack(work.SourcePath, work.Unit);
            if (KeyAt(work.SourcePath, work.Unit) is { } key)
                own.Add(new(key, NameAt(work.SourcePath, work.Unit), isTrack ? DlsiteSubjectKind.Track : DlsiteSubjectKind.Work, [work], SavedId(work) ?? InnerId(work),
                    work.Facts.FirstOrDefault(f => f.Field == NameFields.Author && f.Pattern != LibraryService.SitePattern)?.Value));
            if (!isTrack)
                continue;
            var folder = Path.GetDirectoryName(work.SourcePath) ?? "";
            while (DlsiteLookup.IsPartName(Path.GetFileName(folder)) && Path.GetDirectoryName(folder) is { Length: > 0 } parent)
                folder = parent;
            if (folder.Length > 0)
                (folders.TryGetValue((work.RootId, folder), out var tracks) ? tracks : folders[(work.RootId, folder)] = []).Add(work);
        }
        var albums = folders.Select(f => (f.Key.Folder, Tracks: f.Value, Key: DlsiteLookup.KeyOf(Path.GetFileName(f.Key.Folder)))).Where(f => f.Key is not null)
            .Select(f => new DlsiteSubject(f.Key!, Path.GetFileName(f.Folder), DlsiteSubjectKind.Folder, f.Tracks, SavedId(f.Tracks[0], f.Folder), Folder: f.Folder));
        return [.. own.Where(s => s.Kind == DlsiteSubjectKind.Work), .. albums, .. own.Where(s => s.Kind == DlsiteSubjectKind.Track)];
    }

    /// <summary>「作品\RJ01234567-site\…」のように、中のフォルダーにだけ番号があれば、その番号（絵の場所から分かる）。</summary>
    private static string? InnerId(WorkSummary work) =>
        work is { Unit: WorkUnit.Folder, ThumbnailPath: { } picture } && picture.StartsWith(work.SourcePath + "\\", StringComparison.OrdinalIgnoreCase)
            && picture[(work.SourcePath.Length + 1)..].Split('\\') is [var first, _, ..] && Scanning.WorkDetector.IsNumberOnly(first) ? DlsiteLookup.IdIn(first) : null;

    /// <summary>保存したファイルの入っているフォルダー（上のフォルダーも）と、その作品番号。いくつもの作品が入っているフォルダーは null。</summary>
    private static Dictionary<string, string?> FoldersOf(IReadOnlyList<(string Path, string Id)> saved)
    {
        var ids = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, id) in saved.Where(s => Dlsite.IsValidId(s.Id)))
            for (var at = path.TrimEnd('\\'); at is { Length: > 3 }; at = Path.GetDirectoryName(at))
                ids[at] = !ids.TryGetValue(at, out var known) || known == id ? id : null;
        return ids;
    }

    /// <summary>これから調べるもの（同じ名前は 1 回だけ）。フォルダーの作品が見つかっていれば、その中の曲は調べない。</summary>
    public IReadOnlyList<DlsiteSubject> Due(IReadOnlyList<DlsiteSubject> subjects, bool adult)
    {
        var inAlbum = subjects.Where(s => s.Kind == DlsiteSubjectKind.Folder && (Get(s.Key) is null or { IsUsed: true })).SelectMany(s => s.Works).Select(w => w.Id).ToHashSet();
        return [.. subjects.Where(s => (DlsiteLookup.IsDue(Get(s.Key), adult, _now()) || s.Kind != DlsiteSubjectKind.Track && Get(s.Key) is { State: DlsiteInfoState.NotFound, Rules: < DlsiteLookup.SearchRules }) && !(s.Kind == DlsiteSubjectKind.Track && inAlbum.Contains(s.Works[0].Id))).DistinctBy(s => s.Key)];
    }

    // ---- 調べる ----

    /// <summary>
    /// 1 つ調べて、覚える。持ち主が決めたものは変えない。つながらない・混んでいるときは null（覚えない）。
    /// 題名の検索を断られたときは、見つからないと覚える（覚えないと、次の日も同じ作品から始まり、残りが進まない）。
    /// </summary>
    public async Task<DlsiteInfo?> LookUpAsync(DlsiteSubject subject, bool adult, CancellationToken ct)
    {
        if (Get(subject.Key) is { IsUsed: true, Work: { Illustrators: null } known })
        {
            var (isRead, again) = await ReadWorkAsync(known.Id, ct);
            if (!isRead)
                return null;
            if (Get(subject.Key) is not { } now || now.Work?.Id != known.Id)
                return Get(subject.Key); // 読んでいる間に、持ち主が選び直した
            var read = now with { Work = (again ?? known) with { Illustrators = again?.Illustrators ?? [] } };
            _store.Put(read);
            return read;
        }
        if (await FindAsync(subject, adult, ct) is not { } found)
            return null;
        if (Get(subject.Key) is { State: DlsiteInfoState.Chosen or DlsiteInfoState.Declined } decided)
            return decided; // 調べている間に、持ち主が決めた
        _store.Put(found);
        return found;
    }

    private async Task<DlsiteInfo?> FindAsync(DlsiteSubject subject, bool adult, CancellationToken ct)
    {
        DlsiteInfo Result(DlsiteInfoState state, DlsiteWork? work = null, IReadOnlyList<DlsiteCandidate>? candidates = null) =>
            new(subject.Key, subject.Name, _now(), state, work, candidates is { Count: > 0 } ? candidates : null, adult) { Rules = DlsiteLookup.SearchRules };

        if ((DlsiteLookup.IdIn(subject.Name) ?? subject.Id) is { } id)
        {
            var (isRead, work) = await ReadWorkAsync(id, ct);
            if (!isRead)
                return null;
            if (work is not null)
                return Result(DlsiteInfoState.Sure, work);
        }
        if (DlsiteLookup.Query(subject.Name) is not { Length: > 0 } query)
            return Result(DlsiteInfoState.NotFound);
        var candidates = new List<DlsiteCandidate>();
        foreach (var floor in adult ? new[] { "maniax", "home" } : ["home"])
        {
            var isRefused = false;
            // 1 件も返らなければ、題名の一部でも探す（1 曲だけの名前は、DLsite にないものがほとんどなので、しない）
            foreach (var words in (IEnumerable<string>)[query, .. subject.Kind == DlsiteSubjectKind.Track ? [] : DlsiteLookup.Fallbacks(query)])
            {
                var page = DlsiteLookup.SearchPage(words, floor);
                var answer = await shops.Reader.AskAsync(page, ct);
                if (isRefused = answer.IsRefused)
                    break;
                if (answer.Text is not { } html)
                    return null;
                var found = Shops.AsksAge(page, html) ? [] : Shops.DlsiteWorksOn(html);
                candidates.AddRange(found);
                if (words == query ? found.Count > 0 : DlsiteLookup.Choose(subject.Name, subject.Circle, candidates).Sure is not null)
                    break;
            }
            if (isRefused)
                break;
            if (DlsiteLookup.Choose(subject.Name, subject.Circle, candidates).Sure is not { } sure)
                continue;
            var (isRead, work) = await ReadWorkAsync(sure.Id, ct);
            if (!isRead)
                return null;
            if (work is not null)
                return Result(DlsiteInfoState.Sure, work);
        }
        var others = DlsiteLookup.Choose(subject.Name, subject.Circle, candidates) is var (same, rest) && same is not null ? [same] : rest;
        // 1 曲だけの名前は、似た題名がいくらでもあるので、選んでもらうのを待たない
        return Result(others.Count > 0 && subject.Kind != DlsiteSubjectKind.Track ? DlsiteInfoState.Undecided : DlsiteInfoState.NotFound, null, others);
    }

    /// <summary>作品番号の作品を読む（翻訳版なら、日本語版）。つながらなければ IsRead が false、その番号の作品がなければ Work が null。</summary>
    public async Task<(bool IsRead, DlsiteWork? Work)> ReadWorkAsync(string id, CancellationToken ct)
    {
        if (await shops.Reader.ReadAsync(DlsiteLookup.ProductPage(id), ct) is not { } json)
            return (false, null);
        var work = Dlsite.ParseProduct(json, id);
        if (work is null || work.JapaneseId == work.Id)
            return (true, work);
        return await shops.Reader.ReadAsync(DlsiteLookup.ProductPage(work.JapaneseId), ct) is not { } japanese ? (false, null) : (true, Dlsite.ParseProduct(japanese, work.JapaneseId) ?? work);
    }

    /// <summary>持ち主が決めた。work がなければ「どれでもない」。</summary>
    public DlsiteInfo Decide(DlsiteInfo info, DlsiteWork? work)
    {
        var decided = info with { State = work is null ? DlsiteInfoState.Declined : DlsiteInfoState.Chosen, Work = work, Cover = work is not null && work.Id == info.Work?.Id ? info.Cover : null };
        _store.Put(decided);
        return decided;
    }

    // ---- 作品に入れる ----

    /// <summary>その場所の作品に入れる値（見つけていなければ null）。走査と、名前の変更のたびに使う。</summary>
    public SiteNaming? NamingOf(string path, WorkUnit unit)
    {
        if (KeyAt(path, unit) is not { } key || Get(key) is not { IsUsed: true, Work: { } work } info)
            return null;
        return NamingOf(work, CoverOf(info)) with { Tags = DlsiteLookup.AudioTagsOf(work) };
    }

    internal static SiteNaming NamingOf(DlsiteWork work, string? cover) =>
        new(work.Title, work.MakerName, work.Released?.ToString("yyyy-MM-dd"), work.AgeCategory switch { 1 => AgeRating.General, 2 => AgeRating.R15, 3 => AgeRating.R18, _ => null },
            cover, DlsiteLookup.TagsOf(work));

    public string? CoverOf(DlsiteInfo info) => CoverAt(info.Cover);

    /// <summary>保存した表紙の場所（なければ null）。</summary>
    public string? CoverAt(string? file) => file is { Length: > 0 } && Path.Combine(_covers, file) is var path && File.Exists(path) ? path : null;

    /// <summary>作品の表紙を取っておき、ファイルの名前を返す。取れなければ null。</summary>
    public async Task<string?> DownloadCoverAsync(DlsiteWork work, CancellationToken ct)
    {
        var file = work.Id + ".jpg";
        return File.Exists(Path.Combine(_covers, file)) || work.CoverUrl is { } url && await shops.DownloadPictureAsync(url, Path.Combine(_covers, file), ct) ? file : null;
    }

    /// <summary>その場所の作品の、まだ取っていない表紙の鍵（情報か絵がない・もう取ってあるなら null）。</summary>
    public string? CoverKeyOf(string path, WorkUnit unit) =>
        KeyAt(path, unit) is { } key && Get(key) is { IsUsed: true, Work.CoverUrl: not null } info && CoverOf(info) is null ? key : null;

    /// <summary>表紙を取っておく（もうあれば何もしない）。取れたら true。</summary>
    public async Task<bool> SaveCoverAsync(string key, CancellationToken ct)
    {
        if (Get(key) is not { IsUsed: true, Work: { CoverUrl: not null } work } info || CoverOf(info) is not null || await DownloadCoverAsync(work, ct) is not { } file)
            return false;
        // 取っている間に、持ち主がほかの作品に決め直していたら、そちらを残す
        if (Get(key) is not { IsUsed: true, Work: { } now } latest || now.Id != work.Id)
            return false;
        _store.Put(latest with { Cover = file });
        return true;
    }

    /// <summary>作品の名前を変えた: 見つけてある作品を、新しい名前にも付ける（新しい名前に作品番号を入れたときは、その番号で調べ直す）。</summary>
    public void Carry(string from, string to, WorkUnit unit)
    {
        if (KeyAt(from, unit) is { } old && KeyAt(to, unit) is { } key && key != old && Get(old) is { IsUsed: true } info && Get(key) is not { IsUsed: true } && DlsiteLookup.IdIn(NameAt(to, unit)) is null)
            _store.Put(info with { Key = key, Name = NameAt(to, unit) });
    }
}
