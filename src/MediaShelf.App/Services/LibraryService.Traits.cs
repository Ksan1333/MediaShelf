using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MediaShelf.App.SemanticSearch;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>作品を読んで分かったこと（前に覚えたものと、今読んだもの）。ファイルが変わったら、読んでいないものとみなす。どのスレッドからも使える。</summary>
public sealed class WorkTraits : ISplitSource
{
    private static readonly int Slots = Enum.GetValues<Trait>().Length;

    private readonly ConcurrentDictionary<string, (long Stamp, string?[] Values)> _known = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, SeenState> SeenWorks { get; set; } = new Dictionary<string, SeenState>();

    public string? Trait(WorkSummary work, Trait trait) => _known.TryGetValue(work.Id, out var row) && row.Stamp == StampOf(work) ? row.Values[(int)trait] : null;

    public SeenState Seen(WorkSummary work) => SeenWorks.GetValueOrDefault(work.Id);

    public void Set(WorkSummary work, Trait trait, string value)
    {
        var stamp = StampOf(work);
        _known.AddOrUpdate(work.Id, _ => (stamp, new string?[Slots]), (_, row) => row.Stamp == stamp ? row : (stamp, new string?[Slots])).Values[(int)trait] = value;
    }

    /// <summary>大きさと更新日時を 1 つの数にしたもの。</summary>
    internal static long StampOf(WorkSummary work) => unchecked(work.SizeBytes * 1_000_003 + (work.ModifiedAt ?? (LibraryService.IsOutside(work) ? work.UpdatedAt : default)).Ticks);
}

/// <summary>種類をさらに分けるための、作品を読んで分かること（docs/spec/library-setup.md）。元のファイルは読むだけで、結果は index.db に置く。</summary>
public sealed partial class LibraryService
{
    /// <summary>読み方の版。変えた読み方の番号を上げると、その分だけ読み直す。</summary>
    private static int CodeOf(Trait trait) => (int)trait * 100 + 1;

    /// <summary>台本はあとから足せるので、覚えずに毎回見る。</summary>
    private static bool IsKept(Trait trait) => trait != Trait.Script;

    /// <summary>覚えていることを足す（UI スレッドの外で呼ぶ）。</summary>
    public void LoadTraits(WorkTraits traits, IReadOnlyList<WorkSummary> works)
    {
        traits.SeenWorks = store.GetOpened().ToDictionary(o => o.Key, o => SeenOf(o.Value), StringComparer.Ordinal);
        var saved = _index.Value.GetTraits().ToLookup(t => t.Work);
        if (saved.Count == 0)
            return;
        var codes = Enum.GetValues<Trait>().Where(IsKept).ToDictionary(CodeOf);
        foreach (var work in works)
            foreach (var trait in saved[ShortId(work)])
                if (codes.TryGetValue(trait.What, out var what) && trait.Stamp == WorkTraits.StampOf(work))
                    traits.Set(work, what, trait.Value);
    }

    /// <summary>本は最後まで読んだ記録、動画と音声は「続きから」が最初に戻っていること（最後まで流すと戻る）で決める。</summary>
    private static SeenState SeenOf(OpenedWork opened) =>
        opened.Finished || opened.Page is null or 0 && opened.PositionMs == 0 ? SeenState.Finished : SeenState.Started;

    public void SaveTraits(IReadOnlyCollection<(WorkSummary Work, Trait Trait, string Value)> read) =>
        RetryWhileBusy(() => _index.Value.SaveTraits([.. read.Where(r => IsKept(r.Trait)).Select(r => new SavedTrait(ShortId(r.Work), CodeOf(r.Trait), WorkTraits.StampOf(r.Work), r.Value))]));

