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
public sealed class DownloadService(Store store, Dispatcher dispatcher, ThumbnailCache thumbs, string dataFolder)
{
    static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(60);
    static readonly TimeSpan IntervalBetweenJobs = TimeSpan.FromSeconds(2);
    /// <summary>混み合っていると言われたサイトで、作品の間に足す待ち時間。</summary>
    readonly Dictionary<string, TimeSpan> slowdown = [];
    static readonly TimeSpan IntervalBetweenYouTube = TimeSpan.FromSeconds(10);
    /// <summary>pixiv は短い間隔で続けると制限されることがあるので、少し長めに空ける。</summary>
    static readonly TimeSpan IntervalBetweenPixiv = TimeSpan.FromSeconds(4);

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
            await RunWebAsync(job);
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

    static readonly HttpClient web = CreateWebClient();

    static HttpClient CreateWebClient()
    {
        // 大きい動画もあるので全体の時間制限は付けず、キャンセルで止める
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
        return c;
    }

    static async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PageTimeout);
        using var response = await web.GetAsync(url, timeout.Token);
        ThrowIfFailed(response);
        return await response.Content.ReadAsStringAsync(timeout.Token);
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

    /// <summary>
    /// pixiv の /ajax/… を読むための見えないブラウザを開く（pixiv の軽いページを開いておき、その中から cookie 付きで読む）。
    /// サイトの画面とログイン状態を共有するので、ログインが必要な作品も読める。使い終わったら Close する。
    /// </summary>
    async Task<CoreWebView2Controller> OpenPixivAsync(CancellationToken ct)
    {
        var controller = await environment!.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true;
            controller.Bounds = new System.Drawing.Rectangle(0, 0, 1, 1);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            try { await NavigateAsync(core, Pixiv.BlankPage, ct); }
            // ページがエラー（404 など）でも、pixiv のページの中にいれば /ajax/… は読める
            catch (InvalidOperationException) when (core.Source.StartsWith(Pixiv.Origin + "/", StringComparison.OrdinalIgnoreCase)) { }
            return controller;
        }
        catch
        {
            controller.Close();
            throw;
        }
    }

    /// <summary>
    /// pixiv の /ajax/… を、見えないブラウザの中から読む。サイトのエラーは JSON（error: true）で返るので、そのまま返して読む側で扱う。
    /// アクセスが多すぎると言われたら 429 の HttpRequestException にする。
    /// </summary>
    static async Task<string> PixivGetAsync(CoreWebView2 core, string path, CancellationToken ct)
    {
        var args = JsonSerializer.Serialize(new { expression = Pixiv.FetchScript(path), awaitPromise = true, returnByValue = true });
        string raw;
        try { raw = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args).WaitAsync(PageTimeout, ct); }
        catch (TimeoutException) { throw new HttpRequestException("pixiv の応答がありませんでした。"); }
        using var doc = JsonDocument.Parse(raw);
        var value = doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
        if (value is null) throw new HttpRequestException("pixiv から読めませんでした。");
        using var res = JsonDocument.Parse(value);
        var status = res.RootElement.GetProperty("status").GetInt32();
        var text = res.RootElement.GetProperty("text").GetString() ?? "";
        if (status == 429)
            throw new HttpRequestException("pixiv から一時的に制限されています（アクセスが多すぎます）。", null, System.Net.HttpStatusCode.TooManyRequests);
        if (status == 0) throw new HttpRequestException("pixiv に接続できませんでした（" + text + "）");
        if (status == 404) throw Pixiv.NotFound(text);
        if (text.TrimStart().StartsWith('{')) return text;
        throw new HttpRequestException(status switch
        {
            403 => "pixiv に拒否されました（403）。pixiv タブでページを開き、確認の画面が出ていれば済ませてから再試行してください。",
            404 => "見つかりませんでした（削除された可能性があります）。",
            >= 500 => $"pixiv 側のエラーです（{status}）。しばらく待ってから再試行してください。",
            _ => $"pixiv から読めませんでした（{status}）。",
        }, null, (System.Net.HttpStatusCode)status);
    }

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

            using var client = await CreateDlsiteClientAsync();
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
                    ExtractDlsiteZip(zip, folder, ct);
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

    /// <summary>アプリ内のブラウザ（DLsite のタブ）でログインした cookie を持った、DLsite 用の HttpClient。</summary>
    async Task<HttpClient> CreateDlsiteClientAsync()
    {
        var jar = new System.Net.CookieContainer();
        foreach (var url in new[] { Dlsite.Origin, "https://download.dlsite.com", "https://login.dlsite.com" })
            foreach (var c in await GetCookiesAsync(url))
                try
                {
                    jar.Add(new System.Net.Cookie(c.Name, c.Value, c.Path.Length > 0 ? c.Path : "/", c.Domain) { Secure = c.Secure, HttpOnly = c.HttpOnly });
                }
                catch (System.Net.CookieException) { } // 形式の合わない cookie は使わない
        var client = new HttpClient(new SocketsHttpHandler { CookieContainer = jar, UseCookies = true, AllowAutoRedirect = true, MaxAutomaticRedirections = 10 })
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
    /// DLsite の zip を folder に展開する。ファイル名が UTF-8 の印のないものは Shift_JIS として読む。
    /// 全部が1つのフォルダに入っていれば、そのフォルダは作らずに中身を置く。同じ名前のファイルがあれば番号を付ける。
    /// </summary>
    static void ExtractDlsiteZip(string zip, string folder, CancellationToken ct)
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

    /// <summary>
    /// ASMR Online の作品を保存する。作品の情報とファイルの一覧を API から読み（翻訳版で、ASMR Online に日本語版があれば日本語版）、
    /// ファイルはサイトのフォルダの構成のまま「保存先\作者^作者名\作品名\」に1つずつ置く。
    /// サークル・声優は DLsite のアカウントとして記録し、DLsite でも保存済みとして記録する（二重に保存しないように）。
    /// 再試行では前回の作品のフォルダを使い、取り終えたファイル（大きさが同じもの）は取り直さない。
    /// </summary>
    async Task RunAsmrOneAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? partial = null;
        string? workFolder = null;
        try
        {
            job.Detail = "作品の情報を読み込んでいます…";
            var work = AsmrOne.ParseWork(await GetAsmrOneTextAsync(o => AsmrOne.WorkInfoApi(o, job.Id), ct), job.Id)
                ?? throw new InvalidOperationException("ASMR Online に作品が見つかりませんでした。");
            var asked = work;
            if (asked.JapaneseMissing)
            {
                // 外国語版で、日本語版が ASMR Online にない：外国語版は保存せず、日本語版を DLsite の保存待ちに入れ替える（購入済みなら保存できる）
                SwitchToDlsite(job, asked);
                return;
            }
            if (work.JapaneseId != work.Id)
                work = AsmrOne.ParseWork(await GetAsmrOneTextAsync(o => AsmrOne.WorkInfoApi(o, asked.JapaneseId), ct), asked.JapaneseId)
                    ?? throw new InvalidOperationException($"日本語版（{asked.JapaneseId}）の情報を読めませんでした。");
            job.Title = work.Title;
            if (job.Thumbnail is null && work.ThumbnailUrl != null) _ = LoadThumbnailAsync(job, work.ThumbnailUrl);
            var files = AsmrOne.ParseTracks(await GetAsmrOneTextAsync(o => AsmrOne.TracksApi(o, work.Id), ct));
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
            long done = 0;
            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = files[i];
                var target = Path.GetFullPath(Path.Combine(folder, file.Path));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // フォルダの外には書かない
                job.Detail = $"{i + 1}/{files.Count} をダウンロードしています…（{Path.GetFileName(target)}）";
                RaiseProgress(job);
                var saved = await DiskAsync(() =>
                {
                    if (File.Exists(target) && (file.Size == 0 || new FileInfo(target).Length == file.Size)) return true;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    return false;
                });
                if (saved)
                {
                    done += file.Size; // 前回までに取り終えたファイル
                    continue;
                }
                var part = target + ".part";
                partial = part;
                var before = done;
                var index = i;
                await DownloadAsmrOneFileAsync(file.Url, part, received =>
                {
                    job.Progress = total > 0 ? Math.Round(Math.Min(1, (before + received) / (double)total) * 100, 1)
                        : Math.Round(index * 100.0 / files.Count, 1);
                    RaiseProgress(job);
                }, ct);
                await MoveFileAsync(part, target, overwrite: true);
                partial = null;
                done += file.Size;
            }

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
            await DeletePartialAsync(partial);
            await RemoveEmptyWorkFolderAsync(job, workFolder);
        }
    }

    /// <summary>ASMR Online・DLsite の保存待ちを入れ替えたとき（説明）。サイトの画面の下の帯に出す。</summary>
    public event Action<string>? Notice;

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

    /// <summary>
    /// pixiv の作品を保存する。作品の情報と全ページの原寸画像の URL を /ajax/… から読み、画像は Referer を付けて1枚ずつ取る。
    /// 保存先は「保存先\作者名\yyyymmdd-タイトル_p番号.拡張子」。うごイラはコマ画像から作った GIF。
    /// 同じ名前のファイルがあれば「yyyymmdd-タイトル (2)_p0.jpg」のように番号を付ける。
    /// </summary>
    async Task RunPixivAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? partial = null;
        CoreWebView2Controller? controller = null;
        var loggedIn = false;
        try
        {
            var baseFolder = CreatorFolders.TmpRoot(store, Sources.Pixiv)
                ?? throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            job.Detail = "作品の情報を読み込んでいます…";
            loggedIn = Pixiv.IsLoggedIn(await GetCookiesAsync(Pixiv.Origin));
            controller = await OpenPixivAsync(ct);
            var core = controller.CoreWebView2;
            var illust = Pixiv.ParseIllust(await PixivGetAsync(core, Pixiv.IllustApi(job.Id), ct), job.Id);
            job.Title = illust.Title;
            if (job.Thumbnail is null && illust.ThumbnailUrl != null) _ = LoadThumbnailAsync(job, illust.ThumbnailUrl);
            // 投稿者を記録する（作者に登録すると「作者」の画面でつながる）
            store.RecordItemAccounts(Sources.Pixiv, [(job.Id, illust.UserId, (string?)illust.Title, (string?)job.Url, illust.ThumbnailUrl)]);
            // うごイラは GIF にするので ffmpeg が要る（読みに行く前に確かめる）
            var ffmpeg = store.GetSetting(SettingKeys.FfmpegPath) is { } fp && File.Exists(fp) ? fp : null;
            if (illust.Type == 2 && ffmpeg is null)
                throw new InvalidOperationException("うごイラを GIF にするには ffmpeg が必要です。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」で入手してから再試行してください。");
            PixivUgoira? ugoira = null;
            List<string> urls;
            if (illust.Type == 2)
            {
                ugoira = Pixiv.ParseUgoira(await PixivGetAsync(core, Pixiv.UgoiraApi(job.Id), ct));
                urls = ugoira is null ? [] : [ugoira.ZipUrl];
            }
            else urls = Pixiv.ParsePages(await PixivGetAsync(core, Pixiv.PagesApi(job.Id), ct));
            controller.Close();
            controller = null;
            if (urls.Count == 0)
                throw new PixivException(loggedIn ? "この作品の画像を読めませんでした（見る権限がない可能性があります）。"
                    : "ログインが必要な作品です。pixiv タブでログインしてから再試行してください。", unavailable: false);

            // 登録した作者なら「保存先\作者名」、ほかは「保存先\@tmp\pixiv の作者名」
            var folder = CreatorFolders.FolderOf(store, Sources.Pixiv, job.Id, illust.UserName) ?? Path.Combine(baseFolder, Pixiv.CreatorFolder(illust));
            await CreateFolderAsync(folder);
            job.State = DownloadState.Downloading;
            Raise(job.Source, job.Id);

            var pages = urls; // 名前を選ぶのは裏で行うので、あとで入れ替える urls を直接渡さない
            var fileBase = await PickBaseAsync(job, folder, Pixiv.BaseName(illust, job.Id), b => ugoira != null
                ? [Pixiv.FileName(illust, b, 0, 1, ugoira.ZipUrl)] : pages.Select((u, i) => Pixiv.FileName(illust, b, i, pages.Count, u)));
            int existed = 0;
            string? first = null;
            if (ugoira != null)
            {
                var target = Path.Combine(folder, Pixiv.FileName(illust, fileBase, 0, 1, ugoira.ZipUrl));
                first = target;
                if (await FileExistsAsync(target)) existed = 1;
                else
                {
                    var part = target + ".part";
                    partial = part;
                    await SaveUgoiraGifAsync(job, ugoira, ffmpeg!, part, ct);
                    await MoveFileAsync(part, target);
                    partial = null;
                }
                urls = [];
            }
            for (var i = 0; i < urls.Count; i++)
            {
                var target = Path.Combine(folder, Pixiv.FileName(illust, fileBase, i, urls.Count, urls[i]));
                first ??= target;
                if (await FileExistsAsync(target)) { existed++; continue; }
                job.Detail = urls.Count > 1 ? $"{i + 1}/{urls.Count}：{Path.GetFileName(target)}" : null;
                job.Progress = i * 100.0 / urls.Count;
                RaiseProgress(job);
                var part = target + ".part";
                partial = part;
                await DownloadFileAsync(job, urls[i], Pixiv.Referer, part, i, urls.Count, ct);
                await MoveFileAsync(part, target);
                partial = null;
            }

            var notes = new List<string>();
            if (ugoira != null) notes.Add($"うごイラ（{ugoira.Frames.Count}コマの GIF）");
            else if (urls.Count > 1) notes.Add($"{urls.Count}枚");
            if (existed > 0) notes.Add($"前回保存した{existed}件は飛ばしました");
            job.Path = first;
            job.Progress = 100;
            job.Detail = notes.Count > 0 ? string.Join("・", notes) : null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            store.RecordSaved(Sources.Pixiv, job.Id, job.Url, job.Title, first);
            store.RemoveUnavailable(Sources.Pixiv, job.Id);
            job.LogId = store.AddDownloadLog(Sources.Pixiv, job.Id, job.Title, job.Url, first);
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
            // 制限されている間は、続けても失敗するだけなので pixiv の保存を一時停止する（時間をおいて自動で再開）
            PauseSite(job, "pixiv から一時的に制限されたため一時停止しました", BusyWait);
        }
        catch (PixivException ex) when (ex.Unavailable && !loggedIn)
        {
            // ログインしていないと、R-18 などの作品も「見つからない」と言われることがある
            Fail(job, ex.Message + "（ログインが必要な作品かもしれません。pixiv タブでログインしてから再試行してください）");
        }
        catch (PixivException ex) when (ex.Unavailable)
        {
            // 削除済みなど、何度やっても取れないもの：完了扱いにして別に管理する
            store.RecordUnavailable(Sources.Pixiv, job.Id, job.Title, job.Url, job.Folder, ex.Message);
            job.Error = ex.Message;
            job.Detail = null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException
                                   or JsonException or FormatException or TaskCanceledException or TimeoutException or PixivException
                                   or System.Runtime.InteropServices.COMException)
        {
            Fail(job, ex is TaskCanceledException or TimeoutException ? "時間内に応答がありませんでした。" : ex.Message, ex);
        }
        finally
        {
            controller?.Close();
            await DeletePartialAsync(partial);
        }
    }

    /// <summary>
    /// うごイラを GIF にして output に書く。コマ画像の zip をデータフォルダの tmp に取って展開し、
    /// ffmpeg でコマ全体から色（パレット）を作ってから、コマごとの表示時間どおりに GIF にする。作業用のファイルは最後に消す。
    /// </summary>
    async Task SaveUgoiraGifAsync(DownloadJob job, PixivUgoira ugoira, string ffmpeg, string output, CancellationToken ct)
    {
        var work = Path.Combine(dataFolder, "tmp", "ugoira-" + job.Id);
        try
        {
            await DiskAsync(() =>
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
                Directory.CreateDirectory(work);
            });
            var zip = Path.Combine(work, "frames.zip");
            job.Detail = $"コマ画像を取得しています（{ugoira.Frames.Count}コマ）…";
            await DownloadFileAsync(job, ugoira.ZipUrl, Pixiv.Referer, zip, 0, 1, ct);
            var frames = Path.Combine(work, "frames");
            var missing = await DiskAsync(() =>
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(zip, frames);
                return ugoira.Frames.FirstOrDefault(f => !File.Exists(Path.Combine(frames, f.File)));
            });
            ct.ThrowIfCancellationRequested();
            if (missing != null) throw new InvalidOperationException($"うごイラのコマ画像（{missing.File}）が zip の中にありませんでした。");
            var list = Path.Combine(frames, "frames.ffconcat");
            await File.WriteAllTextAsync(list, Pixiv.ConcatList(ugoira.Frames), ct);

            job.Detail = $"GIF に変換しています（{ugoira.Frames.Count}コマ）…";
            job.Progress = -1; // 変換中は進み具合が分からないので流れる表示にする
            RaiseProgress(job);
            var palette = Path.Combine(work, "palette.png");
            await RunFfmpegAsync(job, ffmpeg, Pixiv.PaletteArguments(list, palette), ct);
            await RunFfmpegAsync(job, ffmpeg, Pixiv.GifArguments(list, palette, output), ct);
            if (!await DiskAsync(() => File.Exists(output) && new FileInfo(output).Length > 0)) throw new InvalidOperationException("GIF を作れませんでした。");
        }
        catch (InvalidDataException)
        {
            throw new InvalidOperationException("うごイラのコマ画像の zip を開けませんでした。再試行してください。");
        }
        finally
        {
            await DiskAsync(() =>
            {
                try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            });
        }
    }

    /// <summary>ffmpeg を窓を出さずに動かす。キャンセルやアプリの終了で止める。失敗したらエラーの最後の行で例外にする。</summary>
    async Task RunFfmpegAsync(DownloadJob job, string ffmpeg, IEnumerable<string> arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg を起動できませんでした。");
        lock (processes) processes.Add(process);
        job.CancelDownload = () => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } };
        try
        {
            if (ct.IsCancellationRequested) job.CancelDownload();
            var error = (await process.StandardError.ReadToEndAsync(CancellationToken.None)).Trim();
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                var last = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
                if (last != null && DiskSpace.IsDiskFullMessage(last)) throw new IOException(last);
                throw new InvalidOperationException("GIF への変換に失敗しました（ffmpeg：" + (last ?? $"終了コード {process.ExitCode}") + "）");
            }
        }
        finally
        {
            job.CancelDownload = null;
            lock (processes) processes.Remove(process);
        }
    }

    /// <summary>
    /// pixiv の作者の作品（イラスト・マンガ）を集める。作品IDの一覧を /ajax/user/…/profile/all から一度に読み、
    /// タイトルとサムネイルを作品一覧のページと同じ数ずつ読む（読めなくても作品は集める）。
    /// </summary>
    async Task<List<CollectedItem>> CollectPixivAsync(string userId, Action<int, int> progress, CancellationToken ct)
    {
        Log($"一括 開始 pixiv users/{userId}");
        if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
        var controller = await OpenPixivAsync(ct);
        try
        {
            var core = controller.CoreWebView2;
            var ids = Pixiv.ParseProfileAll(await PixivGetAsync(core, Pixiv.ProfileAllApi(userId), ct));
            if (ids.Count > BulkCollect.MaxItems) ids = ids.Take(BulkCollect.MaxItems).ToList();
            var items = new List<CollectedItem>();
            var batch = 0;
            foreach (var chunk in ids.Chunk(Pixiv.BatchSize))
            {
                batch++;
                if (batch > 1) await Task.Delay(1000, ct);
                Dictionary<string, PixivWork> works;
                try { works = Pixiv.ParseWorks(await PixivGetAsync(core, Pixiv.WorksApi(userId, chunk), ct)); }
                catch (Exception ex) when (ex is PixivException or FormatException or JsonException
                                           || ex is HttpRequestException { StatusCode: not System.Net.HttpStatusCode.TooManyRequests })
                {
                    Log($"一括 pixiv タイトルを読めない：{ex.Message}");
                    works = [];
                }
                foreach (var id in chunk)
                {
                    var w = works.GetValueOrDefault(id);
                    items.Add(new(id, Pixiv.ArtworkUrl(id), w?.Title is { Length: > 0 } t ? t : null, w?.ThumbnailUrl));
                }
                progress(batch, items.Count);
            }
            Log($"一括 pixiv users/{userId} 計{items.Count}件");
            return items;
        }
        finally
        {
            controller.Close();
        }
    }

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
            var (exitCode, error, files, downloaded) = await RunYtDlpProcessAsync(job, exe,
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
    public sealed record YtDlpRun(int ExitCode, string Error, List<string> Files, bool Downloaded);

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
                try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    async Task<YtDlpRun> ReadYtDlpAsync(DownloadJob job, Process process)
    {
        job.CancelDownload = () => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } };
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
        return new(process.ExitCode, error, files, downloaded);
    }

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

    /// <summary>X の投稿の動画を yt-dlp で保存する。保存先は「保存先\作者名（登録した作者の名前か X の表示名）\yyyymmdd-投稿ID_番号.拡張子」。</summary>
    async Task RunXAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? cookieFile = null;
        try
        {
            var exe = store.GetSetting(SettingKeys.YtDlpPath);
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

            var (exitCode, error, files, downloaded) = await RunYtDlpProcessAsync(job, exe, XDownload.BuildArguments(job.Id, folder, ffmpeg, cookieFile, userFolder: creatorFolder is null));
            if (ct.IsCancellationRequested) { job.State = DownloadState.Canceled; return; }
            if (exitCode != 0)
            {
                if (await StopIfOutOfSpaceAsync(job, DiskSpace.IsDiskFullMessage(error))) return;
                if (error.Length == 0) throw new InvalidOperationException($"yt-dlp がエラーで終了しました（{exitCode}）。");
                var failure = XDownload.Classify(error, loggedIn);
                if (failure.Kind == YtDlpFailureKind.Blocked) { PauseSite(job, failure.Message); return; }
                if (failure.Kind != YtDlpFailureKind.Unavailable) throw new InvalidOperationException(failure.Message);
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

    /// <summary>「URL から保存」で、ページの中の動画が見つかるまで待つ時間。</summary>
    static readonly TimeSpan WebCaptureWait = TimeSpan.FromSeconds(40);

    /// <summary>一括保存で集めた作品 1 件。</summary>
    public sealed record CollectedItem(string Id, string Url, string? Title, string? Thumb);

    sealed record CollectPage(List<CollectedItem> Items, string? Next, bool Click);

    /// <summary>
    /// ユーザーのページを見えないブラウザで開き、作品のリンクをページ送りしながら集める（保存はしない）。
    /// 次のページがない・新しい作品が出なくなった・上限（<see cref="BulkCollect.MaxPages"/> ページ、<see cref="BulkCollect.MaxItems"/> 件）で止める。
    /// サイトに負担をかけないよう、ページの間は少し待つ。
    /// </summary>
    public async Task<List<CollectedItem>> CollectItemsAsync(string startUrl, string hostPattern, string itemPattern,
        Action<int, int> progress, CancellationToken ct, string? preferredUrl = null)
    {
        // pixiv の作者のページは、ページを巡らずに作品一覧の API からまとめて読む
        if (Pixiv.UserIdFromUrl(startUrl) is { } pixivUser) return await CollectPixivAsync(pixivUser, progress, ct);
        Log($"一括 開始 {Short(startUrl)}");
        if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
        var siteUrl = startUrl;
        var controller = await environment.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true; // 非表示だと一覧を描くスクリプトが止まるサイトがあるため、画面の外に置いて表示しておく
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 900);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !StreamCapture.IsSameSite(a.Uri, siteUrl)) a.Cancel = true; };

            var script = BulkCollect.CollectScript(hostPattern, itemPattern);
            async Task<CollectPage> ReadPageAsync()
            {
                var json = await core.ExecuteScriptAsync(script);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return new([], null, false);
                var list = new List<CollectedItem>();
                foreach (var x in root.GetProperty("items").EnumerateArray())
                {
                    string? S(string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (S("id") is { Length: > 0 } id && S("url") is { Length: > 0 } url)
                        list.Add(new(id, url, S("title") is { Length: > 0 } t ? t : null, S("thumb") is { Length: > 0 } th ? th : null));
                }
                var next = root.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                return new(list, next, root.TryGetProperty("click", out var c) && c.ValueKind == JsonValueKind.True);
            }
            // 一覧はスクリプトで後から描かれることが多いので、作品の数が落ち着くまで待つ。
            // previous を渡したときは、一覧がそれと入れ替わる（ページ内のページ送り）まで待つ
            async Task<CollectPage> SettleAsync(string? previous)
            {
                var started = Environment.TickCount64;
                CollectPage page = new([], null, false);
                string? last = null;
                var stable = 0;
                while (Environment.TickCount64 - started < 15000)
                {
                    await Task.Delay(1000, ct);
                    page = await ReadPageAsync();
                    var key = string.Join(",", page.Items.Select(i => i.Id));
                    if (previous != null && key == previous) continue;
                    stable = key == last && page.Items.Count > 0 ? stable + 1 : 0;
                    last = key;
                    if (stable >= 2) break;
                }
                return page;
            }

            var found = new Dictionary<string, CollectedItem>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var url = startUrl;
            // 作品だけの一覧（rule34video の投稿者の「Videos」など）があればそちらから。開けなければ元のページ
            if (preferredUrl != null)
            {
                try { await NavigateAsync(core, preferredUrl, ct); url = preferredUrl; }
                catch (InvalidOperationException ex) { Log($"一括 {Short(preferredUrl)} を開けませんでした：{ex.Message}"); }
            }
            if (url == startUrl) await NavigateAsync(core, url, ct);
            visited.Add(url.Split('#')[0]);
            var current = await SettleAsync(null);
            for (var pageNo = 1; ; pageNo++)
            {
                var added = 0;
                foreach (var item in current.Items)
                    if (found.Count < BulkCollect.MaxItems && found.TryAdd(item.Id, item)) added++;
                Log($"一括 {Short(core.Source)} {pageNo}ページ目 +{added}件（計{found.Count}件） 次={Short(current.Next)}");
                progress(pageNo, found.Count);
                if ((pageNo > 1 && added == 0) || found.Count >= BulkCollect.MaxItems || pageNo >= BulkCollect.MaxPages || current.Next is null) break;
                await Task.Delay(1500, ct);
                if (current.Click)
                {
                    var before = string.Join(",", current.Items.Select(i => i.Id));
                    var clicked = await core.ExecuteScriptAsync(BulkCollect.ClickNextScript);
                    if (clicked != "true") break;
                    current = await SettleAsync(before);
                }
                else
                {
                    var next = current.Next.Split('#')[0];
                    if (!visited.Add(next) || !StreamCapture.IsSameSite(next, siteUrl)) break;
                    await NavigateAsync(core, next, ct);
                    current = await SettleAsync(null);
                }
            }
            return [.. found.Values];
        }
        finally
        {
            controller.Close();
        }
    }

    /// <summary>作品のサムネイル（作者の画面の作品欄でも使う）。</summary>
    public ThumbnailCache Thumbs => thumbs;

    /// <summary>見えないブラウザを使えるか（起動してブラウザの準備が済んだか）。</summary>
    public bool BrowserReady => environment != null;

    /// <summary>
    /// 作者のページを見えないブラウザで開き、作者のアイコンらしい画像の URL（<see cref="CreatorAvatar.FindScript"/>）と、
    /// プロフィールに載っているリンク（<see cref="CreatorLinks.FindScript"/>）を探す。
    /// 画像やプロフィールは後から描かれることがあるので、少しずつ待って何度か探す。
    /// </summary>
    public async Task<CreatorPageInfo> InspectCreatorPageAsync(string pageUrl, bool wantAvatar, bool wantLinks, CancellationToken ct)
    {
        string? avatar = null;
        var links = new List<string>();
        if (environment is null) return new(null, links);
        var controller = await environment.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true; // 非表示だと画像を描かないサイトがあるため、画面の外に置いて表示しておく
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 900);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !StreamCapture.IsSameSite(a.Uri, pageUrl)) a.Cancel = true; };
            // 別サイトの埋め込み枠（広告）は読み込まない。アイコンとプロフィールのリンクはページそのものにある
            core.FrameNavigationStarting += (_, a) => { if (!StreamCapture.IsSameSite(a.Uri, pageUrl) && !a.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) a.Cancel = true; };
            await NavigateAsync(core, pageUrl, ct);
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(1000, ct);
                if (wantAvatar && avatar is null
                    && JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync(CreatorAvatar.FindScript)) is { Length: > 0 } url)
                    avatar = CreatorAvatar.Normalize(url);
                // リンクは、アイコンが描かれた（プロフィールが出た）あとに読む。アイコンが要らないときは少し待ってから
                if (wantLinks && (avatar != null || (!wantAvatar && i >= 2) || i == 7))
                {
                    links = JsonSerializer.Deserialize<List<string>>(await core.ExecuteScriptAsync(CreatorLinks.FindScript)) ?? [];
                    break;
                }
                if (!wantLinks && avatar != null) break;
            }
            Log($"作者のページ {Short(pageUrl)} → アイコン {(avatar is null ? "なし" : Short(avatar))}{(wantLinks ? $"・リンク {links.Count}件" : "")}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or System.Runtime.InteropServices.COMException)
        {
            Log($"作者のページ {Short(pageUrl)} 失敗：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            controller.Close();
        }
        return new(avatar, links);
    }

    /// <summary>同じサイトの中のリンクを全部返す（検索結果のページを読む）。</summary>
    const string SameSiteLinksScript = """
        (() => [...new Set([...document.querySelectorAll('a[href]')].map(a => a.href).filter(h => h.startsWith(location.origin)))])()
        """;

    /// <summary>
    /// 検索結果のページ（1 ページ目だけ。次のページへは送らない）を見えないブラウザで開き、ページの中の同じサイトへのリンクを返す
    /// （2026-11-22: 作者を足したときに hitomi.la・Rule34Video で探す。hitomi.la の検索結果はページのスクリプトが描くので、作者のページへのリンクが出るまで待つ）。
    /// </summary>
    public async Task<List<string>> ReadSearchResultLinksAsync(string searchUrl, CancellationToken ct)
    {
        var links = new List<string>();
        if (environment is null) return links;
        var controller = await environment.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true;
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 900);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !StreamCapture.IsSameSite(a.Uri, searchUrl)) a.Cancel = true; };
            core.FrameNavigationStarting += (_, a) => { if (!StreamCapture.IsSameSite(a.Uri, searchUrl) && !a.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) a.Cancel = true; };
            await NavigateAsync(core, searchUrl, ct);
            var stable = 0;
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(1000, ct);
                var now = JsonSerializer.Deserialize<List<string>>(await core.ExecuteScriptAsync(SameSiteLinksScript)) ?? [];
                var users = now.Count(l => CreatorAccounts.Parse(l) is { Source: Sources.Hitomi or Sources.Rule34Video });
                // 作者のページへのリンクが出て、2 秒続けて数が変わらなくなったら読み終わり
                stable = users > 0 && now.Count == links.Count ? stable + 1 : 0;
                links = now;
                if (stable >= 2) break;
            }
            Log($"検索 {Short(searchUrl)} → リンク {links.Count}件");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or System.Runtime.InteropServices.COMException)
        {
            Log($"検索 {Short(searchUrl)} 失敗：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            controller.Close();
        }
        return links;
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
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !StreamCapture.IsSameSite(a.Uri, searchUrl)) a.Cancel = true; };
            core.FrameNavigationStarting += (_, a) => { if (!StreamCapture.IsSameSite(a.Uri, searchUrl) && !a.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) a.Cancel = true; };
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

    /// <summary>「全部保存」で作品を集めている途中の仕事（ダウンロードの一覧の上に出す）。画面の側（UI のスレッド）で出し入れする。</summary>
    public System.Collections.ObjectModel.ObservableCollection<CollectTask> Collecting { get; } = [];

    /// <summary>Pawchive の作者の一覧（JSON）を取る。</summary>
    public static Task<string> GetPawchiveCreatorsJsonAsync(CancellationToken ct) => GetTextAsync(Pawchive.Origin + "/api/v1/creators", ct);

    /// <summary>見えないブラウザで拾った動画と、それを yt-dlp で取るのに要るもの。CookieFile は使い終わったら消す。</summary>
    /// <param name="Streams">保存を試す順に並べた候補。</param>
    sealed record Captured(List<CapturedStream> Streams, string? UserAgent, string? CookieFile);

    /// <summary>
    /// 見えないブラウザでページを開き、プレーヤーを動かして（音なし・画面外）、プレーヤーが読みに行く動画の URL を拾う。
    /// 環境変数 HIROI_SHOW_CAPTURE=1 なら、見えないブラウザを画面の左上に出す（うまく拾えないときの確認用）。
    /// </summary>
    async Task<Captured> CaptureStreamAsync(DownloadJob job, CancellationToken ct)
    {
        var controller = await environment!.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true;
            // プレーヤーが普通の大きさで動くよう 1280x720 にし、親の窓の外（見えない位置）に置く
            controller.Bounds = Environment.GetEnvironmentVariable("HIROI_SHOW_CAPTURE") == "1"
                ? new System.Drawing.Rectangle(0, 0, 960, 540)
                : new System.Drawing.Rectangle(-4000, -4000, 1280, 720);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true; // 広告のポップアップは開かない
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) =>
            {
                // 広告がページ全体を別サイトへ移そうとしたら止める（ページ自身のリダイレクトは通す）
                if (!a.IsRedirected && !StreamCapture.IsSameSite(a.Uri, job.Url)) a.Cancel = true;
            };
            await core.AddScriptToExecuteOnDocumentCreatedAsync(StreamCapture.AutoPlayScript(includeTop: true));

            // 動画の通信を拾う（プレーヤーの iframe の中の通信も含む）。
            // HLS は再生リストを読んで、生配信（広告のライブ配信など）なら捨て、録画済み（VOD）と分かったら「見つかった」にする
            var captured = new List<CapturedStream>();
            var verified = new HashSet<string>();     // 録画済みと確かめた URL
            var liveHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // 生配信だった配信元
            var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? playerPage = null;
            var userAgent = core.Settings.UserAgent;
            Log($"{job.Source} {job.Id} 開始 {job.Url}");
            var playerPages = new List<string>();     // 開いたプレーヤーのページ（拾えなかったとき yt-dlp に直接渡してみる）
            void Capture(string url, StreamKind kind, string? referer)
            {
                if (kind == StreamKind.None || captured.Any(c => c.Url == url)) return;
                var host = new Uri(url).Host;
                if (liveHosts.Contains(host)) return;
                var from = referer ?? playerPage ?? job.Url;
                if (StreamCapture.IsLikelyAd(from) || StreamCapture.IsLikelyAd(url)) { Log($"  広告として除外 {Short(url)} from={Short(from)}"); return; }
                var stream = new CapturedStream(url, kind, from);
                captured.Add(stream);
                Log($"  候補 {kind} {Short(url)} from={Short(from)}");
                if (kind == StreamKind.Dash) found.TrySetResult();
                if (kind == StreamKind.Hls) _ = CheckHlsAsync(stream);
                if (kind == StreamKind.Mp4) _ = CheckMp4Async(stream);
            }
            async Task CheckHlsAsync(CapturedStream stream)
            {
                var type = await InspectHlsAsync(stream, userAgent);
                Log($"  再生リスト {type} {Short(stream.Url)}");
                if (type == HlsType.Live)
                {
                    liveHosts.Add(new Uri(stream.Url).Host);
                    captured.RemoveAll(c => liveHosts.Contains(new Uri(c.Url).Host));
                }
                else if (type == HlsType.Vod)
                {
                    verified.Add(stream.Url);
                    found.TrySetResult();
                }
            }
            async Task CheckMp4Async(CapturedStream stream)
            {
                // 本編の動画は大きい。広告の短い動画と見分けるため、大きさ（50 MB 以上）で確かめる
                var size = await ContentLengthAsync(stream, userAgent);
                Log($"  動画の大きさ {(size is { } s ? $"{s / 1048576.0:0.0} MB" : "不明")} {Short(stream.Url)}");
                if (size >= 50L << 20)
                {
                    verified.Add(stream.Url);
                    found.TrySetResult();
                }
                else if (size is { } small && small < 20L << 20) captured.Remove(stream);
            }
            static string? Header(CoreWebView2HttpRequestHeaders h, string name)
            {
                try { return h.Contains(name) ? h.GetHeader(name) : null; }
                catch (ArgumentException) { return null; }
            }
            core.FrameNavigationStarting += (_, a) =>
            {
                if (Uri.TryCreate(a.Uri, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && !StreamCapture.IsSameSite(a.Uri, job.Url))
                {
                    var ad = StreamCapture.IsLikelyAd(a.Uri);
                    Log($"  枠 {(ad ? "広告" : "")} {Short(a.Uri)}");
                    if (ad) return;
                    playerPage = a.Uri;
                    if (StreamCapture.IsPlayerCandidate(a.Uri) && !playerPages.Contains(a.Uri)) playerPages.Add(a.Uri);
                }
            };
            foreach (var pattern in new[] { "*m3u8*", "*.mpd*", "*.mp4*" })
                core.AddWebResourceRequestedFilter(pattern, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            // 動画の要素（<video>）が読む通信は、拡張子がなくても拾う（streamtape・dood などは .mp4 の付かない URL で流す）
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Media, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, a) =>
            {
                // プレーヤーのページそのもの（…/e/xxx/name.mp4 のような URL）は動画ではない
                if (a.ResourceContext is CoreWebView2WebResourceContext.Document) return;
                var url = a.Request.Uri;
                var kind = StreamCapture.Classify(url);
                if (kind == StreamKind.None && a.ResourceContext == CoreWebView2WebResourceContext.Media && url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    kind = StreamKind.Mp4;
                Capture(url, kind, Header(a.Request.Headers, "Referer"));
            };
            core.WebResourceResponseReceived += (_, a) =>
            {
                string? type = null;
                try { if (a.Response.Headers.Contains("Content-Type")) type = a.Response.Headers.GetHeader("Content-Type"); }
                catch (ArgumentException) { }
                if (type is null || !(type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) || type.Contains("dash+xml", StringComparison.OrdinalIgnoreCase))) return;
                Capture(a.Request.Uri, StreamCapture.Classify(a.Request.Uri, type), Header(a.Request.Headers, "Referer"));
            };

            await NavigateAsync(core, job.Url, ct);
            var title = (core.DocumentTitle ?? "").Trim();
            if (title.Length > 0 && (job.Title.StartsWith("ID ") || job.Title == job.Id)) job.Title = title;
            if (job.Thumbnail is null)
            {
                var og = await core.ExecuteScriptAsync("document.querySelector('meta[property=\"og:image\"]')?.content || ''");
                _ = LoadThumbnailAsync(job, JsonSerializer.Deserialize<string>(og));
            }
            Raise(job.Source, job.Id);
            job.Detail = "ページの中の動画を探しています…";
            try { await found.Task.WaitAsync(WebCaptureWait, ct); }
            catch (TimeoutException) { }
            // 画質の一覧（master）が後から来ることがあるので、少しだけ待ってから選ぶ
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            var usable = captured.Where(c => !liveHosts.Contains(new Uri(c.Url).Host)).ToList();
            if (usable.Count == 0 && playerPages.Count == 0)
                throw new InvalidOperationException(liveHosts.Count > 0
                    ? "ページの中に、保存できる動画が見つかりませんでした（見つかったのは生配信の広告だけでした）。"
                    : "ページの中に動画が見つかりませんでした。ページの構成が変わったか、プレーヤーが読み込めなかった可能性があります。");
            // 本編と確かめたものを先に試す。それでもだめなら、プレーヤーのページを yt-dlp に直接渡す（dood など yt-dlp が対応しているもの）
            var streams = StreamCapture.Ranked(usable).OrderByDescending(s => verified.Contains(s.Url)).Take(5)
                .Concat(playerPages.Take(4).Select(p => new CapturedStream(p, StreamKind.None, job.Url))).ToList();
            Log($"  保存に使う候補：{string.Join(" / ", streams.Select(s => Short(s.Url)))}");

            // 配信元が cookie を見ることがあるので、動画とプレーヤーのサイトの cookie を yt-dlp に渡す
            var cookies = new List<NetscapeCookie>();
            foreach (var site in streams.SelectMany(s => new[] { s.Url, s.Referer }).OfType<string>().Distinct())
                foreach (var c in await core.CookieManager.GetCookiesAsync(site))
                    cookies.Add(new(c.Domain, c.Path, c.IsSecure, c.IsHttpOnly, c.IsSession ? 0 : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds(), c.Name, c.Value));
            string? cookieFile = null;
            if (cookies.Count > 0)
            {
                cookieFile = Path.Combine(dataFolder, $"capture-cookies-{job.Source}-{job.Id}.txt");
                await File.WriteAllTextAsync(cookieFile, XDownload.ToNetscape(cookies.DistinctBy(c => (c.Domain, c.Path, c.Name))), ct);
            }
            return new(streams, core.Settings.UserAgent, cookieFile);
        }
        finally
        {
            // 見えないブラウザが動画を読み続けないよう、保存の前に閉じる
            controller.Close();
        }
    }

    /// <summary>
    /// HLS の再生リストを1回読んで、録画済み（VOD）か生配信かを調べる。画質の一覧（master）なら最初の画質を読む。
    /// 配信元に合わせて、プレーヤーのページを Referer にし、ブラウザと同じ User-Agent で読む。読めなければ Unknown。
    /// </summary>
    static async Task<HlsType> InspectHlsAsync(CapturedStream stream, string? userAgent)
    {
        try
        {
            var url = stream.Url;
            for (var depth = 0; depth < 2; depth++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (Uri.TryCreate(stream.Referer, UriKind.Absolute, out var r))
                {
                    request.Headers.Referrer = r;
                    request.Headers.TryAddWithoutValidation("Origin", $"{r.Scheme}://{r.Authority}");
                }
                if (!string.IsNullOrEmpty(userAgent)) { request.Headers.UserAgent.Clear(); request.Headers.TryAddWithoutValidation("User-Agent", userAgent); }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await web.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 2_000_000) return HlsType.Unknown;
                var text = await response.Content.ReadAsStringAsync(timeout.Token);
                var type = HlsPlaylist.Inspect(text);
                if (type != HlsType.Master) return type;
                if (HlsPlaylist.FirstVariant(text, url) is not { } variant) return HlsType.Unknown;
                url = variant;
            }
            return HlsType.Unknown;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            return HlsType.Unknown;
        }
    }

    /// <summary>動画ファイルの大きさ（バイト）。先頭の1バイトだけを頼んで、返ってきた全体の大きさを読む。分からなければ null。</summary>
    static async Task<long?> ContentLengthAsync(CapturedStream stream, string? userAgent)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, stream.Url);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            if (Uri.TryCreate(stream.Referer, UriKind.Absolute, out var r))
            {
                request.Headers.Referrer = r;
                request.Headers.TryAddWithoutValidation("Origin", $"{r.Scheme}://{r.Authority}");
            }
            if (!string.IsNullOrEmpty(userAgent)) { request.Headers.UserAgent.Clear(); request.Headers.TryAddWithoutValidation("User-Agent", userAgent); }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await web.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentType?.MediaType is { } type && !type.StartsWith("video/") && type != "application/octet-stream") return null;
            return response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            return null;
        }
    }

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

    /// <summary>
    /// <summary>拾った動画を yt-dlp で保存し、保存したファイルを返す。容量不足で一時停止したときは null。</summary>
    async Task<string?> SaveCapturedAsync(DownloadJob job, string exe, string ffmpeg, Captured captured)
    {
        var target = await ChooseTargetAsync(job, ".mp4", null);
        if (target is null) { job.State = DownloadState.Canceled; return null; }
        string? lastError = null;
        // 候補を順に試す。生配信（広告など）は yt-dlp が飛ばしてファイルが出ないので、次の候補へ
        foreach (var stream in captured.Streams)
        {
            job.Detail = stream.Kind == StreamKind.Hls ? "HLS を保存しています…"
                : stream.Kind == StreamKind.None ? "プレーヤーのページから保存を試しています…" : "保存しています…";
            var (exitCode, error, files, _) = await RunYtDlpProcessAsync(job, exe, StreamCapture.BuildArguments(stream, target, ffmpeg, captured.UserAgent, captured.CookieFile));
            if (job.Cancellation.IsCancellationRequested) { job.State = DownloadState.Canceled; return null; }
            if (exitCode == 0 && files.Count > 0) return files[0];
            if (exitCode != 0 && await StopIfOutOfSpaceAsync(job, DiskSpace.IsDiskFullMessage(error))) return null;
            lastError = exitCode == 0 ? "見つかった動画は生配信（広告など）だったため、保存しませんでした。"
                : error.Length > 0 ? error : $"yt-dlp がエラーで終了しました（{exitCode}）。";
            Log($"  yt-dlp 失敗 {Short(stream.Url)}：{lastError}");
        }
        throw new InvalidOperationException("保存できませんでした：" + lastError);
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

    /// <summary>
    /// 「URL から保存」：まず yt-dlp に URL をそのまま渡す（多くのサイトに対応）。だめなら見えないブラウザでページを開き、
    /// ページの中の動画（m3u8 など）を拾って保存する。保存先は「保存先\web\」。
    /// </summary>
    async Task RunWebAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? cookieFile = null;
        Captured? captured = null;
        try
        {
            var exe = store.GetSetting(SettingKeys.YtDlpPath);
            if (exe is null || !File.Exists(exe))
                throw new InvalidOperationException("yt-dlp が未設定です。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」で入手してください。");
            var folder = FileNames.ResolveSaveFolder(store, Sources.Web)
                ?? throw new InvalidOperationException("保存先が未設定です。「URL から保存」の画面か「設定」で指定してください。");
            await CreateFolderAsync(folder);
            ct.ThrowIfCancellationRequested();
            var ffmpeg = store.GetSetting(SettingKeys.FfmpegPath) is { } f && File.Exists(f) ? f : null;

            // アプリ内のブラウザでログインしているサイトなら、その cookie を使う（使い終わったら消す）
            job.Detail = "yt-dlp で調べています…";
            var cookies = await GetCookiesAsync(job.Url);
            if (cookies.Count > 0)
            {
                cookieFile = Path.Combine(dataFolder, $"web-cookies-{job.Id}.txt");
                await File.WriteAllTextAsync(cookieFile, XDownload.ToNetscape(cookies), ct);
            }
            var (exitCode, error, files, downloaded) = await RunYtDlpProcessAsync(job, exe, WebVideo.BuildArguments(job.Url, job.Id, folder, ffmpeg, cookieFile));
            if (ct.IsCancellationRequested) { job.State = DownloadState.Canceled; return; }
            if (exitCode == 0 && files.Count > 0)
            {
                Complete(job, files[0], downloaded ? null : "同じ名前のファイルがあるため、ダウンロードしませんでした");
                return;
            }
            if (exitCode != 0 && await StopIfOutOfSpaceAsync(job, DiskSpace.IsDiskFullMessage(error))) return;

            // yt-dlp が対応していないページ：見えないブラウザでページの中の動画を探す
            var ytdlpError = error.Length > 0 ? error : $"yt-dlp がエラーで終了しました（{exitCode}）";
            if (ffmpeg is null)
                throw new InvalidOperationException($"{ytdlpError}\nページの中の動画を探して保存するには ffmpeg が必要です。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」で入手してください。");
            job.State = DownloadState.Preparing;
            job.Progress = 0;
            Raise(job.Source, job.Id);
            try { captured = await CaptureStreamAsync(job, ct); }
            catch (InvalidOperationException ex) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"保存できませんでした。yt-dlp：{ytdlpError}／ページ：{ex.Message}");
            }
            if (await SaveCapturedAsync(job, exe, ffmpeg, captured) is { } file) Complete(job, file);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (TimeoutException)
        {
            Fail(job, "時間内にページを開けませんでした。", retry: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                   or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            Fail(job, ex.Message, ex);
        }
        finally
        {
            job.CancelDownload = null;
            DeleteQuietly(cookieFile);
            DeleteQuietly(captured?.CookieFile);
        }
    }

    /// <summary>アプリ内のブラウザ（サイトのタブと共通）に保存されている、その URL の cookie。</summary>
    async Task<List<NetscapeCookie>> GetCookiesAsync(string url)
    {
        var controller = await environment!.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            var list = await controller.CoreWebView2.CookieManager.GetCookiesAsync(url);
            return list.Select(c => new NetscapeCookie(c.Domain, c.Path, c.IsSecure, c.IsHttpOnly,
                    c.IsSession ? 0 : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds(), c.Name, c.Value))
                .DistinctBy(c => (c.Domain, c.Path, c.Name)).ToList();
        }
        finally
        {
            controller.Close();
        }
    }

    /// <summary>「タイトル_jp.mp4」の jp。付いていなければファイル名。</summary>
    static string LanguageTag(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var i = name.LastIndexOf('_');
        return i >= 0 && name.Length - i - 1 is >= 2 and <= 3 ? name[(i + 1)..] : Path.GetFileName(path);
    }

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

    /// <param name="requeue">容量不足のとき、待機中に戻して一時停止する（保存ボタンから始めたもの。サイトのリンクを直接押したものは失敗にする）。</param>
    async Task TrackAsync(DownloadJob job, CoreWebView2DownloadOperation op, bool requeue = false)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        job.CancelDownload = () => { try { op.Cancel(); } catch (InvalidOperationException) { } };
        op.BytesReceivedChanged += (_, _) =>
        {
            job.SetBytes(op.BytesReceived, (long)(op.TotalBytesToReceive ?? 0));
            RaiseProgress(job);
        };
        op.StateChanged += (_, _) =>
        {
            if (op.State == CoreWebView2DownloadState.Completed) done.TrySetResult(true);
            else if (op.State == CoreWebView2DownloadState.Interrupted) done.TrySetResult(false);
        };
        if (op.State == CoreWebView2DownloadState.Completed) done.TrySetResult(true);
        else if (op.State == CoreWebView2DownloadState.Interrupted) done.TrySetResult(false);

        if (await done.Task)
        {
            job.SetBytes(op.BytesReceived, op.BytesReceived);
            var path = op.ResultFilePath;
            if (job.Path is { } target && target != path && BecomesPdf(job, target))
            {
                try { path = await FinishZipAsync(job, path, target); }
                catch (OperationCanceledException) { job.State = DownloadState.Canceled; }
                catch (Exception ex) when (PostPdf.IsFailure(ex)) { Fail(job, ex.Message, ex); }
                if (job.State != DownloadState.Downloading)
                {
                    job.CancelDownload = null;
                    Raise(job.Source, job.Id);
                    return;
                }
            }
            job.Path = path;
            job.State = DownloadState.Completed;
            if (job.Id.Length > 0) store.RecordSaved(job.Source, job.Id, job.Url, job.Title, path);
            job.CompletedAt = DateTimeOffset.Now;
            job.LogId = store.AddDownloadLog(job.Source, job.Id, job.Title, job.Url, path);
        }
        else if (op.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled || job.Cancellation.IsCancellationRequested)
            job.State = DownloadState.Canceled;
        else if (requeue && await StopIfOutOfSpaceAsync(job, op.InterruptReason == CoreWebView2DownloadInterruptReason.FileNoSpace))
        {
            // 容量不足：待機中に戻してこのサイトを一時停止した
        }
        else if (op.InterruptReason == CoreWebView2DownloadInterruptReason.FileNoSpace)
            Fail(job, "保存先の空き容量が足りません。空きを作ってから再試行してください。");
        else
            Fail(job, "ダウンロードが中断されました（" + op.InterruptReason + "）", retry: true);
        job.CancelDownload = null;
        Raise(job.Source, job.Id);
    }

    /// <summary>DLsite のダウンロードの URL からファイルでなく HTML が返った（購入していないか、ログインしていない）。</summary>
    sealed class DlsiteNotPurchasedException(string message) : InvalidOperationException(message);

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

    /// <summary>Pawchive の投稿のファイルの一部（または全部）が配信元になかった（取れたものは保存済み）。自動ではやり直さない。</summary>
    sealed class PawchiveFilesMissingException(string message, Exception? inner)
        : HttpRequestException(message, inner, System.Net.HttpStatusCode.NotFound);

    /// <summary>投稿の中で一度ファイルがなかったあとは、待ってやり直すのは 1 回だけ（2 秒）。</summary>
    static readonly IReadOnlyList<TimeSpan> MissingFileRetryDelays = [TimeSpan.FromSeconds(2)];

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
    /// 作品のページに載っている作者（hitomi.la の作家・サークル、Rule34Video のモデル・投稿者）を作品の投稿者として記録し、
    /// フォルダに使う表示名を返す。分からなければ null。
    /// </summary>
    async Task<string?> RecordPageAuthorAsync(CoreWebView2 core, DownloadJob job)
    {
        if (job.Id.Length == 0 || BulkCollect.UserPattern(job.Source) is not { } pattern) return null;
        try
        {
            var json = await core.ExecuteScriptAsync(CreatorFolders.AuthorLinksScript(pattern));
            var links = JsonSerializer.Deserialize<List<PageLink>>(json) ?? [];
            var (accounts, name) = CreatorFolders.PickAuthor(job.Source, links.Select(l => (l.Url ?? "", l.Text ?? "")));
            if (accounts.Count > 0)
                store.RecordItemAccounts(job.Source, accounts.Select(a => (job.Id, a.AccountId, (string?)job.Title, (string?)job.Url, (string?)null)));
            return name;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log($"作品のページの作者を読めない {job.Url}：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    sealed record PageLink([property: System.Text.Json.Serialization.JsonPropertyName("url")] string? Url,
        [property: System.Text.Json.Serialization.JsonPropertyName("text")] string? Text);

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

    internal static async Task NavigateAsync(CoreWebView2 core, string url, CancellationToken ct)
    {
        var results = System.Threading.Channels.Channel.CreateUnbounded<CoreWebView2NavigationCompletedEventArgs>();
        void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e) => results.Writer.TryWrite(e);
        core.NavigationCompleted += Handler;
        try
        {
            core.Navigate(url);
            CoreWebView2NavigationCompletedEventArgs result;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(PageTimeout);
                try { result = await results.Reader.ReadAsync(timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
            }
            if (!result.IsSuccess && StatusCode(result) is 403 or 503)
            {
                // Cloudflare などの確認ページ（403・503）は、少し待つと自動で本来のページに移ることが多い
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TimeSpan.FromSeconds(25));
                try { while (!result.IsSuccess) result = await results.Reader.ReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            if (!result.IsSuccess) throw new InvalidOperationException("作品ページを開けませんでした（" + NavigationError(result) + "）");
        }
        finally
        {
            core.NavigationCompleted -= Handler;
        }
    }

    /// <summary>
    /// ページを開けなかった理由。サイトがエラーのページを返したとき WebView2 は「Unknown」としか言わないので、HTTP の番号から説明する。
    /// </summary>
    static int StatusCode(CoreWebView2NavigationCompletedEventArgs e)
    {
        try { return e.HttpStatusCode; }
        catch (Exception ex) when (ex is InvalidCastException or NotImplementedException or System.Runtime.InteropServices.COMException) { return 0; }
    }

    static string NavigationError(CoreWebView2NavigationCompletedEventArgs e)
    {
        var code = StatusCode(e);
        return code switch
        {
            404 or 410 => $"HTTP {code}：作品が削除された可能性があります",
            403 => "HTTP 403：サイトに拒否されました。サイトのタブでその作品を開き、確認画面が出ればそれを済ませてから再試行してください",
            429 => "HTTP 429：アクセスが多すぎます。しばらく待ってから再試行してください",
            503 => "HTTP 503：サイトが一時的に応答できない状態です（混雑か確認画面）。サイトのタブでそのページが開けるか確かめてから再試行してください",
            >= 500 => $"HTTP {code}：サイト側のエラーです。しばらく待ってから再試行してください",
            >= 400 => $"HTTP {code}",
            _ => e.WebErrorStatus switch
            {
                CoreWebView2WebErrorStatus.Disconnected or CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.ConnectionReset
                    => "通信が切れました。再試行してください",
                CoreWebView2WebErrorStatus.Timeout => "サイトの応答がありません",
                CoreWebView2WebErrorStatus.HostNameNotResolved or CoreWebView2WebErrorStatus.CannotConnect => "サイトにつながりません",
                CoreWebView2WebErrorStatus.OperationCanceled => "ページの読み込みが途中で止まりました。再試行してください",
                var s => s.ToString(),
            },
        };
    }

    /// <summary>
    /// Rule34Video の作品ページから公式のダウンロードリンク（/get_file/ を含むリンク）を集め、最も高い解像度を選ぶ。
    /// プレビュー動画は除く。ログインしないと出ない画質は、アプリ内ブラウザでログインしておけば対象になる。
    /// </summary>
    static async Task<(string Href, int Quality)> FindRule34LinkAsync(CoreWebView2 core, CancellationToken ct)
    {
        const string script = """
            (() => [...document.querySelectorAll('a[href*="/get_file/"]')]
              .filter(a => !/_preview\.mp4/i.test(a.href))
              .map(a => { const t = (a.textContent || '').trim(); const m = (t + ' ' + a.href).match(/(\d{3,4})p/i);
                          return { href: a.href, q: m ? +m[1] : 0 }; }))()
            """;
        for (int attempt = 0; attempt < 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var json = await core.ExecuteScriptAsync(script);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                var best = doc.RootElement.EnumerateArray()
                    .Select(e => (Href: e.GetProperty("href").GetString()!, Quality: e.GetProperty("q").GetInt32()))
                    .OrderByDescending(x => x.Quality).First();
                return best;
            }
            await Task.Delay(1000, ct);
        }
        throw new InvalidOperationException("ダウンロードリンクが見つかりません。ログインが必要な作品か、ページの構成が変わった可能性があります。");
    }

    /// <summary>hitomi.la の作品ページにある公式の Download ボタンを押す。</summary>
    static async Task ClickHitomiDownloadAsync(CoreWebView2 core, CancellationToken ct)
    {
        const string script = """
            (() => { const b = document.querySelector('#dl-button')
                       || [...document.querySelectorAll('a, button')].find(e => /^\s*download\s*$/i.test(e.textContent || ''));
                     if (!b) return false; b.click(); return true; })()
            """;
        for (int attempt = 0; attempt < 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (await core.ExecuteScriptAsync(script) == "true") return;
            await Task.Delay(1000, ct);
        }
        throw new InvalidOperationException("作品ページに Download ボタンが見つかりません。");
    }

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
