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

public enum RootState
{
    Online,
    /// <summary>ボリュームが接続されていない。データは消さない。</summary>
    Offline,
    /// <summary>ボリュームはあるがフォルダーが見つからない。</summary>
    Missing,
}

public sealed record RootStatus(RootRecord Root, RootState State, string? CurrentPath);

public sealed record AddRootResult(RootRecord? Root, string? Error);

/// <summary>中の登録を上の登録にまとめ直した記録（v0.62.0）。Prefix は上の登録から見た中の登録の場所。</summary>
public sealed record RootMerge(string ChildRootId, string Prefix);

/// <summary>
/// フォルダーを足したときの登録の結果（v0.62.0）。Root は足したフォルダーを含む登録、RelativePath はその中の場所、
/// IsNew は新しく登録したか（走査が要る）、Merged はまとめ直した中の登録。
/// </summary>
public sealed record RegisterFolderResult(RootRecord? Root, string RelativePath, bool IsNew, IReadOnlyList<RootMerge> Merged, string? Error)
{
    public static RegisterFolderResult Fail(string error) => new(null, "", false, [], error);
}

/// <summary>完全バックアップの計画（v1.2.0）。行えないときは Error。</summary>
public sealed record MirrorPreview(MirrorPair Pair, string? SourceFolder, string? TargetFolder, string? Error, BackupSyncPlan? Plan, long? FreeBytes);

/// <summary>
/// 完全バックアップの結果。Copied は写したファイルの数、Replaced は置き換えた数、Recycled はバックアップ先のごみ箱フォルダーへ移した数
/// （2026-11-20 段階①から。前は Windows のごみ箱へ移した数）。
/// </summary>
public sealed record MirrorResult(int Copied, int Replaced, int Recycled, int Failed, IReadOnlyList<string> Errors, bool Cancelled = false, int Renamed = 0)
{
    /// <summary>写した大きさ（置き換えた分も。名前を変えただけのものは数えない）。</summary>
    public long CopiedBytes { get; init; }

    /// <summary>ごみ箱フォルダーへ移したもののうち、終わったあと Windows のごみ箱へ入れたファイルの数（2026-11-23）。</summary>
    public int RecycledToBin { get; init; }

    /// <summary>Windows のごみ箱へ入れずにごみ箱フォルダーに残したものがあれば、その理由（2026-11-23）。</summary>
    public string? TrashNote { get; init; }

    /// <summary>かかった時間。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>この回にものを移したごみ箱フォルダーの中の日時のフォルダー（移さなければ null）。</summary>
    public string? TrashFolder { get; init; }

    /// <summary>まとめて行ったとき（2026-11-20 段階⑤）の、組ごとのその回のごみ箱フォルダー（移した組の分だけ）。</summary>
    public IReadOnlyList<string> TrashFolders { get; init; } = [];
}

/// <summary>
/// まとめて行う単位（2026-11-20 完全バックアップの改善の段階⑤）。バックアップ先のボリュームが同じ組の計画を 1 つにしたもの。Members は組ごとの比べた結果
/// （計画は組の中の相対パス）、Prefixes は Plan の相対パスの頭に付けた組の番号のフォルダー（Members と同じ順。組が 1 つなら ""）。
/// </summary>
public sealed record MirrorGroup(IReadOnlyList<MirrorPreview> Members, IReadOnlyList<string> Prefixes, BackupSyncPlan Plan)
{
    /// <summary>行うものの数（進み具合の分母。RunMirrorGroup と同じ数え方）。</summary>
    public int Files => Plan.Renames.Count + Plan.ExtraFiles + Plan.Different.Count + Plan.CopyFiles;

    /// <summary>写す大きさ（足りないもの＋置き換えるもの）。</summary>
    public long Bytes => Plan.CopyBytes + Plan.DifferentBytes;
}

/// <summary>まとめて比べた結果（2026-11-20 段階⑤）。Previews は渡した組ごと（同じ順。確認の画面に出す）、Groups は行う単位（行えない組は入らない）。</summary>
public sealed record MirrorBatch(IReadOnlyList<MirrorPreview> Previews, IReadOnlyList<MirrorGroup> Groups);

