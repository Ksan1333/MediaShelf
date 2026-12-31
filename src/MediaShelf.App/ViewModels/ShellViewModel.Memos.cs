using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.ViewModels;

// ファイルのメモ（2026-12-31 ユーザー希望「ファイルのメモに書いておけば、万が一 MediaShelf のデータが消えても、そこを読み取れば参照しなおせる」。ADR 0026）。
// 作者・タグ・年齢区分・お気に入り・★と、保存したページを書く。変わったら書き直し、新しくライブラリに入った作品にメモがあれば読み戻す。
public sealed partial class ShellViewModel
{
    /// <summary>作品が変わってから、メモを合わせるまで待つ時間（続けて変えた分をまとめる）。</summary>
    private static readonly TimeSpan MemoDelay = TimeSpan.FromMinutes(2);

    /// <summary>これより多ければ、裏の作業として出す。</summary>
    internal int QuietMemoCount { get; set; } = 200;

    /// <summary>作者・タグなどを、ファイルのメモにも書く（設定の「データと削除」）。</summary>
    [ObservableProperty]
    public partial bool WritesFileMemos { get; set; } = true;

    partial void OnWritesFileMemosChanged(bool value)
    {
        SaveSettings();
        if (value)
            SyncMemosSoon();
    }

    /// <summary>これよりあとにライブラリに入った作品のメモを、読み書きする（この仕組みを初めて動かした日時。前からある作品は「今ある作品にも書く」で）。</summary>
    private DateTime? _memosSince;

    private readonly DateTime _startedAt = DateTime.UtcNow;
    private bool _memosWaiting;

    /// <summary>移した作品のメモを書き終わるまで（テスト用）。</summary>
    internal Task MemosWritten { get; private set; } = Task.CompletedTask;

    private bool UsesMemos => WritesFileMemos && _library.Memos is not null && !IsDetachedWindow && !IsViewerOnly && _settings is not null;

    /// <summary>作品が変わったあと、少し待ってからメモを合わせる。</summary>
    private void SyncMemosSoon()
    {
        if (_memosWaiting || !UsesMemos)
            return;
        _memosWaiting = true;
        _ = WaitAsync();

        async Task WaitAsync()
        {
            do
                await Task.Delay(MemoDelay);
            while (UsesMemos && (IsShowingCachedWorks || Jobs.Queue.IsRestTime(JobPriority.Scheduled))); // 動画を見ている間などは、同じディスクを使わない
            _memosWaiting = false;
            if (UsesMemos)
                await SyncMemosAsync();
        }
    }

