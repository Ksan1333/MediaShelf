using System.Net.Http;
using System.Text.Json;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>nhentai の一覧のページには英字の題名しか出ないので、同じ並びの API から日本語の題名と作者を引く（2027-01-01 ユーザー希望）。</summary>
internal sealed partial class SitePage
{
    readonly Dictionary<string, (string Title, string? Author)> localTitles = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> tagIds = new(StringComparer.Ordinal);
    readonly HashSet<string> askedLists = [];

    /// <summary>API の答えを読む（テストで差し替える。null なら、開いているページの中から読む）。</summary>
    internal Func<string, Task<string>>? NhentaiListApi { get; set; }

    SiteFound WithLocalTitle(SiteFound found) => localTitles.TryGetValue(found.Id, out var local) ? found with { Title = local.Title, Author = local.Author ?? found.Author } : found;

    /// <summary>並んだ作品の日本語の題名を、一覧の 1 ページに 1 回だけ読む。読めなければ、英字のまま。</summary>
    internal async Task ReadLocalTitlesAsync(SiteItemsView view)
    {
        if (Nhentai.ListApi(Address) is not { } list || view.Items.All(i => localTitles.ContainsKey(i.Id)) || !askedLists.Add(list.Account + list.Path))
            return;
        try
        {
            var path = list.Path;
            if (list.Account is { } account)
            {
                if (!tagIds.TryGetValue(account, out var tag))
                {
                    if (Nhentai.ParseTag(await ReadAsync(Nhentai.TagApi(account))) is not { } read)
                        return;
                    tagIds[account] = tag = read;
                }
                path = string.Format(path, tag);
            }
            foreach (var (id, local) in Nhentai.ParseTitles(await ReadAsync(path)))
                localTitles[id] = local;
            var changed = view.Items.Where(i => localTitles.TryGetValue(i.Id, out var local) && local.Title != i.Title).ToList();
            foreach (var item in changed)
                item.Rename(localTitles[item.Id].Title, localTitles[item.Id].Author);
            view.Refresh(changed);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or System.Runtime.InteropServices.COMException)
        {
            askedLists.Remove(list.Account + list.Path); // 次に並べたときに、もう一度
            downloads.Log($"nhentai の日本語の題名を読めない：{ex.GetType().Name} {ex.Message}");
        }

        async Task<string> ReadAsync(string api) => NhentaiListApi is { } fake ? await fake(api)
            : Core is { } core ? await DownloadService.NhentaiGetAsync(core, api, CancellationToken.None) : throw new InvalidOperationException("ページがありません。");
    }
}
