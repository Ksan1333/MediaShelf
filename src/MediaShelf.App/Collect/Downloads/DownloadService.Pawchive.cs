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

/// <summary>Pawchive の投稿の保存（本文・添付・PDF へのまとめ）。</summary>
public sealed partial class DownloadService
{
    /// <summary>
    /// Pawchive は投稿の API からファイルの一覧を読み、サイトのダウンロードリンクと同じ配信元から1つずつ保存する。
    /// 保存先は「保存先\作者名\yyyymmdd-タイトル_番号.拡張子」。同じ名前のファイルがあれば「yyyymmdd-タイトル (2)_番号」のように番号を付ける。
    /// </summary>
    async Task RunPawchiveAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? partial = null;
        var asPdf = PostPdf.IsOn(store, Sources.Pawchive); // 途中で設定を変えても、この投稿は初めの形のまま保存する
        var staged = new List<(string Staged, string Target)>(); // PDF にするまで別の名前で置いてある画像
        try
        {
            var baseFolder = CreatorFolders.TmpRoot(store, Sources.Pawchive)
                ?? throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            job.Detail = "投稿の情報を読み込んでいます…";
            // 2026-11-12: Pawchive は一瞬だけ 404 を返すことがあるので、少し待ってやり直す（再試行すると通る、とユーザー指摘）
            void Retrying(int n) { job.Detail = $"取得できなかったため、少し待ってやり直しています（{n}回目）…"; RaiseProgress(job); }
            var post = Pawchive.ParsePost(await TransientRetry.RunAsync(() => PawchiveTextAsync(Pawchive.PostApiUrl(job.Id), ct), ct, Retrying), job.Id);
            string? creator = null;
            try { creator = Pawchive.ParseCreatorName(await PawchiveTextAsync(Pawchive.ProfileApiUrl(job.Id), ct)); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException) { } // 作者名が取れなければ、作者IDのフォルダにする
            job.Title = post.Title;
            RememberInfo(job, PageInfo.Of(post));
            if (job.Thumbnail is null && post.ThumbnailUrl != null) _ = LoadThumbnailAsync(job, post.ThumbnailUrl);
            if (post.Files.Count == 0 && post.Deferred > 0)
                throw new InvalidOperationException($"添付ファイル（{post.Deferred}件）がまだサイトに取り込まれていません。時間をおいて再試行してください。");
            if (post.Files.Count == 0)
            {
                // 2026-11-14 ユーザー希望「保存できるファイルがありませんの時はスキップしてください」: 文章だけの投稿などは失敗にせず、
                // 飛ばして完了にする。保存済みとして覚え、作者の投稿をまとめて取るときにまた並べない（ファイルがないので保存の記録には足さない）
                job.Path = null;
                job.Progress = 100;
                job.Detail = "保存できるファイルがない投稿のため飛ばしました";
                job.CompletedAt = DateTimeOffset.Now;
                job.State = DownloadState.Completed;
                store.RecordSaved(Sources.Pawchive, job.Id, job.Url, job.Title, null);
                store.RemoveUnavailable(Sources.Pawchive, job.Id);
                return;
            }

            // 登録した作者なら「保存先\作者名」、ほかは「保存先\@tmp\投稿者名」。投稿者名が分からなければ「保存先\@tmp\投稿者ID」
            var folder = CreatorFolders.FolderOf(store, Sources.Pawchive, job.Id, creator) ?? Path.Combine(baseFolder, Pawchive.CreatorFolder(creator, job.Id));
            await CreateFolderAsync(folder);
            job.State = DownloadState.Downloading;
            Raise(job.Source, job.Id);

            // 同じ名前のファイル（同じタイトルの別の投稿）があれば「元 (2)_1.jpg」のように番号を付ける。再試行なら前回の名前の続き
            var baseName = Pawchive.BaseName(post.Date, post.Title == job.Id ? null : post.Title, job.Id);
            string Named(PawchiveFile f, string b) => f.FileName.StartsWith(baseName, StringComparison.Ordinal) ? b + f.FileName[baseName.Length..] : f.FileName;
            var fileBase = await PickBaseAsync(job, folder, baseName, b => post.Files.Select(f => Named(f, b)).Append(Pawchive.PdfName(b))
                // PDF の名前には番号の桁がないので、桁の違う別の投稿の画像とも重ならないようにする
                .Concat(asPdf ? [$"{b}_1.x", $"{b}_01.x", $"{b}_001.x"] : []));

            int saved = 0, existed = 0, missing = 0;
            string? first = null;
            HttpRequestException? lastMissing = null;
            var pages = new List<string>(); // PDF に入れる画像（投稿の順）
            for (var i = 0; i < post.Files.Count; i++)
            {
                var f = post.Files[i] with { FileName = Named(post.Files[i], fileBase) };
                var target = Path.Combine(folder, f.FileName);
                var page = asPdf && FileClassifier.Classify(target) == FileCategory.Image;
                if (await FileExistsAsync(target)) { existed++; first ??= target; if (page) pages.Add(target); continue; }
                var arriving = page ? PostPdf.Staged(target, job.Id) : target;
                if (page && await FileExistsAsync(arriving)) { saved++; pages.Add(arriving); staged.Add((arriving, target)); continue; }
                job.Detail = $"{i + 1}/{post.Files.Count}：{f.FileName}";
                job.Progress = i * 100.0 / post.Files.Count;
                RaiseProgress(job);

                partial = target + ".part";
                var part = partial;
                try
                {
                    // 一度ないと分かった投稿では、ほかのファイルも配信されていないことが多いので、待ってやり直すのは 1 回だけにする
                    await TransientRetry.RunAsync(() => PawchiveFile is { } fake ? fake(f.Url, part, ct) : DownloadFileAsync(job, f.Url, null, part, i, post.Files.Count, ct), ct, Retrying,
                        missing > 0 ? MissingFileRetryDelays : null);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // 2026-11-12: 投稿の情報は取れるのに、元のファイルだけどの配信元でも 404 になることがある（サイトにはサムネイルだけ出る）。
                    // 2026-11-13 ユーザー了承: 投稿の途中で止めず、ないファイルは飛ばして取れるものはすべて保存する
                    await DeletePartialAsync(part);
                    partial = null;
                    missing++;
                    lastMissing = ex;
                    continue;
                }
                await MoveFileAsync(part, arriving);
                partial = null;
                if (page) { pages.Add(arriving); staged.Add((arriving, target)); }
                else first ??= target;
                saved++;
            }
            string? pdfNote = null, made = null;
            if (missing == 0 && pages.Count > 0)
            {
                var pdf = Path.Combine(folder, Pawchive.PdfName(fileBase));
                (var used, pdfNote) = await MakePawchivePdfAsync(job, pdf, pages, ct);
                if (used.Count > 0)
                {
                    made = pdf;
                    staged.RemoveAll(s => used.Contains(s.Staged));
                    await DiskAsync(() => used.ToList().ForEach(TryDelete));
                }
            }
            // PDF に入らなかったもの（動く GIF など）と、PDF にしなかったときの画像は、いつもの名前にする
            var kept = await PlaceStagedAsync(staged);
            first = made ?? new[] { first, kept }.OfType<string>().Min(StringComparer.OrdinalIgnoreCase); // 番号のいちばん若いもの
            if (missing > 0)
                // 投稿が消えたのではなく Pawchive 側の配信の問題なので、そう伝える。保存済みにはしない（再試行でないファイルだけを取る）
                throw new PawchiveFilesMissingException(Pawchive.FileMissingMessage(missing, post.Files.Count, saved + existed), lastMissing);

            var notes = new List<string> { $"{post.Files.Count}ファイル" };
            if (existed > 0) notes.Add($"前回保存した{existed}件は飛ばしました");
            if (post.Deferred > 0) notes.Add($"サイトに未取り込みの添付{post.Deferred}件は保存できませんでした");
            if (pdfNote != null) notes.Add(pdfNote);
            job.Path = first;
            job.Progress = 100;
            job.Detail = string.Join("・", notes);
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            store.RecordSaved(Sources.Pawchive, job.Id, job.Url, job.Title, first);
            store.RemoveUnavailable(Sources.Pawchive, job.Id);
            job.LogId = store.AddDownloadLog(Sources.Pawchive, job.Id, job.Title, job.Url, first);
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
            // アクセスが多すぎると言われている間は、続けても失敗するだけなので Pawchive の保存を一時停止する
            PauseSite(job, "Pawchive が混み合っているため一時停止しました", BusyWait);
        }
        catch (PawchiveFilesMissingException ex)
        {
            // 2026-11-13 ユーザー了承: ファイルが Pawchive に入るまでは何度試しても同じなので、自動ではやり直さない（「すべて再試行」で試せる）
            Fail(job, ex.Message, ex, retry: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException
                                   or JsonException or FormatException or TaskCanceledException)
        {
            Fail(job, ex is TaskCanceledException ? "時間内に応答がありませんでした。" : ex.Message, ex);
        }
        finally
        {
            await DeletePartialAsync(partial);
            // 取りやめたら残さない。一時停止・失敗なら、続きから使う（使わなければ、次に起動したときに片付く）
            if (job.State == DownloadState.Canceled && !job.PauseRequested)
                foreach (var (file, _) in staged) await DeletePartialAsync(file);
        }
    }

