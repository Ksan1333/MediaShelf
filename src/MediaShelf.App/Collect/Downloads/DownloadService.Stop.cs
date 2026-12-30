using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Downloads;

// 新着の整理でよく消す作者の作品は、保存を止める（2026-12-30 ユーザー希望「整理でよく削除される作者を紐づけてDLを阻害するとかの仕組みが欲しい」）。
// 作者が分かっていれば予約のときに、作品のページを読んで初めて分かるサイト（Rule34Video・pixiv など）はファイルを取り始める前に止める。
public sealed partial class DownloadService
{
    /// <summary>止める作者の作品なら止めて、true を返す。</summary>
    /// <param name="pageRead">作品のページを読んで、作者が全部分かっているか。</param>
    bool StopIfOftenDeleted(DownloadJob job, bool pageRead)
    {
        if (job.EvenIfStopped || store.StopOf(job.Source, job.Id, job.Url, pageRead) is not { } author) return false;
        job.StopFor(author);
        Log($"よく消す作者なので保存を止めた {job.Source} {job.Id}");
        return true;
    }

    /// <summary>止めた作品の作者を、これからは止めない。止めていたその作者の作品を保存し、作者（分からなければ null）と、始めた数を返す。</summary>
    public (AuthorVerdict? Author, int Started) AllowAuthorOf(DownloadJob job)
    {
        AuthorVerdict? first = null;
        var started = 0;
        // 作者が何人もいて、全員を止めているときは、全員を止めないようにする
        while (store.StopOf(job.Source, job.Id, job.Url, pageRead: true) is { } author)
        {
            first ??= author;
            started += SetAuthorRule(author, stop: false);
        }
        if (first is not null) return (first, started);
        Retry(job); // もう止める作者ではない（設定を切った・登録したあと）
        return (null, 1);
    }

    /// <summary>その作者の作品を保存しない（true）・止めない（false）と決める。止めないと決めたら、その作者で止めたものを保存する。保存を始めた数を返す。</summary>
    public int SetAuthorRule(AuthorVerdict author, bool stop)
    {
        store.ChooseAuthor(author, stop);
        if (stop) return 0;
        var waiting = Jobs.Where(j => j.State == DownloadState.Stopped && j.Source == author.Source && store.StopOf(j.Source, j.Id, j.Url, pageRead: true) is null)
            .OrderBy(j => j.AddedAt).ToList();
        foreach (var job in waiting) Retry(job);
        return waiting.Count;
    }
}
