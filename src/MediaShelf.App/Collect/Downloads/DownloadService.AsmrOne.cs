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

/// <summary>ASMR Online の音声作品の保存。</summary>
public sealed partial class DownloadService
{
    /// <summary>1 つの作品の中で、一度に取るファイルの数。あまり取られていない作品は、置き場所が 1 本ごとの速さを抑えている（2026-12-24 に測った。1 本 20 MB/秒、4 本で 60〜70 MB/秒）。</summary>
    const int AsmrOneTogether = 3;

    /// <summary>ASMR Online の API とファイルを読む代わりに呼ぶ関数（テストで差し替える。アプリでは null）。</summary>
    internal Func<string, CancellationToken, Task<string>>? AsmrOneText { get; init; }

    /// <inheritdoc cref="AsmrOneText"/>
    internal Func<string, string, Action<long>, CancellationToken, Task>? AsmrOneFile { get; init; }

    Task<string> AsmrOneTextAsync(Func<string, string> url, CancellationToken ct) =>
        AsmrOneText is { } fake ? fake(url(AsmrOne.ApiOrigins[0]), ct) : GetAsmrOneTextAsync(url, ct);

    /// <summary>
    /// ASMR Online の作品を保存する。作品の情報とファイルの一覧を API から読み（翻訳版で、ASMR Online に日本語版があれば日本語版）、
    /// ファイルはサイトのフォルダの構成のまま「保存先\作者^作者名\作品名\」に1つずつ置く。
    /// サークル・声優は DLsite のアカウントとして記録し、DLsite でも保存済みとして記録する（二重に保存しないように）。
    /// 再試行では前回の作品のフォルダを使い、取り終えたファイル（大きさが同じもの）は取り直さない。
    /// </summary>
    async Task RunAsmrOneAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        var partials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? workFolder = null;
        try
        {
            job.Detail = "作品の情報を読み込んでいます…";
            var work = AsmrOne.ParseWork(await AsmrOneTextAsync(o => AsmrOne.WorkInfoApi(o, job.Id), ct), job.Id)
                ?? throw new InvalidOperationException("ASMR Online に作品が見つかりませんでした。");
            var asked = work;
            if (asked.JapaneseMissing)
            {
                // 外国語版で、日本語版が ASMR Online にない：外国語版は保存せず、日本語版を DLsite の保存待ちに入れ替える（購入済みなら保存できる）
                SwitchToDlsite(job, asked);
                return;
            }
            if (work.JapaneseId != work.Id)
                work = AsmrOne.ParseWork(await AsmrOneTextAsync(o => AsmrOne.WorkInfoApi(o, asked.JapaneseId), ct), asked.JapaneseId)
                    ?? throw new InvalidOperationException($"日本語版（{asked.JapaneseId}）の情報を読めませんでした。");
            job.Title = work.Title;
            if (job.Thumbnail is null && work.ThumbnailUrl != null) _ = LoadThumbnailAsync(job, work.ThumbnailUrl);
            var files = AsmrOne.ParseTracks(await AsmrOneTextAsync(o => AsmrOne.TracksApi(o, work.Id), ct));
            if (files.Count == 0) throw new InvalidOperationException("ASMR Online にこの作品のファイルがありませんでした。");

            // サークルと声優を DLsite のアカウントとして記録する（作者に登録すると「作者」の画面でつながる。フォルダはサークルだけで決める）
            var dlsiteUrl = Dlsite.WorkUrl(work.Id);
            var accounts = new List<string>();
            if (work.CircleId is { } circle) accounts.Add(circle);
            accounts.AddRange(work.Voices.Select(Dlsite.CreatorAccountId));
            store.RecordItemAccounts(Sources.Dlsite, accounts.Distinct().Select(a => (work.Id, a, (string?)work.Title, (string?)dlsiteUrl, work.ThumbnailUrl)));
            var creatorFolder = CreatorFolders.AsmrOneFolder(store, work)
                ?? throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            // 作品のフォルダ。同じ名前のフォルダがあれば「作品名 (2)」（再試行なら前回のフォルダの続き）
            var folder = job.FileBase is { } fb && string.Equals(fb.Folder, creatorFolder, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(creatorFolder, fb.Base) : null;
            if (folder is null)
            {
                var b = await PickWorkFolderAsync(job, creatorFolder, Dlsite.FolderName(work.AsDlsite()));
                folder = Path.Combine(creatorFolder, b);
            }
            await CreateFolderAsync(folder);
            workFolder = folder;
            var root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";

            job.State = DownloadState.Downloading;
            Raise(job.Source, job.Id);
            var total = files.Sum(f => f.Size);
            var received = new long[files.Count];
            int next = 0, finished = 0;
            Exception? failed = null;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct); // 1 つがだめなら、ほかも止める
            // 画面のスレッドで進む（受け取りと書き込みは裏）ので、数の足し引きはぶつからない
            async Task LaneAsync()
            {
                try
                {
                    while (next < files.Count)
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        var i = next++;
                        await SaveAsync(i, files[i]);
                        received[i] = files[i].Size;
                        finished++;
                        Tell();
                    }
                }
                catch (Exception ex)
                {
                    failed ??= ex;
                    stop.Cancel();
                }
            }
            void Tell()
            {
                job.Progress = Math.Round(Math.Min(1, total > 0 ? received.Sum() / (double)total : finished / (double)files.Count) * 100, 1);
                RaiseProgress(job);
            }
            async Task SaveAsync(int i, AsmrOneFile file)
            {
                var target = Path.GetFullPath(Path.Combine(folder, file.Path));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return; // フォルダの外には書かない
                var saved = await DiskAsync(() =>
                {
                    if (File.Exists(target) && (file.Size == 0 || new FileInfo(target).Length == file.Size)) return true;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    return false;
                });
                if (saved) return; // 前回までに取り終えたファイル
                job.Detail = $"{finished + 1}/{files.Count} をダウンロードしています…（{Path.GetFileName(target)}）";
                RaiseProgress(job);
                var part = target + ".part";
                partials.Add(part);
                await DownloadAsmrOneFileAsync(file.Url, part, bytes =>
                {
                    if (!partials.Contains(part)) return; // 終わったあとに届いた知らせ
                    received[i] = bytes;
                    Tell();
                }, stop.Token);
                await MoveFileAsync(part, target, overwrite: true);
                partials.Remove(part);
            }
            await Task.WhenAll(Enumerable.Range(0, AsmrOneTogether).Select(_ => LaneAsync()));
            if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);

            var name = Dlsite.FolderName(work.AsDlsite());
            var untidy = folder;
            folder = await DiskAsync(() => TidyAsmrOneFolder(job.Id, creatorFolder, name, untidy, files));
            if (folder != untidy) job.FileBase = (creatorFolder, name);
            if (work.ThumbnailUrl is { } thumbUrl)
                await PlaceAsmrOneThumbnailAsync(folder, thumbUrl, ct);

            job.Path = folder;
            job.Progress = 100;
            job.Detail = work.Id != asked.Id ? $"翻訳版（{asked.Id}）の代わりに日本語版（{work.Id}）を保存しました" : null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            store.RecordSaved(Sources.AsmrOne, job.Id, job.Url, job.Title, folder);
            store.RecordSaved(Sources.Dlsite, work.Id, dlsiteUrl, work.Title, folder);
            store.RemoveUnavailable(Sources.AsmrOne, job.Id);
            job.LogId = store.AddDownloadLog(Sources.AsmrOne, job.Id, job.Title, job.Url, folder);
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
            PauseSite(job, "ASMR Online が混み合っているため一時停止しました", BusyWait);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException
                                   or JsonException or FormatException or TaskCanceledException)
        {
            Fail(job, ex is TaskCanceledException ? "時間内に応答がありませんでした。" : ex.Message, ex);
        }
        finally
        {
            foreach (var part in partials) await DeletePartialAsync(part);
            await RemoveEmptyWorkFolderAsync(job, workFolder);
        }
    }

    /// <summary>
    /// ASMR Online の外国語版の保存待ちを、日本語版の DLsite の保存待ちに入れ替える（ASMR Online に日本語版がないとき）。
    /// 外国語版は保存しない。日本語版を購入していなければ、DLsite の保存がエラーになる。
    /// </summary>
    void SwitchToDlsite(DownloadJob job, AsmrOneWork asked)
    {
        var jp = asked.OriginalId!;
        store.RecordEdition(Sources.AsmrOne, asked.Id, jp); // ASMR Online の画面で、回した先の保存の状態を出す
        job.State = DownloadState.Canceled;
        Raise(job.Source, job.Id); // 保存待ちの記録を消す
        Jobs.Remove(job);
        var result = Enqueue(Sources.Dlsite, jp, Dlsite.WorkUrl(jp), null);
        var message = result switch
        {
            EnqueueResult.AlreadySaved => $"「{asked.Title}」の日本語版（{jp}）は保存済みです（外国語版は保存しません）。",
            EnqueueResult.AlreadyQueued => $"「{asked.Title}」の日本語版（{jp}）は DLsite の保存待ちに入っています。",
            _ => $"「{asked.Title}」の日本語版（{jp}）は ASMR Online にないため、DLsite の保存待ちに入れました（購入済みなら保存します。外国語版は保存しません）。",
        };
        Log($"ASMR Online {asked.Id} → DLsite {jp}：{result}");
        Notice?.Invoke(message);
    }

    /// <summary>前回つながった ASMR Online の API の場所（つながらなければ次の場所を試す）。</summary>
    static string asmrOneOrigin = AsmrOne.ApiOrigins[0];

    /// <summary>
    /// ASMR Online の API から読む。つながらない・サイト側のエラー（500 番台）・時間切れなら、ミラーの API を順に試す。
    /// 作品がない（404）ときは試さずに止める。
    /// </summary>
    static async Task<string> GetAsmrOneTextAsync(Func<string, string> url, CancellationToken ct)
    {
        var origins = AsmrOne.ApiOrigins.OrderBy(o => o == asmrOneOrigin ? 0 : 1).ToList();
        Exception? last = null;
        foreach (var origin in origins)
        {
            try
            {
                var text = await GetTextAsync(url(origin), ct);
                asmrOneOrigin = origin;
                return text;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null or >= System.Net.HttpStatusCode.InternalServerError) { last = ex; }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { last = ex; }
        }
        throw last is TaskCanceledException ? new TaskCanceledException("ASMR Online の API から時間内に応答がありませんでした。", last)
            : new HttpRequestException("ASMR Online の API につながりませんでした（ミラーも試しました）。" + (last?.Message is { } m ? $"（{m}）" : ""), last);
    }

    /// <summary>
    /// 保存し終えた ASMR Online の作品のフォルダを整える（2026-11-12 ユーザー希望）。中断などで前にできた同じ作品のフォルダ
    /// （「作品名」「作品名 (1)」…。中身がこの作品のファイルだけのもの）をごみ箱へ移し、今回のフォルダの「 (2)」などを外す。整えたあとのフォルダを返す。
    /// ごみ箱へ移せない・名前を変えられないときは、そのままにして記録だけ残す（保存は失敗にしない）。
    /// </summary>
    string TidyAsmrOneFolder(string id, string creatorFolder, string name, string folder, IReadOnlyList<AsmrOneFile> files)
    {
        try
        {
            var duplicates = AsmrOneFolders.Duplicates(creatorFolder, name, folder, files.Select(f => f.Path));
            if (duplicates.Count > 0)
            {
                if (new MediaShelf.Platform.WindowsRecycleBin().MoveToRecycleBin(duplicates) is { } error)
                    Log($"ASMR Online {id}：前のフォルダをごみ箱へ移せませんでした（{error}）");
                else
                    Log($"ASMR Online {id}：前のフォルダ {string.Join("、", duplicates.Select(Path.GetFileName))} をごみ箱へ移しました");
            }
            var target = Path.Combine(creatorFolder, name);
            if (!string.Equals(Path.GetFileName(folder), name, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(target) && !File.Exists(target))
            {
                Directory.Move(folder, target);
                return target;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"ASMR Online {id}：フォルダを整えられませんでした（{ex.Message}）");
        }
        return folder;
    }

    /// <summary>作品のフォルダに画像がなければ、サイトのサムネイルを「thumbnail.jpg」などとして置く（2026-11-12 ユーザー希望）。取れなくても保存は失敗にしない。</summary>
    async Task PlaceAsmrOneThumbnailAsync(string folder, string url, CancellationToken ct)
    {
        string? partial = null;
        try
        {
            if (!await DiskAsync(() => AsmrOneFolders.HasNoImage(folder))) return;
            var path = AsmrOneFolders.ThumbnailPath(folder, url);
            var part = path + ".part";
            partial = part;
            await DownloadAsmrOneFileAsync(url, part, _ => { }, ct);
            await MoveFileAsync(part, path, overwrite: true);
            partial = null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            Log($"ASMR Online：サムネイルを置けませんでした（{ex.Message}）");
        }
        finally
        {
            await DeletePartialAsync(partial);
        }
    }

    /// <summary>ASMR Online のファイルを1つ取って path に書く。受け取った大きさを report に知らせる。</summary>
    async Task DownloadAsmrOneFileAsync(string url, string path, Action<long> report, CancellationToken ct)
    {
        if (AsmrOneFile is { } fake)
        {
            await fake(url, path, report, ct);
            return;
        }
        Task<HttpResponseMessage> Send(long from, CancellationToken token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Referrer = new Uri("https://asmr.one/");
            if (from > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, null);
            return web.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        using var response = await Send(0, ct);
        ThrowIfFailed(response);
        await ReceiveAsync(response, Send, path, received => _ = dispatcher.BeginInvoke(() => report(received)), "ASMR Online", ct);
    }
}
