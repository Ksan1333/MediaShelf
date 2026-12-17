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

/// <summary>作者のページで見つけたアイコンの URL と、プロフィールに載っているリンク。</summary>
public sealed record CreatorPageInfo(string? Avatar, List<string> Links);

/// <summary>Unavailable：以前「取得できない」と分かった作品（再試行ボタンからなら、もう一度試せる）。</summary>
public enum EnqueueResult { Added, AlreadyQueued, AlreadySaved, Unavailable }

/// <summary>
/// 利用者が「保存」を押した作品を 1 件ずつ保存する。ログイン状態を共有した見えないブラウザで作品ページを開き、
/// サイト公式のダウンロードリンク／ボタンを使う。一覧の巡回や一括取得は行わない。
/// </summary>
public sealed partial class DownloadService(Store store, Dispatcher dispatcher, ThumbnailCache thumbs, string dataFolder)
{
    static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(60);
    static readonly TimeSpan IntervalBetweenJobs = TimeSpan.FromSeconds(2);
    /// <summary>混み合っていると言われたサイトで、作品の間に足す待ち時間。</summary>
    readonly Dictionary<string, TimeSpan> slowdown = [];

    /// <summary>保存を始める前に、提供元の入れ先のフォルダーを用意する（MediaShelf のメディアに足す。2026-12-17）。</summary>
    public Func<string, Task>? EnsureFolder { get; init; }

    CoreWebView2Environment? environment;
    IntPtr hostWindow;
    readonly Dictionary<string, int> runningBySource = new();

    /// <summary>いま動いているダウンロードの数（画面が止まったときの見張りの記録に出す。2026-11-20。UiStallMonitor）。</summary>
    public static int Running => Volatile.Read(ref running);
    static int running;

    /// <summary>新しい順。以前の起動で完了したものは履歴から読み込む。</summary>
    /// <summary>一時停止中の提供元。再起動しても保つ。</summary>
    readonly HashSet<string> paused = new((store.GetSetting(SettingKeys.PausedSources) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries));

    public ObservableCollection<DownloadJob> Jobs { get; } = Load(store, thumbs);

    /// <summary>完了の履歴と、前回終了時に保存待ち・処理中だった作品（待機中に戻して続きから処理する）を読み込む。</summary>
    static ObservableCollection<DownloadJob> Load(Store store, ThumbnailCache thumbs)
    {
        var jobs = new ObservableCollection<DownloadJob>(store.GetDownloadLog().Select(DownloadJob.FromLog));
        foreach (var u in store.GetUnavailable()) jobs.Add(DownloadJob.FromUnavailable(u));
        foreach (var q in store.GetQueued())
        {
            // 対応をやめたサイト（Supjav など）の保存待ちは捨てる
            if (!Sources.Downloadable.Contains(q.Source)) { store.RemoveQueued(q.Source, q.ExternalId); continue; }
            // 保存済みになった作品は捨てる（保存済みの動画の再ダウンロードは除く）
            if (!q.Options.HasFlag(DownloadOptions.Redownload) && store.GetItem(q.Source, q.ExternalId)?.Saved == true)
            { store.RemoveQueued(q.Source, q.ExternalId); continue; }
            var restored = new DownloadJob(q.Source, q.ExternalId, q.Url, q.Title) { Persisted = true, Folder = q.Folder, Options = q.Options };
            if (q.Error is { } error)
            {
                // 2026-11-14 ユーザー希望「ソフトを再起動するとエラーの投稿が消えてしまうのやめてほしい」: エラーのまま戻す（自動では始めない）
                restored.Error = error;
                restored.CompletedAt = q.FailedAt;
                restored.State = DownloadState.Failed;
                restored.PersistedFailed = true;
            }
            jobs.Insert(0, restored);
        }
        foreach (var j in jobs) { var job = j; job.ThumbnailLoader = () => thumbs.TryLoad(job.Source, job.Id); }
        var paused = (store.GetSetting(SettingKeys.PausedSources) ?? "").Split(',');
        foreach (var j in jobs) j.SitePaused = paused.Contains(j.Source);
        return jobs;
    }

    /// <summary>作品の状態（待機中・処理中・完了など）が変わったとき（提供元, ID）。進み具合だけの変化では呼ばない。</summary>
    public event Action<string, string>? Changed;

    /// <summary>進み具合が変わったとき（1件につき1秒に1回まで）。一覧の表示はバインドで更新されるので、サイト上のボタン用。</summary>
    public event Action<string, string>? ProgressChanged;

    void RaiseProgress(DownloadJob job)
    {
        var now = Environment.TickCount64;
        if (now - job.LastProgressTick < 1000) return;
        job.LastProgressTick = now;
        ProgressChanged?.Invoke(job.Source, job.Id);
    }

