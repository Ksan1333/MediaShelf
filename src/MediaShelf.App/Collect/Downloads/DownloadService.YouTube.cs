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

/// <summary>yt-dlp を使う保存（YouTube など）。</summary>
public sealed partial class DownloadService
{
    static readonly TimeSpan IntervalBetweenYouTube = TimeSpan.FromSeconds(10);

    /// <summary>YouTube は yt-dlp で保存する（窓は出さない）。保存先は「YouTube の保存先\再生リスト名」。</summary>
    async Task RunYtDlpAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? cookieCopy = null;
        try
        {
            var exe = store.GetSetting(SettingKeys.YtDlpPath);
            if (exe is null || !File.Exists(exe))
                throw new InvalidOperationException("yt-dlp が未設定です。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」で入手してください。");
            var baseFolder = FileNames.ResolveFolder(store, Sources.YouTube)
                ?? throw new InvalidOperationException("YouTube の保存先が未設定です。YouTube 画面か「設定」で指定してください。");
            var folder = YtDlpDownload.PlaylistFolder(baseFolder, job.Folder);
            var template = store.GetSetting(SettingKeys.YouTubeTemplate) is { } t && YtDlpDownload.IsValidTemplate(t, out _)
                ? t : YtDlpDownload.DefaultTemplate;
            var ffmpeg = store.GetSetting(SettingKeys.FfmpegPath) is { } f && File.Exists(f) ? f : null;
            // 同じ名前のファイルがあるとき：既定はダウンロードしない（yt-dlp の動き）。「番号を付けて保存」なら作業フォルダに保存してから番号付きで移す
            var numbered = store.GetSetting(SettingKeys.YouTubeOnExisting) == "number";
            // 保存済みの動画の再ダウンロード（2026-11-15 ユーザー報告「過去にダウンロードした動画を再ダウンロードしようとすると…弾かれてしまう」）：
            // 作業フォルダに保存し、できあがってから、同じ名前の前のファイルをごみ箱へ移して置き換える（途中で失敗しても前のファイルは残る）
            var staged = numbered || job.Redownload;
            var target = staged ? YtDlpDownload.StagingFolder(folder, job.Id) : folder;
            await DiskAsync(() =>
            {
                Directory.CreateDirectory(target);
                if (staged) new DirectoryInfo(Path.GetDirectoryName(target)!).Attributes |= FileAttributes.Hidden;
            });
            ct.ThrowIfCancellationRequested();
            job.Detail = "yt-dlp で準備しています…";

            // 年齢制限などのための cookie。cookies.txt は yt-dlp が終了時に書き換えるので、写しを渡して終わったら消す
            string? cookieBrowser = null;
            var cookieMode = store.GetSetting(SettingKeys.YouTubeCookies);
            if (cookieMode == "file")
            {
                var original = store.GetSetting(SettingKeys.YouTubeCookiesFile);
                if (original is null || !await FileExistsAsync(original))
                    throw new InvalidOperationException("cookies.txt が見つかりません。「設定」の「YouTube のログイン（cookie）」で指定し直してください。");
                var copy = Path.Combine(dataFolder, $"cookies-{job.Id}.txt");
                cookieCopy = copy;
                await DiskAsync(() => File.Copy(original, copy, overwrite: true));
            }
            else if (cookieMode == YtDlpDownload.AppBrowserCookies)
            {
                // MediaShelf のブラウザでログインした YouTube の cookie を書き出す（ログイン情報なので、終わったら finally で消す）
                if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
                var cookies = await GetCookiesAsync(YtDlpDownload.CookieSite);
                if (!YtDlpDownload.IsLoggedIn(cookies))
                    throw new InvalidOperationException("MediaShelf のブラウザで YouTube にログインしていません。「設定」の「YouTube のログイン（cookie）」の「YouTube にログイン」からログインして、「再開」してください。");
                cookieCopy = Path.Combine(dataFolder, $"cookies-{job.Id}.txt");
                await File.WriteAllTextAsync(cookieCopy, XDownload.ToNetscape(cookies), ct);
            }
            else cookieBrowser = cookieMode;
            var usedCookies = YtDlpDownload.UsesCookies(cookieMode);

            var japaneseAudio = store.GetSetting(SettingKeys.YouTubeJapaneseAudio) != "false";
            var (exitCode, error, files, downloaded, info) = await RunYtDlpProcessAsync(job, exe,
                YtDlpDownload.BuildArguments(job.Id, target, template, ffmpeg, job.Redownload ? null : YtDlpDownload.OwnArchive(dataFolder),
                    cookieCopy, cookieBrowser, alsoJapanese: japaneseAudio, audioOnly: job.AudioOnly));
            if (ct.IsCancellationRequested) { job.State = DownloadState.Canceled; return; }
            if (exitCode != 0)
            {
                // 容量不足（エラー文で分かったとき、または失敗した時点で空きが 2 GB を下回っているとき）は、失敗にせず一時停止する
                if (await StopIfOutOfSpaceAsync(job, DiskSpace.IsDiskFullMessage(error))) return;
                if (error.Length == 0) throw new InvalidOperationException($"yt-dlp がエラーで終了しました（{exitCode}）。");
                var failure = YtDlpErrors.Classify(error, usedCookies);
                // YouTube から制限されている間は、続けても全部失敗して制限が長引くだけなので、YouTube の保存を一時停止する
                if (failure.Kind == YtDlpFailureKind.Blocked) { PauseSite(job, failure.Message); return; }
                if (failure.Kind != YtDlpFailureKind.Unavailable) throw new InvalidOperationException(failure.Message);
                // 何度やっても取れないもの：失敗として完了扱いにし、別に管理する（保存記録には入れない）。
                // 削除済みだけは archive にも記録して候補から外す。非公開は公開に戻ることがあるので archive には入れない
                var message = failure.Message;
                if (failure.Deleted)
                {
                    ArchiveFile.AppendYouTubeIds(YtDlpDownload.OwnArchive(dataFolder), [job.Id]);
                    message += "（archive に記録しました）";
                }
                store.RecordUnavailable(Sources.YouTube, job.Id, job.Title, job.Url, job.Folder, message);
                job.Error = message;
                job.Detail = null;
                job.CompletedAt = DateTimeOffset.Now;
                job.State = DownloadState.Unavailable;
                if (staged) await DiskAsync(() => DeleteStaging(folder, job.Id));
                return;
            }

            string? detail = null;
            if (files.Count == 0) detail = "保存の記録があるため、ダウンロードしませんでした";
            else if (staged)
            {
                (files, detail) = await DiskAsync(() => PlaceStagedFiles(job.Id, files, folder, job.Redownload));
                // 履歴を見ずに保存したので、MediaShelf の保存履歴にも記録しておく（もともと記録があれば何もしない）
                if (job.Redownload) ArchiveFile.AppendYouTubeIds(YtDlpDownload.OwnArchive(dataFolder), [job.Id]);
            }
            else if (!downloaded) detail = "同じ名前のファイルがあるため、ダウンロードしませんでした";
            if (files.Count > 1)
                detail = string.Join("　", new[] { $"{files.Count}本保存しました（{string.Join("・", files.Select(LanguageTag))}）", detail }.Where(s => s != null));
            // 保存記録・履歴は1本目（日本語版があれば日本語版）を代表にする
            var file = files.FirstOrDefault();
            job.Path = file;
            job.Progress = 100;
            job.Detail = detail;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            RememberInfo(job, info);
            store.RecordSaved(Sources.YouTube, job.Id, job.Url, job.Title, file);
            store.RemoveUnavailable(Sources.YouTube, job.Id);
            job.LogId = store.AddDownloadLog(Sources.YouTube, job.Id, job.Title, job.Url, file);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Fail(job, ex.Message, ex);
        }
        finally
        {
            job.CancelDownload = null;
            if (cookieCopy != null) try { File.Delete(cookieCopy); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            // キャンセルしたときは作業フォルダの途中のファイルを消す（一時停止なら再開で続きから使うので残す）
            if (job.State == DownloadState.Canceled && !job.PauseRequested && FileNames.ResolveFolder(store, Sources.YouTube) is { } b)
                await DiskAsync(() => DeleteStaging(YtDlpDownload.PlaylistFolder(b, job.Folder), job.Id));
        }
    }

