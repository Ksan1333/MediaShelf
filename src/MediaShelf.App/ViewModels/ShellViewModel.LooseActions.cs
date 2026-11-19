using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

// ライブラリの外のファイル（エクスプローラーから開いたもの）の右クリック（v1.14.0。2026-11-11 ユーザー希望
// 「エクスプローラーから直接開いた時でも右クリックでエクスプローラーと同じ操作はできるようにしたい。（パスコピー削除名前変更など）」）。
// DB にない作品なので、タグ・お気に入り・入れる先などは出さず、ファイルそのものの操作（エクスプローラーと同じもの）だけを行う。
// 相手は下の帯と同じく、左の一覧で選んだ画像、なければ見ている画像・ファイル。
public sealed partial class ShellViewModel
{
    /// <summary>見ている作品がライブラリの外のファイルか（右クリックはファイルの操作のメニューを出す）。</summary>
    public bool IsLooseAction => ActionWork is { } work && IsLoose(work.Work);

    /// <summary>ライブラリの外のファイルの操作の相手（選んだ画像があればそれ、なければ見ているファイル）。</summary>
    public IReadOnlyList<WorkRow> LooseTargets =>
        _picked.Count > 0 ? ViewerDisplayOrder().Where(r => _picked.Contains(r.Work.Id) && IsLoose(r.Work)).ToList()
        : ActionWork is { } viewed && IsLoose(viewed.Work) ? [viewed] : [];

    public bool IsLooseSingle => LooseTargets.Count == 1;

    /// <summary>右クリックの先頭に出す相手（ファイル名、2 件以上なら件数）。</summary>
    public string LooseTargetText => LooseTargets switch
    {
        [var single] => Path.GetFileName(single.Work.SourcePath),
        var targets => $"{targets.Count:N0} 個の項目を選択中",
    };

    private void NotifyLooseTargets()
    {
        OnPropertyChanged(nameof(IsLooseAction));
        OnPropertyChanged(nameof(LooseTargets));
        OnPropertyChanged(nameof(IsLooseSingle));
        OnPropertyChanged(nameof(LooseTargetText));
    }

    /// <summary>
    /// ライブラリの外のファイルの操作。action は open-with / reveal / copy-path / copy-name / rename / delete / permanent / properties。
    /// それ以外（タグなど DB の操作）は何もしない。
    /// </summary>
    private async Task LooseActionAsync(string action, IReadOnlyList<WorkRow> targets)
    {
        var single = targets.Count == 1 ? targets[0] : null;
        switch (action)
        {
            case "copy-path":
                Copy(string.Join(Environment.NewLine, targets.Select(t => t.Work.SourcePath)), "パス");
                break;
            case "delete":
                // 2026-11-20: 確認なしでごみ箱へ移し（Ctrl+Z で戻せる）、見ているファイルなら先に次を開く（ShellViewModel.ViewedOrganize）
                await PrepareAndRunViewedChangeAsync(targets, PrepareDeleteAsync);
                await LeaveViewerOnlyIfNothingOpenAsync();
                break;
            case "permanent" when AllowPermanentDelete:
                await DeleteLooseAsync(targets, permanent: true);
                break;
            case "copy-name" when single is not null:
                Copy(Path.GetFileName(single.Work.SourcePath), "名前");
                break;
            case "rename" when single is not null:
                await RenameLooseAsync(single);
                break;
            case "reveal" when single is not null:
                StatusText = Said(_opener.Reveal(single.Work.SourcePath), single, "の場所を開きました", "の場所を開けませんでした");
                break;
            case "open-with" when single is not null:
                StatusText = Said(_opener.OpenWith(single.Work.SourcePath), single, "を開くアプリを選びます", "を開くアプリを選べませんでした");
                break;
            case "properties" when single is not null:
                StatusText = Said(_opener.ShowProperties(single.Work.SourcePath), single, "のプロパティを開きました", "のプロパティを開けませんでした");
                break;
        }
    }

