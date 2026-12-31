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

/// <summary>保存先のファイルの扱い（受け取り・置き場所・一時ファイル・画面の外で行うディスクの操作）。</summary>
public sealed partial class DownloadService
{
    /// <summary>届いた画像を 1 つの PDF にする。入れたファイルと、PDF にできなかったときの説明を返す（元のファイルはまだ消さない）。</summary>
    async Task<(IReadOnlyList<string> Used, string? Note)> MakePawchivePdfAsync(DownloadJob job, string pdf, List<string> pages, CancellationToken ct)
    {
        try
        {
            var used = await DiskAsync(() => PostPdf.FromFiles(pdf, job.Title, pages, PdfProgress(job, pages.Count), ct));
            return (used, null);
        }
        catch (Exception ex) when (PostPdf.IsFailure(ex) && !ct.IsCancellationRequested)
        {
            Log($"PDF にできない {job.Source} {job.Id}：{ex.Message}［{ex.GetType().Name}］");
            return ([], PostPdf.KeptAsIs);
        }
    }

    /// <summary>PDF にしている間の進み具合（裏から呼ばれる）。</summary>
    Action<int> PdfProgress(DownloadJob job, int count)
    {
        long last = 0;
        return n =>
        {
            var now = Environment.TickCount64;
            if (n > 1 && now - last < 200) return;
            last = now;
            _ = dispatcher.BeginInvoke(() =>
            {
                if (job.State != DownloadState.Downloading) return;
                job.Detail = count > 0 ? $"PDF にしています…（{n}/{count}）" : $"PDF にしています…（{n} ページ）";
                RaiseProgress(job);
            });
        };
    }

    /// <summary>別の名前で置いてある画像を、いつもの名前にする。最初の 1 つの場所を返す。</summary>
    static async Task<string?> PlaceStagedAsync(List<(string Staged, string Target)> staged)
    {
        string? first = null;
        while (staged.Count > 0)
        {
            var (from, to) = staged[0];
            await MoveFileAsync(from, to);
            staged.RemoveAt(0);
            first ??= to;
        }
        return first;
    }

    /// <summary>
    /// ブラウザーに書かせる場所。PDF にするもの（<see cref="ChooseTargetAsync"/> が .pdf にした hitomi.la・nhentai の作品）は、zip を別の名前で受け取り、
    /// 届いてから PDF にする（<see cref="FinishZipAsync"/>）。ほかは target のまま。
    /// </summary>
    async Task<string> ArrivingAsync(DownloadJob job, string target)
    {
        if (!BecomesPdf(job, target)) return target;
        var zip = PostPdf.Staged(Path.ChangeExtension(target, ".zip"), job.Id);
        return await DiskAsync(() => FileNames.Unique(zip));
    }

    /// <summary>1 つの作品のページを、1 つの zip で保存するサイトか。</summary>
    static bool ZipsPages(string source) => source is Sources.Hitomi or Sources.Nhentai;

    static bool BecomesPdf(DownloadJob job, string target) => ZipsPages(job.Source) && target.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>届いた zip を PDF にして、保存したものの場所を返す。できなければ zip のまま残す。</summary>
    async Task<string> FinishZipAsync(DownloadJob job, string zip, string pdf)
    {
        var ct = job.Cancellation.Token;
        job.Detail = "PDF にしています…";
        var (path, note) = await DiskAsync(() => PostPdf.FromZip(zip, pdf, job.Title, PdfProgress(job, 0), ct));
        job.Detail = note;
        if (note != null) Log($"PDF にできない {job.Source} {job.Id}");
        return path;
    }

