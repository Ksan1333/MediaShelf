using System.Diagnostics;
using System.IO;
using MediaShelf.App.SemanticSearch;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>中身を読むファイル。ModifiedAt は、変わったかを見るためだけの文字。</summary>
public sealed record IndexFile(string Path, long Size, string ModifiedAt)
{
    public string Key { get; } = CatalogStore.PathKey(Path);
}

/// <param name="Failed">読めなかった数（壊れている・保護されている）。</param>
public sealed record IndexResult(int Done, int Failed, bool Cancelled);

/// <summary>書類の中身と画像の意味で探すための索引（docs/design/features/search.md）。元のファイルは読むだけで、結果は index.db に置く。</summary>
public sealed partial class LibraryService
{
    /// <summary>絵の中の文字を読むもの（テストでは偽物に替える）。Windows に日本語の読み取りが入っていなければ null。</summary>
    public Func<IPictureTextReader?> PictureTextFactory { get; set; } = WindowsTextReader.Create;

    /// <summary>「意味で探す」のモデルを開く（引数は使うスレッドの数。入れていなければ null。テストでは偽物に替える）。</summary>
    public Func<int, ISemanticModel?> SemanticModelFactory { get; set; } = threads => SemanticModels.Open(store.DataDirectory, threads);

    // 探すときは待っているので、半分まで使う
    private SharedSemanticModel SearchModel => field ??= new(() => SemanticModelFactory(Math.Max(1, Environment.ProcessorCount / 2)));

    /// <summary>コレクションに入れた、ライブラリの外のファイル。</summary>
    private IReadOnlyList<string> CollectedPaths => FullPathsOf(store.GetCollectedPaths(lockedOnly: false));

    /// <summary>
    /// 書類のうち、まだ読んでいないもの・変わったもの。なくなった書類の分は、ここで索引から外す。読むのは「ドキュメント」のメディアの対象フォルダーの書類と、
    /// コレクションに入れたライブラリの外の書類、足したフォルダーの書類。画像は、漫画の絵を全部読むことにならないよう、あとの 2 つだけで読む。
    /// </summary>
    public IReadOnlyList<IndexFile> FindUnreadDocuments(IReadOnlyCollection<string> added, CancellationToken cancellationToken = default)
    {
        var (folders, excluded, allOnline) = DocumentFolders();
        var mirrors = MirrorTargetFolders().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, IndexFile>(StringComparer.Ordinal);
        var unreadable = new List<string>();
        void Add(FileInfo file, bool pictures)
        {
            if (pictures ? DocumentReader.IsSupported(file.FullName) : DocumentText.IsSupported(file.FullName))
            {
                var one = new IndexFile(file.FullName, file.Length, FileWatcher.StampOf(file.LastWriteTimeUtc));
                found[one.Key] = one;
            }
        }
        foreach (var folder in folders)
            WalkFiles(folder, f => !mirrors.Contains(f) && !excluded.Contains(f), f => Add(f, pictures: false), _ => { }, unreadable, null, cancellationToken);
        foreach (var folder in added)
        {
            if (Directory.Exists(folder))
                WalkFiles(folder, f => !mirrors.Contains(f), f => Add(f, pictures: true), _ => { }, unreadable, null, cancellationToken);
            else
                unreadable.Add(folder);
        }
        foreach (var path in CollectedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (new FileInfo(path) is { Exists: true } file)
                Add(file, pictures: true);
            else if (!Directory.Exists(Path.GetPathRoot(path)))
                unreadable.Add(path);
        }
        var known = _index.Value.GetIndexedTexts();
        // 対象から外した・消したものだけを忘れる（つながっていないドライブの分は残す）
        if (allOnline)
            _index.Value.ForgetTexts([.. known.Values.Where(k => DocumentReader.IsSupported(k.Path) && !found.ContainsKey(k.Key) && !unreadable.Any(u => IsUnderFolder(k.Path, u))).Select(k => k.Key)]);
        return [.. found.Values.Where(f => !known.TryGetValue(f.Key, out var old) || old.Size != f.Size || old.ModifiedAt != f.ModifiedAt).OrderBy(f => f.Key, StringComparer.Ordinal)];
    }

