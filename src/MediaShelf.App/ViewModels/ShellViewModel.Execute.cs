using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>バックアップの画面の「中断した操作」の 1 行。</summary>
public sealed class InterruptedRow(InterruptedOperation operation)
{
    public InterruptedOperation Operation { get; } = operation;

    public string Summary => Operation.Summary;

    public string Advice => Operation.Advice;

    public bool CanCleanUp => Operation.CanCleanUp;
}

// P4-1: 作品の移動（§5.11 ③〜⑥）と、中断した操作の復旧。v0.79.0 から受信箱の「入れる先」で確認なしですぐ移す（移動の計画はやめた）。
// 同じドライブは名前の付け替え、別のドライブはコピー → サイズと SHA-256 の照合 → 確定 → 元を消す（照合が済むまで元は消さない）。
// 再生中・表示中の作品は延期する（ほかのプロセスは終了させない）。
public sealed partial class ShellViewModel
{
    /// <summary>移している間 true（続けて押しても重ねて動かさない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotExecuting))]
    public partial bool IsExecuting { get; private set; }

    public bool IsNotExecuting => !IsExecuting;

    /// <summary>バックアップの画面: 途中で止まったファイル操作。</summary>
    public ObservableCollection<InterruptedRow> Interrupted { get; } = [];

    public bool HasInterrupted => Interrupted.Count > 0;

    /// <summary>2 件以上あるときに「すべて片付ける」を出す（2026-11-23 ユーザー指摘「途中で止まった操作が 1 件ずつしか出ないのが気になる」）。</summary>
    public bool HasManyInterrupted => Interrupted.Count > 1;

    /// <summary>再生中・表示中の作品（移動を延期する）。</summary>
    private HashSet<string> BusyWorkIds() =>
        new[] { _playerWork?.Work.Id, _viewerWork?.Work.Id }.OfType<string>().ToHashSet();