    /// <summary>
    /// 作業フォルダーに保存したファイルを folder へ移し、作業フォルダーを消す。移したあとの場所と、一覧に出す説明を返す。
    /// 再ダウンロードなら、同じ名前の前のファイルをごみ箱へ移してから置く。裏のスレッドで呼ぶ（ごみ箱へ移すのに秒単位でかかることがある）。
    /// </summary>
    (List<string> Files, string? Detail) PlaceStagedFiles(string id, IReadOnlyList<string> staged, string folder, bool replace)
    {
        var placed = new List<string>();
        string? detail = null;
        foreach (var from in staged)
        {
            var same = Path.Combine(folder, Path.GetFileName(from));
            if (replace && File.Exists(same))
            {
                if (new MediaShelf.Platform.WindowsRecycleBin().MoveToRecycleBin([same]) is { } recycleError)
                    Log($"YouTube {id}：前のファイルをごみ箱へ移せませんでした（{recycleError}）");
                else detail = "前のファイルをごみ箱へ移して置き換えました";
            }
            var final = FileNames.Unique(same);
            if (Path.GetFileName(final) != Path.GetFileName(from)) detail = "同じ名前のファイルがあったため、番号を付けました";
            File.Move(from, final);
            placed.Add(final);
        }
        DeleteStaging(folder, id);
        return (placed, detail);
    }

