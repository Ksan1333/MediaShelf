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

/// <summary>Stopped：新着の整理でよく消す作者の作品なので止めた（もう一度頼めば保存する）。Unavailable：以前「取得できない」と分かった作品（再試行ボタンからなら、もう一度試せる）。</summary>
public enum EnqueueResult { Added, AlreadyQueued, AlreadySaved, Unavailable, Stopped }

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
    /// <param name="force">保存済み・取得できないと分かった作品も並べる。保存済みの YouTube の動画なら再ダウンロードになる（もう一度保存するか聞くサイトも。起動し直しても、保存済みとして捨てない）。</param>
    /// <param name="audioOnly">YouTube の音声だけを保存する。</param>
    /// <param name="redownload">
    /// YouTube の再ダウンロードにする（保存の記録がなく archive.txt にだけある動画も、履歴で飛ばさずに取り直す）。force と一緒に使う。
    /// </param>
    /// <param name="evenIfStopped">
    /// 整理でよく消す作者の作品でも、止めずに保存するか。null（1 件ずつ頼むとき）なら、止めてある作品をもう一度頼んだときだけ止めない（理由はもう見せてある）。
    /// </param>
    public EnqueueResult Enqueue(string source, string id, string url, string? title, bool force = false, string? thumbnailUrl = null, string? folder = null,
        bool audioOnly = false, bool redownload = false, bool? evenIfStopped = null)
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
            | ((source == Sources.YouTube || Sources.AsksWhenOwned(source)) && force && (saved || redownload) ? DownloadOptions.Redownload : DownloadOptions.None)
            | ((evenIfStopped ?? existing?.State == DownloadState.Stopped) || existing is { EvenIfStopped: true } ? DownloadOptions.EvenIfStopped : DownloadOptions.None);
        var job = new DownloadJob(source, id, url, string.IsNullOrWhiteSpace(title) ? null : title)
        {
            Folder = folder, Options = options, SitePaused = paused.Contains(source),
            AddedAt = existing is { State: DownloadState.Failed or DownloadState.Canceled } ? existing.AddedAt : DateTimeOffset.Now,
        };
        var stopped = StopIfOftenDeleted(job, pageRead: false);
        Jobs.Insert(0, job);
        _ = LoadThumbnailAsync(job, thumbnailUrl);
        Raise(source, id);
        if (stopped) return EnqueueResult.Stopped;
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

    /// <summary>自動で再開する時刻。利用者が再開するまで止めたままなら null。</summary>
    internal DateTimeOffset? ResumesAt(string source) => pauseReasons.GetValueOrDefault(source)?.ResumeAt;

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

    /// <summary>失敗・キャンセルしたものと、止めたものを一覧から消す（完了したものは履歴として残す）。</summary>
    public void ClearFinished()
    {
        foreach (var j in Jobs.Where(j => j.State is DownloadState.Failed or DownloadState.Canceled or DownloadState.Stopped).ToList())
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
        job.ThumbnailLoader = () => thumbs.TryLoad(source, job.Id);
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
            try
            {
                await RunAsync(job);
            }
            catch (Exception ex)
            {
                // 思いがけない失敗でも「準備中」のまま残さない（残ると、やり直しもできない）
                if (job.Cancellation.IsCancellationRequested) job.State = DownloadState.Canceled;
                else Fail(job, ex.Message, ex);
                Raise(job.Source, job.Id);
            }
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
                Sources.X when job.IsLight => IntervalBetweenJobs,
                Sources.YouTube or Sources.X => IntervalBetweenYouTube,
                Sources.Pixiv or Sources.Dlsite or Sources.AsmrOne => IntervalBetweenPixiv,
                Sources.Booth => BoothGap,
                Sources.Nhentai => Nhentai.Gap,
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
        var folder = job.Source == Sources.AsmrOne ? CreatorFolders.AsmrOneRoot(store)
            : job.Source == Sources.Booth ? CreatorFolders.BoothFolder(store, BoothKind(job.Id)) : FileNames.ResolveFolder(store, job.Source);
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
        PauseSite(job.Source, message, resumeAfter);
    }

    /// <summary>サイトを自動で一時停止する（もう止まっていれば、そのまま）。</summary>
    void PauseSite(string source, string message, TimeSpan? resumeAfter)
    {
        var already = paused.Contains(source);
        SetPaused(source, true);
        if (already) return;
        var now = DateTimeOffset.Now;
        pauseReasons[source] = new(message, now, resumeAfter is { } wait ? now + wait : null);
        SavePauseReasons();
        Log($"一時停止 {source}：{message}" + (resumeAfter is { } w ? $"（{w.TotalMinutes:0}分後に自動で再開）" : ""));
        EnsureResumeTimer();
        AutoPaused?.Invoke(source, PauseReason(source) ?? message);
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
            try { await ensure(job.Source == Sources.Booth ? Booth.SettingSource(BoothKind(job.Id)) : job.Source); }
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
        if (StopIfOftenDeleted(job, pageRead: false)) // 待っている間に、止める作者になったもの
        {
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
        if (job.Source == Sources.Misskey)
        {
            await RunMisskeyAsync(job);
            Raise(job.Source, job.Id);
            return;
        }
        if (job.Source == Sources.Nhentai)
        {
            await RunNhentaiAsync(job);
            Raise(job.Source, job.Id);
            return;
        }
        if (job.Source == Sources.Booth)
        {
            await RunBoothAsync(job);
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
            if (FileNames.IsNameless(job.Title, job.Id) || job.Title.StartsWith("ID ")) job.Title = core.DocumentTitle;
            author = await RecordPageAuthorAsync(core, job);
            await RecordPageInfoAsync(core, job);
            if (StopIfOftenDeleted(job, pageRead: true)) return;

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
        catch (PageFailedException ex) when (ex.Missing && job.Source == Sources.Hitomi)
        {
            Fail(job, "hitomi.la にこの作品がありません（消えたか、まだ載っていません）。e-hentai で見つけた作品なら、作品のページの「Archive Download」から保存できます。");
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

    /// <summary>ASMR Online・DLsite の保存待ちを入れ替えたとき（説明）。サイトの画面の下の帯に出す。</summary>
    public event Action<string>? Notice;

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