    /// <summary>
    /// 作品を順に入れる先へ移し、結果を状態欄に出してから一覧を読み直す。skipped は移さなかった（保管・ゲーム）件数。
    /// 1 件でも移せたら、最近使った先に覚える。「しまう」なら、入れる先は作品ごとに決める。viewerBefore は移す前のビューアの左の一覧（絞っていたとき）。
    /// pending は、もう一覧から外した操作（<see cref="MoveAtOnceAsync"/>。一覧を直すのは、そちらでする）。
    /// </summary>
    private async Task<string> RunMovesAsync(IReadOnlyList<WorkSummary> works, MoveDestination destination, int nextIndex, int skipped,
        Func<Task>? afterReload = null, (IReadOnlyList<WorkRow>? List, string Label) viewerBefore = default, PendingChange? pending = null)
    {
        IsExecuting = true;
        var roots = _roots;
        var busy = BusyWorkIds();
        var shelving = destination.Kind == DestinationKind.Shelf;
        var places = works.Select(w => shelving ? ShelfPlaceOf(w) : destination).ToList();
        var authorFolders = new Dictionary<(string, string, string), string>(); // 入れる先と作者のキー → 入れる先の中の作者のフォルダーの名前
        IReadOnlyDictionary<string, SavedOrigin> origins = new Dictionary<string, SavedOrigin>(); // 作品の ID → 保存したページ（移すと、保存の記録の場所と合わなくなるので先に引く）
        var registered = new Dictionary<string, string>(_registeredAuthors, StringComparer.OrdinalIgnoreCase); // 裏で使う分
        // 進み具合の報告はあとから届くことがあるので、終わったあとの報告は捨てる（結果の文を上書きしない）
        var finished = false;
        var status = new ThrottledProgress<string>(text => { if (!Volatile.Read(ref finished)) StatusText = text; });
        var results = new List<(WorkSummary Work, MoveResult Result, MoveDestination? To, string? AuthorFolder)>();
        var stayed = new List<WorkSummary>(); // しまうとき、もう自分の場所にあった作品（集めるで保存した音声など）
        try
        {
            await Task.Run(() =>
            {
                origins = SavedOriginsOf([.. works.Where(w => w.IsInInbox)], roots);
                for (var i = 0; i < works.Count; i++)
                {
                    var (work, to) = (works[i], places[i]);
                    if (shelving && work.Policy.Handling != FolderHandling.Inbox)
                    {
                        stayed.Add(work);
                        continue;
                    }
                    var label = $"移動中 {i + 1:N0} / {works.Count:N0}: {work.Title}";
                    ((IProgress<string>)status).Report(label);
                    var bytes = new Progress<long>(done => ((IProgress<string>)status).Report($"{label}（{MoveExecutor.FormatBytes(done)}）"));
                    MoveResult result;
                    string? authorFolder = null;
                    try
                    {
                        // 2026-11-29 ユーザー希望「親フォルダに入れた場合のみ作者^フォルダごとうつしてほしい」・回答「メディアのフォルダーだけ」「投稿のフォルダーのまま」:
                        // メディアの対象フォルダーそのものへ移すときは、@tmp の作者の作品を「作者^名前」に入れる（InboxAuthorFolders）
                        var place = to is not null && IsMediaFolder(to.RootId, to.RelativePath) ? InboxAuthorFolders.PlaceOf(work) : null;
                        if (to is null)
                            result = new MoveResult("しまう先のメディアのフォルダーがありません（メディア別の「メディアを足す」で作れます）");
                        else if (shelving && !KeepsWorksByFolder(to) && (place is null ? !LibraryService.MovesContents(work, roots) : place is { Inside: "", IsWholeFolder: false }))
                        {
                            // しまう: 作者のフォルダーを作らずに、そのまま入れる。作者は作品に付けて残し、同じ名前のものがあれば番号を付ける。
                            // 投稿のフォルダーの中のファイルと、作者のフォルダーごと 1 つの作品と、フォルダーの階層で作品を決めているメディアは、作品の分かれ方が変わらないように、
                            // 今までどおり作者のフォルダーに入れる
                            result = _library.MoveWorkTo(work, to.RootId, to.RelativePath, roots, busy.Contains(work.Id), bytes, numbered: true);
                        }
                        else if (place is not null)
                        {
                            // メディアのフォルダーそのものへ: 「作者^名前」（同じ名前の作者のフォルダーがあればその中）に、投稿のフォルダーのまま入れる。
                            // 作者のフォルダーの中の場所（下のフォルダー）も保つ。作者のフォルダーごと 1 つの作品なら、その中身を「作者^名前」に入れる
                            var key = (to.RootId, to.RelativePath, AuthorFolders.Key(place.Name));
                            if (!authorFolders.TryGetValue(key, out authorFolder))
                                authorFolders[key] = authorFolder = InboxAuthorFolders.FolderNameIn(FullPathOf(to.RootId, to.RelativePath), place.Name);
                            result = place.IsWholeFolder
                                ? _library.MoveFolderContentsTo(work, to.RootId, to.RelativePath, roots, busy.Contains(work.Id), bytes, newFolder: authorFolder)
                                : _library.MoveWorkTo(work, to.RootId, Path.Combine(to.RelativePath, authorFolder, place.Inside), roots, busy.Contains(work.Id), bytes);
                        }
                        else
                        {
                            // 2026-11-22 ユーザー指摘「整理で移動したとき、フォルダごと移動してる節がある。中身のファイルだけを移動してほしい」・回答「新着の整理の移動だけ・本はそのまま」:
                            // 新着の整理のフォルダーの作品は、中身だけを入れる先へ移す（画像だけのフォルダー＝1 冊の本はフォルダーのまま）
                            result = LibraryService.MovesContents(work, roots)
                                ? _library.MoveFolderContentsTo(work, to.RootId, to.RelativePath, roots, busy.Contains(work.Id), bytes)
                                : _library.MoveWorkTo(work, to.RootId, to.RelativePath, roots, busy.Contains(work.Id), bytes);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 2026-11-20: 1 件が例外（記録のファイルに書けないなど）で終わっても、ほかの作品の結果は一覧に反映して、移せなかったことを出す
                        // （前は例外がそのまま抜けて、先に移せた作品も一覧では古い場所のままになり、何も知らせなかった）
                        result = new MoveResult($"移動できませんでした: {ex.Message}");
                    }
                    results.Add((work, result, to, result.Succeeded ? authorFolder : null));
                }
                KeepAuthorsOf([.. results.Where(r => r.Result is { Succeeded: true, ContentsMovedTo: null } && r.AuthorFolder is null && AuthorFolders.Find(r.To!.RelativePath) is null).Select(r => r.Work)], origins, registered);
                if (stayed.Count > 0)
                    _library.SetReviewed(stayed, _library.UtcNow(), roots);
            });
        }
        finally
        {
            IsExecuting = false;
            Volatile.Write(ref finished, true);
        }
        var moved = results.Where(r => r.Result.Succeeded).ToList();
        var failed = results.Where(r => !r.Result.Succeeded).ToList();
        var notes = results.Select(r => r.Result.Leftover).OfType<string>().ToList();
        // 作者のフォルダーに入れたときは、入れたフォルダーまで出す（すべて同じ作者のフォルダーのとき。2026-11-29）
        var oneAuthor = moved.Select(m => m.AuthorFolder).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is [{ } only] ? only : null;
        var folderText = moved.Select(m => m.To!.FolderText).Distinct(StringComparer.Ordinal).ToList() is [var one] ? one : null; // しまう先がいくつかに分かれたら null
        var where = folderText is null ? "それぞれのメディア" : oneAuthor is null ? $"「{folderText}」" : $"「{folderText}\\{oneAuthor}」";
        var done = shelving ? "にしまいました" : "へ移しました";
        var text = moved.Count switch
        {
            0 => "",
            1 => $"「{moved[0].Work.Title}」を{where}{done}",
            _ => $"{moved.Count:N0} 件を{where}{done}",
        };
        if (oneAuthor is null && moved.Count(m => m.AuthorFolder is not null) is > 0 and var intoAuthors)
            text += $"（{intoAuthors:N0} 件は作者のフォルダーに入れました）";
        if (stayed.Count > 0)
            text += (text.Length > 0 ? "。" : "") + (stayed.Count == 1 && moved.Count == 0
                ? $"「{stayed[0].Title}」は、もうメディアのフォルダーにあるので、そのまま確認済みにしました"
                : $"{stayed.Count:N0} 件は、もうメディアのフォルダーにあるので、そのまま確認済みにしました");
        if (failed.Count > 0)
        {
            text += (text.Length > 0 ? "。" : "") + (failed.Count == 1 && moved.Count == 0
                ? $"「{failed[0].Work.Title}」は移せませんでした: {failed[0].Result.Error}"
                : $"{failed.Count:N0} 件は移せませんでした（「{failed[0].Work.Title}」: {failed[0].Result.Error}）");
        }
        if (skipped > 0)
            text += $"。{skipped:N0} 件は移しません（保管フォルダーの作品・ゲーム）";
        if (notes.Count > 0)
            text += $"。注意: {notes[0]}";
        // 2026-12-01 ユーザー指摘「Ctrl+Z を押しても戻せなかった」: 入れる先へ移した作品も、ドラッグで移したときと同じく Ctrl+Z で元の場所へ戻せるようにする
        // （中身だけを移したフォルダーの作品は、作品がなくなるので戻さない）
        var undoable = moved.Where(m => m.Result.ContentsMovedTo is null).Select(m => m.Work).ToList();
        _library.EndRemoval([.. moved.Select(m => m.Work.Id), .. stayed.Select(w => w.Id)]); // 一覧から先に外していたもの: 新しい場所で出してよい
        if (undoable.Count + stayed.Count > 0)
        {
            text += "（Ctrl+Z で元に戻せます）";
            List<WorkSummary> all = [.. undoable, .. stayed];
            var what = all.Count == 1 ? $"「{UndoName(all[0].Title)}」" : $"{all.Count:N0} 件";
            Remember(new UndoStep(
                what + (!shelving ? $"を{UndoName(where)}へ移した" : undoable.Count > 0 ? "をしまった" : "を確認済みにした"),
                what + (undoable.Count > 0 ? "を元の場所へ戻しました" : "を新着の整理に戻しました"),
                async () =>
                {
                    var undoRoots = _roots;
                    var errors = await Task.Run(() =>
                    {
                        if (stayed.Count > 0)
                            _library.SetReviewed(stayed, null, undoRoots);
                        var current = _library.ListWorks([.. undoable.Select(w => w.Id)]).ToDictionary(w => w.Id);
                        return undoable.Select(w => current.TryGetValue(w.Id, out var now)
                            ? _library.MoveWorkTo(now, w.RootId, Path.GetDirectoryName(w.SourcePath) ?? "", undoRoots, name: Path.GetFileName(w.SourcePath)).Error
                            : $"「{w.Title}」が見つかりません").ToList();
                    });
                    return errors.FirstOrDefault(e => e is not null);
                })
                {
                    Shows = all,
                    ViewerBefore = pending?.ViewerBefore ?? viewerBefore,
                }, pending);
        }
        if (pending is not { Undone: true })
            StatusText = text;
        if (moved.Count > 0 && !shelving)
            RememberDestination(destination.RootId, destination.RelativePath);
        var contents = moved.Where(m => m.Result.ContentsMovedTo is not null).ToList();
        if (pending is null)
            await AfterMovesAsync(nextIndex, afterReload, [.. moved.Select(m => m.Work), .. stayed], failed.Count > 0);
        else
        {
            _rootCountsStale |= moved.Exists(m => m.Work.RootId != m.To!.RootId);
            ForgetDestinationFolders();
            await LoadInterruptedAsync();
        }
        MemosWritten = WriteMemosInTurnAsync([.. undoable.Concat(stayed).Select(w => w.Id)], origins);
        if (contents.Count > 0)
        {
            // 中身だけを移したフォルダーの作品はなくなった（DB から外した）。入れる先を走査して、移した中身を作品にする
            var folders = contents.GroupBy(m => m.To!.RootId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)Collapse(g.Select(m => m.Result.ContentsMovedTo!)), StringComparer.Ordinal);
            if (pending is null)
                await ScanAsWorksAsync();
            else
                pending.Then = ScanAsWorksAsync;

            async Task ScanAsWorksAsync()
            {
                await ScanDroppedAsync(folders, where);
                if (pending is null || pending.Order == _undoOrder)
                    StatusText = text; // 走査の知らせで、移した結果の文を上書きしない（あとからほかの操作をしていれば、そのまま）
            }
        }
        return text;
    }

