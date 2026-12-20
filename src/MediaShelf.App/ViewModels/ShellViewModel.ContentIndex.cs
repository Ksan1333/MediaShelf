using System.Collections.ObjectModel;
using System.Data.Common;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Collect;
using MediaShelf.App.SemanticSearch;
using MediaShelf.App.Services;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

// 中身と意味で探すための索引を、裏で少しずつ作る（docs/design/features/search.md）。何を読むかは聞かずに決め、新しいもの・変わったものだけを読む。
public partial class ShellViewModel
{
    private static readonly TimeSpan IndexEvery = TimeSpan.FromHours(6);

    private readonly List<string> _contentFolders = [];
    private BackgroundJob? _documentJob, _pictureJob;
    private CancellationTokenSource? _semanticModelCancel;

    /// <summary>次に調べる時（起動して一覧を読み終えるまでは、調べない）。</summary>
    private DateTime _indexFrom = DateTime.MaxValue;

    /// <summary>索引を作り終えるまで（テスト用）。</summary>
    internal Task ContentIndexing { get; private set; } = Task.CompletedTask;

    public bool IsReadingDocuments => _documentJob is not null;
    public bool IsReadingPictures => _pictureJob is not null;

    private void StartContentIndex(DateTime nowUtc) => _indexFrom = nowUtc + TimeSpan.FromMinutes(1); // 起動したばかりの間は、ディスクを空けておく

    private void IndexContentSoon(TimeSpan wait)
    {
        if (_indexFrom != DateTime.MaxValue && DateTime.UtcNow + wait is var from && from < _indexFrom)
            _indexFrom = from;
    }

    /// <summary>ときどき呼ぶ（App が 2 秒ごと）。</summary>
    internal void UpdateContentIndex(DateTime nowUtc)
    {
        if (nowUtc < _indexFrom || !ContentIndexing.IsCompleted || IsViewerOnly || !(IsFeatureOn(Feature.ContentSearch) || IsFeatureOn(Feature.SemanticSearch) || IsFeatureOn(Feature.Transcripts) || IsFeatureOn(Feature.Photos)))
            return;
        if (Jobs.Queue.IsRestTime(JobPriority.Scheduled))
            return; // 何が新しいかを調べるだけでも、ディスクを読む
        _indexFrom = nowUtc + IndexEvery;
        ContentIndexing = IndexContentsAsync();
    }