/// <summary>
/// 中身の照合の計画。Files は読み比べるファイル（続きからなら残りだけ）。NotCompared は揃っていないので比べないものの数、Unreadable は一覧を読めなかったフォルダー。
/// </summary>
public sealed record MirrorVerifyPreview(MirrorPair Pair, string? SourceFolder, string? TargetFolder, string? Error, IReadOnlyList<(string Path, long Bytes)> Files,
    bool Resuming, int NotCompared, IReadOnlyList<string> Unreadable)
{
    public long TotalBytes => Files.Sum(f => f.Bytes);
}

/// <summary>中身の照合の結果。Problems は今回見つけた数、TotalProblems はこの組に残っている数。Stopped は途中で続けられなくなった理由。</summary>
public sealed record MirrorVerifyResult(int Checked, int Problems, int TotalProblems, int Changed, bool Cancelled = false, string? Stopped = null);

/// <summary>再生する 1 つのファイル。Title は作品の中での名前（フォルダーの作品では「mp3 / 01 はじまり」など）。</summary>
public sealed record PlaylistItem(string Path, string Title)
{
    /// <summary>入っているフォルダー（「SEあり / mp3」。直下なら空）。曲の一覧の見出しに使う。</summary>
    public string Group => Title.LastIndexOf(" / ", StringComparison.Ordinal) is var i and >= 0 ? Title[..i] : "";

    /// <summary>フォルダーを除いた曲名。</summary>
    public string Name => Title.LastIndexOf(" / ", StringComparison.Ordinal) is var i and >= 0 ? Title[(i + 3)..] : Title;
}

/// <summary>
/// 作品の中の 1 つのファイル（作品の中身の画面で使う）。RelativePath は作品の中でのパス（区切りは \）。
/// ZIP の中のものは ZipEntry に中での名前が入り、FullPath は ZIP のパス。
/// </summary>
public sealed record ContentEntry(string RelativePath, long SizeBytes, string FullPath, string? ZipEntry = null)
{
    /// <summary>再生に渡す場所（ZIP の中は展開せずに読む mediashelf-zip://）。</summary>
    public string MediaPath => ZipEntry is null ? FullPath : ZipMedia.Url(FullPath, ZipEntry);

    public FileCategory Category => FileClassifier.Classify(RelativePath);
}

/// <summary>
/// ZIP のゲームの展開の結果。Folder は展開してできたゲームの作品（見つからなければ null。ZIP の作品はそのまま）。
/// ZipRecycled は元の ZIP をごみ箱へ移したか。移せなかったとき（保管フォルダーなど）は KeptReason に理由があり、ZIP は解除だけしている。
/// </summary>
public sealed record ExtractResult(string? Error, WorkSummary? Folder, bool ZipRecycled = false, string? KeptReason = null);