    private static string Said(OpenResult result, WorkRow row, string done, string failed)
    {
        var name = Path.GetFileName(row.Work.SourcePath);
        return result switch
        {
            OpenResult.Opened => $"「{name}」{done}",
            OpenResult.NotFound => $"「{name}」が見つかりません",
            _ => $"「{name}」{failed}",
        };
    }

    /// <summary>画像を前後へ送るビューアで、ライブラリの外の画像を見ているか。</summary>
    private bool IsLooseImageList => Viewer is not null && _viewerWork is null && _viewerImages.Count > 0 && _viewerImages.All(r => IsLoose(r.Work));

    /// <summary>見ている画像（画像のビューアでなければ null）。</summary>
    private WorkRow? CurrentLooseImage =>
        IsLooseImageList && Viewer!.CurrentPage < _viewerImages.Count ? _viewerImages[Viewer.CurrentPage] : null;

    /// <summary>
    /// 完全に削除する（ごみ箱へ移すのは PrepareDeleteAsync。2026-11-20 から確認なし・取り消せる）。確認してから、見ている画像が消えるなら
    /// 先に次の画像へ移り（なければ閉じて）、それからファイルを消す。動画・ZIP・PDF などは閉じてから消す。
    /// 何も開いていなくなったら、ふつうの MediaShelf として動き始める。
    /// </summary>
    private async Task DeleteLooseAsync(IReadOnlyList<WorkRow> targets, bool permanent)
    {
        var paths = targets.Select(t => t.Work.SourcePath).ToList();
        var label = targets.Count == 1 ? $"「{Path.GetFileName(paths[0])}」" : $"{targets.Count:N0} 個の項目";
        var confirmed = permanent
            ? _dialogs.Confirm("完全に削除", $"{label}を完全に削除します。ごみ箱には入らず、元に戻せません。", paths, "完全に削除")
            : _dialogs.Confirm("ごみ箱へ移す", $"{label}をごみ箱へ移します。", paths, "ごみ箱へ");
        if (!confirmed)
            return;

        var ids = targets.Select(t => t.Work.Id).ToHashSet();
        var listLabel = _viewerListLabel;
        var images = IsLooseImageList ? _viewerImages.ToList() : null;
        if (images is not null)
        {
            var current = CurrentLooseImage;
            var remaining = images.Where(r => !ids.Contains(r.Work.Id)).ToList();
            if (remaining.Count == 0)
                CloseViewed();
            else if (current is not null && ids.Contains(current.Work.Id))
                OpenImages(NextRemaining(images, remaining, current), remaining, listLabel);
            else if (current is not null)
                OpenImages(current, remaining, listLabel);
        }
        else if (ActionWork is { } viewed && ids.Contains(viewed.Work.Id))
        {
            CloseViewed(); // 開いているファイルを放してから消す
        }
        _picked.ExceptWith(ids);

        var failed = await Task.Run(() => paths
            .Select(p => (Path: p, Error: permanent ? LibraryService.DeleteLoosePermanently(p) : _library.RecycleLoose(p)))
            .Where(r => r.Error is not null)
            .ToList());
        var done = paths.Count - failed.Count;
        var verb = permanent ? "完全に削除しました" : "ごみ箱へ移しました";
        StatusText = failed.Count == 0
            ? (targets.Count == 1 ? $"{label}を{verb}" : $"{done:N0} 個の項目を{verb}")
            : $"{done:N0} 個の項目を{verb}。{failed.Count:N0} 個は消せませんでした（「{Path.GetFileName(failed[0].Path)}」: {failed[0].Error}）";

        // 消せなかった画像は並びに戻す
        if (images is not null && failed.Count > 0)
        {
            var survivors = images.Where(r => File.Exists(r.Work.SourcePath)).ToList();
            var status = StatusText;
            if (survivors.Count > 0 && (CurrentLooseImage ?? survivors[0]) is { } keep)
                OpenImages(survivors.Find(r => r.Work.Id == keep.Work.Id) ?? survivors[0], survivors, listLabel);
            StatusText = status;
        }
        // フォルダー画面: 消したファイルをすぐ一覧から外す（2026-11-20）
        ForgetDiskPaths([.. paths.Where(p => failed.All(f => f.Path != p))]);
        if (IsFolderMode)
            ApplyFilter();
        SyncPickMarks();
        if (Viewer is null && !IsVideoOpen)
            await LeaveViewerOnlyAsync();
    }

