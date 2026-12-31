using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>DLsite の購入した作品の保存と展開。</summary>
public sealed partial class DownloadService
{
    /// <summary>
    /// DLsite の購入済みの作品を保存する。作品の情報は作品情報の API から読み、翻訳版なら日本語版を保存する。
    /// ファイルはアプリ内のブラウザでログインした cookie を付けてダウンロードの URL から取り、
    /// 「種類ごとの保存先\Dlsite\[サークル名] 作品名\」に置く（2026-11-29 ADR 0011。zip は展開して消す。分割されたファイルはそのまま置く）。
    /// </summary>
    async Task RunDlsiteAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? partial = null;
        string? workFolder = null;
        try
        {
            job.Detail = "作品の情報を読み込んでいます…";
            var work = Dlsite.ParseProduct(await GetTextAsync(Dlsite.ProductApi(job.Id), ct), job.Id)
                ?? throw new InvalidOperationException("DLsite に作品が見つかりませんでした。");
            var asked = work;
            // 翻訳版なら日本語版（サークル名・作品名も日本語版のものを使う）
            if (work.JapaneseId != work.Id)
                work = Dlsite.ParseProduct(await GetTextAsync(Dlsite.ProductApi(work.JapaneseId), ct), work.JapaneseId)
                    ?? throw new InvalidOperationException($"日本語版（{work.JapaneseId}）の情報を読めませんでした。");
            job.Title = work.Title;
            if (job.Thumbnail is null && work.ThumbnailUrl != null) _ = LoadThumbnailAsync(job, work.ThumbnailUrl);
            // サークルと声優を記録する（作者に登録すると「作者」の画面でつながる。フォルダの名前はサークル名で決める）
            var accounts = new List<string>();
            if (work.MakerId is { } maker) accounts.Add(maker);
            accounts.AddRange((work.Voices ?? []).Select(Dlsite.CreatorAccountId));
            store.RecordItemAccounts(Sources.Dlsite, accounts.Distinct().Select(a => (job.Id, a, (string?)work.Title, (string?)job.Url, work.ThumbnailUrl)));
            var dlsiteFolder = CreatorFolders.DlsiteFolder(store, work)
                ?? throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            // 作品のフォルダ「[サークル名] 作品名」。同じ名前のフォルダがあれば「… (2)」（再試行なら前回のフォルダの続き）
            var folder = job.FileBase is { } fb && string.Equals(fb.Folder, dlsiteFolder, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(dlsiteFolder, fb.Base) : null;
            if (folder is null)
            {
                var b = await PickWorkFolderAsync(job, dlsiteFolder, CreatorFolders.DlsiteWorkName(work));
                folder = Path.Combine(dlsiteFolder, b);
            }
            await CreateFolderAsync(folder);
            workFolder = folder;

            using var client = await CreateCookieClientAsync(Dlsite.Origin, "https://download.dlsite.com", "https://login.dlsite.com");
            job.State = DownloadState.Downloading;
            Raise(job.Source, job.Id);
            var parts = Math.Max(1, work.SplitCount);
            var saved = new List<string>();
            for (var i = 0; i < parts; i++)
            {
                var url = Dlsite.DownloadUrl(work.SiteId, work.Id, work.SplitCount > 0 ? i + 1 : null);
                job.Detail = parts > 1 ? $"{i + 1}/{parts} をダウンロードしています…" : "ダウンロードしています…";
                RaiseProgress(job);
                var part = Path.Combine(folder, $".{work.Id}-{i + 1}.part");
                partial = part;
                var fileName = await DownloadDlsiteFileAsync(job, client, url, part, i, parts, work, asked, ct);
                saved.Add(await DiskAsync(() =>
                {
                    var target = FileNames.Unique(Path.Combine(folder, fileName));
                    File.Move(part, target);
                    return target;
                }));
                partial = null;
            }

            // zip は展開して消す（分割されたファイル・zip でないファイルはそのまま）
            var notes = new List<string>();
            if (work.Id != asked.Id) notes.Add($"翻訳版（{asked.Id}）の代わりに日本語版（{work.Id}）を保存しました");
            if (saved.Count == 1 && saved[0].EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                job.Detail = "展開しています…";
                job.Progress = -1;
                RaiseProgress(job);
                var zip = saved[0];
                await DiskAsync(() =>
                {
                    ExtractShopZip(zip, folder, ct);
                    File.Delete(zip);
                });
            }
            else if (saved.Count > 1) notes.Add($"分割されたファイル（{saved.Count}個）は展開していません");

            job.Path = folder;
            job.Progress = 100;
            job.Detail = notes.Count > 0 ? string.Join("・", notes) : null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            store.RecordSaved(Sources.Dlsite, job.Id, job.Url, job.Title, folder);
            store.RemoveUnavailable(Sources.Dlsite, job.Id);
            job.LogId = store.AddDownloadLog(Sources.Dlsite, job.Id, job.Title, job.Url, folder);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (IOException ex) when (IsOutOfSpace(job, ex))
        {
            await StopIfOutOfSpaceAsync(job, diskFull: true); // 容量不足：待機中に戻してこのサイトを一時停止する
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            PauseSite(job, "DLsite が混み合っているため一時停止しました", BusyWait);
        }
        catch (DlsiteNotPurchasedException ex)
        {
            // 2026-11-13 ユーザー指示「買っていれば DLsite、なければ保存しない。失敗でそのことが分かるメッセージを残して」:
            // ASMR Online の翻訳版から回した日本語版なら、そう分かるように書く。買うかログインするまでは同じなので自動ではやり直さない
            var message = store.FindEditionFrom(Sources.AsmrOne, job.Id) is { } from
                ? $"ASMR Online の翻訳版（{from}）の日本語版（{job.Id}）は ASMR Online になく、DLsite でも購入していないため保存しませんでした（翻訳版も保存しません）。"
                  + "DLsite で購入したら再試行してください（DLsite タブでログインしていないときも、この表示になります）。"
                : ex.Message;
            Fail(job, message, ex, retry: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException
                                   or JsonException or FormatException or TaskCanceledException or InvalidDataException
                                   or System.Runtime.InteropServices.COMException)
        {
            Fail(job, ex is TaskCanceledException ? "時間内に応答がありませんでした。" : ex.Message, ex);
        }
        finally
        {
            await DeletePartialAsync(partial);
            await RemoveEmptyWorkFolderAsync(job, workFolder);
        }
    }

    /// <summary>アプリ内のブラウザ（サイトの画面）でログインした cookie を持った、買った作品を取るための HttpClient。</summary>
    /// <param name="sites">cookie を渡すサイト。</param>
    async Task<HttpClient> CreateCookieClientAsync(params string[] sites)
    {
        var jar = new System.Net.CookieContainer();
        foreach (var url in sites)
            foreach (var c in await GetCookiesAsync(url))
                try
                {
                    jar.Add(new System.Net.Cookie(c.Name, c.Value, c.Path.Length > 0 ? c.Path : "/", c.Domain) { Secure = c.Secure, HttpOnly = c.HttpOnly });
                }
                catch (System.Net.CookieException) { } // 形式の合わない cookie は使わない
        var client = new HttpClient(new Services.LiveHttp.AnswerLimit(new SocketsHttpHandler { CookieContainer = jar, UseCookies = true, AllowAutoRedirect = true, MaxAutomaticRedirections = 10 }))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36");
        return client;
    }

    /// <summary>
    /// DLsite のダウンロードの URL から1つ取って path に書き、ファイル名を返す。
    /// ファイルでなく HTML のページが返ってきたら、ログインしていないか購入していない作品として止める。
    /// </summary>
    async Task<string> DownloadDlsiteFileAsync(DownloadJob job, HttpClient client, string url, string path, int index, int files,
        DlsiteWork work, DlsiteWork asked, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        ThrowIfFailed(response);
        var type = response.Content.Headers.ContentType?.MediaType ?? "";
        if (type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
            throw new DlsiteNotPurchasedException(work.Id != asked.Id
                ? $"日本語版（{work.Id}）をダウンロードできませんでした。DLsite タブでログインしているか、日本語版を購入しているか確かめてください（翻訳版 {asked.Id} は保存していません）。"
                : "ダウンロードできませんでした。DLsite タブでログインしているか、この作品を購入しているか確かめてください。");
        var name = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName;
        name = name?.Trim('"');
        if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(response.RequestMessage?.RequestUri?.Segments.LastOrDefault() ?? "");
        name = FileNames.Sanitize(Path.GetFileName(name ?? ""));
        if (name.Length == 0 || name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) name = $"{work.Id}{(files > 1 ? $".part{index + 1}" : "")}.zip";

        var total = response.Content.Headers.ContentLength ?? 0;
        await ReceiveAsync(response, (from, token) =>
        {
            var again = new HttpRequestMessage(HttpMethod.Get, url);
            again.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, null);
            return client.SendAsync(again, HttpCompletionOption.ResponseHeadersRead, token);
        }, path, received => _ = dispatcher.BeginInvoke(() =>
        {
            var part = total > 0 ? Math.Min(1, received / (double)total) : 0;
            job.Progress = Math.Round((index + part) * 100.0 / files, 1);
            RaiseProgress(job);
        }), $"DLsite {job.Id}", ct);
        return name;
    }

    /// <summary>
    /// DLsite・BOOTH の zip を folder に展開する。ファイル名が UTF-8 の印のないものは Shift_JIS として読む。
    /// 全部が1つのフォルダに入っていれば、そのフォルダは作らずに中身を置く。同じ名前のファイルがあれば番号を付ける。
    /// </summary>
    static void ExtractShopZip(string zip, string folder, CancellationToken ct)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        using var archive = new System.IO.Compression.ZipArchive(File.OpenRead(zip), System.IO.Compression.ZipArchiveMode.Read, false,
            System.Text.Encoding.GetEncoding(932));
        var entries = archive.Entries.ToList();
        var paths = Dlsite.ExtractPaths(entries.Select(e => e.FullName).ToList());
        var root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        for (var i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (paths[i].Relative is not { } rel) continue;
            var target = Path.GetFullPath(Path.Combine(folder, rel));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // フォルダの外には書かない
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            System.IO.Compression.ZipFileExtensions.ExtractToFile(entries[i], FileNames.Unique(target));
        }
    }

    /// <summary>DLsite のダウンロードの URL からファイルでなく HTML が返った（購入していないか、ログインしていない）。</summary>
    sealed class DlsiteNotPurchasedException(string message) : InvalidOperationException(message);
}
