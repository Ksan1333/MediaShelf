using System.IO;
using System.Security.Cryptography;
using System.Text;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>メモを書いた結果（書いた作品・メモを書けないドライブの作品・書けなかった作品と、その最初の理由）。</summary>
public sealed record MemoResult(int Written, int Unsupported, int Failed, string? Error = null);

// ---- ファイルのメモ（ADR 0026）。作者・タグなど、名前や場所からは読み直せないものを、ファイルにも書いておく ----
public sealed partial class LibraryService
{
    /// <summary>メモを読み書きするもの（null なら、書かないし読まない）。</summary>
    public IFileMemos? Memos { get; init; }

    /// <summary>作品のメモにすること（保存したページは、ライブラリでは分からないので入らない）。</summary>
    public static FileMemo MemoOf(WorkSummary work) => new()
    {
        Authors = AuthorTags.In(work.Tags) is { Count: > 0 } tagged ? tagged : [.. work.Facts.Where(IsKnownAuthor).Select(f => f.Value).Distinct(StringComparer.Ordinal)],
        Tags = work.Tags,
        Age = work.EffectiveAgeRating is var age and not AgeRating.Unrated ? age : null,
        Favorite = work.IsFavorite,
        Rating = work.Rating,
    };

    /// <summary>
    /// 付けた作者か、調べた作者か。ファイルの名前から読んだだけの作者は、メモに書かない（名前から読み直せるうえ、
    /// 読み戻すと「付けた作者」になり、写真の「20240901 星空」のような名前まで作者のタグになる。ADR 0032）。
    /// </summary>
    private static bool IsKnownAuthor(NameFact fact) =>
        RegisteredAuthors.IsAttached(fact) || fact is { Field: NameFields.Author, Pattern: SitePattern or SeriesPattern };

    /// <summary>メモを書くファイル: 1 ファイルの作品はそのファイル、フォルダーの作品はフォルダーと、中のはじめのファイル（控え。<see cref="FileMemo.ForFolder"/>）、束は中のファイル全部。</summary>
    private IReadOnlyList<string> MemoFiles(WorkSummary work, string root)
    {
        if (work.Unit == WorkUnit.File)
            return [Path.Combine(root, work.SourcePath)];
        var inside = AssetPaths(work).Order(NaturalStringComparer.Instance).Select(p => Path.Combine(root, p));
        return work.Unit == WorkUnit.Group ? [.. inside] : [Path.Combine(root, work.SourcePath), .. inside.Take(1)];
    }

    /// <summary>作品のメモを読む。フォルダーの作品は、フォルダーになければ、中のファイルの控えを使う（控えは、そのファイルだけの作品には使わない）。</summary>
    private static FileMemo? MemoIn(IFileMemos memos, WorkSummary work, IReadOnlyList<string> files) =>
        FileMemo.FromText(memos.Read(files[0])) is { ForFolder: false } memo ? memo
        : work.Unit == WorkUnit.Folder && files is [_, var inside] && FileMemo.FromText(memos.Read(inside)) is { ForFolder: true } copy ? copy
        : null;

    /// <summary>
    /// 書いたときの印（<see cref="MemoMark.Stamp"/>）。控えのファイルは場所と大きさで覚えるので、それも印に入れる（移した・名前を変えた・中身を直したら、書き直す）。
    /// </summary>
    private static string StampOf(IFileMemos memos, WorkSummary work, FileMemo memo, string root) => memos.FollowsFile(root) ? memo.Stamp
        : memo.Stamp + "@" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{work.SourcePath}|{work.SizeBytes}")), 0, 8);

    /// <summary>名前や場所からは読み直せないもの（付けた作者・タグ・お気に入り・★・手で決めた年齢区分）があるか。</summary>
    private static bool HasOwnInfo(WorkSummary work) =>
        work.Tags.Count > 0 || work.IsFavorite || work.Rating > 0 || work.AgeRatingIsManual || work.Facts.Any(RegisteredAuthors.IsAttached);