    /// <summary>新しく入った作品のメモを読み戻し、変わった作品のメモを書き直す。</summary>
    internal async Task SyncMemosAsync()
    {
        if (_memosSince is null)
        {
            _memosSince = _startedAt;
            SaveSettings();
        }
        var (works, roots, since) = (_allWorks, _roots, _memosSince.Value);
        try
        {
            var (read, write) = await Task.Run(() => _library.PendingMemos(works, roots, since));
            if (read.Count > 0)
            {
                var restored = new List<string>();
                await RunMemosAsync("ファイルのメモを読む", read.Count, each => _library.ReadMemos(read, roots, restored, each));
                if (restored.Count > 0)
                    await MergeWorksAsync(restored);
                (works, roots) = (_allWorks, _roots);
                (_, write) = await Task.Run(() => _library.PendingMemos(works, roots, since)); // メモのなかった作品には、ここで書く
            }
            if (write.Count > 0)
                await RunMemosAsync("ファイルのメモを書く", write.Count, each => _library.WriteMemos(write, roots, SavedOriginsOf(write, roots), each));
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"ファイルのメモを合わせられなかった（次のときに、またする）: {ex.Message}");
        }
    }

    /// <summary>移した作品のメモを、もう並んでいる操作のあとに書く（書いている間に、そのファイルを動かさない。元に戻した作品には書かない）。</summary>
    private async Task WriteMemosInTurnAsync(IReadOnlyCollection<string> ids, IReadOnlyDictionary<string, SavedOrigin> origins)
    {
        if (ids.Count == 0 || !UsesMemos)
            return;
        await InTurnAsync(() => WriteMemosOfAsync(ids, origins));
        await FinishFileWorkAsync();
    }

    /// <summary>移した作品のメモを書く（保存したページは、移すと引けなくなるので、移す前に引いたものを使う）。</summary>
    private async Task WriteMemosOfAsync(IReadOnlyCollection<string> ids, IReadOnlyDictionary<string, SavedOrigin> origins)
    {
        var roots = _roots;
        try
        {
            var result = await Task.Run(() => _library.WriteMemos([.. _library.ListWorks(ids.ToHashSet(StringComparer.Ordinal)).Where(w => !w.IsInInbox)], roots, origins));
            if (result.Failed > 0)
                CrashLog.Write($"ファイルのメモを書けなかった作品 {result.Failed:N0} 件: {result.Error}");
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"ファイルのメモを書けなかった: {ex.Message}");
        }
    }

    /// <summary>設定の「今ある作品にも書く」: 作者かタグなどの付いている作品すべてに、メモを書く。</summary>
    [RelayCommand]
    private async Task WriteAllMemosAsync()
    {
        if (_library.Memos is null || IsDetachedWindow)
            return;
        var (works, roots) = (_allWorks, _roots);
        var targets = await Task.Run(() => works.Where(w => w.Availability == Availability.Online && !w.IsInInbox && !LibraryService.MemoOf(w).IsEmpty).ToList());
        if (targets.Count == 0)
        {
            StatusText = "作者やタグの付いている作品がありません";
            return;
        }
        StatusText = $"{targets.Count:N0} 件のメモを書いています。進み具合は「裏の作業」に出ます";
        MemoResult? result = null;
        await RunMemosAsync("ファイルのメモを書く", targets.Count, each => result = _library.WriteMemos(targets, roots, SavedOriginsOf(targets, roots), each), quiet: false);
        StatusText = result is not { } r ? "メモを書くのを途中でやめました（書いた分は残っています）"
            : (r.Written > 0 ? $"{r.Written:N0} 件の作品のメモを書きました" : "新しく書くメモはありませんでした")
                + (r.Unsupported > 0 ? $"。{r.Unsupported:N0} 件は、メモを書けない形式（exFAT など）のドライブにあります" : "")
                + (r.Failed > 0 ? $"。{r.Failed:N0} 件は書けませんでした（{r.Error}）" : "");
    }

    /// <summary>設定の「メモから読み戻す」: すべての作品のメモを読んで、足りない作者・タグなどを戻す。</summary>
    [RelayCommand]
    private async Task ReadAllMemosAsync()
    {
        if (_library.Memos is null || IsDetachedWindow)
            return;
        var (works, roots) = (_allWorks.Where(w => w.Availability == Availability.Online).ToList(), _roots);
        StatusText = $"{works.Count:N0} 件のメモを読んでいます。進み具合は「裏の作業」に出ます";
        var restored = new List<string>();
        var finished = false;
        await RunMemosAsync("ファイルのメモを読む", works.Count, each =>
        {
            _library.ReadMemos(works, roots, restored, each);
            finished = true;
        }, quiet: false);
        if (restored.Count > 0)
            await MergeWorksAsync(restored);
        StatusText = (finished ? "" : "途中でやめました。") + (restored.Count > 0 ? $"メモのあった {restored.Count:N0} 件の、作者・タグなどを読み戻しました" : "メモのあるファイルはありませんでした");
    }

    /// <summary>メモを読む・書く処理を裏で動かす。多いときは、裏の作業の列に並べる（動画を見ている間などは休む）。</summary>
    private async Task RunMemosAsync(string name, int total, Action<Action<string, Action>?> run, bool quiet = true)
    {
        if (quiet && total <= QuietMemoCount)
        {
            await Task.Run(() =>
            {
                using var _ = BackgroundIo.Begin();
                run(null);
            });
            return;
        }
        var job = Jobs.Queue.AddOnce(name, quiet ? JobPriority.Scheduled : JobPriority.Started, turns =>
        {
            var (reads, done) = (new JobReads(turns), 0);
            try
            {
                using var _ = BackgroundIo.Begin();
                run((path, act) =>
                {
                    turns.Cancel.ThrowIfCancellationRequested();
                    reads.Read(path, act);
                    if (++done % 20 == 0 || done == total)
                        turns.Report(100.0 * done / total, $"{done:N0} / {total:N0} 件", null, total > 1);
                });
            }
            catch (Exception ex) when (ex is SqliteException)
            {
                throw new JobFailedException(ex.Message);
            }
            return Task.CompletedTask;
        });
        await job.Completion;
    }
}
