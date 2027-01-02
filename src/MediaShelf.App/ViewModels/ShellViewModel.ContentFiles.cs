using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

// 音声の画面の一覧からの、ファイルの操作（2026-12-23 ユーザー希望「音声ビュワーでも右クリック走査したい。削除とか文字起こしとか」）。
// 作品の中の 1 つのファイルを相手にする。消すのはごみ箱へで、「元に戻す」で戻せる。
public sealed partial class ShellViewModel
{
    private async Task ContentFileActionAsync(WorkContentsViewModel contents, string action, IReadOnlyList<ContentNode> nodes)
    {
        var paths = TopPaths(nodes);
        switch (action)
        {
            case "copy":
                PutOnClipboard(paths, cut: false);
                break;
            case "copy-path" when paths.Count > 0:
                CopyPaths(paths);
                break;
            case "reveal" when paths is [var only, ..]:
                LeaveContents();
                ShowPlaceOf(only);
                break;
            case "explorer" when paths is [var only, ..]:
                OpenInBackground(() => _opener.Reveal(only), result => StatusText = result == OpenResult.Opened
                    ? $"「{Path.GetFileName(only)}」の場所を開きました" : $"「{Path.GetFileName(only)}」の場所を開けませんでした");
                break;
            case "delete" when !IsKeptContents(contents):
                await DeleteContentFilesAsync(contents, paths);
                break;
            case "rename" when CanChangeContents(contents) && paths is [var only]:
                await RenameContentFileAsync(contents, only);
                break;
        }
    }

