using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>
/// 新着の整理で消した・残した作品を、collect.db に覚える（2026-12-30 ユーザー希望「整理でよく削除される作者を紐づけてDLを阻害する」）。
/// 作者ごとに数えて保存を止めるのは <see cref="Store.StopOf"/>。裏で、頼まれた順に 1 つずつ書く（消してすぐ元に戻しても、入れ替わらない）。
/// </summary>
public sealed class SortingRecord(string dataDirectory)
{
    private readonly Lock _gate = new();
    private readonly List<AuthorVerdict> _stopped = [];
    private Task _last = Task.CompletedTask;

    /// <summary>消した（kept が false）・残した（true）・元に戻した（null）作品のファイルかフォルダー。場所は、新着の整理にあったときのフルパス。</summary>
    public void Add(IReadOnlyList<string> paths, bool? kept)
    {
        if (paths.Count == 0)
            return;
        Enqueue(store =>
        {
            var stopped = store.RecordVerdicts(paths, kept);
            lock (_gate)
                _stopped.AddRange(stopped);
        });
    }

    /// <summary>これまでの整理を数える（この PC で 1 度だけ。read は操作の記録を読むもの）。</summary>
    public Task CountPastAsync(Func<IEnumerable<(string Path, bool Kept, DateTimeOffset At)>> read) => Enqueue(store =>
    {
        if (store.GetSetting(SettingKeys.PastSortingCounted) is not null)
            return;
        store.ImportVerdicts(read());
        store.SetSetting(SettingKeys.PastSortingCounted, "true");
    });

    /// <summary>頼んだ分を書き終えるのを待ち、それで新しく保存を止めることになった作者を受け取る（受け取るのは 1 度だけ）。</summary>
    public async Task<IReadOnlyList<AuthorVerdict>> TakeStoppedAsync()
    {
        Task last;
        lock (_gate)
            last = _last;
        await last;
        lock (_gate)
        {
            AuthorVerdict[] taken = [.. _stopped];
            _stopped.Clear();
            return taken;
        }
    }

    private Task Enqueue(Action<Store> write)
    {
        lock (_gate)
            return _last = _last.ContinueWith(_ => Run(write), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Run(Action<Store> write)
    {
        try
        {
            if (CollectTakeover.IsOwned(dataDirectory)) // 集めるを使っていなければ、数えるものがない
                write(new Store(Path.Combine(dataDirectory, CollectImport.FileName)));
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"整理で消した・残したことを覚えられなかった: {ex.Message}");
        }
    }
}
