using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Remote;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.Collect;

// スマホ（MediaShelf Go）の「集める」（2026-12-17 ユーザー回答「GO の中に新着の一覧も出す」）。保存するのはいつも PC で、スマホには一覧と絵だけを渡す。
// ログイン・保存先・確認済みの印は、PC のサイトの画面と同じものを使う。
public sealed partial class CollectView
{
    /// <summary>届いたものを 1 回に返す数。</summary>
    const int PhoneArrivals = 60;

    SiteReader? reader;

    /// <summary>スマホに見せた作品（保存・絵のときに、URL を端末からでなくここから取る）。</summary>
    readonly Dictionary<(string Source, string Id), SiteEntry> shownToPhone = [];

    /// <summary>テスト用: サイトを読むブラウザの代わり。</summary>
    internal SiteReader? ReaderForTest { set => reader = value; }

    /// <summary>動いているダウンロードがあるか（窓を出さない本体を終えてよいかを決める）。</summary>
    internal bool HasActiveDownloads => downloads?.Jobs.Any(j => j.State is DownloadState.Preparing or DownloadState.Downloading || j is { State: DownloadState.Waiting, SitePaused: false }) == true;

    /// <summary>「集める」の頼みごとに答える（画面のスレッドで呼ぶ）。知らない頼みごとなら null。</summary>
    internal async Task<DeskReply?> AnswerPhoneAsync(DeskRequest request, CancellationToken cancel)
    {
        if (store is null || downloads is null)
            return DeskChannel.Refuse("PC で「集める」をまだ始めていません。PC の MediaShelf で「ダウンロード」を開いて始めてください");
        _ = InitializeBrowsersAsync(); // 窓を出さずに動いているときも、待っている保存を始める
        var args = request.Args;
        string Text(string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        var source = Text("source");
        switch (request.Op)
        {
            case "sites":
                return Ok(PhoneSites(request.HideR18));
            case "site-open":
            {
                if (request.HideR18 || SiteList.FirstOrDefault(s => s.Source == source) is not { Home: { } home })
                    return DeskChannel.Refuse("そのサイトは開けません");
                var url = Text("url") is { Length: > 0 } asked ? asked : home;
                // ほかのサイトは開かない（ログインしたブラウザなので、決まったサイトだけにする）
                if (!WebVideo.IsValidUrl(url, out url) || !System.Text.RegularExpressions.Regex.IsMatch(new Uri(url).Host, SitePage.HostPattern(source), System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    return DeskChannel.Refuse("そのサイトのページではありません");
                return await ReadSiteAsync(source, r => r.OpenAsync(source, url, cancel)!);
            }
            case "site-more":
                return request.HideR18 ? DeskChannel.Refuse("そのサイトは開けません")
                    : await ReadSiteAsync(source, r => r.MoreAsync(args["session"]?.GetValue<int>() ?? 0, cancel));
            case "site-seen":
            {
                var items = Asked(source, args["ids"]);
                store.MarkReviewed(source, items.Select(i => (i.Id, (string?)i.Url, i.Title)));
                return Say($"{items.Count} 件を確認済みにしました");
            }
            case "save":
            {
                var items = Asked(source, args["ids"]);
                if (items.Count == 0)
                    return DeskChannel.Refuse("作品が見つかりません。一覧を開き直してください");
                var results = items.Select(i => Save(source, i.Id, i.Url, i.Title, i.Thumb)).ToList();
                return results.Count == 1 ? Say(SaveText(results[0])) : Say($"{results.Count(r => r == EnqueueResult.Added)} 件の保存を頼みました");
            }
            case "save-url":
                return SaveUrl(Text("url"), request.HideR18);
            case "jobs":
                return Ok(await PhoneJobsAsync(args["offset"]?.GetValue<int>() ?? 0, request.HideR18));
            case "retry":
                if (downloads.Find(source, Text("id")) is not { CanRetry: true } failed)
                    return DeskChannel.Refuse("もう一度保存できる作品ではありません");
                downloads.FromPhone.Add((failed.Source, failed.Id));
                downloads.Retry(failed);
                return Say("もう一度保存します");
            case "retry-all":
            {
                foreach (var job in downloads.Jobs.Where(j => j.State is DownloadState.Failed or DownloadState.Canceled))
                    downloads.FromPhone.Add((job.Source, job.Id));
                return Say($"{downloads.RetryErrors(null)} 件をもう一度保存します");
            }
            case "cancel":
                return downloads.Find(source, Text("id")) is { } active && downloads.Withdraw(active) ? Say("保存を取りやめました") : DeskChannel.Refuse("もう終わっています");
            case "forget":
                if (downloads.Find(source, Text("id")) is not { CanRetry: true } old)
                    return DeskChannel.Refuse("一覧から外せる作品ではありません");
                downloads.Forget(old);
                return Say("一覧から外しました");
            case "pause":
            {
                if (!Sources.Downloadable.Contains(source))
                    return DeskChannel.Refuse("そのサイトはありません");
                var on = args["on"]?.GetValue<bool>() ?? true;
                downloads.SetPaused(source, on);
                return Say(on ? $"{Sources.DisplayName(source)} の保存を止めました" : $"{Sources.DisplayName(source)} の保存を再開しました");
            }
            case "pic":
                return await PictureAsync(source, Text("id"), request.HideR18);
            default:
                return null;
        }
    }

    static DeskReply Ok(JsonObject json) => new(200, json);

    static DeskReply Say(string text) => Ok(new JsonObject { ["message"] = text });

    /// <summary>「R18 を出さない」のときは、成人向けのことが多いサイトのものを出さない（作品ごとの区分は分からないので、サイトで分ける）。</summary>
    static bool IsHidden(string source, bool hideR18) => hideR18 && source is not (Sources.YouTube or Sources.Web);

    // ───────────── サイト ─────────────

    JsonObject PhoneSites(bool hideR18)
    {
        var order = route?.Order ?? [];
        var sites = new JsonArray();
        if (!hideR18)
            foreach (var site in SiteList.OrderBy(s => order.ToList().IndexOf(s.Source) is >= 0 and var i ? i : int.MaxValue))
                sites.Add(new JsonObject { ["source"] = site.Source, ["name"] = site.Name, ["home"] = site.Home });
        return new JsonObject { ["sites"] = sites, ["hidden"] = hideR18 };
    }

    async Task<DeskReply> ReadSiteAsync(string source, Func<SiteReader, Task<SiteRead?>> read)
    {
        reader ??= new SiteReader(BrowserEnvironmentAsync,
            () => Application.Current?.MainWindow is { } window ? new WindowInteropHelper(window).EnsureHandle() : IntPtr.Zero);
        SiteRead? page;
        try
        {
            page = await read(reader);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Text.Json.JsonException or System.Runtime.InteropServices.COMException)
        {
            return DeskChannel.Refuse(ex is TimeoutException ? "サイトが開くまでに時間がかかりすぎました。もう一度開いてください" : $"サイトを読めませんでした：{ex.Message}");
        }
        if (page is null)
            return DeskChannel.Refuse("一覧が閉じています。もう一度開いてください");
        if (shownToPhone.Count > 4000)
            shownToPhone.Clear();
        var states = store!.GetStates(source, page.Fresh.Select(e => e.Id));
        var items = new JsonArray();
        foreach (var entry in page.Fresh)
        {
            shownToPhone[(source, entry.Id)] = entry;
            var state = states.GetValueOrDefault(entry.Id);
            items.Add(new JsonObject
            {
                ["id"] = entry.Id, ["title"] = entry.Title, ["picture"] = entry.Thumb is not null, ["seen"] = state?.Reviewed ?? false,
                ["saved"] = downloads!.IsSaved(source, entry.Id), ["job"] = JobText(downloads.Find(source, entry.Id)),
            });
        }
        return Ok(new JsonObject { ["session"] = page.Session, ["source"] = source, ["url"] = page.Url, ["more"] = page.More, ["items"] = items });
    }

    static string? JobText(DownloadJob? job) => job?.State switch
    {
        DownloadState.Waiting or DownloadState.Preparing => "waiting",
        DownloadState.Downloading => "saving",
        DownloadState.Failed or DownloadState.Canceled => "failed",
        DownloadState.Unavailable => "unavailable",
        _ => null,
    };

    List<SiteEntry> Asked(string source, JsonNode? ids) =>
        [.. (ids as JsonArray ?? []).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var id) ? shownToPhone.GetValueOrDefault((source, id)) : null).OfType<SiteEntry>()];

    // ───────────── 保存 ─────────────

    EnqueueResult Save(string source, string id, string url, string? title, string? thumb)
    {
        if (source != Sources.Web)
            store!.MarkReviewed(source, id, url, title);
        downloads!.FromPhone.Add((source, id));
        return downloads.Enqueue(source, id, url, title, thumbnailUrl: thumb);
    }

    static string SaveText(EnqueueResult result) => result switch
    {
        EnqueueResult.Added => "PC に保存を頼みました",
        EnqueueResult.AlreadyQueued => "もう保存を待っています",
        EnqueueResult.AlreadySaved => "もう保存してあります",
        _ => "前に「取れない」と分かった作品です。下の「取れなかったもの」から、もう一度保存できます",
    };

    DeskReply SaveUrl(string text, bool hideR18)
    {
        // スマホの共有は、題名と URL がつながった文で届くことがある
        var found = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.StartsWith("http", StringComparison.OrdinalIgnoreCase));
        if (!WebVideo.IsValidUrl(found, out var url))
            return DeskChannel.Refuse("URL ではないようです。作品のページの URL を入れてください", 400);
        if (Sources.TryParseUrl(url, out var source, out var id))
            return IsHidden(source, hideR18) ? DeskChannel.Refuse("「R18 の作品を出さない」にしているので、このサイトは使えません") : Say(SaveText(Save(source, id, url, null, null)));
        // 対応しているサイトの一覧・作者のページ：保存せずに、一覧として開いてもらう
        var host = new Uri(url).Host;
        if (!hideR18 && SiteList.FirstOrDefault(s => System.Text.RegularExpressions.Regex.IsMatch(host, SitePage.HostPattern(s.Source), System.Text.RegularExpressions.RegexOptions.IgnoreCase)) is { Source: { } site })
            return Ok(new JsonObject { ["open"] = new JsonObject { ["source"] = site, ["url"] = url }, ["message"] = "作品の一覧として開きます" });
        return Say(SaveText(Save(Sources.Web, WebVideo.IdFor(url), url, null, null)));
    }