/// <summary>ルート登録・走査・作品一覧・作品のファイル操作をまとめる。UI に依存しない（非GUIテスト可能）。</summary>
public sealed partial class LibraryService(CatalogStore store, IVolumeCatalog volumes, DirectoryWalker walker,
    IRecycleBin? recycleBin = null, OperationJournal? journal = null)
{
    /// <summary>作品の一覧の印（前に印を付けたあと DB に書き込みがあれば null。2026-11-19 起動のキャッシュ）。</summary>
    public string? GetWorksToken() => store.GetWorksToken() is { } token ? token + LockStamp() + Covers?.Stamp() : null;

    /// <summary>作品の一覧を DB から読む前に呼ぶ: 印を受け取る（このあと書き込みがあれば消える）。</summary>
    public string? BeginWorksSnapshot() => store.BeginWorksSnapshot() is { } token ? token + LockStamp() + Covers?.Stamp() : null;

    /// <summary>ルートの登録を外す（v0.59.0。ファイルには触れない。CatalogStore.RemoveRoot）。</summary>
    public void RemoveRoot(string rootId) => store.RemoveRoot(rootId);

    public AddRootResult AddRoot(string folderPath)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return new AddRootResult(null, "フォルダーが見つかりません");
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return new AddRootResult(null, "このドライブは登録できません（ネットワークドライブ等は未対応）");

        // ルートの重複・入れ子は作品の二重登録になるので拒否する
        var key = CatalogStore.PathKey(relative);
        foreach (var existing in store.GetRoots().Where(r => r.VolumeId == volume.VolumeId))
        {
            var existingKey = CatalogStore.PathKey(existing.RelativeRoot);
            if (IsSameOrUnder(key, existingKey) || IsSameOrUnder(existingKey, key))
                return new AddRootResult(null, $"登録済みのルート「{existing.DisplayName}」と重なっています");
        }

        var name = relative.Length == 0 ? volume.MountPath : Path.GetFileName(fullPath);
        return new AddRootResult(store.AddRoot(volume, relative, name), null);
    }

    /// <summary>
    /// フォルダーを足したときの登録（v0.62.0。2026-11-04 ユーザー決定: 「登録したフォルダー」は画面に出さず、メディア・受信箱・R18 で
    /// 足したフォルダーを裏で登録する）。
    /// - 登録したフォルダーの中なら、その登録を返す（新しく登録しない）。
    /// - 中に登録したフォルダーがあれば、足したフォルダーを登録し、中の登録をまとめ直す（作品・タグ・お気に入りは同じ作品のまま）。
    /// addToBuiltinMedia が false なら基本メディアの対象フォルダーに入れない（メディアの対象として足すとき）。
    /// </summary>
    public RegisterFolderResult RegisterFolder(string folderPath, bool addToBuiltinMedia)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return RegisterFolderResult.Fail("フォルダーが見つかりません");
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return RegisterFolderResult.Fail("このドライブのフォルダーは足せません（ネットワークドライブ等は未対応）");
        var key = CatalogStore.PathKey(relative);
        var sameVolume = store.GetRoots().Where(r => r.VolumeId == volume.VolumeId).ToList();
        if (sameVolume.FirstOrDefault(r => IsSameOrUnder(key, CatalogStore.PathKey(r.RelativeRoot))) is { } containing)
        {
            var inside = Path.GetRelativePath(Path.Combine(volume.MountPath, containing.RelativeRoot), fullPath);
            return new RegisterFolderResult(containing, inside == "." ? "" : inside, false, [], null);
        }
        var children = sameVolume.Where(r => IsSameOrUnder(CatalogStore.PathKey(r.RelativeRoot), key)).ToList();
        var name = relative.Length == 0 ? volume.MountPath : Path.GetFileName(fullPath);
        var root = store.AddRoot(volume, relative, name, addToBuiltinMedia);
        var merged = new List<RootMerge>();
        foreach (var child in children)
        {
            var prefix = Path.GetRelativePath(Path.Combine(volume.MountPath, relative), Path.Combine(volume.MountPath, child.RelativeRoot));
            prefix = prefix == "." ? "" : prefix;
            store.MergeRootInto(child.Id, root.Id, prefix);
            merged.Add(new RootMerge(child.Id, prefix));
        }
        return new RegisterFolderResult(root, "", true, merged, null);
    }

    /// <summary>各ルートの現在の場所を、ボリューム GUID から求める（ドライブ文字の変更に追従する）。</summary>
    public IReadOnlyList<RootStatus> GetRoots()
    {
        var mounted = volumes.GetMountedVolumes().ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
        var result = new List<RootStatus>();
        foreach (var root in store.GetRoots())
        {
            if (!mounted.TryGetValue(root.VolumeId, out var volume))
            {
                result.Add(new RootStatus(root, RootState.Offline, null));
                continue;
            }
            if (!string.Equals(volume.MountPath, root.LastMountPath, StringComparison.OrdinalIgnoreCase))
                store.UpdateVolumeMount(volume);

            var path = Path.Combine(volume.MountPath, root.RelativeRoot);
            result.Add(new RootStatus(root, Directory.Exists(path) ? RootState.Online : RootState.Missing, path));
        }
        return result;
    }

    /// <summary>作品の一覧。フォルダー設定（扱い・既定の年齢区分）を受け継いだ結果を付ける。</summary>
    /// <summary>作品の一覧。ids を渡すとその作品だけを読む。持ち主が選んだサムネイルを重ねる。</summary>
    public IReadOnlyList<WorkSummary> ListWorks(IReadOnlyCollection<string>? ids = null, bool includeMissing = true) =>
        WithPolicies(store.ListWorks(ids, includeMissing).Select(WithCover));

    /// <summary>
    /// ルートの中のフォルダー（"" はルート全体）にある、見つからないではない作品（2026-11-17。走査したフォルダーだけを一覧に入れ替えるのに使う）。
    /// </summary>
    public IReadOnlyList<WorkSummary> ListWorksIn(string rootId, IReadOnlyCollection<string> folders) =>
        store.ListPresentWorkIds(rootId, folders) is { Count: > 0 } ids ? ListWorks(ids, includeMissing: false) : [];

    /// <summary>作品の ID だけ（ListWorks() と同じ作品。見つからない作品も含む）。2026-11-17</summary>
    public HashSet<string> ListWorkIds() => store.ListWorkIds();

    /// <summary>
    /// 確かめるまで新着の整理に出す、集めるで保存した音声作品のフォルダー（2026-11-29。ADR 0013）。画面が collect.db から読んで渡し、
    /// <see cref="WithPolicies"/> が作品に <see cref="WorkSummary.AwaitsReview"/> を付ける。
    /// </summary>
    public SavedForReview ReviewSaves { get; set; } = SavedForReview.Empty;

    /// <summary>作品に今のフォルダーの設定を付ける（DB から読んだ一覧・起動のキャッシュから戻した一覧）。集めるで保存した音声作品の印も付ける。</summary>
    public IReadOnlyList<WorkSummary> WithPolicies(IEnumerable<WorkSummary> works)
    {
        var policies = GetFolderPolicies();
        var cache = new Dictionary<(string, string), FolderPolicy>();
        var review = ReviewSaves;
        return works.Select(w => w with
        {
            Policy = policies.Resolve(w.RootId, w.SourcePath, cache),
            AwaitsReview = w.Kind == MediaKind.Audio && review.Covers(w.RootId, w.SourcePath),
        }).ToList();
    }

    // ---- アプリ内で開く（P2） ----

    /// <summary>作品の本体のフルパス（ドライブが接続されていなければ null）。</summary>
    public string? FullPathOf(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        RootPathOf(work, roots) is { } rootPath ? Path.Combine(rootPath, work.SourcePath) : null;

    /// <summary>今の時刻（テストで期限を進める）。</summary>
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
}