    /// <summary>
    /// ファイルを1つ取って path に書く（files 個のうち index 番目として、全体の進み具合を出す）。書き込みは UI スレッドの外で行う。
    /// </summary>
    /// <param name="referer">配信元が求める Referer（pixiv の画像など）。</param>
    async Task DownloadFileAsync(DownloadJob job, string url, string? referer, string path, int index, int files, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (referer != null) request.Headers.Referrer = new Uri(referer);
        using var response = await web.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        ThrowIfFailed(response);
        var total = response.Content.Headers.ContentLength ?? 0;
        await ReceiveAsync(response, (from, token) =>
        {
            var again = new HttpRequestMessage(HttpMethod.Get, url);
            if (referer != null) again.Headers.Referrer = new Uri(referer);
            again.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, null);
            return web.SendAsync(again, HttpCompletionOption.ResponseHeadersRead, token);
        }, path, received => _ = dispatcher.BeginInvoke(() =>
        {
            var part = total > 0 ? Math.Min(1, received / (double)total) : 0;
            job.Progress = Math.Round((index + part) * 100.0 / files, 1);
            RaiseProgress(job);
        }), $"{job.Source} {job.Id}", ct);
    }

    /// <summary>受け取りの途中で通信が切れたときに、続きから取り直す回数。</summary>
    const int ResumeAttempts = 5;

    /// <summary>
    /// 応答の中身を path に書く。受け取った大きさ（続きから取り直した分を含む）を 250 ミリ秒ごとに report に知らせる。
    /// 途中で通信が切れたら（2026-11-12 ユーザー報告「The response ended prematurely, with at least 29904832 additional bytes expected」）、
    /// 少し待って resume で続き（Range）を頼み、書いたところから続ける。サーバーが続きに応じなければ最初から取り直す。
    /// </summary>
    Task ReceiveAsync(HttpResponseMessage first, Func<long, CancellationToken, Task<HttpResponseMessage>> resume, string path,
        Action<long> report, string label, CancellationToken ct) =>
        ReceiveAsync(first, resume, path, report, line => Log($"{label}：{line}"), TimeSpan.FromSeconds(2), ct);

    /// <param name="log">取り直したことの記録。</param>
    /// <param name="wait">取り直す前に待つ時間（n 回目は n 倍待つ）。</param>
    public static async Task ReceiveAsync(HttpResponseMessage first, Func<long, CancellationToken, Task<HttpResponseMessage>> resume, string path,
        Action<long> report, Action<string> log, TimeSpan wait, CancellationToken ct)
    {
        var response = first;
        var firstWasPage = first.Content.Headers.ContentType?.MediaType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true;
        try
        {
            long have = 0;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var from = have;
                    var current = response;
                    await Task.Run(() => CopyAsync(current, path, from, report, ct), ct);
                    return;
                }
                catch (BrokenTransferException ex) when (attempt < ResumeAttempts)
                {
                    log($"受け取りの途中で通信が切れました（{attempt} 回目。{ex.InnerException?.Message}）。続きから取り直します");
                }
                catch (BrokenTransferException ex)
                {
                    throw new IOException($"通信が途中で切れました（{ResumeAttempts} 回続きから取り直しても受け取れませんでした）。少し待って再試行してください。", ex.InnerException);
                }
                // 続きを頼む（つながらなければ、それも 1 回と数える）
                while (true)
                {
                    await Task.Delay(wait * attempt, ct);
                    have = await DiskAsync(() => File.Exists(path) ? new FileInfo(path).Length : 0);
                    if (!ReferenceEquals(response, first)) response.Dispose();
                    response = first;
                    try
                    {
                        response = await resume(have, ct);
                        break;
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode is null && attempt < ResumeAttempts - 1 && !ct.IsCancellationRequested)
                    {
                        log($"続きを頼めませんでした（{attempt} 回目。{ex.Message}）");
                        attempt++;
                    }
                }
                if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable && have > 0)
                    return; // 書き終えていた
                ThrowIfFailed(response);
                // ファイルの代わりにページ（ログインの画面など）が返ってきたら、ファイルに混ぜずに止める
                if (!firstWasPage && response.Content.Headers.ContentType?.MediaType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
                    throw new IOException("通信が途中で切れたあと、続きを受け取れませんでした（ファイルの代わりにページが返ってきました）。再試行してください。");
                // 続きに応じない（200 で全体を返した）か、頼んだところと違うところから返したときは、最初から書き直す
                if (response.StatusCode != System.Net.HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != have)
                    have = 0;
            }
        }
        finally
        {
            if (!ReferenceEquals(response, first)) response.Dispose();
        }
    }

    /// <summary>応答の中身を path の from バイト目から書く（from が 0 なら作り直す）。読み出しで通信が切れたら BrokenTransferException。</summary>
    static async Task CopyAsync(HttpResponseMessage response, string path, long from, Action<long> report, CancellationToken ct)
    {
        Stream src;
        try { src = await response.Content.ReadAsStreamAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException) { throw new BrokenTransferException(ex); }
        await using var source = src;
        await using var dst = new FileStream(path, from > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true); // まとめて書く（HDD で、ほかの読み書きの合間に細かく割り込まない）
        var buffer = new byte[1 << 16];
        long received = from, lastReport = 0;
        while (true)
        {
            int read;
            try { read = await Services.LiveHttp.ReadLiveAsync(src, buffer, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException) { throw new BrokenTransferException(ex); }
            if (read == 0) break;
            await SaveGate.WaitAsync(ct);
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;
            if (Environment.TickCount64 - lastReport >= 250)
            {
                lastReport = Environment.TickCount64;
                report(received);
            }
        }
    }

    /// <summary>受け取りの途中で通信が切れた（ディスクへの書き込みの失敗とは分ける）。</summary>
    sealed class BrokenTransferException(Exception inner) : Exception(inner.Message, inner);

    static void DeleteQuietly(string? file)
    {
        if (file != null) TryDelete(file);
    }

    /// <summary>
    /// 保存先のファイルの操作（フォルダーを作る・有無を見る・移す・消す・空きを調べる）を、画面のスレッドの外で行う。
    /// 保存の流れは画面のスレッドで進む（一覧がジョブの状態を直接見ているため）ので、そのまま触ると、止まっていた外付けドライブが
    /// 回り出すまで・混んでいるドライブが返すまで、アプリ全体が止まる（2026-12-01 に Pawchive の保存で 71 秒。2026-12-15）。
    /// work の中では、ジョブの状態や Jobs に触らない（画面のスレッドのもの）。
    /// </summary>
    static Task DiskAsync(Action work) => Task.Run(work);

    /// <inheritdoc cref="DiskAsync(Action)"/>
    static Task<T> DiskAsync<T>(Func<T> work) => Task.Run(work);

    static Task CreateFolderAsync(string folder) => DiskAsync(() => { Directory.CreateDirectory(folder); });

    static Task<bool> FileExistsAsync(string path) => DiskAsync(() => File.Exists(path));

    static Task MoveFileAsync(string from, string to, bool overwrite = false) => DiskAsync(() => File.Move(from, to, overwrite));

    /// <summary>途中のファイルを消す（なければ何もしない。消せなくても続ける）。</summary>
    static Task DeletePartialAsync(string? file) => file is null ? Task.CompletedTask : DiskAsync(() => TryDelete(file));

    static void DeleteStaging(string folder, string videoId)
    {
        try
        {
            var staging = YtDlpDownload.StagingFolder(folder, videoId);
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            var root = Path.GetDirectoryName(staging)!;
            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 作品のフォルダーの名前（同じ名前があれば「名前 (2)」）。2026-11-13: 前に失敗して残った空のフォルダーは使い直す
    /// （前は失敗するたびに空のフォルダーが残り、次の保存が「(2)」「(3)」になっていた）。ほかの保存が使っているフォルダーは使わない。
    /// </summary>
    async Task<string> PickWorkFolderAsync(DownloadJob job, string creatorFolder, string name)
    {
        // 選ぶのは 1 つずつ（同時に選ぶと、どちらもまだ作っていない同じ名前を選んでしまう）
        await namingFolder.WaitAsync();
        try
        {
            var used = Jobs.Where(j => j != job && j.IsActive && j.FileBase is { } fb && string.Equals(fb.Folder, creatorFolder, StringComparison.OrdinalIgnoreCase))
                .Select(j => j.FileBase!.Value.Base).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var result = await DiskAsync(() => UnusedFolderName(creatorFolder, name, used));
            job.FileBase = (creatorFolder, result);
            return result;
        }
        finally
        {
            namingFolder.Release();
        }
    }

    /// <summary>作品のフォルダーの名前を選ぶ・空のまま消すのを 1 つずつにする。</summary>
    readonly SemaphoreSlim namingFolder = new(1, 1);

    /// <summary>folder の中で使える名前（使っていれば「名前 (2)」…）。空のフォルダーは使ってよいが、used（ほかの保存が使っている名前）は避ける。</summary>
    public static string UnusedFolderName(string folder, string name, IReadOnlySet<string> used)
    {
        bool Taken(string b)
        {
            if (used.Contains(b)) return true;
            var path = Path.Combine(folder, b);
            return File.Exists(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();
        }
        var result = name;
        for (var i = 2; Taken(result); i++) result = $"{name} ({i})";
        return result;
    }

    /// <summary>保存できなかったとき、作った作品のフォルダーが空なら消す（次の保存で同じ名前を使えるように）。</summary>
    async Task RemoveEmptyWorkFolderAsync(DownloadJob job, string? folder)
    {
        if (folder is null || job.State == DownloadState.Completed) return;
        await namingFolder.WaitAsync();
        try
        {
            // 同じ名前を選んだばかりの保存が、まだ何も置いていないことがある（消すと書けなくなる）
            if (Jobs.Any(j => j != job && j.IsActive && j.FileBase is { } fb && string.Equals(Path.Combine(fb.Folder, fb.Base), folder, StringComparison.OrdinalIgnoreCase))) return;
            var removed = await DiskAsync(() =>
            {
                try
                {
                    if (!Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any()) return false;
                    Directory.Delete(folder);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            });
            if (removed) job.FileBase = null;
        }
        finally
        {
            namingFolder.Release();
        }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 何枚かに分かれる作品のファイル名の元。同じ名前のファイルがあれば番号を付ける。
    /// 同じフォルダへの再試行なら、前回選んだ名前のまま（保存済みのファイルは飛ばし、残りを続けて保存する）。
    /// </summary>
    static async Task<string> PickBaseAsync(DownloadJob job, string folder, string baseName, Func<string, IEnumerable<string>> files)
    {
        if (job.FileBase is { } fb && string.Equals(fb.Folder, folder, StringComparison.OrdinalIgnoreCase)) return fb.Base;
        var b = await DiskAsync(() => FileNames.UniqueBase(folder, baseName, files));
        job.FileBase = (folder, b);
        return b;
    }

    /// <summary>
    /// 保存先のファイルパスを決める。「毎回保存先を選ぶ」ならダイアログを出す。キャンセルなら null。
    /// <paramref name="author"/> は作品のページで分かった作者の表示名（登録した作者につながらないときのフォルダ名）。
    /// 保存先のフォルダーを作る・同じ名前を調べるのは裏で行う（2026-11-22: 完全バックアップ中で E: が混んでいたとき、
    /// 画面のスレッドの Directory.CreateDirectory が 70 秒止まった。crash.log の「画面の停止の場所」）。
    /// </summary>
    async Task<string?> ChooseTargetAsync(DownloadJob job, string extension, string? suggested, string? author = null)
    {
        if (string.IsNullOrEmpty(extension)) extension = ZipsPages(job.Source) ? ".zip" : ".mp4";
        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) && ZipsPages(job.Source) && PostPdf.IsOn(store, job.Source))
        {
            extension = ".pdf"; // zip で届いたあと、PDF にする
            suggested = Path.ChangeExtension(suggested, extension);
        }
        var name = job.Id.Length > 0 ? FileNames.Titled(job.Title, job.Id, extension) : suggested ?? "download" + extension;
        // 登録した作者なら「保存先\作者名」、ほかは「保存先\@tmp\ページの作者名」。作者が分からなければ「保存先\@tmp\サイト名」
        var folder = (job.Id.Length > 0 ? CreatorFolders.FolderOf(store, job.Source, job.Id, author) : null)
            ?? (CreatorFolders.Applies(job.Source) ? CreatorFolders.UnknownFolder(store, job.Source) : null) ?? FileNames.ResolveSaveFolder(store, job.Source);
        if (AsksPath(job))
        {
            var dialog = new SaveFileDialog
            {
                FileName = name,
                Filter = $"{extension.TrimStart('.').ToUpperInvariant()} ファイル|*{extension}|すべてのファイル|*.*",
            };
            // 保存先が存在すれば、その下のサイト名のフォルダを作って最初に開く
            if (folder != null && FileNames.ResolveFolder(store, job.Source) is { } root && await DiskAsync(() => Directory.Exists(root)))
            {
                await CreateFolderAsync(folder);
                dialog.InitialDirectory = folder;
            }
            return dialog.ShowDialog(Services.WpfDialogService.FrontWindow) == true ? dialog.FileName : null;
        }
        if (folder is null) throw new InvalidOperationException("保存先が未設定です。");
        return await DiskAsync(() =>
        {
            Directory.CreateDirectory(folder);
            return FileNames.Unique(Path.Combine(folder, name));
        });
    }

    /// <summary>スマホから頼まれた作品（提供元・作品 ID）。PC の前にいないので、保存先の窓は出さずに決まった所へ入れる（2026-12-17）。</summary>
    internal HashSet<(string Source, string Id)> FromPhone { get; } = [];

    /// <summary>保存のたびに保存先を聞くか。スマホから頼まれたもの・窓を出さずに動いている間（スマホのために起こした本体）は聞かない。</summary>
    bool AsksPath(DownloadJob job) => store.GetSetting(SettingKeys.AskSavePath) == "true" && !FromPhone.Contains((job.Source, job.Id))
        && !(Application.Current is { } app && app.Dispatcher.CheckAccess() && app.MainWindow is MainWindow { IsVisible: false });
}