    internal async Task IndexContentsAsync()
    {
        try
        {
            if (IsFeatureOn(Feature.Photos))
                await ReadPhotoFactsAsync();
            if (IsFeatureOn(Feature.ContentSearch))
                await ReadDocumentsAsync();
            if (IsFeatureOn(Feature.SemanticSearch))
                await ReadPicturesAsync();
            await RefreshWhisperStateAsync();
            if (IsFeatureOn(Feature.Transcripts))
                await TranscribeFoldersAsync();
        }
        catch (OperationCanceledException)
        {
            _indexFrom = DateTime.UtcNow + TimeSpan.FromMinutes(10); // 調べている途中で休む番になった
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"中身の索引を作れなかった: {ex.Message}"); // 次の機会にやり直す
        }
        await RefreshContentIndexStateAsync();
    }

    private async Task ReadDocumentsAsync()
    {
        IReadOnlyList<string> folders = [.. _contentFolders];
        // 数えるだけなら列に並ばない（読むものがなければ、右下にも何も出さない）
        var due = await LookAsync(cancel => _library.FindUnreadDocuments(folders, cancel));
        if (due.Count == 0)
            return;
        await RunIndexJobAsync("書類の中身を読む", due.Count, job => _documentJob = job,
            (progress, turns) => _library.ReadDocuments(due, progress, turns.Cancel, new JobReads(turns)));
    }

    /// <summary>列に乗せる前に、読むものを探す。休む番になったらやめる。</summary>
    /// <exception cref="OperationCanceledException">休む番になった。</exception>
    private async Task<T> LookAsync<T>(Func<CancellationToken, T> find)
    {
        using var rest = new CancellationTokenSource();
        var work = Task.Run(() => BackgroundIo.Run(() => find(rest.Token)));
        while (await Task.WhenAny(work, Task.Delay(500)) != work)
            if (!rest.IsCancellationRequested && Jobs.Queue.IsRestTime(JobPriority.Scheduled))
                rest.Cancel();
        return await work;
    }

    private async Task ReadPicturesAsync()
    {
        if (SemanticModelDirectory is not { } directory || !SemanticModels.IsInstalled(directory, SemanticModelFiles))
            return;
        // PC を使いながらでも気にならないよう、スレッドの 3 分の 1 だけを使う
        using var model = await Task.Run(() => _library.SemanticModelFactory(Math.Max(1, Environment.ProcessorCount / 3)));
        if (model is null)
            return;
        var due = await Task.Run(() => _library.FindUnreadPictures(model.ModelName));
        if (due.Count == 0)
            return;
        await RunIndexJobAsync("画像を意味で探せるようにする", due.Count, job => _pictureJob = job,
            (progress, turns) => _library.ReadPictures(model, due, progress, turns.Cancel, new JobReads(turns)));
    }

    private async Task RunIndexJobAsync(string name, int total, Action<BackgroundJob?> keep, Func<IProgress<int>, JobTurns, IndexResult> run)
    {
        IndexResult? result = null;
        string? error = null;
        var job = Jobs.Queue.AddOnce(name, JobPriority.Scheduled, turns =>
        {
            JobDisks.Forget(); // 外付けのディスクは、つなぎ直すと番号が変わる
            try
            {
                result = BackgroundIo.Run(() => run(new ProgressRelay<int>(done => turns.Report(100.0 * done / total, $"{done:N0} / {total:N0} 件")), turns));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new JobFailedException(error = ex.Message);
            }
            return Task.CompletedTask;
        });
        keep(job);
        try
        {
            await job.Completion;
        }
        finally
        {
            keep(null);
        }
        if (error is not null || result is { Failed: > 0 })
            CrashLog.Write($"{name}: {result?.Done ?? 0:N0} / {total:N0} 件（読めない {result?.Failed ?? 0:N0} 件）{error}");
        _contentQuery = ""; // 次に一覧を作るとき、新しい索引で探し直す
    }

    private void StopIndexing(BackgroundJob? job)
    {
        if (job is not null)
            Jobs.Queue.Stop(job);
    }

    // ---- 設定の「機能」の「検索」 ----

    /// <summary>「書類 1,204 件・画像 88,010 枚を探せます」。</summary>
    [ObservableProperty]
    public partial string ContentIndexText { get; private set; } = "…";

    internal async Task RefreshContentIndexStateAsync()
    {
        IsSemanticModelInstalled = SemanticModelDirectory is { } directory && SemanticModels.IsInstalled(directory, SemanticModelFiles);
        await RefreshWhisperStateAsync();
        try
        {
            var (texts, pictures) = await Task.Run(_library.CountIndexed);
            ContentIndexText = $"書類と動画 {texts:N0} 件・画像 {pictures:N0} 枚";
        }
        catch (Exception ex) when (ex is DbException or IOException)
        {
            ContentIndexText = $"読めませんでした: {ex.Message}";
        }
    }

    /// <summary>中身を読むために足したフォルダー。</summary>
    public ObservableCollection<string> ContentFolders => field ??= new(_contentFolders);

    public bool HasNoContentFolders => _contentFolders.Count == 0;

    [RelayCommand]
    private void AddContentFolder()
    {
        foreach (var path in _dialogs.PickFolders("中身の文字で探すフォルダーを選ぶ"))
            if (!_contentFolders.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _contentFolders.Add(path);
                ContentFolders.Add(path);
            }
        ContentFoldersChanged();
    }

    [RelayCommand]
    private void RemoveContentFolder(string? path)
    {
        if (path is null || !_contentFolders.Remove(path))
            return;
        ContentFolders.Remove(path);
        ContentFoldersChanged();
    }

    private void ContentFoldersChanged()
    {
        OnPropertyChanged(nameof(HasNoContentFolders));
        SaveSettings();
        IndexContentSoon(TimeSpan.Zero);
    }

    // ---- 「意味で探す」のモデル ----

    /// <summary>取ってくるファイル（テストで差し替える）。</summary>
    internal IReadOnlyList<AiModelFile> SemanticModelFiles { get; set; } = SemanticModels.Files;

    private string? SemanticModelDirectory => _dataDirectory is null ? null : SemanticModels.DirectoryIn(_dataDirectory);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SemanticModelStatus), nameof(CanInstallSemanticModel))]
    public partial bool IsSemanticModelInstalled { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SemanticModelStatus), nameof(CanInstallSemanticModel))]
    public partial bool IsInstallingSemanticModel { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SemanticModelStatus))]
    public partial long SemanticModelReceived { get; private set; }

    private string _semanticModelError = "";

    public bool CanInstallSemanticModel => !IsInstallingSemanticModel && !IsSemanticModelInstalled;

    public string SemanticModelInstallText => $"入れる（{SemanticModels.Files.Sum(f => f.Size) / 1e6:N0} MB）";

    public string SemanticModelStatus =>
        IsInstallingSemanticModel ? $"取っています… {SemanticModelReceived / 1e6:N0} / {SemanticModelFiles.Sum(f => f.Size) / 1e6:N0} MB"
        : IsSemanticModelInstalled ? "導入済み"
        : _semanticModelError.Length > 0 ? $"未導入（{_semanticModelError}）"
        : "未導入。入れると「海と夕日」のような言葉で画像を探せます";

    /// <summary>「入れる」。公式から版を固定して取り、SHA-256 で確かめる。</summary>
    [RelayCommand]
    internal async Task InstallSemanticModelAsync()
    {
        if (SemanticModelDirectory is not { } directory || !CanInstallSemanticModel)
            return;
        using var cancel = _semanticModelCancel = new();
        (_semanticModelError, SemanticModelReceived) = ("", 0);
        IsInstallingSemanticModel = true;
        var progress = new ThrottledProgress<long>(bytes => SemanticModelReceived = bytes);
        try
        {
            await Task.Run(() => SemanticModels.InstallAsync(AiModelHttp, directory, progress, cancel.Token, SemanticModelFiles));
            StatusText = "「意味で探す」のモデルを入れました。裏で画像を順に調べ、調べた分から探せます";
        }
        catch (OperationCanceledException)
        {
            _semanticModelError = "途中で止めました";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _semanticModelError = ex.Message;
            StatusText = $"モデルを取れませんでした: {ex.Message}";
        }
        finally
        {
            _semanticModelCancel = null;
            IsInstallingSemanticModel = false;
            await RefreshContentIndexStateAsync();
            OnPropertyChanged(nameof(SemanticModelStatus));
            IndexContentSoon(TimeSpan.Zero);
        }
    }

    [RelayCommand]
    private void CancelSemanticModelInstall() => _semanticModelCancel?.Cancel();
}
