using System.IO;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 作者を登録・編集したときや、作者にアカウントが増えたときに、その作者につながる保存済みの作品を
/// 「保存先\作者名」のフォルダへ自動で移す（サイトの名前のフォルダや、前の名前のフォルダにあるもの）。
/// 1人ずつ順に、裏で動かす。移せなかったファイル（使用中など）は元の場所に残してログに書く。
/// </summary>
public sealed class CreatorWorksMover(Store store, DownloadService downloads, Action<string> status)
{
    readonly Queue<long> queue = new();
    readonly HashSet<long> queued = [];
    bool running;

    /// <summary>作品を移し終えたとき（作者の ID）。作者の画面の作品の場所を読み直すのに使う。</summary>
    public event Action<long>? Moved;

    /// <summary>作品を移したとき（移す前と移した先の場所）。MediaShelf のライブラリへ入れ直すのに使う。</summary>
    public event Action<IReadOnlyList<string>>? PathsMoved;

    /// <summary>この作者の作品を、作者のフォルダへ移す（すでに移す順番に入っていれば何もしない）。</summary>
    public void Request(long creatorId)
    {
        if (!queued.Add(creatorId)) return;
        queue.Enqueue(creatorId);
        if (!running) _ = PumpAsync();
    }

    /// <summary>
    /// nhentai の作品のうち、英字の作者名のフォルダー（「@tmp\sample artist」）にあるものを、日本語の名前のフォルダーへ移す（2027-01-01 ユーザー希望「既にDLしたやつも直せないか」）。
    /// </summary>
    /// <param name="ask">名前が分からない作品の記録を、サイトから読み直すか（作者 1 人に 1 回、間隔を空けて）。</param>
    public async Task UseLocalNamesAsync(bool ask)
    {
        if (isNaming) return;
        isNaming = true;
        try
        {
            var works = await Task.Run(store.GetNhentaiInRomaji);
            if (works.Count == 0) return;
            if (ask) await downloads.LearnNhentaiNamesAsync([.. works.Select(w => (w.Asset.ExternalId, w.Accounts))]);
            var (moves, moved, errors) = await Task.Run(() =>
            {
                var named = works.Select(w => (w.Asset, Name: CreatorFolders.LocalName(store, w.Asset.Source, w.Accounts, null, store.BulkAuthorOf(w.Asset.Source, w.Asset.ExternalId))))
                    .Where(w => w.Name is not null).Select(w => w.Asset with { CreatorName = w.Name! });
                var plan = CreatorFolders.PlanInTmp(store, named);
                var (count, failed) = CreatorFolders.Apply(store, plan);
                return (plan, count, failed);
            });
            if (moves.Count == 0) return;
            downloads.Log($"nhentai の作品 {moved}件を、作者の日本語の名前のフォルダに移した" + string.Concat(errors.Select(x => "\n  失敗 " + x)));
            if (moved > 0) PathsMoved?.Invoke([.. moves.SelectMany(m => new[] { m.Asset.Path, m.NewPath })]);
            status($"nhentai の作品 {moved}件を、作者の日本語の名前のフォルダーに移しました。" + (errors.Count > 0 ? $"（{errors.Count}件は使用中などで移せませんでした）" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            downloads.Log($"nhentai の作者のフォルダーの名前を直せない：{ex.GetType().Name} {ex.Message}");
        }
        finally { isNaming = false; }
    }

    bool isNaming;

    async Task PumpAsync()
    {
        running = true;
        try
        {
            while (queue.TryDequeue(out var id))
            {
                try { await MoveAsync(id); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                           or Microsoft.Data.Sqlite.SqliteException)
                {
                    downloads.Log($"作者 {id} の作品を作者のフォルダに移せない：{ex.GetType().Name} {ex.Message}");
                }
                finally { queued.Remove(id); }
            }
        }
        finally { running = false; }
    }

    async Task MoveAsync(long id)
    {
        var moves = await Task.Run(() => CreatorFolders.Plan(store, store.GetCreatorAssets().Where(a => a.CreatorId == id)));
        if (moves.Count == 0) return;
        var name = moves[0].Asset.CreatorName;
        var (moved, errors) = await Task.Run(() => CreatorFolders.Apply(store, moves));
        downloads.Log($"作者「{name}」の作品 {moved}件を作者のフォルダに移した" + string.Concat(errors.Select(x => "\n  失敗 " + x)));
        if (moved > 0)
            PathsMoved?.Invoke([.. moves.SelectMany(m => new[] { m.Asset.Path, m.NewPath })]);
        if (moved > 0 || errors.Count > 0)
            status($"「{name}」の保存済みの作品 {moved}件を「{Path.GetDirectoryName(moves[0].NewPath)}」に移しました。"
                + (errors.Count > 0 ? $"（{errors.Count}件は使用中などで移せませんでした）" : ""));
        Moved?.Invoke(id);
    }
}