    /// <summary>選んだものの場所。フォルダーとその中のファイルを両方選んでいれば、フォルダーだけにする。</summary>
    private static List<string> TopPaths(IReadOnlyList<ContentNode> nodes)
    {
        var paths = nodes.Select(WorkContentsViewModel.PathOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return [.. paths.Where(p => !paths.Any(other => IsInside(p, other)))];
    }

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsAt(string path, IReadOnlyList<string> places) =>
        places.Any(p => string.Equals(path, p, StringComparison.OrdinalIgnoreCase) || IsInside(path, p));

    private bool CanChangeContents(WorkContentsViewModel contents)
    {
        if (!IsScanning)
            return !IsKeptContents(contents);
        StatusText = "走査中は変えられません。走査が終わってからもう一度押してください";
        return false;
    }

    private bool IsKeptContents(WorkContentsViewModel contents)
    {
        if (!contents.Work.Work.IsKept)
            return false;
        StatusText = $"「{contents.Work.Title}」は保管フォルダーの作品なので、変えません";
        return true;
    }

    /// <summary>ファイル 1 つの作品の、そのファイルか。</summary>
    private bool IsTheWorkItself(WorkRow row, string path) =>
        row.Work.Unit == WorkUnit.File && string.Equals(_library.FullPathOf(row.Work, _roots), path, StringComparison.OrdinalIgnoreCase);

    /// <summary>画面に並べた曲のうち、それだけで 1 つの作品のもの（ファイル 1 つの作品か、フォルダーに並ぶ 1 曲ずつの作品）。</summary>
    private List<WorkRow> WorksAt(WorkRow row, IReadOnlyList<string> paths) =>
        [.. (AlbumOf(row.Work)?.Tracks.Select(RowFor) ?? [row]).Where(w => paths.Any(p => IsTheWorkItself(w, p)))];

    private async Task DeleteContentFilesAsync(WorkContentsViewModel contents, IReadOnlyList<string> paths)
    {
        var row = contents.Work;
        if (paths.Count == 0)
            return;
        if (AlbumOf(row.Work) is not null && await Task.Run(() => paths.Where(Directory.Exists).ToList()) is { Count: > 0 } folders)
            paths = [.. paths.Except(folders).Concat(AlbumOf(row.Work)!.Tracks.Select(t => _library.FullPathOf(t, _roots)).OfType<string>().Where(p => folders.Exists(f => IsInside(p, f)))
                .Concat(contents.AllNodes.Select(WorkContentsViewModel.PathOf).OfType<string>().Where(p => folders.Exists(f => IsInside(p, f)) && !folders.Contains(p)))).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (WorksAt(row, paths) is { Count: > 0 } own)
        {
            await DeleteContentFilesAsync(contents, [.. paths.Where(p => !own.Exists(w => IsTheWorkItself(w, p)))]); // 一緒に選んだ、画像や台本
            // 作品そのもの（タグなども、戻すと元のとおり）
            if (ViewedIn(IdsOf(own)) is not null)
            {
                await DeleteViewedAsync(own); // 何も残らないので、次の作品へ
                return;
            }
            var again = HoldTracks(row, paths);
            _leavingFiles.AddRange(paths);
            var hidden = HideFromContentsAsync(row);
            await InTurnAsync(async () =>
            {
                try
                {
                    await WaitForScanAsync(NameOf(paths));
                    if (await PrepareDeleteAsync(own) is { } change)
                        await change.Run();
                }
                finally
                {
                    StopLeaving(paths);
                }
                await hidden;
                await RefreshContentsAsync(row);
            });
            if (again is not null)
                await again(row, p => IsAt(p, paths) ? null : p);
            return;
        }
        var play = HoldTracks(row, paths);
        var order = ++_undoOrder;
        var twins = TwinsText(contents, paths);
        _leavingFiles.AddRange(paths);
        // 押したその場で一覧から外し、ファイルは裏で移す（2027-01-02 ユーザー指摘「削除をしてもすぐ反映されない」）。移せなければ、一覧に戻る
        var hiding = HideFromContentsAsync(row);
        NotifyUndo();
        await InTurnAsync(async () =>
        {
            List<string> gone;
            try
            {
                await WaitForScanAsync(NameOf(paths));
                gone = await RecyclePartsAsync(row, paths, order, twins);
            }
            finally
            {
                StopLeaving(paths);
                NotifyUndo();
            }
            if (play is not null)
                await play(row, p => IsAt(p, gone) ? null : p); // 読み直しを待たずに、次の曲を流す
            await hiding;
            await RefreshContentsAsync(row);
        });
    }

    /// <summary>ごみ箱へ移している、作品の中のファイルとフォルダー（中身の画面には出さない）。</summary>
    private readonly List<string> _leavingFiles = [];

    private void StopLeaving(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
            _leavingFiles.Remove(path);
    }

    private static string NameOf(IReadOnlyList<string> paths) => paths is [var one] ? $"「{UndoName(Path.GetFileName(one))}」" : $"{paths.Count:N0} 個のファイル";

    /// <summary>移している途中のファイルを、読み直しを待たずに中身の画面から外す（曲が残らなければ、移し終えてから画面をしまう）。</summary>
    private async Task HideFromContentsAsync(WorkRow row)
    {
        if (Contents is not { } shown || shown.Work.Work.Id != row.Work.Id)
            return;
        var left = shown.Entries.Where(e => !IsAt(e.FullPath, _leavingFiles)).ToList();
        if (left.Count == shown.Entries.Count || !left.Exists(e => e.Category is FileCategory.Audio or FileCategory.Video))
            return;
        await ReplaceContentsAsync(shown, NewContents(shown.Work, left, AlbumOf(shown.Work.Work), null, shown.ResumeText, shown.PreferredVariant));
    }

    /// <summary>同じフォルダーに、同じ曲の別の形式が残るときの知らせ（消した wav の所に mp3 が並び、消えていないように見えた。2027-01-02 ユーザー指摘）。</summary>
    private static string TwinsText(WorkContentsViewModel shown, IReadOnlyList<string> paths)
    {
        static (string, string) KeyOf(ContentEntry e) => ((Path.GetDirectoryName(e.RelativePath) ?? "").ToUpperInvariant(), TrackVersions.NameOf(e.RelativePath));
        var tracks = shown.Entries.Where(e => e.Category == FileCategory.Audio).ToLookup(e => IsAt(e.FullPath, paths));
        var gone = tracks[true].Select(KeyOf).ToHashSet();
        var left = tracks[false].Where(e => gone.Contains(KeyOf(e))).ToList();
        return left.Count == 0 ? "" : $"。同じ曲の {string.Join("・", left.Select(e => Path.GetExtension(e.RelativePath).TrimStart('.').ToLowerInvariant()).Distinct())} が {left.Count:N0} 曲残っています";
    }

    /// <summary>走査の途中で消すと、走査が書く記録と食い違うので、終わるのを待つ。</summary>
    private async Task WaitForScanAsync(string what)
    {
        if (!IsScanning)
            return;
        StatusText = $"{what}は、走査が終わりしだいごみ箱へ移します";
        while (IsScanning)
            await Task.Delay(200);
    }

    /// <summary>作品の中のファイルとフォルダーをごみ箱へ移し、移せたものを返す。</summary>
    private async Task<List<string>> RecyclePartsAsync(WorkRow row, IReadOnlyList<string> paths, long order, string twins)
    {
        var since = DateTime.UtcNow;
        var results = await Task.Run(() => paths.Select(p => (Path: p, Error: _library.RecycleLoose(p))).ToList());
        var gone = results.Where(r => r.Error is null).Select(r => r.Path).ToList();
        var failed = results.Where(r => r.Error is not null).ToList();
        if (gone.Count > 0)
        {
            var what = NameOf(gone);
            PushUndo(new UndoStep($"{what}をごみ箱へ移した", $"{what}をごみ箱から戻しました", async () =>
            {
                var error = await Task.Run(() => _library.RestoreLoose(gone, since));
                await RefreshContentsAsync(row);
                return error;
            }, null, [], [.. gone.Select(p => ("", p))]) { Order = order });
            StatusText = $"{what}をごみ箱へ移しました（Ctrl+Z で元に戻せます）" + (failed.Count > 0 ? $"。{failed.Count:N0} 個は移せませんでした: {failed[0].Error}" : twins);
        }
        else
        {
            StatusText = $"{NameOf(paths)}をごみ箱へ移せませんでした: {failed[0].Error}";
        }
        return gone;
    }

    private async Task RenameContentFileAsync(WorkContentsViewModel contents, string path)
    {
        var row = contents.Work;
        if (WorksAt(row, [path]) is [var own, ..])
        {
            if (AskRename(own) is not { } title)
                return;
            var again = HoldTracks(row, [path]);
            await ApplyRenameAsync(own, title);
            var renamed = _allWorks.FirstOrDefault(w => w.Id == own.Work.Id) is { } work ? RowFor(work) : own;
            var shown = _allWorks.FirstOrDefault(w => w.Id == row.Work.Id) is { } lead ? RowFor(lead) : row;
            await RefreshContentsAsync(shown);
            if (again is not null)
                await again(shown, p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase) ? _library.FullPathOf(renamed.Work, _roots) ?? p : p);
            return;
        }
        var taken = await NamesInAsync(Path.GetDirectoryName(path) ?? "");
        var name = _dialogs.PromptRename($"「{Path.GetFileName(path)}」の名前を変更", Path.GetFileNameWithoutExtension(path), Path.GetExtension(path), input =>
        {
            var (problem, target) = LibraryService.PlanLooseRename(path, input, false, p => taken.Contains(Path.GetFileName(p)));
            return new RenamePreview(problem, target is null ? [] : [$"{Path.GetFileName(path)}  →  {Path.GetFileName(target)}"]);
        });
        if (name is null)
            return;
        var (planError, newPath) = await _drives.QueryAsync(() => LibraryService.PlanLooseRename(path, name));
        if (newPath is null)
        {
            if (!string.IsNullOrEmpty(planError))
                StatusText = planError;
            return;
        }
        var play = HoldTracks(row, [path]);
        var error = await Task.Run(() => _library.RenameOutside(path, newPath));
        StatusText = error is null ? $"名前を「{Path.GetFileName(newPath)}」に変更しました" : $"「{Path.GetFileName(path)}」の名前を変更できませんでした: {error}";
        var now = await RefreshContentsAsync(row);
        if (play is not null)
            await play(now ?? row, p => error is null && string.Equals(p, path, StringComparison.OrdinalIgnoreCase) ? newPath : p);
    }

    /// <summary>
    /// 流している曲の一覧に、変えるファイルが入っていれば、済んだあとに続きから流し直す操作を返す（入っていなければ null）。
    /// 今鳴っている曲なら、ファイルを放すために先に止める。渡す関数は、曲の場所を今の場所に直す（なくなったら null）。
    /// </summary>
    private Func<WorkRow, Func<string, string?>, Task>? HoldTracks(WorkRow row, IReadOnlyList<string> changing)
    {
        if (Player is not { IsVideo: false } player || _playerWork?.Work.Id != row.Work.Id || !player.Items.Any(i => IsAt(i.Path, changing)))
            return null;
        var (items, index, seconds, paused) = (player.Items, player.Index, player.Position, player.IsPaused || player.IsFinished);
        if (IsAt(items[index].Path, changing))
            StopPlayer();
        return async (now, move) =>
        {
            if (Player is { } other && !ReferenceEquals(other, player))
                return; // その間に、ほかの曲を流し始めた
            if (Player is not null)
                seconds = player.Position;
            var kept = items.Select((item, i) => (Path: move(item.Path), i)).Where(k => k.Path is not null).ToList();
            var at = kept.FindIndex(k => k.i >= index);
            if (at < 0)
            {
                StopPlayer(); // 後ろに曲が残っていない
                return;
            }
            var tracks = kept.Select(k => new PlaylistItem(k.Path!, k.Path == items[k.i].Path ? items[k.i].Title
                : items[k.i].Title[..^Path.GetFileName(items[k.i].Path).Length] + Path.GetFileName(k.Path))).ToList();
            await PlayFromContentsAsync(now, tracks, at, kept[at].i == index ? seconds : 0, paused, quiet: true);
        };
    }

    /// <summary>
    /// 中のファイルを変えた作品を走査し直し、出している中身も作り直す（開いていたフォルダーと、見る場所に出していたものはそのまま）。
    /// 今の行を返す。作品がなくなっていれば画面をしまって null。
    /// </summary>
    private async Task<WorkRow?> RefreshContentsAsync(WorkRow row)
    {
        var fresh = row.Work.Unit == WorkUnit.Folder && !IsLoose(row.Work) ? await RescanWorkAsync(row) : row;
        if (Contents is not { } shown || shown.Work.Work.Id != row.Work.Id)
            return fresh;
        if (await BuildContentsAsync(fresh, quiet: true) is not { } contents || !contents.AllNodes.Any(n => n.IsPlayable))
        {
            LeaveContents();
            Contents = null;
            return null;
        }
        if (Contents is not { } latest || latest.Work.Work.Id != row.Work.Id)
            return fresh; // その間に、ほかの作品を開いた
        if (contents.Work.Work.Id == latest.Work.Work.Id && contents.Entries.SequenceEqual(latest.Entries) && contents.ResumeText == latest.ResumeText)
            latest.Rebind(contents.Work); // もう外して見せたとおりなので、選んだものやスクロールの位置を保つ
        else
            await ReplaceContentsAsync(latest, contents);
        return fresh;
    }

    /// <summary>中身の画面を作り直したものに替える（開いていたフォルダーと、見る場所に出していたものはそのまま）。</summary>
    private async Task ReplaceContentsAsync(WorkContentsViewModel shown, WorkContentsViewModel contents)
    {
        contents.OpenedTrackId = shown.OpenedTrackId;
        var view = shown.Remember();
        UseContents(contents);
        await contents.RestoreAsync(view);
    }

    /// <summary>曲を消した・元に戻した: 開いているフォルダーの曲の並びも、今のファイルに合わせる。</summary>
    private async Task RefreshAlbumInContentsAsync()
    {
        if (Contents is { } contents && AlbumOf(contents.Work.Work) is not null)
            await RefreshContentsAsync(contents.Work);
    }

    /// <summary>
    /// 作品のフォルダーだけを走査し直して、今の行を返す。フォルダーの中を分類し直すと、曲が減ったときに 1 曲ずつの作品へ分かれてタグが外れるので、
    /// 作品のフォルダーとして読む（ScanWorkFolder）。走査できなければ、今の行のまま（次の走査で合う）。
    /// </summary>
    private async Task<WorkRow> RescanWorkAsync(WorkRow row)
    {
        try
        {
            if (_roots.FirstOrDefault(r => r.Root.Id == row.Work.RootId) is not { } root)
                return row;
            if (await Task.Run(() => _library.ScanWorkFolder(root, row.Work.SourcePath)) is not null)
                await MergeScannedAsync([(root, [row.Work.SourcePath])]);
            return _allWorks.FirstOrDefault(w => w.Id == row.Work.Id) is { } fresh ? RowFor(fresh) : row;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            return row;
        }
    }

    private async Task TranscribeContentsAsync(IReadOnlyList<ContentNode> tracks, bool english)
    {
        List<string> paths = [.. tracks.Select(WorkContentsViewModel.PathOf).OfType<string>()];
        await TranscribeAsync(paths, JobPriority.Started, english || paths.Count == 1 ? english : null);
        if (Contents is { CaptionNote.Length: > 0 } contents)
            await contents.LoadCaptionsAsync(); // 止めた・起こせなかったときも、「聞き取っています」のままにしない
    }

    /// <summary>作品をごみ箱へ移す前に、流している音声なら止め、中身の画面もしまう。</summary>
    private void LetGoOf(IEnumerable<WorkRow> works)
    {
        var ids = works.Select(w => w.Work.Id).ToHashSet();
        if (Player is { IsVideo: false } player && _playerWork is { } playing && ids.Contains((_workAt?.Invoke(player.Index) ?? playing.Work).Id))
            StopPlayer();
        // フォルダーの曲の一部だけなら、残りの曲を並べ直す（DeleteContentFilesAsync）
        if (Contents is { } contents && (AlbumOf(contents.Work.Work) is { } album ? album.Tracks.All(t => ids.Contains(t.Id)) || !IsSheetExpanded && album.Tracks.Any(t => ids.Contains(t.Id)) : ids.Contains(contents.Work.Work.Id)))
        {
            LeaveContents();
            Contents = null;
        }
    }
}
