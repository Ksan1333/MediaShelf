using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// ---- 集める（MediaPick の統合の段階3。2026-11-11）----
// 保存が終わった作品を、再走査を待たずにライブラリへ入れる。保存したファイル（かフォルダー）の入っているフォルダーだけを走査する
// （メディアの再走査と同じく、登録フォルダーのほかの場所は読まない）。保存が続くときは少し待ってまとめて読む。
public sealed partial class ShellViewModel
{
    /// <summary>左の一覧の「集める」の見出し。</summary>
    public const string CollectSection = "集める";

    /// <summary>「集める」の画面の名前。</summary>
    public const string SitesLabel = "サイト";

    /// <summary>サイトの右のダウンロードの欄（左の一覧には出さない。ホームのカードから <see cref="OpenDownloads"/> で開く）。</summary>
    public const string DownloadsLabel = "ダウンロード";

    /// <summary>ダウンロードの欄を出してほしい（集めるの画面が出したら戻す。画面はメインの窓の ViewModel を見ている）。</summary>
    [ObservableProperty]
    public partial bool WantsDownloads { get; set; }

    /// <summary>サイトの画面を、右のダウンロードの欄を出して開く。</summary>
    public void OpenDownloads()
    {
        if (!CanShowPage(SitesLabel))
            return;
        (Group?.Main ?? this).WantsDownloads = true;
        ShowNavPage(SitesLabel);
    }

    /// <summary>集めるの画面（サイト・AIのサイト）を開いている。</summary>
    public bool IsCollectPage => SelectedNav?.IsCollect == true;

    /// <summary>集めるの画面のどれを開いているか（「サイト」「AIのサイト」。ほかの画面なら null）。</summary>
    public string? CollectPageName => IsCollectPage ? SelectedNav!.Label : null;

    /// <summary>まだライブラリに入れていない、保存したファイル・フォルダー。</summary>
    private readonly HashSet<string> _savedPending = new(StringComparer.OrdinalIgnoreCase);

    private Task? _savedIntake;

    /// <summary>保存が続くとき、まとめて読むまで待つ時間。</summary>
    public TimeSpan SavedIntakeDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 保存したファイル・フォルダーをライブラリへ入れる（集めるのダウンロードが終わったときに呼ぶ）。
    /// 登録フォルダーの外に保存したものは入れない（入れる先がない）。
    /// </summary>
    public Task TakeInSavedAsync(IEnumerable<string> paths)
    {
        lock (_savedPending)
        {
            foreach (var path in paths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    _savedPending.Add(path);
            }
            if (_savedPending.Count == 0)
                return Task.CompletedTask;
            return _savedIntake ??= RunSavedIntakeAsync();
        }
    }

    /// <summary>
    /// 前の形（作者^名前\作品名）で保存した DLsite の作品を新しい形（Dlsite\[名前] 作品名）へ移し、ライブラリの作品を同じ作品のまま
    /// 新しい場所へ付け替えて一覧を読み直す（2026-11-29 ADR 0011。お気に入り・タグ・続きの位置などを引き継ぐ）。
    /// ライブラリの外・別のルートへ移したものは、保存したときと同じく走査で入れる。
    /// </summary>
    public async Task<(List<MediaShelf.Collecting.DlsiteMove> Moved, List<string> Errors)> MoveDlsiteWorksAsync(
        MediaShelf.Collecting.Store store, IReadOnlyList<MediaShelf.Collecting.DlsiteMove> moves)
    {
        var roots = _roots;
        var (result, relinked, others) = await Task.Run(() =>
        {
            var moved = _library.MoveFoldersAndRelink(
                () => MediaShelf.Collecting.DlsiteMoves.Apply(store, moves), r => r.Moved.Select(m => (m.From, m.To)), roots);
            RefreshReviewSaves(roots); // 保存の記録の場所も新しい場所に変わったので、新着の整理に出す音声作品も読み直す
            return moved;
        });
        if (relinked.Count > 0)
        {
            await MergeAsync(new WorksChange
            {
                Folders = [.. relinked.GroupBy(r => r.RootId, StringComparer.Ordinal)
                    .Select(g => (g.Key, (IReadOnlyCollection<string>)[.. g.SelectMany(r => new[] { r.From, r.To })]))],
                Policies = true,
            });
        }
        if (others.Count > 0)
            _ = TakeInSavedAsync(others.SelectMany(o => new[] { o.From, o.To }));
        return result;
    }