    // ───────────── 進み具合と届いたもの ─────────────

    async Task<JsonObject> PhoneJobsAsync(int offset, bool hideR18)
    {
        var active = new JsonArray();
        var problems = new JsonArray();
        foreach (var job in downloads!.Jobs.Where(j => !IsHidden(j.Source, hideR18)).OrderBy(j => j.AddedAt))
        {
            if (job.IsActive && !job.Withdrawn && active.Count < 200)
                active.Add(Job(job));
            else if (job.CanRetry && problems.Count < 200)
                problems.Add(Job(job));
        }
        var paused = new JsonArray();
        foreach (var source in Sources.Downloadable.Where(s => downloads.IsPaused(s) && !IsHidden(s, hideR18)))
            paused.Add(new JsonObject { ["source"] = source, ["name"] = Sources.DisplayName(source), ["reason"] = downloads.PauseReason(source) });
        var opened = store!;
        var (arrivals, total) = await Task.Run(() =>
        {
            var all = opened.GetArrivals().Where(a => !IsHidden(a.Log.Source, hideR18)).ToList();
            all.Reverse();
            return (all.Skip(Math.Max(0, offset)).Take(PhoneArrivals).ToList(), all.Count);
        });
        var works = await shell.WorksAtAsync([.. arrivals.Select(a => a.Log.Path).OfType<string>()], hideR18);
        var arrived = new JsonArray();
        foreach (var a in arrivals)
            arrived.Add(new JsonObject
            {
                ["source"] = a.Log.Source, ["id"] = a.Log.ExternalId, ["at"] = a.Log.CompletedAt.ToString("O"), ["site"] = Sources.DisplayName(a.Log.Source),
                ["title"] = string.IsNullOrWhiteSpace(a.Log.Title) ? Path.GetFileNameWithoutExtension(a.Log.Path) : a.Log.Title,
                ["seconds"] = a.DurationSeconds, ["pages"] = a.Pages, ["work"] = a.Log.Path is { } path ? works.GetValueOrDefault(path) : null,
            });
        return new JsonObject { ["active"] = active, ["problems"] = problems, ["paused"] = paused, ["arrived"] = arrived, ["total"] = total, ["offset"] = offset };

        static JsonObject Job(DownloadJob job) => new()
        {
            ["source"] = job.Source, ["site"] = Sources.DisplayName(job.Source), ["id"] = job.Id, ["title"] = job.Title, ["state"] = JobText(job),
            ["percent"] = job.Progress, ["text"] = job.CanRetry ? job.ProblemText : job.StateText, ["paused"] = job.SitePaused,
        };
    }

    async Task<DeskReply> PictureAsync(string source, string id, bool hideR18)
    {
        if (id.Length == 0 || !Sources.Downloadable.Contains(source) || !Sources.IsValidId(source, id) || IsHidden(source, hideR18))
            return DeskChannel.Refuse("絵がありません", 404);
        var entry = shownToPhone.GetValueOrDefault((source, id));
        var file = await downloads!.Thumbs.FetchAsync(source, id, entry?.Thumb, entry?.Url);
        return file is null ? DeskChannel.Refuse("絵がありません", 404) : new DeskReply(200, [], await File.ReadAllBytesAsync(file));
    }
}