/// <summary>
/// バックアップの進み具合（v1.3.0。2026-11-06 ユーザー希望「バックアップの進捗が分かるようにしたい」）。
/// ファイルの数と大きさ。Current はいま扱っているもの（バックアップ元・バックアップ先からの相対パス。なければ null）。
/// </summary>
public sealed record BackupCopyProgress(int DoneFiles, int TotalFiles, long DoneBytes, long TotalBytes, string? Current)
{
    /// <summary>写したあと読み直して照合した大きさ（2026-11-20 段階①。完全バックアップのコピーだけ。DoneBytes は写した大きさ）。</summary>
    public long CheckedBytes { get; init; }

    /// <summary>写したものを照合で読み直すか（完全バックアップ）。そのときは、進み具合をコピーと照合の 2 回分で数える。中身の照合（読み比べるだけ）は false。</summary>
    public bool ChecksCopies { get; init; }

    /// <summary>いまの段階（null は写している・名前を変えている・ごみ箱フォルダーへ移しているなど。「照合しています」「書き込みを確定しています（…）」）。</summary>
    public string? Phase { get; init; }

    /// <summary>いま扱っているファイルの進み具合（0〜100。写したものを照合するときは、写し終えて 50。null は分からない）。</summary>
    public double? FilePercent { get; init; }

    /// <summary>済んだ仕事の量（バイト。写すのと照合の読み直しの両方）。進み具合の割合と残り時間に使う。</summary>
    public long DoneWork => ChecksCopies ? DoneBytes + CheckedBytes : DoneBytes;

    /// <summary>全体の仕事の量（バイト）。</summary>
    public long TotalWork => ChecksCopies ? TotalBytes * 2 : TotalBytes;
}

/// <summary>写すたびに、済んだ数と大きさを足して報告する（UI スレッドの外で使う）。checksCopies は写したものを照合で読み直すか（完全バックアップ）。</summary>
internal sealed class CopyMeter(IProgress<BackupCopyProgress>? progress, int totalFiles, long totalBytes, bool checksCopies = false)
{
    private int _files;
    private long _bytes;
    private long _checked;

