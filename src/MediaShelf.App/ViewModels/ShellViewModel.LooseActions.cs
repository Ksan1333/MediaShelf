using System.IO;
using MediaShelf.App.Services;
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
    /// ライブラリの外のファイルの操作。action は open-with / reveal（フォルダー画面で開く）/ explorer（エクスプローラーで表示）/ copy-path / copy-name / rename / delete / properties。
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
            case "collect":
                await AddToCollectionAsync(targets);
                break;
            case "copy-name" when single is not null:
                Copy(Path.GetFileName(single.Work.SourcePath), "名前");
                break;
            case "rename" when single is not null:
                await RenameLooseAsync(single);
                break;
            case "edit" when single is not null:
                await EditContentAsync(single);
                break;
            case "reveal" when single is not null:
                ShowPlaceOf(single.Work.SourcePath);
                break;
            case "explorer" when single is not null:
                // 2026-11-20 フリーズ対策 #3: 確かめと起動は裏で
                OpenInBackground(() => _opener.Reveal(single.Work.SourcePath), result => Said(result, single, "の場所を開きました", "の場所を開けませんでした"));
                break;
            case "open-with" when single is not null:
                OpenInBackground(() => _opener.OpenWith(single.Work.SourcePath), result => Said(result, single, "を開くアプリを選びます", "を開くアプリを選べませんでした"));
                break;
            case "properties" when single is not null:
                await ShowPropertiesOfAsync(single.Work.SourcePath);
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
    /// 名前の変更（F2）。ファイルは拡張子を変えない。見ているファイルなら放してから変えて、同じものを開き直す（画像は並びの中で差し替える）。
    /// </summary>
    private async Task RenameLooseAsync(WorkRow row)
    {
        var path = row.Work.SourcePath;
        var (isFolder, exists) = await _drives.QueryAsync(() => Directory.Exists(path) ? (true, true) : (false, File.Exists(path)));
        if (!exists)
        {
            StatusText = $"「{Path.GetFileName(path)}」が見つかりません";
            return;
        }
        var taken = await NamesInAsync(Path.GetDirectoryName(path) ?? "");
        var current = isFolder ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var name = _dialogs.PromptRename($"「{Path.GetFileName(path)}」の名前を変更", current, isFolder ? null : Path.GetExtension(path), input =>
        {
            var (error, target) = LibraryService.PlanLooseRename(path, input, isFolder, p => taken.Contains(Path.GetFileName(p)));
            return new RenamePreview(error, target is null ? [] : [$"{Path.GetFileName(path)}  →  {Path.GetFileName(target)}"]);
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
            var (error, finalRow) = await Task.Run(() => _library.RenameOutside(path, newPath) is { } failed
                ? (failed, row)
                : ((string?)null, LooseRow(newPath, isFolder, row.Work.Kind)));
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
                await OpenLooseAsync(finalRow.Work.SourcePath);
            }
            if (error is null)
                await NoteLooseChangesAsync([newPath], mayBeNew: true);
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