    /// <summary>「ドキュメント」のメディアの、つながっている対象フォルダーと、除外するフォルダー。</summary>
    private (List<string> Folders, HashSet<string> Excluded, bool AllOnline) DocumentFolders()
    {
        var roots = LibraryRootsOnline().ToDictionary(r => r.RootId, r => r.Path, StringComparer.Ordinal);
        var media = GetMediaDefinitions().Where(m => m.BuiltinKey == BuiltinMedia.Document).ToList();
        IEnumerable<string> Places(IEnumerable<MediaFolder> folders) => folders.Where(f => roots.ContainsKey(f.RootId))
            .Select(f => Path.TrimEndingDirectorySeparator(Path.Combine(roots[f.RootId], f.RelativePath))).Distinct(StringComparer.OrdinalIgnoreCase);
        var all = Places(media.SelectMany(m => m.Folders)).ToList();
        return (all.Where(f => Directory.Exists(f) && !all.Any(o => o != f && IsUnderFolder(f, o))).ToList(), // 中のフォルダーは、外のほうでたどる
            Places(media.SelectMany(m => m.ExcludedFolders)).ToHashSet(StringComparer.OrdinalIgnoreCase),
            media.SelectMany(m => m.Folders).All(f => roots.TryGetValue(f.RootId, out var root) && Directory.Exists(Path.Combine(root, f.RelativePath))));
    }

