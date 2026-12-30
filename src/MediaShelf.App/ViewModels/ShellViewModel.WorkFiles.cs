using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>選んだ作品のファイルの操作（開く・場所・コピー・名前の変更・削除）。</summary>
public sealed partial class ShellViewModel
{
    /// <summary>
    /// 開く: マンガ・画像はアプリ内のビューア（P2-1）、動画はアプリ内のプレイヤー（P2-3）、
    /// 音声は中身のメニュー（まだ再生しない。2026-10-29 ユーザー希望）、ゲームは起動（P2-4）、それ以外は既定のアプリ。
    /// v0.56.0: 新しい形式（rar・epub・psd など）は既定のアプリ、HTML5 ゲームは既定のブラウザ（D14）。
    /// </summary>
    [RelayCommand]
    private async Task OpenAsync(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out _))
            return;
        _galleryActive = false; // 2026-11-22: ギャラリーと並べているとき、開いたらキーは右のビューアに効かせる
        EnterTreeFolderOf(row); // 2026-11-22: フォルダーの階層で今のフォルダーにない作品なら、そのフォルダーに入る（ビューアの一覧もそのフォルダー）
        // ゲームは確認の画面・展開（「裏の作業」）があるので出さない
        using var loading = row.Work.Kind == MediaKind.Game ? null : BeginLoading($"「{row.Title}」を開いています…");
        if (CanOpenInApp(row.Work) || await IsVideoPostWithPicturesAsync(row))
            await OpenViewerAsync(row);
        else if (CanPlay(row.Work) && HasContents(row.Work))
            await ShowContentsAsync(row);
        else if (CanPlay(row.Work))
            await OpenPlayerAsync(row);
        else if (row.Work.Reason == MediaShelf.Scanning.WorkDetector.HtmlGameReason)
            OpenInBrowser(row); // HTML5 ゲーム（v0.56.0）は index.html を既定のブラウザで開く
        else if (row.Work.Kind == MediaKind.Game && _games is not null)
            await LaunchGameAsync(row);
        else
            OpenExternal(row);
    }

    /// <summary>右クリックの「既定のアプリで開く」（関連付けられたアプリ。実行ファイルは開かない）。</summary>
    [RelayCommand]
    private void OpenExternal(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out var path))
            return;
        var title = row.Title;
        OpenInBackground(() => _opener.Open(path), result => result switch // 2026-11-20 フリーズ対策 #3: 確かめと起動は裏で
        {
            OpenResult.Opened => $"「{title}」を開きました",
            OpenResult.NotFound => $"「{title}」が見つかりません。再走査してください",
            OpenResult.Blocked => "実行ファイルは「既定のアプリで開く」では開きません（ゲームは「起動」で起動します）",
            OpenResult.SelfAssociated => SelfAssociatedText(title, null), // 既定のアプリが MediaShelf 自身（2026-11-28）
            _ => $"「{title}」を開けませんでした",
        });
    }

    /// <summary>右クリックの「ブラウザで開く」: ブラウザで開く形式の作品の HTML を既定のブラウザで開く（ユーザーが選んだときだけ）。</summary>
    [RelayCommand]
    private void OpenInBrowser(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out _))
            return;
        // 2026-11-20 フリーズ対策 #3: HTML を探す（DB を読む）のと、確かめて起動するのは裏で
        var (title, work, roots) = (row.Title, row.Work, _roots);
        OpenInBackground(() => _library.BrowserPageOf(work, roots) is { } page ? _opener.Open(page) : OpenResult.NotFound, result => result switch
        {
            OpenResult.Opened => $"「{title}」をブラウザで開きました",
            OpenResult.NotFound => $"「{title}」の HTML が見つかりません。再走査してください",
            _ => $"「{title}」をブラウザで開けませんでした",
        });
    }

    /// <summary>右クリックの「ファイルの場所を開く」。フォルダー画面の新しいタブで、作品を選んだ状態にする（ファイルは開かない）。</summary>
    [RelayCommand]
    private void Reveal(WorkRow? row)
    {
        if (!TryResolvePath(ref row, out var path))
            return;
        var title = row.Title;
        ShowPlaceOf(path, title);
    }

    [RelayCommand]
    private void CopyPath(WorkRow? row)
    {
        if (TryResolvePath(ref row, out var path))
            Copy(path, "パス");
    }

    [RelayCommand]
    private void CopyTitle(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is not null)
            Copy(row.Title, "タイトル");
    }

    /// <summary>
    /// 右クリックの「名前の変更」（F2）。ファイル作品は拡張子を変えず、付属ファイルも合わせて変える。
    /// 入力のたびに計画を作って検証・プレビューし、決定後に計画を作りなおして実行する（§5.11）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditFiles))]
    private async Task RenameAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is not null && IsBesideViewer)
        {
            // 2026-11-22: ギャラリーと並べた左のギャラリーから。見ている作品なら、ビューアの帯と同じくファイルを放してから変えて開き直す
            await RenameViewedAsync(row);
            RebindViewedRows();
            return;
        }
        if (row is not null && AskRename(row) is { } name)
            await ApplyRenameAsync(row, name);
    }

    /// <summary>新しい名前を聞く（保管フォルダーの作品は聞かない。キャンセルは null）。</summary>
    private string? AskRename(WorkRow row)
    {
        if (row.Work.IsKept)
        {
            StatusText = $"「{row.Title}」は保管フォルダーの作品なので、名前を変更しません";
            return null;
        }
        var work = row.Work;
        var roots = _roots;
        // フォルダーとファイルの束（v0.44.0）は拡張子なし。束は番号の前の名前を変え、番号と拡張子はそのまま
        var isFile = work.Unit == WorkUnit.File;
        var current = isFile ? Path.GetFileNameWithoutExtension(work.SourcePath) : Path.GetFileName(work.SourcePath);
        return _dialogs.PromptRename($"「{row.Title}」の名前を変更", current, isFile ? Path.GetExtension(work.SourcePath) : null,
            input =>
            {
                if (input == current)
                    return new RenamePreview("", []);
                var preview = _library.PlanRename(work, roots, input);
                return new RenamePreview(preview.Error,
                    preview.Moves.Select(m => $"{Path.GetFileName(m.From)}  →  {Path.GetFileName(m.To)}").ToList());
            });
    }

    /// <summary>名前を変える。afterReload は一覧を読み直した直後に呼ぶ（ビューアを開き直す）。</summary>
    private async Task ApplyRenameAsync(WorkRow row, string name, Func<Task>? afterReload = null)
    {
        var work = row.Work;
        var roots = _roots;
        var error = await Task.Run(() =>
        {
            var plan = _library.PlanRename(work, roots, name);
            return plan.IsValid ? _library.Rename(work, plan) : plan.Error;
        });
        StatusText = error ?? $"名前を「{name}」に変更しました";
        await MergeWorksAsync([work.Id]); // 2026-11-17: その作品だけを読み直す（前はライブラリ全体を読み直していた）
        SelectedWork = Works.FirstOrDefault(w => w.Work.Id == work.Id);
        if (afterReload is not null)
            await afterReload();
    }

    /// <summary>
    /// 右クリックの「削除」（Delete）。ごみ箱へ移す（完全削除はしない。§5.13）。確認なしですぐ一覧から外し、Ctrl+Z で戻せる（ShellViewModel.QuickDelete）。
    /// 複数選択中は選んだ作品をまとめて移す。保管フォルダーの作品と、計画を作れない作品（見つからない等）は除き、状態欄に理由を出す。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDelete), AllowConcurrentExecutions = true)]
    private async Task DeleteAsync(WorkRow? row)
    {
        if (IsBesideViewer)
        {
            await ChangeBesideViewerAsync(TargetsOf(row), PrepareDeleteAsync); // 2026-11-22: ギャラリーと並べた左のギャラリーから
            return;
        }
        await DeleteFromListAsync(TargetsOf(row));
    }

    private Task<PreparedChange?> PrepareDeleteAsync(IReadOnlyList<WorkRow> targets) => PrepareDeleteAsync(targets, takenOut: false);

    /// <summary>
    /// 削除の計画を作る（消せる作品がないときは null）。ファイルを変えるのは Run。
    /// takenOut は、もう今の一覧から外した（<see cref="DeleteFromListAsync"/>。一覧に戻す・タグを数え直すのは、そちらでする）。
    /// </summary>
    private async Task<PreparedChange?> PrepareDeleteAsync(IReadOnlyList<WorkRow> targets, bool takenOut)
    {
        if (targets.Count == 0)
            return null;
        var single = targets.Count == 1 ? targets[0] : null;
        // ライブラリの外のファイル（フォルダー画面のファイル・エクスプローラーから開いたファイル）は、ファイルとしてごみ箱へ移す（保管の決まりは作品だけ）
        var files = targets.Where(t => IsLoose(t.Work)).ToList();
        var candidates = targets.Where(t => !IsLoose(t.Work) && !t.Work.IsKept).ToList();
        if (candidates.Count == 0 && files.Count == 0)
        {
            StatusText = single is not null
                ? $"「{single.Title}」は保管フォルダーの作品なので、削除しません"
                : "選んだ作品はすべて保管フォルダーの作品なので、削除しません";
            return null;
        }
        var roots = _roots;
        var (plans, lostFiles) = await Task.Run(() => (
            candidates.Select(r => (Row: r, Plan: _library.PlanDelete(r.Work, roots))).ToList(),
            files.Where(f => !File.Exists(f.Work.SourcePath) && !Directory.Exists(f.Work.SourcePath)).ToHashSet()));
        var ready = plans.Where(p => p.Plan.IsValid).ToList();
        var readyFiles = files.Where(f => !lostFiles.Contains(f)).ToList();
        var skipped = plans.Where(p => !p.Plan.IsValid).Select(p => (p.Row, p.Plan.Error))
            .Concat(lostFiles.Select(f => (Row: f, Error: (string?)"見つかりません")))
            .ToList();
        if (ready.Count == 0 && readyFiles.Count == 0)
        {
            StatusText = single is not null
                ? $"「{single.Title}」は削除できません: {skipped[0].Error}"
                : $"削除できる作品がありません（「{skipped[0].Row.Title}」: {skipped[0].Error}）";
            return null;
        }

        // v0.79.0（2026-11-06 ユーザー決定「即時反映」）: 受信箱ではごみ箱へ確認なしで移していた。
        // 2026-11-20 ユーザー指摘「ビュワーでの削除にダイアログが挟まる」「整理画面と同じような操作感にしてほしい」: どの画面でも確認なしで移し、
        // Ctrl+Z（状態欄の「元に戻す」）でごみ箱から戻せるようにした。移さなかった作品（保管・見つからない など）は状態欄に出す
        var notes = "";
        var keptCount = targets.Count - files.Count - candidates.Count;
        if (single is null && keptCount > 0)
            notes += $"。保管フォルダーの {keptCount:N0} 件は移しません";
        if (single is null && skipped.Count > 0)
            notes += $"。{skipped.Count:N0} 件は移せません（「{skipped[0].Row.Title}」: {skipped[0].Error}）";
        // ビューアの左の一覧を絞っていれば、消す前の並びを覚える（Ctrl+Z で戻したら元の位置に出す。次の作品を開くと絞った一覧から外れるので、ここで覚える）
        var viewerBefore = (_viewerList, _viewerListLabel);

        return new PreparedChange([.. ready.Select(p => p.Row), .. readyFiles], async () =>
        {
            var since = DateTime.UtcNow;
            LetGoOf(ready.Select(p => p.Row)); // 流している音声のファイルは、放してから移す
            var (results, fileResults) = await Task.Run(() => (
                ready.Select(p => (p.Row, p.Plan, Error: _library.Recycle(p.Row.Work, p.Plan))).ToList(),
                readyFiles.Select(f => (Row: f, Error: _library.RecycleLoose(f.Work.SourcePath))).ToList()));
            var recycled = results.Where(r => r.Error is null).ToList();
            var recycledFiles = fileResults.Where(r => r.Error is null).Select(r => r.Row).ToList();
            var failed = results.Where(r => r.Error is not null).Select(r => (r.Row, r.Error)).Concat(fileResults.Where(r => r.Error is not null)).ToList();
            var removed = recycled.Select(r => r.Row).Concat(recycledFiles).ToList();
            var unit = recycled.Count == 0 ? "個の項目" : "件";
            var label = single is not null ? $"「{UndoName(single.Title)}」をごみ箱へ移した" : $"{removed.Count:N0} {unit}をごみ箱へ移した";
            RememberRecycled([.. recycled.Select(r => (r.Row.Work, r.Plan))], [.. recycledFiles.Select(f => f.Work.SourcePath)], since, label, viewerBefore);
            var undo = removed.Count > 0 ? "（Ctrl+Z で元に戻せます）" : "";
            StatusText = single is not null
                ? failed.FirstOrDefault().Error ?? $"「{UndoName(single.Title)}」をごみ箱へ移しました{undo}"
                : failed.Count == 0
                    ? $"{removed.Count:N0} {unit}をごみ箱へ移しました{undo}{notes}"
                    : $"{removed.Count:N0} {unit}をごみ箱へ移しました{undo}。{failed.Count:N0} 件は移せませんでした（「{failed[0].Row.Title}」: {failed[0].Error}）{notes}";
            if (SelectedWork is { } selected && removed.Contains(selected))
                SelectedWork = null;
            // フォルダー画面: 消したファイルをすぐ一覧から外す（ディスクを読み直すまで残っていた。2026-11-20 ユーザー指摘「削除したのにギャラリーで残留したまま」）
            ForgetDiskPaths([.. recycled.SelectMany(r => r.Plan.Paths.Select(p => Path.Combine(r.Plan.RootPath, p))), .. recycledFiles.Select(f => f.Work.SourcePath)]);
            await NoteLooseChangesAsync(recycledFiles.Select(f => f.Work.SourcePath));
            if (takenOut)
            {
                if (recycledFiles.Count > 0)
                    ApplyFilter();
                return;
            }
            if (results.Any(r => r.Error is not null))
                await ReloadAsync();
            else if (recycled.Count > 0)
                await RemoveWorksAsync(recycled.Select(r => r.Row.Work.Id).ToHashSet());
            else
                ApplyFilter();
            await NoteStoppedAuthorsAsync();
        });
    }

    /// <summary>名前の変更: 走査中・保管フォルダーの作品・複数選択中は使えない（右クリックの項目を淡色にする）。</summary>
    private bool CanEditFiles(WorkRow? row) => !IsScanning && (row ?? SelectedWork)?.Work.IsKept != true && TargetsOf(row).Count <= 1;

    /// <summary>削除: 対象（複数選択中は選んだ作品）に保管フォルダー以外の作品が 1 件でもあれば使える（走査中は、一覧から外しておき、走査が終わってから移す）。</summary>
    private bool CanDelete(WorkRow? row) => TargetsOf(row).Any(t => !t.Work.IsKept);

    private void Copy(string text, string what) =>
        StatusText = _clipboard.SetText(text) ? $"{what}をコピーしました: {text}" : $"{what}をコピーできませんでした（クリップボードが使用中）";

    /// <summary>作品（null なら選択中の作品）の今のフルパス。ドライブが未接続なら状態欄に知らせて false。</summary>
    private bool TryResolvePath([NotNullWhen(true)] ref WorkRow? row, [NotNullWhen(true)] out string? path)
    {
        row ??= SelectedWork;
        path = row is null ? null : LibraryService.ResolveWorkPath(row.Work, _roots);
        if (row is not null && path is null)
            StatusText = $"「{row.Title}」のドライブが接続されていません";
        return path is not null;
    }
}