    private static long ShortId(WorkSummary work)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(work.Id), hash);
        return BinaryPrimitives.ReadInt64LittleEndian(hash);
    }

    /// <summary>登録していないフォルダーの作品（パスは絶対パス）。</summary>
    internal static bool IsOutside(WorkSummary work) => work.RootId == ViewModels.ShellViewModel.LooseRootId;

    /// <summary>作品の場所（つながっていなければ null）。</summary>
    internal string? PlaceOf(WorkSummary work, IReadOnlyList<RootStatus> roots) => IsOutside(work) ? work.SourcePath : FullPathOf(work, roots);

    /// <summary>もう分かっている大きさ（重複を探したときに読んだもの）を入れる。</summary>
    public void FillSizes(WorkTraits traits, IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var videos = _index.Value.GetVideoProbes();
        var pictures = store.GetImageSizes();
        foreach (var work in works.Where(w => w.Unit == WorkUnit.File))
        {
            if (PlaceOf(work, roots) is not { } path)
                continue;
            var key = CatalogStore.PathKey(path);
            if (videos.TryGetValue(key, out var video) && video.Size == work.SizeBytes && video.Width > 0)
                traits.Set(work, Trait.Size, $"{video.Width}x{video.Height}");
            else if (pictures.TryGetValue(key, out var picture) && picture.Size == work.SizeBytes && picture.Width > 0)
                traits.Set(work, Trait.Size, $"{picture.Width}x{picture.Height}");
        }
    }

    /// <summary>「意味で探す」のために読んだ画像を、写真か絵か・写っているものに分ける（ファイルは読まない）。</summary>
    public void FillSense(WorkTraits traits, PictureSense sense, IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots, CancellationToken cancel = default)
    {
        var wanted = new Dictionary<string, WorkSummary>(StringComparer.Ordinal);
        foreach (var work in works.Where(w => w.Kind == MediaKind.Image && w.Unit == WorkUnit.File))
            if (PlaceOf(work, roots) is { } path)
                wanted[CatalogStore.PathKey(path)] = work;
        var found = new List<(WorkSummary, Trait, string)>();
        if (wanted.Count > 0)
            _index.Value.VisitClipVectors(sense.ModelName, (key, size, vector) =>
            {
                cancel.ThrowIfCancellationRequested();
                if (wanted.TryGetValue(key, out var work) && work.SizeBytes == size)
                    found.AddRange([(work, Trait.Subject, sense.SubjectOf(vector)), (work, Trait.Photo, sense.PhotoOf(vector))]);
            });
        foreach (var (work, trait, value) in found)
            traits.Set(work, trait, value);
        SaveTraits(found);
    }

    /// <summary>まだ「意味で探す」のベクトルがないライブラリの画像（読んだついでに残して、2 度読まない）。</summary>
    internal IReadOnlyDictionary<string, IndexFile> UnreadPictures(string model) => FindUnreadPictures(model).ToDictionary(f => f.Key, StringComparer.Ordinal);

    internal void SavePictureVectors(string model, IReadOnlyCollection<ClipVector> vectors) => RetryWhileBusy(() => _index.Value.SaveClipVectors(model, vectors));

    /// <summary>本・画像のまとまりを、ページの並びとして開く（絵がなければ null）。登録していないフォルダーの作品も開く。</summary>
    /// <exception cref="ReadingException">壊れている・鍵がかかっている。</exception>
    /// <exception cref="IOException">ない・使用中。</exception>
    internal IPageSource? OpenAnyBook(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (!IsOutside(work))
            return FullPathOf(work, roots) is null ? throw new IOException("ドライブが接続されていません") : OpenPages(work, roots).Source;
        if (work.Unit == WorkUnit.File)
            return FileClassifier.Classify(work.SourcePath) switch
            {
                FileCategory.Archive => BookArchive.Open(work.SourcePath),
                FileCategory.Pdf => PdfPageSource.Open(work.SourcePath),
                FileCategory.Image => new FilePageSource([work.SourcePath]),
                _ => null,
            };
        var images = FilesIn(work, roots).Where(p => FileClassifier.Classify(p) == FileCategory.Image).Order(NaturalStringComparer.Instance).ToList();
        return images.Count == 0 ? null : new FilePageSource(images);
    }

    /// <summary>フォルダーか束の作品のファイル（絶対パス）。</summary>
    internal IReadOnlyList<string> FilesIn(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (!IsOutside(work))
            return RootPathOf(work, roots) is { } root ? [.. AssetPaths(work).Select(p => Path.Combine(root, p))] : throw new IOException("ドライブが接続されていません");
        // 束（同じ頭の名前のファイル）は、名前の頭で探す
        return work.Unit == WorkUnit.Group
            ? [.. Directory.EnumerateFiles(Path.GetDirectoryName(work.SourcePath)!, Path.GetFileName(work.SourcePath) + "*")]
            : [.. Directory.EnumerateFiles(work.SourcePath, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 }).Take(5000)];
    }

    /// <summary>書庫の中の絵の数（目録だけを読む。巻ごとの書庫をまとめたものは、最初の巻の数）。なければ 0。</summary>
    /// <exception cref="IOException">ない・使用中。</exception>
    internal int CountPages(string archive) => walker.Archives.Inspect(archive) is var list && list.Images > 0 ? list.Images : list.Inner?.Images ?? 0;

    /// <summary>台本・字幕のファイルか、聞き取った字幕があるか。</summary>
    internal bool HasScript(WorkSummary work, IReadOnlyList<RootStatus> roots, IReadOnlySet<string> transcribed)
    {
        if (PlaceOf(work, roots) is not { } path)
            throw new IOException("ドライブが接続されていません");
        if (work.Unit != WorkUnit.File)
            return FilesIn(work, roots).Any(f => TimedText.IsTimedText(f) || IsScript(f) || transcribed.Contains(CatalogStore.PathKey(f)));
        if (transcribed.Contains(CatalogStore.PathKey(path)))
            return true;
        if (FileClassifier.Classify(path) == FileCategory.Archive)
        {
            using var archive = ArchiveReader.Open(path);
            return archive.Items.Any(i => TimedText.IsTimedText(i.Name) || IsScript(i.Name));
        }
        // 動画のそばの書類は、その動画のものとは限らないので、同じ名前の字幕だけを見る
        return Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Take(5000)
            .Any(f => TimedText.IsTimedText(f) ? TimedText.BelongsTo(f, path) : work.Kind == MediaKind.Audio && IsScript(f));

        static bool IsScript(string file) => Path.GetExtension(file).ToLowerInvariant() is ".txt" or ".pdf"
            && !NotScripts.Any(w => Path.GetFileName(file).Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] NotScripts = ["readme", "read me", "はじめに", "お読み", "読んで", "クレジット", "credit", "利用規約", "注意", "あとがき", "trackl", "トラックリスト", "url", "link"];

    /// <summary>文字に起こしてあるファイル。</summary>
    internal IReadOnlySet<string> Transcribed() => _index.Value.GetTranscribed().Where(t => t.Value.State == TextState.Done).Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
}