    /// <summary>書類を読んで、索引に入れる（UI スレッドの外で呼ぶ）。1 つごとに残すので、止めても続きから読める。</summary>
    public IndexResult ReadDocuments(IReadOnlyList<IndexFile> files, IProgress<int>? progress = null, CancellationToken cancellationToken = default, JobReads? reads = null)
    {
        var reader = new DocumentReader(PictureTextFactory());
        var (done, failed) = (0, 0);
        try
        {
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<DocumentPage> pages = [];
                var state = TextState.Done;
                void Read()
                {
                    try
                    {
                        pages = reader.Read(file.Path, cancellationToken);
                    }
                    catch (Exception ex) when (ex is ReadingException or InvalidDataException)
                    {
                        state = TextState.Unreadable;
                    }
                }
                try
                {
                    if (reads is null)
                        Read();
                    else
                        reads.ReadHeavy(file.Path, Read);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue; // 使用中・外れた: 次の機会に読む
                }
                _index.Value.SaveText(new(file.Key, file.Path, file.Size, file.ModifiedAt, state), pages.Select(p => (p.Place, p.Text)));
                if (state == TextState.Unreadable)
                    failed++;
                done++;
                progress?.Report(done);
            }
            return new(done, failed, false);
        }
        catch (OperationCanceledException)
        {
            return new(done, failed, true);
        }
    }

    /// <summary>画像のうち、まだベクトルのないもの・変わったもの（走査で分かっているファイルから選ぶので、ディスクは読まない）。</summary>
    public IReadOnlyList<IndexFile> FindUnreadPictures(string model)
    {
        var all = GetRoots();
        var roots = all.Where(r => r.State == RootState.Online && r.CurrentPath is not null).ToDictionary(r => r.Root.Id, r => r.CurrentPath!, StringComparer.Ordinal);
        var known = _index.Value.GetClipStamps(model);
        var left = known.Keys.ToHashSet(StringComparer.Ordinal);
        var due = new List<IndexFile>();
        foreach (var (root, relative, size, modified) in store.GetPictureFiles())
        {
            if (!roots.TryGetValue(root, out var folder))
                continue;
            var file = new IndexFile(Path.Combine(folder, relative), size, modified);
            left.Remove(file.Key);
            if (!known.TryGetValue(file.Key, out var old) || old != (size, modified))
                due.Add(file);
        }
        if (roots.Count == all.Count)
            _index.Value.ForgetClipVectors(left);
        return due;
    }

    /// <summary>画像をベクトルにして残す（UI スレッドの外で呼ぶ）。10 秒ごとに残すので、止めても続きから作れる。</summary>
    public IndexResult ReadPictures(ISemanticModel model, IReadOnlyList<IndexFile> files, IProgress<int>? progress = null, CancellationToken cancellationToken = default, JobReads? reads = null)
    {
        var (done, failed) = (0, 0);
        var pending = new List<ClipVector>();
        var clock = Stopwatch.StartNew();
        void Flush()
        {
            if (pending.Count > 0)
                RetryWhileBusy(() => _index.Value.SaveClipVectors(model.ModelName, pending));
            pending.Clear();
            clock.Restart();
        }
        try
        {
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                float[]? vector = null;
                void Read() => vector = model.EmbedImage(file.Path);
                try
                {
                    if (reads is null)
                        Read();
                    else
                        reads.ReadHeavy(file.Path, Read);
                }
                catch (InvalidDataException)
                {
                    failed++; // 壊れている: 変わるまで読み直さない
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue; // なくなった・使用中・外れた
                }
                pending.Add(new(file.Key, file.Size, file.ModifiedAt, vector));
                done++;
                progress?.Report(done);
                if (clock.Elapsed.TotalSeconds >= 10)
                    Flush();
            }
            return new(done, failed, false);
        }
        catch (OperationCanceledException)
        {
            return new(done, failed, true);
        }
        finally
        {
            Flush();
        }
    }

    /// <summary>中身を探せる書類（と文字に起こした動画）の数・意味で探せる画像の数。</summary>
    public (int Texts, int Pictures) CountIndexed() => (_index.Value.CountTexts(), _index.Value.CountClipVectors());

    /// <summary>中身の文字が合ったファイルと、その作品（作品でないファイルは null）。鍵付きのコレクションのものは除く。</summary>
    public IReadOnlyList<ContentHit> SearchTexts(string query, int most, IReadOnlyList<WorkSummary> works, Func<string, WorkSummary, bool> isInMedia)
    {
        var terms = ContentSearch.Terms(query);
        if (terms.Count == 0)
            return [];
        var hits = _index.Value.SearchText(terms);
        return [.. Resolve(hits, h => h.Path, works, isInMedia).Take(most).Select(f => new ContentHit(f.Item.Path, f.Work, f.Item.Place, f.Item.Count)
            { Excerpt = ContentSearch.Excerpt(_index.Value.GetText(f.Item.Id) ?? "", terms) })];
    }

    /// <summary>言葉に近い画像（近い順）。鍵付きのコレクションのものは除く。</summary>
    public IReadOnlyList<ContentHit> SearchPictures(string query, int most, IReadOnlyList<WorkSummary> works, Func<string, WorkSummary, bool> isInMedia)
    {
        // 鍵付きのものなどを除いても足りるよう、多めに取る
        var hits = SearchModel.Use(model => _index.Value.SearchClip(model.ModelName, model.EmbedText(query), most * 3, _ => true)) ?? [];
        return [.. Resolve(hits, h => h.Key, works, isInMedia).Where(f => f.Work is not null).Take(most).Select(f => new ContentHit(f.Item.Key, f.Work, 0, 1))];
    }

    /// <summary>ファイルごとに、その作品か、それが入っている作品を探す。鍵付きのコレクションのものは外す。</summary>
    private IEnumerable<(T Item, WorkSummary? Work)> Resolve<T>(IReadOnlyList<T> items, Func<T, string> pathOf, IReadOnlyList<WorkSummary> works, Func<string, WorkSummary, bool> isInMedia)
    {
        if (items.Count == 0)
            return [];
        var locked = LockedWorks(isInMedia);
        var lockedPaths = LockedPaths();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
            for (var path = pathOf(item); path is { Length: > 0 } && paths.Add(path); path = Path.GetDirectoryName(path)) { }
        var byPath = FindWorksByPath(paths, works, GetRoots());
        return items.Select(item =>
        {
            var path = pathOf(item);
            var work = byPath.GetValueOrDefault(path);
            var hidden = lockedPaths.Contains(path) || (work is not null && locked(work));
            // 入っているフォルダーの作品も見る（鍵付きの作品の中のファイルは出さない）
            for (var folder = Path.GetDirectoryName(path); folder is { Length: > 0 } && !hidden; folder = Path.GetDirectoryName(folder))
            {
                hidden = lockedPaths.Contains(folder);
                if (byPath.TryGetValue(folder, out var parent) && parent.Unit == WorkUnit.Folder)
                {
                    work ??= parent;
                    hidden |= locked(parent);
                }
            }
            return (Item: item, Work: work, Hidden: hidden);
        }).Where(f => !f.Hidden).Select(f => (f.Item, f.Work));
    }
}

/// <summary>中身で見つけたファイル。Place は最初に合ったページ（動画はミリ秒）、Count は合った所の数。</summary>
public sealed record ContentHit(string Path, WorkSummary? Work, int Place, int Count)
{
    public (string Text, IReadOnlyList<(int Start, int Length)> Marks) Excerpt { get; init; } = ("", []);
}