    /// <summary>消える画像の次（なければ前）に残る画像。</summary>
    private static WorkRow NextRemaining(List<WorkRow> images, List<WorkRow> remaining, WorkRow current)
    {
        var at = images.FindIndex(r => r.Work.Id == current.Work.Id);
        return images.Skip(at + 1).FirstOrDefault(remaining.Contains)
            ?? images.Take(Math.Max(at, 0)).LastOrDefault(remaining.Contains)
            ?? remaining[0];
    }

    /// <summary>
    /// 名前の変更（F2）。ファイルは拡張子を変えない。見ているファイルなら放してから変えて、同じものを開き直す（画像は並びの中で差し替える）。
    /// </summary>
    private async Task RenameLooseAsync(WorkRow row)
    {
        var path = row.Work.SourcePath;
        var isFolder = Directory.Exists(path);
        if (!isFolder && !File.Exists(path))
        {
            StatusText = $"「{Path.GetFileName(path)}」が見つかりません";
            return;
        }
        var current = isFolder ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var name = _dialogs.PromptRename($"「{Path.GetFileName(path)}」の名前を変更", current, isFolder ? null : Path.GetExtension(path), input =>
        {
            var (error, target) = LibraryService.PlanLooseRename(path, input);
            return new RenamePreview(error, target is null ? [] : [$"{Path.GetFileName(path)}  →  {Path.GetFileName(target)}"]);
        });
        if (name is null)
            return;
        var (planError, newPath) = LibraryService.PlanLooseRename(path, name);
        if (newPath is null)
        {
            if (!string.IsNullOrEmpty(planError))
                StatusText = planError;
            return;
        }

        var renamed = LooseRow(newPath, isFolder, row.Work.Kind);
        var label = _viewerListLabel;
        var images = IsLooseImageList ? _viewerImages.ToList() : null;
        var viewedId = (images is not null ? CurrentLooseImage : ActionWork)?.Work.Id;
        var isViewed = viewedId == row.Work.Id;
        var wasVideo = IsVideoOpen;
        IsViewedHolding = isViewed;
        try
        {
            if (isViewed && images is null)
                CloseViewed(); // ZIP・PDF・動画は開いているファイルを放してから変える
            var error = await Task.Run(() => LibraryService.RenameLoose(path, newPath));
            var finalRow = error is null ? renamed : row;
            if (images is not null)
            {
                var rows = images.Select(r => r.Work.Id == row.Work.Id ? finalRow : r).ToList();
                var keep = rows.Find(r => r.Work.Id == (isViewed ? finalRow.Work.Id : viewedId)) ?? rows[0];
                var pages = Viewer?.DisplayedPages;
                OpenImages(keep, rows, label);
                if (pages is not null)
                    Viewer?.KeepShowing(pages);
            }
            else if (isViewed)
            {
                await OpenLooseAsync(finalRow.Work.SourcePath, Path.GetFileName(finalRow.Work.SourcePath));
            }
            StatusText = error is null
                ? $"名前を「{Path.GetFileName(newPath)}」に変更しました" + (wasVideo && isViewed ? "（はじめから再生します）" : "")
                : $"「{Path.GetFileName(path)}」の名前を変更できませんでした: {error}";
        }
        finally
        {
            IsViewedHolding = false;
        }
        if (Viewer is null && !IsVideoOpen)
            await LeaveViewerOnlyAsync();
    }
}