    /// <summary>今まとめて読んでいるもの（テスト用）。</summary>
    public Task WhenSavedTakenIn() => _savedIntake ?? Task.CompletedTask;

    /// <summary>
    /// 集めるで保存した音声作品のうち、確かめるまで新着の整理に出すもの（collect.db の保存の記録）を読み直して、ライブラリに渡す
    /// （2026-11-29 ユーザー回答「音声に関しては1で」。ADR 0013）。作品の一覧を読む前（起動・読み直し）と、保存したものを入れる前に呼ぶ。
    /// 読めなければ前に読んだもののまま。裏のスレッドで呼ぶ（collect.db を読む）。
    /// </summary>
    private void RefreshReviewSaves(IReadOnlyList<RootStatus> roots)
    {
        if (SavedForReview.ReadSavedPaths(_dataDirectory) is { } paths)
            _library.ReviewSaves = SavedForReview.FromPaths(paths, roots);
    }

    private async Task RunSavedIntakeAsync()
    {
        while (true)
        {
            await Task.Delay(SavedIntakeDelay);
            // 走査中なら、終わってから読む（同じルートを 2 つ同時に書かない）
            while (IsScanning)
                await Task.Delay(SavedIntakeDelay);
            List<string> paths;
            lock (_savedPending)
            {
                paths = [.. _savedPending];
                _savedPending.Clear();
                if (paths.Count == 0)
                {
                    _savedIntake = null;
                    return;
                }
            }
            try
            {
                await TakeInAsync(paths);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException)
            {
                CrashLog.Write($"保存したものをライブラリに入れられなかった（次の走査で入る）: {ex.Message}");
            }
        }
    }

    private async Task TakeInAsync(List<string> paths)
    {
        var roots = await Task.Run(_library.GetRoots);
        var scopes = SavedFolderScopes(roots, paths);
        if (scopes.Count == 0)
            return;
        await Task.Run(() =>
        {
            // 保存した DLsite・ASMR Online の音声作品は、読み込んだときから新着の整理に出す（保存の記録は保存し終えたときに書いてある）
            RefreshReviewSaves(roots);
            foreach (var (root, folders) in scopes)
                _library.ScanFolders(root, folders);
        });
        await MergeScannedAsync(scopes);
    }

    /// <summary>
    /// 保存したもの（ファイルかフォルダー）を、どのルートのどのフォルダーを読めばよいかにまとめる。
    /// ファイルはその入っているフォルダー、フォルダーはその親（作品のフォルダーが 1 作品として読まれるように）。登録フォルダーの外は除く。
    /// </summary>
    public static List<(RootStatus Root, IReadOnlyCollection<string> Folders)> SavedFolderScopes(IEnumerable<RootStatus> roots, IEnumerable<string> paths)
    {
        var online = roots.Where(r => r.State == RootState.Online && r.CurrentPath is not null)
            .Select(r => (Root: r, Path: Path.GetFullPath(r.CurrentPath!).TrimEnd('\\', '/')))
            .OrderByDescending(r => r.Path.Length) // 入れ子のルートは深いほうを先に
            .ToList();
        var result = new Dictionary<string, (RootStatus Root, HashSet<string> Folders)>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            string full;
            try
            {
                full = Path.GetFullPath(path).TrimEnd('\\', '/');
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            var folder = Path.GetDirectoryName(full);
            if (folder is null)
                continue;
            foreach (var (root, rootPath) in online)
            {
                if (!string.Equals(folder, rootPath, StringComparison.OrdinalIgnoreCase)
                    && !folder.StartsWith(rootPath + "\\", StringComparison.OrdinalIgnoreCase))
                    continue;
                var relative = folder.Length == rootPath.Length ? "" : folder[(rootPath.Length + 1)..];
                if (!result.TryGetValue(root.Root.Id, out var entry))
                    result[root.Root.Id] = entry = (root, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                entry.Folders.Add(relative);
                break;
            }
        }
        return [.. result.Values.Select(e => (e.Root, (IReadOnlyCollection<string>)[.. e.Folders]))];
    }
}