    /// <summary>Pawchive の API とファイルを読む代わりに呼ぶ関数（テストで差し替える。アプリでは null）。</summary>
    internal Func<string, CancellationToken, Task<string>>? PawchiveText { get; init; }

    /// <inheritdoc cref="PawchiveText"/>
    internal Func<string, string, CancellationToken, Task>? PawchiveFile { get; init; }

    Task<string> PawchiveTextAsync(string url, CancellationToken ct) => PawchiveText is { } fake ? fake(url, ct) : GetTextAsync(url, ct);

    /// <summary>Pawchive の作者の一覧（JSON）を取る。</summary>
    public static Task<string> GetPawchiveCreatorsJsonAsync(CancellationToken ct) => GetTextAsync(Pawchive.Origin + "/api/v1/creators", ct);

    /// <summary>Pawchive の投稿のファイルの一部（または全部）が配信元になかった（取れたものは保存済み）。自動ではやり直さない。</summary>
    sealed class PawchiveFilesMissingException(string message, Exception? inner)
        : HttpRequestException(message, inner, System.Net.HttpStatusCode.NotFound);

    /// <summary>投稿の中で一度ファイルがなかったあとは、待ってやり直すのは 1 回だけ（2 秒）。</summary>
    static readonly IReadOnlyList<TimeSpan> MissingFileRetryDelays = [TimeSpan.FromSeconds(2)];
}