    public void Attach(CoreWebView2Environment env, IntPtr hwnd)
    {
        // アプリを閉じたら外の道具も止める（App がないとき・ほかのスレッドの App のとき（テスト）は付けない。集めるの画面も同じものを付けている）
        if (environment is null && Application.Current is { } app && app.CheckAccess()) app.Exit += (_, _) => StopProcesses();
        environment = env;
        hostWindow = hwnd;
        Pump();
    }

    public DownloadJob? Find(string source, string id) => Jobs.FirstOrDefault(j => j.Source == source && j.Id == id);

    /// <summary>
    /// 保存済みか。ASMR Online の作品は DLsite の作品番号で見分けるので、DLsite で保存した作品も保存済みとみなす
    /// （ASMR Online で保存した作品は DLsite でも保存済みとして記録する）。
    /// </summary>
    public bool IsSaved(string source, string id) =>
        store.GetItem(source, id)?.Saved == true || (source == Sources.AsmrOne && store.GetItem(Sources.Dlsite, id)?.Saved == true);

    /// <param name="thumbnailUrl">一覧で見えていたサムネイルの URL（任意）。</param>
    /// <param name="folder">保存先のサブフォルダ（YouTube の再生リスト名）。</param>
    /// <param name="force">保存済み・取得できないと分かった作品も並べる。保存済みの YouTube の動画なら再ダウンロードになる。</param>
    /// <param name="audioOnly">YouTube の音声だけを保存する。</param>
    /// <param name="redownload">
    /// YouTube の再ダウンロードにする（保存の記録がなく archive.txt にだけある動画も、履歴で飛ばさずに取り直す）。force と一緒に使う。
    /// </param>
    public EnqueueResult Enqueue(string source, string id, string url, string? title, bool force = false, string? thumbnailUrl = null, string? folder = null,
        bool audioOnly = false, bool redownload = false)
    {
        var existing = Find(source, id);
        if (existing is { IsActive: true, Withdrawn: true })
        {
            // 取りやめて止まるのを待っている間に、また「保存」を押した: 止まったら待機中に戻して、最初から保存する（一時停止と同じ道）
            existing.Withdrawn = false;
            existing.PauseRequested = true;
            Raise(source, id);
            return EnqueueResult.Added;
        }
        if (existing is { IsActive: true }) return EnqueueResult.AlreadyQueued;
        var saved = IsSaved(source, id);
        if (!force && saved) return EnqueueResult.AlreadySaved;
        if (!force && existing is { State: DownloadState.Unavailable }) return EnqueueResult.Unavailable;
        if (existing is { State: not DownloadState.Completed }) Jobs.Remove(existing);
        var options = (source == Sources.YouTube && audioOnly ? DownloadOptions.AudioOnly : DownloadOptions.None)
            | (source == Sources.YouTube && force && (saved || redownload) ? DownloadOptions.Redownload : DownloadOptions.None);
        var job = new DownloadJob(source, id, url, string.IsNullOrWhiteSpace(title) ? null : title)
        {
            Folder = folder, Options = options, SitePaused = paused.Contains(source),
            AddedAt = existing is { State: DownloadState.Failed or DownloadState.Canceled } ? existing.AddedAt : DateTimeOffset.Now,
        };
        Jobs.Insert(0, job);
        _ = LoadThumbnailAsync(job, thumbnailUrl);
        Raise(source, id);
        Pump();
        return EnqueueResult.Added;
    }

    async Task LoadThumbnailAsync(DownloadJob job, string? imageUrl)
    {
        if (job.Thumbnail != null) return;
        var image = await thumbs.GetAsync(job.Source, job.Id, imageUrl, job.Url);
        if (image != null) job.Thumbnail = image;
    }

    public void Retry(DownloadJob job) => Enqueue(job.Source, job.Id, job.Url, job.Title, force: true, folder: job.Folder, audioOnly: job.AudioOnly);

    /// <summary>
    /// エラー（途中で止まった・キャンセル）の作品をまとめてもう一度試す。source が null なら全サイト。
    /// 前に予約した順に並べ直す（古いものから先に始まる）。戻り値は試し直した件数。
    /// </summary>
    public int RetryErrors(string? source)
    {
        var targets = Jobs.Where(j => j.State is DownloadState.Failed or DownloadState.Canceled && (source is null || j.Source == source))
            .OrderBy(j => j.AddedAt).ToList();
        foreach (var j in targets) Retry(j);
        return targets.Count;
    }

