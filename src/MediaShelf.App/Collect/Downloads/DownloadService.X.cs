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

/// <summary>X（Twitter）の投稿の動画の保存と、アカウント探し（画像と、まとめて集めた投稿は DownloadService.Posts.cs）。</summary>
public sealed partial class DownloadService
{
    /// <summary>
    /// アプリ内ブラウザ（X タブ）の cookie を、yt-dlp に渡す cookies.txt に書き出す。ログイン状態はサイト画面と共有している。
    /// 書き出したファイルにはログイン情報が入るので、使い終わったら必ず消す。
    /// </summary>
    async Task<(string File, bool LoggedIn)> ExportXCookiesAsync(DownloadJob job)
    {
        var controller = await environment!.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            var manager = controller.CoreWebView2.CookieManager;
            var cookies = new List<NetscapeCookie>();
            foreach (var site in new[] { "https://x.com", "https://twitter.com" })
                foreach (var c in await manager.GetCookiesAsync(site))
                    cookies.Add(new(c.Domain, c.Path, c.IsSecure, c.IsHttpOnly, c.IsSession ? 0 : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds(), c.Name, c.Value));
            var file = Path.Combine(dataFolder, $"x-cookies-{job.Id}.txt");
            await File.WriteAllTextAsync(file, XDownload.ToNetscape(cookies.DistinctBy(c => (c.Domain, c.Path, c.Name))));
            return (file, XDownload.IsLoggedIn(cookies));
        }
        finally
        {
            controller.Close();
        }
    }

    /// <summary>
    /// X の投稿を保存する。まとめて集めたものと画像の投稿は <see cref="SaveXPostAsync"/>、ほかは動画とみて yt-dlp で保存し、動画がなければ画像を探す。
    /// 保存先は「保存先\作者名（登録した作者の名前か X の表示名）\yyyymmdd-投稿ID_番号.拡張子」。
    /// </summary>
    async Task RunXAsync(DownloadJob job)
    {
        var exe = store.GetSetting(SettingKeys.YtDlpPath);
        if (await SaveXPostAsync(job, read: XPosts.IsPhotoUrl(job.Url) || !File.Exists(exe))) return;
        var ct = job.Cancellation.Token;
        string? cookieFile = null;
        try
        {
            if (exe is null || !File.Exists(exe))
                throw new InvalidOperationException("yt-dlp が未設定です。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」で入手してください。");
            // 投稿の URL（x.com/ユーザー名/status/…）から投稿者を記録し、登録した作者につなげる
            if (Uri.TryCreate(job.Url, UriKind.Absolute, out var postUrl) && postUrl.Segments.Length >= 3 && postUrl.Segments[1].Trim('/') != "i"
                && CreatorAccounts.Parse($"https://x.com/{postUrl.Segments[1].Trim('/')}") is { Source: Sources.X } poster)
                store.RecordItemAccounts(Sources.X, [(job.Id, poster.AccountId, job.Title, (string?)job.Url, null)]);
            // 登録した作者の投稿は「保存先\作者名」にそのまま、ほかは「保存先\@tmp\表示名」（yt-dlp がフォルダを作る）
            var creatorFolder = CreatorFolders.FolderOf(store, Sources.X, job.Id);
            var folder = creatorFolder ?? CreatorFolders.TmpRoot(store, Sources.X)
                ?? throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            await CreateFolderAsync(folder);
            ct.ThrowIfCancellationRequested();
            var ffmpeg = store.GetSetting(SettingKeys.FfmpegPath) is { } f && File.Exists(f) ? f : null;
            job.Detail = "yt-dlp で準備しています…";
            (cookieFile, var loggedIn) = await ExportXCookiesAsync(job);

            var (exitCode, error, files, downloaded, _) = await RunYtDlpProcessAsync(job, exe, XDownload.BuildArguments(job.Id, folder, ffmpeg, cookieFile, userFolder: creatorFolder is null));
            if (ct.IsCancellationRequested) { job.State = DownloadState.Canceled; return; }
            if (exitCode != 0)
            {
                if (await StopIfOutOfSpaceAsync(job, DiskSpace.IsDiskFullMessage(error))) return;
                if (error.Length == 0) throw new InvalidOperationException($"yt-dlp がエラーで終了しました（{exitCode}）。");
                var failure = XDownload.Classify(error, loggedIn);
                if (failure.Kind == YtDlpFailureKind.Blocked) { PauseSite(job, failure.Message); return; }
                if (failure.Kind != YtDlpFailureKind.Unavailable) throw new InvalidOperationException(failure.Message);
                if (!failure.Deleted && await SaveXPostAsync(job, read: true)) return; // 動画ではなく、画像の投稿だった
                // 動画のない投稿・削除済みなど、何度やっても取れないもの：完了扱いにして別に管理する
                store.RecordUnavailable(Sources.X, job.Id, job.Title, job.Url, job.Folder, failure.Message);
                job.Error = failure.Message;
                job.Detail = null;
                job.CompletedAt = DateTimeOffset.Now;
                job.State = DownloadState.Unavailable;
                return;
            }

            string? detail = files.Count switch
            {
                0 => "保存できる動画がありませんでした",
                > 1 => $"動画{files.Count}本を保存しました",
                _ => downloaded ? null : "同じ名前のファイルがあるため、ダウンロードしませんでした",
            };
            var file = files.FirstOrDefault();
            job.Path = file;
            job.Progress = 100;
            job.Detail = detail;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            store.RecordSaved(Sources.X, job.Id, job.Url, job.Title, file);
            store.RemoveUnavailable(Sources.X, job.Id);
            job.LogId = store.AddDownloadLog(Sources.X, job.Id, job.Title, job.Url, file);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                   or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        {
            Fail(job, ex.Message, ex);
        }
        finally
        {
            job.CancelDownload = null;
            if (cookieFile != null) try { File.Delete(cookieFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>X のユーザー検索の結果の、ユーザーの欄のリンク（いちばん上から。左のメニューのログイン中のユーザーなどは含めない）。</summary>
    const string XUserCellLinksScript = """
        (() => [...document.querySelectorAll('[data-testid="UserCell"] a[href]')].map(a => a.href))()
        """;

    /// <summary>
    /// X で名前をユーザー検索し、いちばん上のアカウントを返す（2026-11-24 ユーザー希望「作者を登録するときに、自動で X は探して埋めてほしい」）。
    /// 見えないブラウザ（集めるのサイトと同じログインの状態）で開く。ログインしていない・見つからない・ブラウザがまだなら null。
    /// </summary>
    public async Task<AccountRef?> FindXAccountAsync(string name, CancellationToken ct)
    {
        name = name.Trim();
        if (environment is null || name.Length == 0) return null;
        var searchUrl = $"https://x.com/search?q={Uri.EscapeDataString(name)}&src=typed_query&f=user";
        AccountRef? found = null;
        var controller = await environment.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true; // 非表示だと描かないことがあるので、画面の外に置いて表示しておく
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 900);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !WebUrl.IsSameSite(a.Uri, searchUrl)) a.Cancel = true; };
            core.FrameNavigationStarting += (_, a) => { if (!WebUrl.IsSameSite(a.Uri, searchUrl) && !a.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) a.Cancel = true; };
            await NavigateAsync(core, searchUrl, ct);
            for (var i = 0; i < 10 && found is null; i++)
            {
                await Task.Delay(1000, ct);
                var links = JsonSerializer.Deserialize<List<string>>(await core.ExecuteScriptAsync(XUserCellLinksScript)) ?? [];
                found = links.Select(CreatorAccounts.Parse).FirstOrDefault(a => a is { Source: Sources.X });
            }
            Log($"X で「{name}」を探した → {found?.Url ?? "なし"}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or System.Runtime.InteropServices.COMException)
        {
            Log($"X で「{name}」を探せない：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            controller.Close();
        }
        return found;
    }
}