    /// <summary>
    /// 入れる先がメディアの対象フォルダーそのもの（入れる先のいちばん上。中のフォルダーではない）か
    /// （2026-11-29 ユーザー「親フォルダに入れた場合のみ作者^フォルダごとうつしてほしい」の「親フォルダ」）。
    /// </summary>
    private bool IsMediaFolder(string rootId, string relativePath) =>
        _media.Any(m => m.Folders.Any(f => f.RootId == rootId
            && string.Equals(f.RelativePath.TrimEnd('\\'), relativePath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)));

    /// <summary>移したあと: 一覧を直して次を選ぶ → afterReload（ビューアを開き直す）。</summary>
    private async Task AfterMovesAsync(int nextIndex, Func<Task>? afterReload, IReadOnlyList<WorkSummary> moved, bool anyFailed)
    {
        await RefreshMovedWorksAsync(moved, anyFailed);
        SelectNextAfterRemoval(nextIndex);
        if (afterReload is not null)
            await afterReload();
        await LoadInterruptedAsync();
    }

    /// <summary>
    /// 移したあとの一覧の直し（v1.4.2。2026-11-07 ユーザー「移動時の動作がもっさりしてる」）: 移した作品だけを DB から読み直して差し替える。
    /// 前は全部を読み直して、すべての作品の行を作り直していた（カードを作り直してサムネイルも読み直すので、一覧がちらついて重かった）。
    /// 別の登録（ルート）へ移した作品があるときは、ルートの件数も変わるので、移した作品を入れ替えてから数え直す（2026-11-17 まで全部を読み直していた）。
    /// 移せなかった作品があるときは、今までどおり全部を読み直す。
    /// </summary>
    private async Task RefreshMovedWorksAsync(IReadOnlyList<WorkSummary> moved, bool anyFailed)
    {
        if (anyFailed)
        {
            await ReloadAsync(); // 移せなかった作品があるときは、念のため全部を読み直す（前と同じ）
            return;
        }
        if (moved.Count == 0)
            return;
        var ids = moved.Select(w => w.Id).ToHashSet();
        var (updated, locked) = await Task.Run(() => (_library.ListWorks(ids), _library.LockedWorks()));
        if (updated.Count != ids.Count || updated.Any(u => moved.First(m => m.Id == u.Id).RootId != u.RootId))
        {
            // 2026-11-17: 移した作品だけを入れ替え、ルートの件数は数え直す（前はライブラリ全体を読み直していた）
            await MergeWorksAsync(ids);
            ForgetDestinationFolders();
            return;
        }
        Interlocked.Increment(ref _worksVersion);
        // 2026-11-20 フリーズ対策 #2（見張りの記録で、新着の整理のビューアで移すたびに 0.5〜1 秒止まっていた）: 作品の一覧（15 万件）を 1 件ずつ見て
        // 差し替える・タブの件数（要確認は作品ごとにメディアの定義と照らす）を数え直す・今の画面の一覧を作り直す、をやめ、移した作品の分だけ直す
        var changes = Changes(_allWorks, updated, moved, locked);
        SetAllWorks(ReplaceInOrder(_allWorks, changes), changes);
        ForgetDestinationFolders();
        ApplyWorkChanges(changes); // 新着の整理から出た作品を外す（ほかの行・カードはそのまま）
        PublishLibrary(ids); // 2026-11-18: タブを分けた窓にも知らせる
    }