    private BackupCopyProgress Make(int files, long bytes, long checkedBytes, string? current, double? file, string? phase = null) =>
        new(files, totalFiles, bytes, totalBytes, current) { CheckedBytes = checkedBytes, ChecksCopies = checksCopies, Phase = phase, FilePercent = file };

    /// <summary>1 つのファイルの進み具合。照合で読み直すときは、写すので前の半分、照合で後ろの半分。</summary>
    private double Part(long done, long size, bool verifying = false)
    {
        var part = size > 0 ? 100.0 * Math.Min(done, size) / size : 100;
        return !checksCopies ? part : verifying ? 50 + (part / 2) : part / 2;
    }

    /// <summary>1 つ始めた（大きさの報告のないもの: ごみ箱フォルダーへ移すなど）。</summary>
    public void Start(string path) => progress?.Report(Make(_files, _bytes, _checked, path, 0));

    /// <summary>1 つの読み比べの中の進み具合（ContentVerifier の大きさの報告を、全体の大きさに直す）。</summary>
    public IProgress<long>? Bytes(string path, long size)
    {
        if (progress is null)
            return null;
        Start(path);
        var before = _bytes;
        var checkedBefore = _checked;
        var files = _files;
        return new InlineProgress<long>(done => progress.Report(Make(files, before + done, checkedBefore, path, Part(done, size))));
    }

    /// <summary>
    /// 1 つのコピーの中の進み具合（MoveExecutor の写す・確定させる・照合するの報告を、全体の大きさに直す）。bytes はこのコピーの大きさ
    /// （計画で数えた大きさ。システムのファイルなど計画で数えないものの分は、全体の大きさを超えないように切る）。
    /// </summary>
    public IProgress<CopyProgress>? Steps(string path, long bytes)
    {
        if (progress is null)
            return null;
        Start(path);
        var before = _bytes;
        var checkedBefore = _checked;
        var files = _files;
        return new InlineProgress<CopyProgress>(p => progress.Report(p.Phase switch
        {
            CopyPhase.Copy => Make(files, before + Math.Min(p.Done, bytes), checkedBefore, path, Part(p.Done, p.Total)),
            CopyPhase.Flush => Make(files, before + bytes, checkedBefore, path, Part(1, 1),
                $"書き込みを確定しています（{MoveExecutor.FormatBytes(p.Done)} / {MoveExecutor.FormatBytes(p.Total)}）"),
            _ => Make(files, before + bytes, checkedBefore + Math.Min(p.Done, bytes), path, Part(p.Done, p.Total, verifying: true), "照合しています"),
        }));
    }

    /// <summary>
    /// 1 ファイルずつのコピー（MoveExecutor.CopyFiles。2026-11-20 段階②）の進み具合を、全体の数と大きさに直す。paths は渡した一覧の相対パス（いま扱っているものに出す）、
    /// files・bytes はこのコピーの数と大きさ（計画で数えたもの。超えないように切る）。終わったら Finish(files, bytes) を呼ぶ。
    /// </summary>
    public IProgress<FilesCopyProgress>? Files(IReadOnlyList<string> paths, int files, long bytes)
    {
        if (progress is null)
            return null;
        var filesBefore = _files;
        var before = _bytes;
        var checkedBefore = _checked;
        return new InlineProgress<FilesCopyProgress>(p => progress.Report(Make(
            filesBefore + Math.Min(p.Done, files),
            before + Math.Min(p.Copied, bytes),
            checkedBefore + Math.Min(p.Verified, bytes),
            p.Index >= 0 && p.Index < paths.Count ? paths[p.Index] : null,
            p.Phase == CopyPhase.Flush ? Part(1, 1) : p.FileSize == 0 ? 100 : Part(p.FileDone, p.FileSize, p.Phase == CopyPhase.Verify),
            p.Phase switch
            {
                CopyPhase.Flush => $"書き込みを確定しています（{MoveExecutor.FormatBytes(p.Flushed)} / {MoveExecutor.FormatBytes(p.Batch)}）",
                CopyPhase.Verify => "照合しています",
                _ => null,
            })));
    }

    /// <summary>1 つ済んだ（失敗しても数える）。</summary>
    public void Finish(int files, long bytes)
    {
        _files += files;
        _bytes += bytes;
        if (checksCopies)
            _checked += bytes;
        progress?.Report(Make(_files, _bytes, _checked, null, 100));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