    public void Cancel(DownloadJob job)
    {
        job.Cancellation.Cancel();
        job.CancelDownload?.Invoke();
        if (job.State == DownloadState.Waiting) job.State = DownloadState.Canceled;
        Raise(job.Source, job.Id);
    }

    /// <summary>
    /// 保存を取りやめる（2026-12-16。ページの「保存」をもう一度押したとき。押し間違いを戻せるように）。
    /// 押し間違いなので「キャンセル」として残さず、止まったら一覧から消す。もう終わっていれば何もしないで false。
    /// </summary>
    public bool Withdraw(DownloadJob job)
    {
        if (!job.IsActive || job.Withdrawn) return false;
        job.Withdrawn = true;
        Cancel(job);
        return true;
    }

    public bool IsPaused(string source) => paused.Contains(source);

    /// <summary>自動で一時停止した理由と、止めた時刻・自動で再開する時刻。再起動しても保つ。</summary>
    sealed record PauseInfo(string Message, DateTimeOffset At, DateTimeOffset? ResumeAt);

    /// <summary>
    /// 自動で一時停止した理由（容量不足など）と、止めた時刻・自動で再開する時刻。利用者が止めたときや、再開したあとは null。
    /// </summary>
    public string? PauseReason(string source)
    {
        if (!pauseReasons.TryGetValue(source, out var p)) return null;
        static string When(DateTimeOffset t) { var l = t.ToLocalTime(); return l.Date == DateTime.Today ? l.ToString("HH:mm") : l.ToString("M/d HH:mm"); }
        var resume = p.ResumeAt is { } r ? $"・{When(r)} に自動で再開します" : "";
        return $"{p.Message}（{When(p.At)} に停止{resume}）";
    }
    readonly Dictionary<string, PauseInfo> pauseReasons = LoadPauseReasons(store);

    static Dictionary<string, PauseInfo> LoadPauseReasons(Store store)
    {
        var paused = (store.GetSetting(SettingKeys.PausedSources) ?? "").Split(',');
        try
        {
            var all = JsonSerializer.Deserialize<Dictionary<string, PauseInfo>>(store.GetSetting(SettingKeys.PauseReasons) ?? "{}") ?? [];
            return all.Where(kv => paused.Contains(kv.Key) && !string.IsNullOrEmpty(kv.Value.Message)).ToDictionary();
        }
        catch (JsonException) { return []; }
    }

    void SavePauseReasons() =>
        store.SetSetting(SettingKeys.PauseReasons, pauseReasons.Count == 0 ? null : JsonSerializer.Serialize(pauseReasons));

    DispatcherTimer? resumeTimer;