    private async Task LoadInterruptedAsync()
    {
        IReadOnlyList<InterruptedOperation> list;
        try
        {
            list = await Task.Run(_library.FindInterrupted);
        }
        catch (IOException)
        {
            return; // 2026-11-20: 記録をほかのプログラムが開いたままで読めないときは、前の一覧のままにする（移した結果の反映を止めない）
        }
        FillInterrupted(list);
    }

    /// <summary>同期で読む（画面書き出し・テスト用）。</summary>
    public void LoadInterrupted() => FillInterrupted(_library.FindInterrupted());

    private readonly object _interruptedFill = new();

    private void FillInterrupted(IReadOnlyList<InterruptedOperation> list)
    {
        // 画面のスレッドがないとき（テスト・画面書き出し）は、非同期の読み込みの続きが別のスレッドで動く。消して足す間に割り込まれると行が重なる
        lock (_interruptedFill)
        {
            Interrupted.Clear();
            foreach (var operation in list)
                Interrupted.Add(new InterruptedRow(operation));
        }
        OnPropertyChanged(nameof(HasInterrupted));
        OnPropertyChanged(nameof(HasManyInterrupted));
        RaiseBackupTree();
    }

    /// <summary>中断した操作の「片付ける」: 途中のコピーを消す（元のファイルには触れない）。</summary>
    [RelayCommand]
    private async Task CleanUpInterruptedAsync(InterruptedRow? row)
    {
        if (row is null)
            return;
        string? error;
        try
        {
            error = await Task.Run(() => _library.CleanUpInterrupted(row.Operation));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"操作の記録に書けませんでした（もう一度押してください）: {ex.Message}";
        }
        StatusText = error ?? $"片付けました: {row.Summary}";
        if (error is null)
            RemoveInterruptedRow(row);
        await LoadInterruptedAsync();
    }

