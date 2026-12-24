using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// フォルダー画面で、ファイルを一覧のフォルダー（カード・リストの行・左のツリー）へドラッグして移す（2026-11-20 ユーザー指摘
// 「フォルダなのにファイルを一覧のフォルダに移動できない」。新着の整理で作品を左のツリーへドラッグして移すのと同じ操作）。
// ライブラリの 1 つのファイルの作品は作品として移す（タグ・お気に入り・続きの位置を保つ。登録したフォルダーの外へ出すときは一覧から外す）。
// ほかのファイルはそのまま移す。移す先に同じ名前のものがあれば移さない（上書きしない）。移したらすぐ一覧から外し、Ctrl+Z で元の場所へ戻せる。
public sealed partial class ShellViewModel
{
    /// <summary>フォルダー画面で、一覧のファイルをドラッグして移せるか（ドライブの一覧では移さない）。</summary>
    public bool CanDragDiskFiles => IsFolderMode && _location.RootId is not null;

    /// <summary>ドラッグで移すファイル（選んだファイルの 1 つをつかんだら、選んだファイルすべて）。</summary>
    public IReadOnlyList<WorkRow> DiskDragTargets(WorkRow row) => DiskTargets(row);

    /// <summary>rows（フォルダー画面のファイル）を folder へ落とせるか。ファイルのあるフォルダーそのものと、移している途中は落とせない。</summary>
    public bool CanDropDiskFiles(IReadOnlyList<WorkRow> rows, string? folder)
    {
        if (folder is null || rows.Count == 0 || !IsFolderMode || IsExecuting)
            return false;
        var target = Path.TrimEndingDirectorySeparator(folder);
        return rows.All(r => IsLoose(r.Work) && r.Work.Unit == WorkUnit.File
            && !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(r.Work.SourcePath) ?? ""), target, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 1 つのファイルを移した結果（戻すときに使う）。Work はライブラリの作品で、Relocated なら登録したフォルダーの中で作品として移した
    /// （そうでなければ登録したフォルダーの外へ出した）。To は移した先（移せなければ null）。Note は移せたが気をつけること。
    /// </summary>
    private sealed record DiskMove(WorkRow Row, WorkSummary? Work, string From, string? To, string? Error, bool Relocated, string? Note = null);

    /// <summary>フォルダー画面のファイルを folder へ移す（一覧のフォルダー・左のツリーへドラッグして落とした）。</summary>
    public async Task DropDiskFilesAsync(IReadOnlyList<WorkRow> rows, string folder)
    {
        if (!CanDropDiskFiles(rows, folder))
            return;
        if (IsBesideViewer)
        {
            // 2026-11-22: ギャラリーと並べた左のギャラリーから。見ているファイルなら、ビューアの帯と同じく先に次の作品を開いてから移す（開いているファイルを放す）
            await ChangeViewedAsync([.. rows.Select(r => LibraryRowOf(r) ?? r)], _ => MoveDiskFilesAsync(rows, folder));
            RebindViewedRows();
            return;
        }
        await MoveDiskFilesAsync(rows, folder);
    }

    private async Task MoveDiskFilesAsync(IReadOnlyList<WorkRow> rows, string folder)
    {
        var roots = _roots;
        var busy = BusyWorkIds();
        var into = LibraryLocationOf(folder);
        var items = rows.Select(r => (Row: r, Work: LibraryRowOf(r)?.Work)).ToList();
        var next = FirstIndexOf(rows.Select(r => r.Work.Id).ToHashSet());
        var name = DiskName(folder);
        List<DiskMove> results;
        IsExecuting = true;
        try
        {
            using var loading = BeginLoading(rows.Count == 1 ? $"「{rows[0].Title}」を「{name}」へ移しています…" : $"{rows.Count:N0} 個の項目を「{name}」へ移しています…");
            results = await Task.Run(() => items.Select(i => MoveDiskFile(i.Row, i.Work, folder, into, roots, busy)).ToList());
        }
        finally
        {
            IsExecuting = false;
        }

        var moved = results.Where(r => r.To is not null).ToList();
        var failed = results.Where(r => r.To is null).ToList();
        // 移したファイルはすぐ一覧から外し、同じ位置の項目を選ぶ（新着の整理と同じ）
        ForgetDiskPaths([.. moved.Select(m => m.From)]);
        if (moved.Any(m => m.Relocated))
            await RereadFolderAsync(); // 作品といっしょに移った付属のファイル（字幕など）も一覧から外す
        else
            ApplyFilter();
        if (moved.Where(m => m.Work is not null).Select(m => m.Work!.Id).ToList() is { Count: > 0 } ids)
            await MergeWorksAsync(ids); // 作品の場所を新しくする（登録したフォルダーの外へ出した作品は一覧から外れる）
        SelectNextAfterRemoval(next);
        if (moved.Count > 0)
            RememberDiskMoves(moved, name);
        await NoteDiskMovesAsync(moved, back: false);

        var undo = moved.Count > 0 ? "（Ctrl+Z で元に戻せます）" : "";
        var text = moved.Count switch
        {
            0 => "",
            1 => $"「{UndoName(moved[0].Row.Title)}」を「{UndoName(name)}」へ移しました{undo}",
            _ => $"{moved.Count:N0} 個の項目を「{UndoName(name)}」へ移しました{undo}",
        };
        if (failed.Count > 0)
        {
            text += (text.Length > 0 ? "。" : "") + (failed.Count == 1 && moved.Count == 0
                ? $"「{failed[0].Row.Title}」を移せませんでした: {failed[0].Error}"
                : $"{failed.Count:N0} 個は移せませんでした（「{failed[0].Row.Title}」: {failed[0].Error}）");
        }
        if (moved.Select(m => m.Note ?? m.Error).OfType<string>().FirstOrDefault() is { } note)
            text += $"。注意: {note}";
        StatusText = text;
    }

    /// <summary>1 つのファイルを移す（裏のスレッドで動く）。</summary>
    private DiskMove MoveDiskFile(WorkRow row, WorkSummary? work, string folder, FolderLocation? into, IReadOnlyList<RootStatus> roots, IReadOnlySet<string> busy)
    {
        var from = row.Work.SourcePath;
        if (work is not null && into is { RootId: { } rootId, Path: var relative })
        {
            // 登録したフォルダーの中: 作品として移す（ジャーナルに残し、DB の場所を付け替える。保管フォルダーの作品・ゲームは移さない）
            var result = _library.MoveWorkTo(work, rootId, relative, roots, busy.Contains(work.Id));
            return new DiskMove(row, work, from, result.Succeeded ? Path.Combine(folder, Path.GetFileName(from)) : null, result.Error, Relocated: true, result.Leftover);
        }
        if (work is not null)
        {
            var (error, target) = _library.MoveOutOfLibrary(work, from, folder);
            return new DiskMove(row, work, from, target, error, Relocated: false);
        }
        var (looseError, looseTarget) = _library.MoveOutside(from, folder);
        return new DiskMove(row, null, from, looseTarget, looseError, Relocated: false);
    }

    /// <summary>ドラッグで移したファイルを覚える（Ctrl+Z で元の場所へ戻す。作品は作品として戻す）。</summary>
    private void RememberDiskMoves(IReadOnlyList<DiskMove> moved, string folderName)
    {
        var first = UndoName(Path.GetFileName(moved[0].From));
        folderName = UndoName(folderName);
        var label = moved.Count == 1 ? $"「{first}」を「{folderName}」へ移した" : $"{moved.Count:N0} 個の項目を「{folderName}」へ移した";
        var undone = moved.Count == 1 ? $"「{first}」を元の場所へ戻しました" : $"{moved.Count:N0} 個の項目を元の場所へ戻しました";
        var ids = moved.Where(m => m.Work is not null).Select(m => m.Work!.Id).ToHashSet();
        PushUndo(new UndoStep(label, undone, async () =>
        {
            var roots = _roots;
            var errors = await Task.Run(() =>
            {
                var current = ids.Count == 0 ? new Dictionary<string, WorkSummary>() : _library.ListWorks(ids).ToDictionary(w => w.Id);
                return moved.Select(m => MoveDiskFileBack(m, current, roots)).ToList();
            });
            if (ids.Count > 0)
                await MergeWorksAsync(ids);
            await AfterFilesReturnedAsync();
            await NoteDiskMovesAsync(moved, back: true);
            return errors.FirstOrDefault(e => e is not null);
        }, Works: ids));
    }

    /// <summary>移した（戻した）あと、作品でないファイルが入った先と、作品のフォルダーの中が変わった所を走査する。</summary>
    private async Task NoteDiskMovesAsync(IReadOnlyList<DiskMove> moved, bool back)
    {
        await NoteLooseChangesAsync(moved.Where(m => m.Work is null).Select(m => back ? m.From : m.To!), mayBeNew: true);
        await NoteLooseChangesAsync(moved.SelectMany(m => new[] { m.From, m.To! }));
    }

    /// <summary>移したファイルを元の場所へ戻す（裏のスレッドで動く）。失敗したら理由を返す。</summary>
    private string? MoveDiskFileBack(DiskMove move, IReadOnlyDictionary<string, WorkSummary> current, IReadOnlyList<RootStatus> roots)
    {
        if (move.To is not { } to)
            return null;
        if (move.Work is { } work && move.Relocated)
        {
            if (!current.TryGetValue(work.Id, out var now)) // 作品のフォルダーの中へ移したあとの走査で、その作品の中身になった: ファイルとして戻す
                return _library.MoveOutside(to, Path.GetDirectoryName(move.From)!).Error;
            return _library.MoveWorkTo(now, work.RootId, Path.GetDirectoryName(work.SourcePath) ?? "", roots).Error;
        }
        if (move.Work is { } outside)
            return _library.MoveBackIntoLibrary(outside, to, move.From);
        return _library.MoveOutside(to, Path.GetDirectoryName(move.From)!).Error;
    }
}