    /// <summary>自動で再開する時刻を過ぎたか、ときどき確かめる。</summary>
    void EnsureResumeTimer()
    {
        if (resumeTimer != null || !pauseReasons.Values.Any(p => p.ResumeAt != null)) return;
        resumeTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(20) };
        resumeTimer.Tick += (_, _) =>
        {
            var now = DateTimeOffset.Now;
            foreach (var (source, p) in pauseReasons.ToList())
            {
                if (p.ResumeAt is not { } at || at > now || !paused.Contains(source)) continue;
                Log($"自動で再開 {source}");
                SetPaused(source, false);
                AutoResumed?.Invoke(source);
            }
        };
        resumeTimer.Start();
    }

    /// <summary>混み合って一時停止したあと、自動で再開したとき（提供元）。</summary>
    public event Action<string>? AutoResumed;

    /// <summary>混み合っていると言われたときに、自動で再開するまで待つ時間（何度続いても 10 分）。</summary>
    static readonly TimeSpan BusyWait = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 提供元ごとにまとめて一時停止／再開する。一時停止すると新しく始めず、処理中のものも止めて待機中に戻す
    /// （再開時は最初から。YouTube は yt-dlp が途中のファイルから続ける）。
    /// </summary>
    public void SetPaused(string source, bool pause)
    {
        if (pause ? !paused.Add(source) : !paused.Remove(source)) return;
        if (!pause && pauseReasons.Remove(source)) SavePauseReasons();
        store.SetSetting(SettingKeys.PausedSources, paused.Count == 0 ? null : string.Join(",", paused));
        foreach (var j in Jobs.Where(j => j.Source == source).ToList())
        {
            j.SitePaused = pause;
            if (pause && j.State is DownloadState.Preparing or DownloadState.Downloading)
            {
                j.PauseRequested = true;
                j.Cancellation.Cancel();
                j.CancelDownload?.Invoke();
            }
        }
        Changed?.Invoke(source, "");
        Pump();
    }

    /// <summary>失敗・キャンセルしたものを一覧から消す（完了したものは履歴として残す）。</summary>
    public void ClearFinished()
    {
        foreach (var j in Jobs.Where(j => j.State is DownloadState.Failed or DownloadState.Canceled).ToList())
        {
            if (j.Persisted) { store.RemoveQueued(j.Source, j.Id); j.Persisted = false; j.PersistedFailed = false; } // エラーの記録も消す
            Jobs.Remove(j);
        }
    }

    /// <summary>「取得できない」の記録を消す。消したものは未保存に戻り、また保存の対象になる。</summary>
    public void ClearUnavailable()
    {
        foreach (var j in Jobs.Where(j => j.State == DownloadState.Unavailable).ToList())
        {
            store.RemoveUnavailable(j.Source, j.Id);
            Jobs.Remove(j);
            Raise(j.Source, j.Id);
        }
    }

    /// <summary>取れなかったもの 1 件を、一覧から消す（<see cref="ClearFinished"/>・<see cref="ClearUnavailable"/> の 1 件分）。</summary>
    public void Forget(DownloadJob job)
    {
        if (!job.CanRetry) return;
        if (job.State == DownloadState.Unavailable) store.RemoveUnavailable(job.Source, job.Id);
        else if (job.Persisted) { store.RemoveQueued(job.Source, job.Id); job.Persisted = false; job.PersistedFailed = false; }
        Jobs.Remove(job);
        Raise(job.Source, job.Id);
    }

    /// <summary>届いたもの 1 件を、履歴から消す。保存したファイルと「保存済み」の記録は残る。</summary>
    public void ForgetArrival(long logId)
    {
        store.DeleteDownloadLog([logId]);
        if (Jobs.FirstOrDefault(j => j.LogId == logId) is { } job) Jobs.Remove(job);
    }

    /// <summary>完了の履歴を消す。保存したファイルと「保存済み」の記録は残る。</summary>
    public void ClearHistory()
    {
        store.ClearDownloadLog(); // Jobs にあるのは新しい 500 件だけ。ダウンロードの画面には全部出るので、全部消す（2026-12-16）
        foreach (var j in Jobs.Where(j => j.State == DownloadState.Completed).ToList()) Jobs.Remove(j);
    }

    /// <summary>
    /// 利用者がサイト上で公式のダウンロードリンクを直接押した場合も、保存先とファイル名をそろえて一覧に載せる。
    /// </summary>
    public void Adopt(CoreWebView2DownloadStartingEventArgs args, string source, string? id, string? url, string? title)
    {
        var job = new DownloadJob(source, id ?? "", url ?? args.DownloadOperation.Uri, title ?? Path.GetFileNameWithoutExtension(args.ResultFilePath));
        job.Thumbnail = thumbs.TryLoad(source, job.Id);
        var deferral = args.GetDeferral();
        dispatcher.BeginInvoke(async () =>
        {
            try
            {
                var target = await ChooseTargetAsync(job, Path.GetExtension(args.ResultFilePath), Path.GetFileName(args.ResultFilePath));
                if (target is null) { args.Cancel = true; return; }
                args.ResultFilePath = await ArrivingAsync(job, target);
                args.Handled = true;
                job.Path = target;
                job.State = DownloadState.Downloading;
                Jobs.Insert(0, job);
                _ = TrackAsync(job, args.DownloadOperation);
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                MessageBox.Show(ex.Message, "MediaShelf");
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    /// <summary>
    /// 提供元ごとの同時ダウンロード数の上限。提供元が違えば並列に進める。
    /// </summary>
    public static int LimitFor(string source) => source switch
    {
        Sources.Rule34Video => 3,
        Sources.Hitomi => 3,
        _ => 1, // YouTube などは1件ずつ
    };

    /// <summary>提供元ごとに、上限まで待機中の作品（古い順）を開始する。UIスレッドで呼ぶ。</summary>
    void Pump()
    {
        EnsureResumeTimer(); // 前回の起動で混み合って止めたものも、時刻が来たら再開する
        if (environment is null) return;
        foreach (var job in Jobs.Where(j => j.State == DownloadState.Waiting).Reverse().ToList())
        {
            if (paused.Contains(job.Source)) continue;
            if (job.RetryAt is { } at && at > DateTimeOffset.Now) continue;
            var n = runningBySource.GetValueOrDefault(job.Source);
            if (n >= LimitFor(job.Source)) continue;
            runningBySource[job.Source] = n + 1;
            _ = RunSlotAsync(job);
        }
    }

    async Task RunSlotAsync(DownloadJob job)
    {
        // 2026-11-20 フリーズ対策の見張り: ダウンロードは画面のスレッドで動く（フリーズの原因の一覧の #1）。各段階の入口に印を付ける
        Services.UiActivity.Mark("Download.RunSlotAsync");
        Interlocked.Increment(ref running);
        try
        {
            await RunAsync(job);
            if (job.PauseRequested && job.State != DownloadState.Canceled) job.PauseRequested = false; // 止まる前に終わった
            if (job.PauseRequested)
            {
                // 一時停止で止めたものは、再開したら最初からやり直せるよう待機中に戻す（キャンセル扱いにしない）
                job.ResetForResume();
                Raise(job.Source, job.Id);
                return;
            }
            if (ScheduleAutoRetry(job)) Raise(job.Source, job.Id);
            if (job.State == DownloadState.Completed && slowdown.TryGetValue(job.Source, out var slow))
            {
                // うまくいき続けたら、混み合って広げた間隔を少しずつ戻す
                slow -= TimeSpan.FromSeconds(1);
                if (slow <= TimeSpan.Zero) slowdown.Remove(job.Source); else slowdown[job.Source] = slow;
            }
            // 同じサイトへの連続アクセスを少し空ける（YouTube は短い間隔で続けるとボット判定されるので長めに）
            // X も短い間隔で続けるとアカウントを制限されることがあるので長めに空ける
            await Task.Delay(job.Source switch
            {
                Sources.YouTube or Sources.X => IntervalBetweenYouTube,
                Sources.Pixiv or Sources.Dlsite or Sources.AsmrOne => IntervalBetweenPixiv,
                _ => IntervalBetweenJobs,
            } + slowdown.GetValueOrDefault(job.Source));
        }
        finally
        {
            Interlocked.Decrement(ref running);
            runningBySource[job.Source]--;
            Pump();
        }
    }

    /// <summary>容量不足や YouTube の制限で、その提供元を自動で一時停止したとき（提供元, 説明）。</summary>
    public event Action<string, string>? AutoPaused;

    /// <summary>空き容量を調べる場所（保存先のフォルダ）。決まっていなければ null。</summary>
    string? TargetFolder(DownloadJob job)
    {
        var folder = job.Source == Sources.AsmrOne ? CreatorFolders.AsmrOneRoot(store) : FileNames.ResolveFolder(store, job.Source);
        return job.Source == Sources.YouTube && folder != null ? YtDlpDownload.PlaylistFolder(folder, job.Folder) : folder;
    }

    /// <summary>
    /// 保存先の空きが 2 GB を下回っていれば（diskFull なら空きに関係なく）、作品を待機中に戻し、その提供元を一時停止して知らせる。
    /// 途中まで保存したファイルは残す（YouTube は再開したときに続きから使う）。止めたら true。
    /// </summary>
    async Task<bool> StopIfOutOfSpaceAsync(DownloadJob job, bool diskFull)
    {
        var folder = TargetFolder(job);
        if (folder is null) return false;
        var free = await DiskAsync(() => FreeSpace.Of(folder));
        if (!diskFull && !DiskSpace.IsLow(free)) return false;
        PauseSite(job, DiskSpace.StopMessage(folder, free));
        return true;
    }

    /// <summary>容量不足で書けなかったか（保存先が決まっていて、<see cref="StopIfOutOfSpaceAsync"/> で一時停止できるとき）。</summary>
    bool IsOutOfSpace(DownloadJob job, IOException ex) => DiskSpace.IsDiskFullMessage(ex.Message) && TargetFolder(job) is not null;

    /// <summary>
    /// 作品を待機中に戻し（途中のファイルは残す）、その提供元を一時停止して知らせる。
    /// 容量不足や YouTube の制限（ボット判定）など、続けても全部失敗するだけのときに使う。
    /// </summary>
    /// <param name="resumeAfter">この時間がたったら自動で再開する（混み合っているときなど）。null なら利用者が再開するまで止めたまま。</param>
    void PauseSite(DownloadJob job, string message, TimeSpan? resumeAfter = null)
    {
        if (resumeAfter != null)
        {
            // 2026-11-13: 混み合って止めても、再開すると数分でまた混み合っていた（Pawchive で 10 分おきに繰り返していた）。
            // 再開したあとはそのサイトの作品の間を広げる（5 秒から倍々で最大 60 秒。うまくいくたびに 1 秒ずつ戻す）
            var slow = slowdown.GetValueOrDefault(job.Source);
            slowdown[job.Source] = TimeSpan.FromSeconds(Math.Min(60, Math.Max(5, slow.TotalSeconds * 2)));
        }
        job.State = DownloadState.Canceled;
        job.PauseRequested = true; // RunSlotAsync が待機中に戻す
        var already = paused.Contains(job.Source);
        SetPaused(job.Source, true);
        if (already) return;
        var now = DateTimeOffset.Now;
        pauseReasons[job.Source] = new(message, now, resumeAfter is { } wait ? now + wait : null);
        SavePauseReasons();
        Log($"一時停止 {job.Source}：{message}" + (resumeAfter is { } w ? $"（{w.TotalMinutes:0}分後に自動で再開）" : ""));
        EnsureResumeTimer();
        AutoPaused?.Invoke(job.Source, PauseReason(job.Source) ?? message);
    }

    async Task RunAsync(DownloadJob job)
    {
        // 先に「準備中」にする（空きを調べて待っている間に、待機中の作品としてもう一度始まらないように）
        job.State = DownloadState.Preparing;
        job.Detail = "保存先を確かめています…";
        job.Error = null;
        Raise(job.Source, job.Id);
        if (EnsureFolder is { } ensure)
        {
            try { await ensure(job.Source); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { Log($"入れ先の用意に失敗 {job.Source}：{ex.Message}"); }
        }
        if (await StopIfOutOfSpaceAsync(job, diskFull: false)) return;
        if (job.Cancellation.IsCancellationRequested)
        {
            // 待っている間にキャンセル・一時停止した
            job.State = DownloadState.Canceled;
            Raise(job.Source, job.Id);
            return;
        }
        job.Detail = "作品ページを開いています…";
        if (job.Source == Sources.YouTube)
        {
            await RunYtDlpAsync(job);
            Raise(job.Source, job.Id);
            return;
        }
        if (job.Source == Sources.Pawchive)
        {
            await RunPawchiveAsync(job);
            Raise(job.Source, job.Id);
            return;
        }
        if (job.Source == Sources.Pixiv)
        {
            await RunPixivAsync(job);
            Raise(job.Source, job.Id);
            return;
        }
        if (job.Source == Sources.Dlsite)
        {
            await RunDlsiteAsync(job);
            Raise(job.Source, job.Id);
            return;
        }
        if (job.Source == Sources.AsmrOne)
        {
            await RunAsmrOneAsync(job);
            Raise(job.Source, job.Id);
            return;
        }
        if (job.Source == Sources.X)
        {
            await RunXAsync(job);
            Raise(job.Source, job.Id);
            return;
        }
        if (job.Source == Sources.Web)
        {
            // 前の版で予約して残っていたもの（2026-12-17 になくした）
            Fail(job, "「URL から保存」はなくなりました。");
            Raise(job.Source, job.Id);
            return;
        }
        CoreWebView2Controller? controller = null;
        var ct = job.Cancellation.Token;
        try
        {
            if (FileNames.ResolveFolder(store, job.Source) is null && !AsksPath(job))
                throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");

            controller = await environment!.CreateCoreWebView2ControllerAsync(hostWindow);
            controller.IsVisible = true; // 非表示だとページのスクリプトが止まることがあるため、1px で表示しておく
            controller.Bounds = new System.Drawing.Rectangle(0, 0, 1, 1);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);

            var started = new TaskCompletionSource<CoreWebView2DownloadOperation>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? author = null; // 作品のページで分かった作者の表示名（「保存先\作者名」に使う）
            core.DownloadStarting += (_, a) =>
            {
                var deferral = a.GetDeferral();
                dispatcher.BeginInvoke(async () =>
                {
                    try
                    {
                        var target = await ChooseTargetAsync(job, Path.GetExtension(a.ResultFilePath), null, author);
                        if (target is null)
                        {
                            a.Cancel = true;
                            started.TrySetCanceled();
                            return;
                        }
                        a.ResultFilePath = await ArrivingAsync(job, target);
                        a.Handled = true; // 既定のダウンロード表示を出さない
                        job.Path = target;
                        started.TrySetResult(a.DownloadOperation);
                    }
                    catch (Exception ex)
                    {
                        a.Cancel = true;
                        started.TrySetException(ex);
                    }
                    finally
                    {
                        deferral.Complete();
                    }
                });
            };

            await NavigateAsync(core, job.Url, ct);
            if (job.Thumbnail is null)
            {
                // 一覧から来なかった場合は、作品ページの og:image をサムネイルにする
                var og = await core.ExecuteScriptAsync("document.querySelector('meta[property=\"og:image\"]')?.content || ''");
                _ = LoadThumbnailAsync(job, System.Text.Json.JsonSerializer.Deserialize<string>(og));
            }
            if (string.IsNullOrWhiteSpace(job.Title) || job.Title.StartsWith("ID ")) job.Title = core.DocumentTitle;
            author = await RecordPageAuthorAsync(core, job);

            TimeSpan wait;
            if (job.Source == Sources.Rule34Video)
            {
                var (href, quality) = await FindRule34LinkAsync(core, ct);
                job.Detail = quality > 0 ? $"{quality}p" : null;
                core.Navigate(href);
                wait = PageTimeout;
            }
            else if (job.Source == Sources.Hitomi)
            {
                await ClickHitomiDownloadAsync(core, ct);
                job.Detail = "作品ページで画像をまとめています…（ページ数が多いと数分かかります）";
                wait = TimeSpan.FromMinutes(30);
            }
            else throw new NotSupportedException("この提供元の保存には対応していません。");

            var operation = await started.Task.WaitAsync(wait, ct);
            job.State = DownloadState.Downloading;
            if (job.Source == Sources.Hitomi) job.Detail = null;
            await TrackAsync(job, operation, requeue: true);
        }
        catch (Exception ex) when (ex is OperationCanceledException || ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (TimeoutException)
        {
            Fail(job, "時間内にダウンロードが始まりませんでした。", retry: true);
        }
        catch (Exception ex)
        {
            Fail(job, ex.Message, ex);
        }
        finally
        {
            controller?.Close();
            Raise(job.Source, job.Id);
        }
    }

    static void ThrowIfFailed(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw new HttpRequestException((int)response.StatusCode switch
        {
            404 => "見つかりませんでした（削除された可能性があります）。",
            429 => "サイトが混み合っています（アクセスが多すぎます）。しばらく待ってから再試行してください。",
            >= 500 => $"サイト側のエラーです（{(int)response.StatusCode}）。しばらく待ってから再試行してください。",
            var code => $"取得できませんでした（{code}）。",
        }, null, response.StatusCode);
    }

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
    /// ブラウザーに書かせる場所。PDF にするもの（<see cref="ChooseTargetAsync"/> が .pdf にした hitomi.la の作品）は、zip を別の名前で受け取り、
    /// 届いてから PDF にする（<see cref="FinishZipAsync"/>）。ほかは target のまま。
    /// </summary>
    async Task<string> ArrivingAsync(DownloadJob job, string target)
    {
        if (!BecomesPdf(job, target)) return target;
        var zip = PostPdf.Staged(Path.ChangeExtension(target, ".zip"), job.Id);
        return await DiskAsync(() => FileNames.Unique(zip));
    }

    static bool BecomesPdf(DownloadJob job, string target) => job.Source == Sources.Hitomi && target.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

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

    /// <summary>ASMR Online・DLsite の保存待ちを入れ替えたとき（説明）。サイトの画面の下の帯に出す。</summary>
    public event Action<string>? Notice;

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
        await using var dst = new FileStream(path, from > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 16];
        long received = from, lastReport = 0;
        while (true)
        {
            int read;
            try { read = await src.ReadAsync(buffer, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException) { throw new BrokenTransferException(ex); }
            if (read == 0) break;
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

    static readonly object logLock = new();

    /// <summary>
    /// 動画を探したときの記録（データフォルダの capture.log）。うまく保存できなかったとき、何を拾って何を捨てたかを確かめるため。
    /// 1 MB を超えたら古い分を消す。
    /// </summary>
    public void Log(string line)
    {
        try
        {
            var path = Path.Combine(dataFolder, "capture.log");
            lock (logLock)
            {
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:MM/dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>ログ用に URL を短くする（クエリ文字列は消す。トークンなどを残さないため）。</summary>
    static string Short(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url ?? "";
        var s = u.Host + u.AbsolutePath;
        return s.Length > 120 ? s[..120] + "…" : s;
    }

    /// <summary>保存できた作品を完了にして、保存済み・履歴に記録する。</summary>
    void Complete(DownloadJob job, string file, string? detail = null)
    {
        job.Path = file;
        job.Progress = 100;
        job.Detail = detail;
        job.CompletedAt = DateTimeOffset.Now;
        job.State = DownloadState.Completed;
        store.RecordSaved(job.Source, job.Id, job.Url, job.Title, file);
        store.RemoveUnavailable(job.Source, job.Id);
        job.LogId = store.AddDownloadLog(job.Source, job.Id, job.Title, job.Url, file);
    }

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

    /// <param name="cause">失敗の元の例外。一時的な失敗（つながらない・時間切れ・サイト側のエラーなど）なら、あとで自動でやり直す。</param>
    /// <param name="retry">自動でやり直すかを呼ぶ側が決めるとき。</param>
    void Fail(DownloadJob job, string message, Exception? cause = null, bool? retry = null)
    {
        job.AutoRetryable = retry ?? (cause is not null && IsTemporaryFailure(cause));
        job.Error = message;
        job.State = DownloadState.Failed;
        // 2026-11-13: エラーの理由が記録に残らず、なぜエラーが多いのか追えなかったので、capture.log に書く
        Log($"エラー {job.Source} {job.Id}（{(job.AutoRetryable ? "自動でやり直す" : "やり直さない")}）：{message}"
            + (cause is null ? "" : $"［{cause.GetType().Name}{(cause is HttpRequestException { StatusCode: { } code } ? " " + (int)code : "")}］"));
    }

    /// <summary>時間をおけば通るかもしれない失敗か（つながらない・時間切れ・404 や 5xx・混み合い・途中で切れた）。</summary>
    public static bool IsTemporaryFailure(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } code } => (int)code >= 500 || code is System.Net.HttpStatusCode.NotFound
            or System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.RequestTimeout,
        TaskCanceledException or TimeoutException => true,
        IOException { InnerException: not null } => true,
        System.Runtime.InteropServices.COMException => true, // ブラウザー（WebView2）側の一時的な失敗
        _ => ex.InnerException is { } inner && IsTemporaryFailure(inner),
    };

    /// <summary>
    /// 自動でやり直すまでの待ち時間（1 回目・2 回目・3 回目）。3 回やり直しても通らなければエラーのまま残す。
    /// 2026-11-13 ユーザー指摘「現在、大多数がエラーとなるため、エラーとならないようなルートを考えてほしい」。
    /// Pawchive の一瞬の 404・混み合い・時間切れなどは、時間をおいて「もう一度試す」と通っていた。
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> AutoRetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20)];

    /// <summary>失敗した作品を、時間をおいて自動でもう一度試すよう待機中に戻す。戻したら true。</summary>
    bool ScheduleAutoRetry(DownloadJob job)
    {
        if (job.State != DownloadState.Failed || !job.AutoRetryable || job.Withdrawn || job.AutoRetries >= AutoRetryDelays.Count) return false;
        var reason = job.Error;
        var wait = AutoRetryDelays[job.AutoRetries];
        job.ResetForResume();
        job.AutoRetries++;
        job.RetryReason = reason;
        job.RetryAt = DateTimeOffset.Now + wait;
        Log($"  {wait.TotalMinutes:0}分後に自動でやり直す（{job.AutoRetries}回目） {job.Source} {job.Id}");
        EnsureRetryTimer();
        return true;
    }

    DispatcherTimer? retryTimer;

    /// <summary>自動でやり直す時刻が来た作品を始めるため、ときどき Pump する。待つ作品がなくなれば止める。</summary>
    void EnsureRetryTimer()
    {
        if (retryTimer is null)
        {
            retryTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(15) };
            retryTimer.Tick += (_, _) =>
            {
                if (!Jobs.Any(j => j.State == DownloadState.Waiting && j.RetryAt != null)) { retryTimer.Stop(); return; }
                Pump();
            };
        }
        retryTimer.Start();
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
        if (string.IsNullOrEmpty(extension)) extension = job.Source == Sources.Hitomi ? ".zip" : ".mp4";
        if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) && job.Source == Sources.Hitomi && PostPdf.IsOn(store, job.Source))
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
            return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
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

    void Raise(string source, string id)
    {
        if (id.Length == 0) return;
        Services.UiActivity.Mark("Download.Raise"); // collect.db に書く
        // 待機中・処理中の作品はデータベースにも残し、アプリを再起動しても続きから処理する
        if (Find(source, id) is { } job)
        {
            if (job is { Withdrawn: true, PauseRequested: false, State: DownloadState.Canceled or DownloadState.Failed })
            {
                // 取りやめたもの: 止まったので、保存待ちの記録からも一覧からも消す
                if (job.Persisted) store.RemoveQueued(source, id);
                Jobs.Remove(job);
            }
            else if (job.IsActive)
            {
                if (!job.Persisted || job.PersistedFailed) { store.AddQueued(source, id, job.Url, job.Title, job.Folder, job.Options); job.Persisted = true; job.PersistedFailed = false; }
            }
            else if (job.State == DownloadState.Failed && !job.PauseRequested)
            {
                // 2026-11-14: エラーの作品も残し、再起動したらエラーのまま一覧に戻す
                store.RecordQueuedFailure(source, id, job.Url, job.Title, job.Folder, job.Error ?? "エラー", job.Options);
                job.Persisted = true;
                job.PersistedFailed = true;
            }
            else if (job.Persisted && !job.PauseRequested) { store.RemoveQueued(source, id); job.Persisted = false; job.PersistedFailed = false; }
        }
        Changed?.Invoke(source, id);
    }
}