    /// <param name="Files">保存したファイル（複数出ることがある。同じ名前は1つにまとめる）。</param>
    /// <param name="Downloaded">進み具合が一度でも出たか。出ずにファイル名だけ出たら、同じ名前のファイルが既にあった。</param>
    public sealed record YtDlpRun(int ExitCode, string Error, List<string> Files, bool Downloaded, PageInfo? Info = null);

    /// <summary>yt-dlp を動かす代わりに呼ぶ関数（テストで差し替える。アプリでは null）。</summary>
    public Func<DownloadJob, IReadOnlyList<string>, Task<YtDlpRun>>? YtDlpRunner { get; init; }

    /// <summary>yt-dlp を窓を出さずに動かし、進み具合・タイトル・保存したファイルを読み取る（YouTube と X で共通）。</summary>
    async Task<YtDlpRun> RunYtDlpProcessAsync(DownloadJob job, string exe, IEnumerable<string> arguments)
    {
        if (YtDlpRunner is { } runner) return await runner(job, [.. arguments]);
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("yt-dlp を起動できませんでした。");
        lock (processes) processes.Add(process);
        try { return await ReadYtDlpAsync(job, process); }
        finally { lock (processes) processes.Remove(process); }
    }

    /// <summary>動かしている yt-dlp（終了時に止める。止めないとアプリを閉じても裏で保存を続け、次の起動の分と重なる）。</summary>
    readonly HashSet<Process> processes = [];

    /// <summary>アプリの終了時に、動いている yt-dlp と ffmpeg を止める。待機中・処理中の作品は次の起動で続きから処理する。</summary>
    public void StopProcesses()
    {
        lock (processes)
            foreach (var p in processes)
                try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }

    async Task<YtDlpRun> ReadYtDlpAsync(DownloadJob job, Process process)
    {
        job.CancelDownload = () => { try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { } };
        if (job.Cancellation.IsCancellationRequested) job.CancelDownload();

        var error = "";
        var stderr = Task.Run(async () =>
        {
            string? l;
            while ((l = await process.StandardError.ReadLineAsync()) != null)
                if (l.StartsWith("ERROR:", StringComparison.Ordinal)) error = l[6..].Trim();
        });
        var files = new List<string>();
        string? line;
        var downloaded = false;
        PageInfo? info = null;
        while ((line = await process.StandardOutput.ReadLineAsync()) != null)
        {
            if (YtDlpDownload.ParseProgress(line) is { } p)
            {
                downloaded = true;
                job.Detail = p.Detail.Length > 0 ? p.Detail : null;
                job.Progress = p.Percent;
                if (job.State != DownloadState.Downloading) { job.State = DownloadState.Downloading; Raise(job.Source, job.Id); }
                else RaiseProgress(job);
            }
            else if (line.StartsWith(YtDlpDownload.FilePrefix + " ", StringComparison.Ordinal))
            {
                var printed = line[(YtDlpDownload.FilePrefix.Length + 1)..].Trim();
                if (!files.Contains(printed, StringComparer.OrdinalIgnoreCase)) files.Add(printed);
            }
            else if (line.StartsWith(YtDlpDownload.TitlePrefix + " ", StringComparison.Ordinal))
            {
                var printed = line[(YtDlpDownload.TitlePrefix.Length + 1)..].Trim();
                if (printed.Length > 0 && printed != "NA" && job.Title.StartsWith("ID ", StringComparison.Ordinal)) { job.Title = printed; Raise(job.Source, job.Id); }
            }
            else if (line.StartsWith(YtDlpDownload.InfoPrefix + " ", StringComparison.Ordinal))
            {
                if (line[(YtDlpDownload.InfoPrefix.Length + 1)..].Split('|', 2) is [var day, var channel]) info = PageInfo.OfVideo(channel, day);
            }
            else if (YtDlpDownload.ParsePostProcess(line) is { } step)
            {
                // 後処理の間は進捗が出ないので、何をしているかと始めた時刻を出す（進捗バーは流れる表示にする）
                job.Detail = $"{step}（{DateTime.Now:HH:mm} 開始。大きい動画は時間がかかります）";
                job.Progress = -1;
                if (job.State != DownloadState.Downloading) { job.State = DownloadState.Downloading; Raise(job.Source, job.Id); }
                else RaiseProgress(job);
            }
        }
        await stderr;
        await process.WaitForExitAsync(CancellationToken.None);
        return new(process.ExitCode, error, files, downloaded, info);
    }
}