    /// <summary>
    /// 片付けた・確かめた行をすぐ一覧から外す（2026-11-21 ユーザー指摘「片づける押してもカードが消えない」: 読み直しは記録をほかの処理が開いていると
    /// 黙って前の一覧のままにするので、押した行が残って見えた。読み直せたときは、読んだ一覧で置き換わる）。
    /// </summary>
    private void RemoveInterruptedRow(InterruptedRow row)
    {
        lock (_interruptedFill)
        {
            if (Interrupted.FirstOrDefault(r => r.Operation.Id == row.Operation.Id) is { } shown)
                Interrupted.Remove(shown);
        }
        OnPropertyChanged(nameof(HasInterrupted));
        OnPropertyChanged(nameof(HasManyInterrupted));
        RaiseBackupTree();
    }

    /// <summary>中断した操作の「確認した」: 一覧から外す（ファイルには触れない）。</summary>
    [RelayCommand]
    private async Task ResolveInterruptedAsync(InterruptedRow? row)
    {
        if (row is null)
            return;
        try
        {
            await Task.Run(() => _library.ResolveInterrupted(row.Operation));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"操作の記録に書けませんでした（もう一度押してください）: {ex.Message}";
            return;
        }
        RemoveInterruptedRow(row);
        await LoadInterruptedAsync();
    }

    /// <summary>
    /// 「すべて片付ける」（2026-11-23 ユーザー指摘「途中で止まった操作が 1 件ずつしか出ないのが気になる」）: 1 件ずつ押さずに、片付けられるものは途中のコピーを消し、
    /// ほかは確認したことにしてまとめて外す（元のファイルには触れない）。外せなかったものは残す。
    /// </summary>
    [RelayCommand]
    private async Task ResolveAllInterruptedAsync()
    {
        var rows = Interrupted.ToList();
        if (rows.Count == 0)
            return;
        var errors = await Task.Run(() =>
        {
            var failed = new List<string>();
            foreach (var row in rows)
            {
                try
                {
                    if (row.CanCleanUp)
                    {
                        if (_library.CleanUpInterrupted(row.Operation) is { } error)
                            failed.Add($"{row.Summary}: {error}");
                    }
                    else
                        _library.ResolveInterrupted(row.Operation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed.Add($"{row.Summary}: {ex.Message}");
                }
            }
            return failed;
        });
        StatusText = errors.Count == 0 ? $"途中で止まった操作 {rows.Count} 件を片付けました" : $"片付けられなかったものがあります: {string.Join(" / ", errors)}";
        await LoadInterruptedAsync();
    }

    /// <summary>閉じるとき: 進んでいるバックアップを止める（2026-11-23。写している分を片付けて、記録に「取り消した」を残せるように）。</summary>
    public void CancelBackupForExit()
    {
        try
        {
            _backupCancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