    /// <summary>作品の今の作者・タグなどを、ファイルのメモに書く（裏で呼ぶ）。書くものも前のメモもない作品は飛ばす。</summary>
    /// <param name="origins">保存したページ（作品の ID ごと）。渡さない作品は、前のメモのものを残す。</param>
    /// <param name="each">1 作品ずつの前に呼ぶ（順番を待つ・止める）。</param>
    public MemoResult WriteMemos(IReadOnlyCollection<WorkSummary> works, IReadOnlyList<RootStatus> roots, IReadOnlyDictionary<string, SavedOrigin>? origins = null,
        Action<string, Action>? each = null)
    {
        if (Memos is not { } memos)
            return new(0, 0, 0);
        var (marks, written, unsupported, failed) = (new List<MemoMark>(), 0, 0, 0);
        string? error = null;
        try
        {
            foreach (var work in works)
            {
                if (RootPathOf(work, roots) is not { } root)
                    continue;
                var memo = MemoOf(work);
                if (!memos.CanWrite(root))
                {
                    unsupported++;
                    marks.Add(new(work.Id, work.RootId, memo.Stamp)); // メモを書けるドライブへ移したら書く（ルートが変わったと分かるように）
                    continue;
                }
                if (MemoFiles(work, root) is not { Count: > 0 } files)
                    continue;
                try
                {
                    var changed = false;
                    if (each is null)
                        changed = Write();
                    else
                        each(files[0], () => changed = Write());
                    written += changed ? 1 : 0;
                    marks.Add(new(work.Id, work.RootId, StampOf(memos, work, memo, root)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    error ??= ex.Message;
                }

                bool Write()
                {
                    var (origin, wrote) = (origins?.GetValueOrDefault(work.Id), false);
                    foreach (var file in files)
                    {
                        var old = memos.Read(file);
                        var before = FileMemo.FromText(old);
                        var isCopy = work.Unit == WorkUnit.Folder && file != files[0];
                        if (old is null && memo.IsEmpty || isCopy && before is { ForFolder: false }) // 中のファイルに、そのファイルのメモがあれば残す
                            continue;
                        var text = (memo with { Page = origin?.Page ?? before?.Page, AuthorPages = origin?.AuthorPages ?? before?.AuthorPages ?? [], ForFolder = isCopy }).ToText();
                        if (text == old && memos.IsUpToDate(file))
                            continue;
                        if (memos.FollowsFile(root))
                            OwnChanges.ChangeOnly(file, () => memos.Write(file, text));
                        else
                            memos.Write(file, text); // ファイルには触らない
                        wrote = true;
                    }
                    return wrote;
                }
            }
        }
        finally
        {
            try
            {
                memos.Flush();
            }
            catch (IOException ex)
            {
                // どこまで書けたか分からないので、書いたことにしない（次のときに、また書く）
                marks.Clear();
                (failed, written, error) = (failed + written, 0, ex.Message);
            }
            _index.Value.SaveMemoMarks(marks); // 途中で止めても、書いた分は覚える
        }
        return new(written, unsupported, failed, error);
    }

    /// <summary>
    /// ファイルのメモを読んで、作品に作者・タグ・年齢区分・お気に入り・★を戻す（裏で呼ぶ）。今あるものは消さず、手で決めたものは変えない。
    /// 戻した作品の ID は restored に入れる（途中で止めても、そこまでの分は戻す）。
    /// </summary>
    public void ReadMemos(IReadOnlyCollection<WorkSummary> works, IReadOnlyList<RootStatus> roots, ICollection<string> restored, Action<string, Action>? each = null)
    {
        if (Memos is not { } memos)
            return;
        var marks = new List<MemoMark>();
        var found = new List<(WorkSummary Work, FileMemo Memo)>();
        try
        {
            foreach (var work in works)
            {
                if (RootPathOf(work, roots) is not { } root)
                    continue;
                try
                {
                    FileMemo? memo = null;
                    if (memos.CanWrite(root) && MemoFiles(work, root) is { Count: > 0 } files)
                    {
                        if (each is null)
                            memo = MemoIn(memos, work, files);
                        else
                            each(files[0], () => memo = MemoIn(memos, work, files));
                    }
                    if (memo is not null)
                        found.Add((work, memo));
                    marks.Add(new(work.Id, work.RootId, memo?.Stamp ?? ""));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 読めなければ、次のときにまた見る
                }
            }
        }
        finally
        {
            RetryWhileBusy(Apply);
            _index.Value.SaveMemoMarks(marks);
            foreach (var (work, _) in found)
                restored.Add(work.Id);
        }

        void Apply()
        {
            store.SetPageAuthors(found.Where(f => f.Memo.Authors.Count > 0).ToDictionary(f => f.Work.Id, f => f.Memo.Authors));
            if (found.Where(f => f.Memo.Tags.Count > 0).ToDictionary(f => f.Work.Id, f => f.Memo.Tags) is { Count: > 0 } tags)
                store.ApplyAutoTags(tags);
            foreach (var age in found.Where(f => f.Memo.Age is { } a && !f.Work.AgeRatingIsManual && a != f.Work.EffectiveAgeRating).GroupBy(f => f.Memo.Age!.Value))
                store.SetAgeRatingManually([.. age.Select(f => f.Work.Id)], age.Key);
            if (found.Where(f => f.Memo.Favorite && !f.Work.IsFavorite).Select(f => f.Work.Id).ToList() is { Count: > 0 } favorites)
                store.SetFavorite(favorites, true);
            foreach (var rating in found.Where(f => f.Memo.Rating is > 0 and <= 5 && f.Work.Rating == 0).GroupBy(f => f.Memo.Rating))
                store.SetRating([.. rating.Select(f => f.Work.Id)], rating.Key);
        }
    }

    /// <summary>
    /// メモを読む作品と、書く作品を選ぶ。読むのは、since よりあとにライブラリに入って、まだメモを見ていない作品。
    /// 書くのは、since よりあとに入って、名前や場所からは読み直せないものがある作品と、前にメモを書いて、そのあと中身が変わったか、別のルートへ移した作品
    /// （新着の整理にある間は書かない）。
    /// </summary>
    public (IReadOnlyList<WorkSummary> Read, IReadOnlyList<WorkSummary> Write) PendingMemos(IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots, DateTime since)
    {
        if (Memos is not { } memos)
            return ([], []);
        var ready = roots.Where(r => r is { State: RootState.Online, CurrentPath: { } path } && memos.CanWrite(path)).ToDictionary(r => r.Root.Id, r => r.CurrentPath!, StringComparer.Ordinal);
        var marks = _index.Value.GetMemoMarks();
        var (read, write) = (new List<WorkSummary>(), new List<WorkSummary>());
        foreach (var work in works)
        {
            var mark = marks.GetValueOrDefault(work.Id);
            if (work.Availability != Availability.Online || !ready.TryGetValue(work.RootId, out var root) || mark is null && work.CreatedAt < since)
                continue;
            if (mark is null)
                read.Add(work);
            else if (!work.IsInInbox && (mark.Stamp.Length > 0 ? mark.RootId != work.RootId || mark.Stamp != StampOf(memos, work, MemoOf(work), root) : work.CreatedAt >= since && HasOwnInfo(work)))
                write.Add(work);
        }
        return (read, write);
    }

    /// <summary>まだ作者の付いていない作品に、作者を付けて残す（ファイルの場所から読めなくなる前に）。</summary>
    public void KeepAuthors(IReadOnlyDictionary<string, IReadOnlyList<string>> authorsByWork) => RetryWhileBusy(() => store.SetPageAuthors(authorsByWork));

    /// <summary>作者の名前の変更・統合に、作品に付けた作者を付いていかせる。変わった作品の ID を返す。</summary>
    public IReadOnlyList<string> RenameKeptAuthor(string from, string to)
    {
        IReadOnlyList<string> changed = [];
        RetryWhileBusy(() => changed = store.RenamePageAuthor(from, to));
        return changed;
    }
}
