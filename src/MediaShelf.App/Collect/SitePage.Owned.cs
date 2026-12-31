using System.Windows;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

// もう持っている作品を保存しようとしたとき、手元のものと比べて聞く（2027-01-01 ユーザー希望。hitomi.la・nhentai・Rule34Video）
internal sealed partial class SitePage
{
    /// <summary>もう持っているものを探す（作品の番号 → 手元のもの）。</summary>
    public Func<string, IReadOnlyList<(string Id, string? Title)>, Task<IReadOnlyDictionary<string, OwnedCopy>>>? FindOwned { get; init; }

    /// <summary>窓を出して聞く（テストで差し替える）。</summary>
    internal Func<Window?, OwnedPanel, IReadOnlyList<OwnedRow>?> AskOwned { get; set; } = OwnedPanel.Ask;

    /// <summary>保存済みの作品も押せる（比べてから、もう一度保存できる）。</summary>
    public bool SavesAgain => FindOwned is not null && Sources.AsksWhenOwned(source);

    /// <summary>聞いているところの作品（続けて押しても、窓を 2 つ出さない）。</summary>
    readonly HashSet<string> asking = new(StringComparer.Ordinal);

    /// <summary>ページ数を先に読んで比べる作品の数の上限（窓を出すまで待たせすぎない・サイトに負担をかけない）。</summary>
    const int MostGalleries = 60;
    const int MostNhentaiGalleries = 10;

    /// <summary>頼まれた作品を保存する。もう持っているものは、手元のものと比べて聞いてから。</summary>
    internal async Task SaveAsync(IReadOnlyList<SiteFound> picked)
    {
        var single = picked.Count == 1;
        if (!SavesAgain)
        {
            foreach (var item in picked) StartDownload(item, single);
            return;
        }
        var items = picked.Where(i => asking.Add(i.Id)).ToList();
        try
        {
            items = await NamedAsync(items);
            var owned = await OwnedAsync(items);
            foreach (var item in items.Where(i => !owned.ContainsKey(i.Id))) StartDownload(item, single);
            if (owned.Count == 0) return;
            status(single ? "もう持っている作品です。比べてください。" : $"もう持っている作品が {owned.Count:N0} 件あります。比べてください。");
            var rows = await CompareAsync(items, owned, picks: !single);
            var header = single ? "この作品は、もう持っているようです。もう一度保存しますか？"
                : $"選んだ {items.Count:N0} 件のうち {owned.Count:N0} 件は、もう持っているか、同じ題名のものが手元にあります。もう一度保存するものだけ選んでください。" + (items.Count > owned.Count ? "\nほかのものは、もう保存を始めました。" : "");
            await confirmGate.WaitAsync();
            IReadOnlyList<OwnedRow>? again;
            try { again = AskOwned(Window.GetWindow(this), new OwnedPanel(header, rows, 0, !single, MeasureOnSite)); }
            finally { confirmGate.Release(); }
            if (again is null or { Count: 0 })
            {
                status(single ? $"保存しませんでした：{items[0].Title ?? items[0].Id}" : "もう持っているものは、保存しませんでした。");
                PushStates(items.Select(i => i.Id));
                return;
            }
            foreach (var row in again) StartDownload(row.Item, single, again: row.Mine.SameNumber);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            downloads.Log($"持っているか調べる 失敗：{ex.GetType().Name} {ex.Message}");
            status("もう持っているかを調べられませんでした。もう一度押してください。");
        }
        finally
        {
            foreach (var item in items) asking.Remove(item.Id);
        }
    }

    /// <summary>e-hentai のページの題名はローマ字なので、hitomi.la の題名にする（ファイルの名前と、同じ題名のものを探すのに使う）。</summary>
    async Task<List<SiteFound>> NamedAsync(List<SiteFound> found)
    {
        if (site != Sources.EHentai) return found;
        var known = items?.Items.Where(i => i.Gallery is not null).DistinctBy(i => i.Id).ToDictionary(i => i.Id, i => i.Title) ?? []; // 並べたときに読んである
        var names = await downloads.ReadHitomiTitlesAsync(found.Select(i => i.Id).Where(id => !known.ContainsKey(id)));
        return [.. found.Select(i => i with { Title = known.GetValueOrDefault(i.Id) ?? names.GetValueOrDefault(i.Id) ?? i.Title })];
    }

    /// <summary>もう持っているもの（保存を待っている・しているものは除く）。</summary>
    async Task<IReadOnlyDictionary<string, OwnedCopy>> OwnedAsync(IEnumerable<SiteFound> items) =>
        !SavesAgain ? new Dictionary<string, OwnedCopy>() : await FindOwned!(source, [.. items.Where(i => JobOf(i.Id) is not { IsActive: true }).Select(i => (i.Id, i.Title))]);

    /// <summary>比べる行。漫画は、サイトのページ数を先に読んでおく。</summary>
    async Task<IReadOnlyList<OwnedRow>> CompareAsync(IEnumerable<SiteFound> items, IReadOnlyDictionary<string, OwnedCopy> owned, bool picks)
    {
        var (found, read) = (items.Where(i => owned.ContainsKey(i.Id)).DistinctBy(i => i.Id).ToList(), new Dictionary<string, SiteCopy>(StringComparer.Ordinal));
        // nhentai の「全部保存」では、集めたときにページ数も届いている。残りは、サイトの目安（1 分に 20 回まで）に合わせて少しだけ読む
        if (source == Sources.Nhentai)
            foreach (var (id, pages) in await downloads.ReadNhentaiPagesAsync([.. found.Where(i => i.Pages == 0).Take(MostNhentaiGalleries).Select(i => i.Id)], CancellationToken.None))
                read[id] = new(Pages: pages);
        if (downloads.CountsPages(source))
            await Parallel.ForEachAsync(found.Take(MostGalleries), new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (item, ct) =>
            {
                if (await downloads.ReadPagesAsync(source, item.Id, item.Thumb, ct) is { } pages)
                    lock (read) read[item.Id] = new(Pages: pages);
            });
        return [.. found.Select(i => new OwnedRow(i, owned[i.Id], read.GetValueOrDefault(i.Id) ?? new(OwnedCompare.ReadTime(i.Time), i.Pages > 0 ? i.Pages : null), picks))];
    }

    /// <summary>サイトの容量を調べる（分からないサイトなら null）。</summary>
    Func<OwnedRow, CancellationToken, Task<SiteCopy?>>? MeasureOnSite =>
        downloads.CanMeasure(source) ? (row, ct) => downloads.MeasureAsync(source, row.Item.Url, ct) : null;
}
