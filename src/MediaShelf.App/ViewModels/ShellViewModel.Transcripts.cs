using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.App.Transcription;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.ViewModels;

// 動画と音声の文字起こし（docs/design/features/search.md B）。右クリック・プレイヤーの「文字」と、設定で選んだフォルダーの新しいもの。
public partial class ShellViewModel
{
    private readonly List<string> _speechFolders = [];

    /// <summary>起こしている・順番を待っているファイル。</summary>
    private readonly HashSet<string> _transcribing = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<BackgroundJob> _speechJobs = [];
    private CancellationTokenSource? _whisperCancel;

    public bool IsTranscribing => _speechJobs.Count > 0;

    // ---- プレイヤーの「文字」 ----

    public TranscriptViewModel Transcript => field ??= MakeTranscript();

    private TranscriptViewModel MakeTranscript()
    {
        var made = new TranscriptViewModel(_library, _dialogs, path => _ = TranscribeAsync([path], JobPriority.Started), text => StatusText = text);
        made.SeekRequested += seconds => Player?.Seek(seconds);
        return made;
    }

    /// <summary>右の欄に「情報」と「文字」の切り替えを出すか。</summary>
    public bool HasTranscriptTab => IsVideoOpen && IsFeatureOn(Feature.Transcripts);

    /// <summary>「文字」を選んでいる（開いている間だけ覚える）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsTranscript))]
    public partial bool IsTranscriptChosen { get; set; }

    public bool ShowsTranscript => HasTranscriptTab && IsTranscriptChosen;

    [RelayCommand]
    private void ChooseInfoTab(string? tab) => IsTranscriptChosen = tab == "Transcript";

    partial void OnIsTranscriptChosenChanged(bool value) => RefreshTranscript();

    /// <summary>開いた動画・曲の送り・起こし終えたときに読み直す。</summary>
    private void RefreshTranscript()
    {
        OnPropertyChanged(nameof(HasTranscriptTab));
        OnPropertyChanged(nameof(ShowsTranscript));
        if (!ShowsTranscript || Player is not { } player || player.Index >= player.Items.Count)
            return;
        var path = player.Items[player.Index].Path;
        Transcript.Show(LibraryService.CanTranscribe(path) ? path : null, _transcribing.Contains(path));
    }

    private void FollowTranscript(PlayerViewModel player, string? property)
    {
        if (!ReferenceEquals(player, Player))
            return;
        if (property == nameof(PlayerViewModel.Index))
            RefreshTranscript();
        else if (property == nameof(PlayerViewModel.Position) && ShowsTranscript)
            Transcript.Follow(player.Position);
    }

    // ---- スマホの音声の画面の「字幕」 ----

    /// <summary>今聞き取っているファイルと、その進み（生成が終わるのを待っている間は null）。</summary>
    private (string Path, double? Part) _hearing = ("", null);

    /// <summary>スマホから頼まれた曲（終わるまで、窓を出さない本体を終わらせない）。</summary>
    private readonly HashSet<string> _phoneHearing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 曲の聞き取りを始める（start）・様子を答える。path は、サーバーが公開フォルダーの中と確かめた場所。
    /// hearing が false なら、もう聞き取っていない（終わった・止めた）。
    /// </summary>
    private async Task<DeskReply> HearForPhoneAsync(string path, bool start)
    {
        if (start && !_transcribing.Contains(path))
        {
            if (!IsFeatureOn(Feature.Transcripts))
                return Failed("PC の設定で「動画と音声を文字に起こす」を切っています");
            if (!LibraryService.CanTranscribe(path))
                return Failed("この曲は聞き取れません");
            if (!IsWhisperInstalled)
                await RefreshWhisperStateAsync();
            if (!IsWhisperInstalled)
                return Failed("PC に文字起こしのプログラムが入っていません（PC の設定の「機能」の「検索」で入れられます）");
            _phoneHearing.RemoveWhere(p => !_transcribing.Contains(p));
            _phoneHearing.Add(path);
            _ = TranscribeAsync([path], JobPriority.Started);
        }
        var isHearing = _transcribing.Contains(path);
        var isNow = isHearing && _hearing.Path.Equals(path, StringComparison.OrdinalIgnoreCase);
        return Answer(new JsonObject
        {
            ["hearing"] = isHearing,
            ["part"] = isNow ? _hearing.Part : null,
            ["paused"] = isNow && _hearing.Part is null,
        });
    }

    // ---- 右クリック ----

    private static bool IsSpeechTarget(WorkSummary work) => work.Kind is MediaKind.Video or MediaKind.Audio
        && !(work.Unit == WorkUnit.File && !LibraryService.CanTranscribe(work.SourcePath)); // ZIP の中の音声は起こせない

    public bool CanTranscribeMenu => IsFeatureOn(Feature.Transcripts) && TargetsOf(null).Any(t => IsSpeechTarget(t.Work));

    public string TranscribeMenuText => TargetsOf(null).Count(t => IsSpeechTarget(t.Work)) is > 1 and var count ? $"文字に起こす（{count:N0} 件）" : "文字に起こす";

    public string TranscribeEnglishMenuText => TargetsOf(null).Count(t => IsSpeechTarget(t.Work)) is > 1 and var count ? $"英語で文字に起こす（{count:N0} 件）" : "英語で文字に起こす";

    [RelayCommand]
    private Task TranscribeWorksAsync(object? target) => TranscribeWorksAsync(target, english: false); // 作者・タグのカードの右クリックからも来る

    /// <summary>英語の動画（2026-12-22。言葉は日本語に決めて起こすので、英語のものは 1 本ずつ選んでもらう）。</summary>
    [RelayCommand]
    private Task TranscribeWorksInEnglishAsync(object? target) => TranscribeWorksAsync(target, english: true);

    /// <param name="english">英語で起こすか。日本語のとき、まとめて頼んだ分では、英語で起こしてあるものは英語のまま飛ばす。</param>
    private async Task TranscribeWorksAsync(object? target, bool english)
    {
        var works = TargetsOf(target as WorkRow).Select(t => t.Work).Where(IsSpeechTarget).ToList();
        var roots = _roots;
        var paths = await Task.Run(() => works.SelectMany(w => IsLoose(w) ? [w.SourcePath] : _library.OpenPlaylist(w, roots).Items?.Select(i => i.Path) ?? [])
            .Where(p => LibraryService.CanTranscribe(p) && File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        var found = paths.Count;
        if (found > 1) // まとめて頼んだときは、起こし終わったものを飛ばす（1 件だけなら、起こし直す）
        {
            var (all, allRoots) = (_allWorks, roots);
            paths = await Task.Run(() => _library.NotYetTranscribed(paths, AdultPaths(paths, all, allRoots).Contains, _ => english).ToList());
        }
        if (found == 0)
            StatusText = "文字に起こせる動画・音声が見つかりません";
        else if (paths.Count == 0)
            StatusText = $"{found:N0} 件とも、もう文字に起こしてあります";
        else
        {
            await TranscribeAsync(paths, JobPriority.Started, english || found == 1 ? english : null); // 1 件だけなら、選んだ言葉で起こし直す
            if (found > paths.Count)
                StatusText = $"起こしてある {found - paths.Count:N0} 件を飛ばし、{paths.Count:N0} 件を起こします";
        }
    }

    /// <summary>列に並べて文字に起こす。</summary>
    /// <param name="english">英語で起こすか。null は、英語で起こしてあるものは英語、ほかは日本語（起こし直す・自動で起こすフォルダー）。</param>
    internal async Task TranscribeAsync(IReadOnlyList<string> paths, JobPriority priority, bool? english = null)
    {
        if (!IsWhisperInstalled)
            await RefreshWhisperStateAsync();
        if (!IsWhisperInstalled)
        {
            StatusText = $"文字に起こすには、設定の「{FeatureSettings}」の「検索」で、文字起こしのプログラムを入れてください";
            return;
        }
        IReadOnlyList<string> due = [.. paths.Where(_transcribing.Add)];
        if (due.Count == 0)
            return;
        MarkSpeech();
        RefreshTranscript();
        IProgress<(string Path, string? Problem)> finished = new Progress<(string Path, string? Problem)>(f => Transcribed(f.Path, f.Problem)); // 画面のスレッドに届く
        IProgress<(string Path, double? Part)> heard = new Progress<(string Path, double? Part)>(h =>
        {
            _hearing = h; // スマホにも、同じ進みを出す
            Contents?.Hear(h.Path, h.Part);
        });
        IndexResult? result = null;
        string? error = null;
        var (works, roots) = (_allWorks, _roots);
        var adult = await Task.Run(() => AdultPaths(due, works, roots)); // R18 の作品のファイル（言葉と書き方を変える）
        var inEnglish = english is { } all ? (all ? due.ToHashSet(StringComparer.OrdinalIgnoreCase) : [])
            : await Task.Run(() => _library.TranscribedInEnglish(due));
        var job = Jobs.Queue.AddOnce("動画と音声を文字に起こす", priority, turns =>
        {
            JobDisks.Forget();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                result = BackgroundIo.Run(() => _library.Transcribe(due, () => Create is { Run.IsActive: true },
                    p =>
                    {
                        heard.Report((due[Math.Min(p.Done, due.Count - 1)], p.Part)); // 音声の画面の字幕の所にも出す
                        turns.Report(100 * (p.Done + (p.Part ?? 0)) / due.Count,
                            $"{p.Done + 1:N0} / {due.Count:N0} 本{(p.Part is { } part ? $"・{part * 100:0}%" : "・生成が終わるのを待っています")}"
                            + RemainingText(watch.Elapsed, p.Done + (p.Part ?? 0), due.Count), 100 * (p.Part ?? 0), due.Count > 1);
                    },
                    (path, problem) => finished.Report((path, problem)), turns, turns.Cancel, adult.Contains, inEnglish.Contains));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new JobFailedException(error = ex.Message);
            }
            return Task.CompletedTask;
        });
        _speechJobs.Add(job);
        try
        {
            await job.Completion;
        }
        finally
        {
            _speechJobs.Remove(job);
            _transcribing.ExceptWith(due);
            _hearing = ("", null);
        }
        if (priority == JobPriority.Started || error is not null)
            StatusText = error is not null ? $"文字に起こせませんでした: {error}"
                : result is not { Cancelled: false } ? "文字起こしを止めました。終わった分は残ります"
                : result.Failed > 0 ? $"{result.Done - result.Failed:N0} 本を文字に起こしました（{result.Failed:N0} 本は音を読み取れませんでした）"
                : $"{result.Done:N0} 本を文字に起こしました。検索欄から探せます";
        if (error is not null)
            CrashLog.Write($"文字起こし: {error}");
        _contentQuery = ""; // 次に一覧を作るとき、探し直す
        RefreshTranscript();
        await LoadSpeechMarksAsync(); // 止めた・待っていた分の「起こし中」を外す
        await RefreshContentIndexStateAsync();
    }

    /// <summary>
    /// 残りの見込み（2026-12-21。何本も起こすと何時間もかかる）。ここまでの 1 本あたりの時間から出す。半分の 1 本も終わらないうちは出さない。
    /// 待っていた時間（生成・休み）も入るので、目安。
    /// </summary>
    internal static string RemainingText(TimeSpan elapsed, double done, int total)
    {
        if (done < 0.5 || done >= total)
            return "";
        var left = TimeSpan.FromSeconds(elapsed.TotalSeconds / done * (total - done));
        return left.TotalMinutes < 1 ? "・残り 1 分ほど"
            : left.TotalHours < 1 ? $"・残り約 {Math.Ceiling(left.TotalMinutes):0} 分"
            : $"・残り約 {(int)left.TotalHours} 時間{(left.Minutes > 0 ? $" {left.Minutes} 分" : "")}";
    }

    /// <summary>R18 の作品（ファイルの作品・束の作品・中にあるフォルダーの作品）のファイル。年齢区分はカードの札と同じ（手で決めた値 → AI → フォルダーの既定）。</summary>
    internal static HashSet<string> AdultPaths(IReadOnlyCollection<string> paths, IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var adult = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = LibraryService.FindWorksByPath(paths, works, roots);
        var rootPaths = roots.Where(r => r.CurrentPath is { Length: > 0 }).GroupBy(r => r.Root.Id).ToDictionary(g => g.Key, g => g.First().CurrentPath!, StringComparer.Ordinal);
        var folders = works.Where(w => w.Unit == WorkUnit.Folder && w.EffectiveAgeRating == AgeRating.R18)
            .Select(w => MarkKeyOf(w, rootPaths)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (found.TryGetValue(path, out var work) ? work.EffectiveAgeRating == AgeRating.R18 : InFolder(CatalogStore.PathKey(path)))
                adult.Add(path);
        }
        return adult;

        bool InFolder(string key)
        {
            for (var end = key.LastIndexOf('\\'); end > 0; end = key.LastIndexOf('\\', end - 1))
            {
                if (folders.Contains(key[..end]))
                    return true;
            }
            return false;
        }
    }

    private void Transcribed(string path, string? problem)
    {
        _transcribing.Remove(path);
        MarkSpeech(problem is null ? path : null);
        if (problem is not null)
            CrashLog.Write($"文字に起こせないファイルがありました: {problem}");
        RefreshTranscript();
        _ = Contents?.RefreshWordsAsync([path]);
    }

    private void StopTranscribing()
    {
        foreach (var job in _speechJobs.ToList())
            StopIndexing(job);
    }

    /// <summary>設定で選んだフォルダーの、新しい動画と音声。</summary>
    private async Task TranscribeFoldersAsync()
    {
        IReadOnlyList<string> folders = [.. _speechFolders];
        if (folders.Count == 0 || !IsWhisperInstalled)
            return;
        var due = await LookAsync(cancel => _library.FindUntranscribed(folders, cancel));
        if (due.Count > 0)
            await TranscribeAsync(due, JobPriority.Scheduled);
    }

    // ---- 設定の「機能」の「検索」 ----

    /// <summary>新しい動画と音声を、裏で起こすフォルダー。</summary>
    public ObservableCollection<string> SpeechFolders => field ??= new(_speechFolders);

    [RelayCommand]
    private void AddSpeechFolder()
    {
        foreach (var path in _dialogs.PickFolders("文字に起こすフォルダーを選ぶ"))
            if (!_speechFolders.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _speechFolders.Add(path);
                SpeechFolders.Add(path);
            }
        SaveSettings();
        IndexContentSoon(TimeSpan.Zero);
    }

    [RelayCommand]
    private void RemoveSpeechFolder(string? path)
    {
        if (path is null || !_speechFolders.Remove(path))
            return;
        SpeechFolders.Remove(path);
        SaveSettings();
    }

    /// <summary>GPU 版を選ぶか（テストで決める）。</summary>
    internal bool UsesGpuWhisper { get; set; } = WhisperTools.HasGpu;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WhisperStatus), nameof(CanInstallWhisper))]
    public partial bool IsWhisperInstalled { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WhisperStatus), nameof(CanInstallWhisper))]
    public partial bool IsInstallingWhisper { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WhisperStatus))]
    public partial long WhisperReceived { get; private set; }

    private string _whisperError = "";

    public bool CanInstallWhisper => !IsInstallingWhisper && !IsWhisperInstalled;

    private double WhisperSize => WhisperTools.Files(UsesGpuWhisper).Sum(f => f.Size) / 1e6;

    public string WhisperInstallText => $"入れる（{WhisperSize:N0} MB）";

    public string WhisperStatus =>
        IsInstallingWhisper ? $"取っています… {WhisperReceived / 1e6:N0} / {WhisperSize:N0} MB"
        : IsWhisperInstalled ? $"導入済み（{(UsesGpuWhisper ? "GPU で動かします" : "CPU で動かします")}）"
        : _whisperError.Length > 0 ? $"未導入（{_whisperError}）"
        : UsesGpuWhisper ? "未導入。この PC では GPU で動かし、精度重視のモデルを使います" : "未導入。この PC では CPU で動かし、速さ重視のモデルを使います（動画と同じくらいの時間がかかります）";

    private async Task RefreshWhisperStateAsync()
    {
        if (_dataDirectory is { } data && await Task.Run(() => WhisperTools.Installed(data) is { } gpu ? (Gpu: gpu, Ffmpeg: LibraryService.FfmpegOf(data) is not null) : default((bool Gpu, bool Ffmpeg)?)) is { Ffmpeg: true } found)
            (UsesGpuWhisper, IsWhisperInstalled) = (found.Gpu, true);
    }

    /// <summary>「入れる」。whisper.cpp とモデル（なければ ffmpeg も）を公式から取る。</summary>
    [RelayCommand]
    internal async Task InstallWhisperAsync()
    {
        if (_dataDirectory is not { } data || !CanInstallWhisper)
            return;
        using var cancel = _whisperCancel = new();
        (_whisperError, WhisperReceived) = ("", 0);
        IsInstallingWhisper = true;
        var progress = new ThrottledProgress<long>(bytes => WhisperReceived = bytes);
        try
        {
            await Task.Run(async () =>
            {
                await WhisperTools.InstallAsync(AiModelHttp, data, UsesGpuWhisper, progress, cancel.Token);
                if (LibraryService.FfmpegOf(data) is null)
                    await ToolInstaller.InstallFfmpegAsync(Path.Combine(data, "collect"), new ProgressRelay<string>(_ => { }), cancel.Token);
            });
            await RefreshWhisperStateAsync();
            StatusText = "文字起こしのプログラムを入れました。動画を右クリックして「文字に起こす」を選ぶと始まります";
        }
        catch (OperationCanceledException)
        {
            _whisperError = "途中で止めました";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            _whisperError = ex.Message;
            StatusText = $"文字起こしのプログラムを取れませんでした: {ex.Message}";
        }
        finally
        {
            _whisperCancel = null;
            IsInstallingWhisper = false;
            OnPropertyChanged(nameof(WhisperStatus));
            IndexContentSoon(TimeSpan.Zero);
        }
    }

    [RelayCommand]
    private void CancelWhisperInstall() => _whisperCancel?.Cancel();
}
