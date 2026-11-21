using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// v0.51.0: AI で画像にタグを付ける（2026-10-30 ユーザー決定: Danbooru の AI（WD タガー）をアプリの中で動かす。
// 選んでから右クリックで指示したときだけ、画像・写真の作品に付ける。v0.68.0 から「AI:」は付けず、信頼率を ai_tags に残す。モデルは設定のボタンで初回に取ってくる。
// 翻訳対応表にないタグは英語のまま）。画像は PC の外へ送らない。手で外したタグは付け直さない（自動のタグと同じ覚え方）。
// v0.53.0: 対象は画像（GIF を含む）・写真・マンガの表紙（2026-11-03 ユーザー決定「AI訳は画像とgifと漫画のサムネのみを対象に行いたい」、
// 写真も含める）。マンガはサムネイルと同じ作り方の表紙（ZIP の最初の画像・PDF の表紙）を読む。GIF は 1 コマ目を読む。
// 2026-11-21: 読んだときに年齢区分（一般・R15・R18）も決めて保存する（ユーザー希望「AI分析でSFWかR-15かR-18か自動でタグ付けして保存するようにしてほしい。
// ロジックはMediaShelfPocketを参考にして」。決め方は AgeRatingClassifier）。手で決めた区分には負け、フォルダーの既定には勝つ（同日のユーザー決定）。
public sealed partial class ShellViewModel
{
    /// <summary>まとめて保存する作品の数（途中で止めても、そこまでのタグは残す）。</summary>
    private const int AiTagBatch = 20;

    private static readonly HttpClient ModelHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private CancellationTokenSource? _aiModelCancel;
    private CancellationTokenSource? _aiTagCancel;
    private AiTagNames? _aiTagNames;

    /// <summary>タガーの作り方（モデルのフォルダーを受け取る。テストで偽物に替える）。</summary>
    public Func<string, IImageTagger> AiTaggerFactory { get; set; } = directory => new WdTagger(directory);

    /// <summary>モデルを取ってくる HTTP（テストで偽のサーバーに替える）。</summary>
    public HttpClient AiModelHttp { get; set; } = ModelHttp;

    /// <summary>モデルのファイル（テストで小さい偽物に替える）。</summary>
    public IReadOnlyList<AiModelFile> AiModelFiles { get; set; } = AiTagModel.Files;

    /// <summary>
    /// DB が使用中（走査の書き込み中など）のとき、保存を待つ長さ（v0.53.2。テストで短くする）。
    /// 走査はルート 1 つを 1 回で書くので、大きいルートでは数十秒かかる。
    /// </summary>
    public TimeSpan AiSaveWaitLimit { get; set; } = TimeSpan.FromMinutes(5);

    private string? AiModelDirectory => _dataDirectory is null ? null : AiTagModel.DirectoryIn(_dataDirectory);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiModelStatus), nameof(IsAiModelMissing))]
    [NotifyCanExecuteChangedFor(nameof(InstallAiModelCommand))]
    public partial bool IsAiModelInstalled { get; private set; }

    public bool IsAiModelMissing => !IsAiModelInstalled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiModelStatus), nameof(IsNotInstallingAiModel))]
    [NotifyCanExecuteChangedFor(nameof(InstallAiModelCommand), nameof(CancelAiModelInstallCommand))]
    public partial bool IsInstallingAiModel { get; private set; }

    public bool IsNotInstallingAiModel => !IsInstallingAiModel;

    /// <summary>取り終えたバイト数。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiModelStatus))]
    public partial long AiModelReceived { get; private set; }

    /// <summary>直前の取得の失敗（なければ空）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiModelStatus))]
    public partial string AiModelError { get; private set; } = "";

    public static string AiModelSizeText => $"約 {AiTagModel.TotalSize / 1e6:N0} MB";

    public string AiModelStatus =>
        IsInstallingAiModel ? $"取っています… {AiModelReceived / 1e6:N0} / {AiTagModel.TotalSize / 1e6:N0} MB"
        : IsAiModelInstalled ? "導入済み"
        : AiModelError.Length > 0 ? $"未導入（{AiModelError}）"
        : "未導入";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TagWithAiCommand), nameof(CancelAiTaggingCommand))]
    public partial bool IsAiTagging { get; private set; }

    /// <summary>v0.61.0: 訳はアプリの Danbooru 対応表だけを使う（設定で書く訳の行はやめた。前に保存した行は読まない）。</summary>
    private void LoadAiTagSettings(ViewSettings view) => RefreshAiModelState();

    private void RefreshAiModelState() =>
        IsAiModelInstalled = AiModelDirectory is { } directory && AiTagModel.IsInstalled(directory, AiModelFiles);

    /// <summary>マンガの表紙を読む横幅（WD タガーは 448×448 に縮めて読む）。</summary>
    private const int AiCoverWidth = 448;

    /// <summary>AI でタグを付けられる作品（画像・GIF・写真の 1 枚の作品と、表紙のあるマンガ）。</summary>
    public static bool IsAiTagTarget(WorkSummary work) =>
        (work.Kind is MediaKind.Image && work.Unit == WorkUnit.File && !MediaExtensions.IsExternalFile(work))
        || (work.Kind == MediaKind.Manga && work.ThumbnailPath is not null
            && work.ThumbnailMode is ThumbnailMode.Image or ThumbnailMode.ZipFirstImage or ThumbnailMode.Shell
            && !MediaExtensions.IsExternalFile(work)); // v0.56.0: rar・psd などは Windows のサムネイル（アイコンのこともある）なので読まない

    /// <summary>右クリックの「AI でタグを付ける」を出すか（対象に画像・写真・マンガがあるとき）。</summary>
    public bool CanTagWithAiMenu => AiTargetsOf(null).Any(t => IsAiTagTarget(t.Work));

    /// <summary>「AI でタグを付ける（3 件）」。フォルダー画面でライブラリに入っていない画像も選んでいたら「（1 件・ライブラリに入っていない 2 件は除く）」。</summary>
    public string TagWithAiMenuText
    {
        get
        {
            var count = AiTargetsOf(null).Count(t => IsAiTagTarget(t.Work));
            var outside = AiTargetsOutsideLibrary(null);
            return outside > 0 ? $"AI でタグを付ける（{count:N0} 件・ライブラリに入っていない {outside:N0} 件は除く）"
                : count > 1 ? $"AI でタグを付ける（{count:N0} 件）"
                : "AI でタグを付ける";
        }
    }

    /// <summary>右クリックの「AI のタグと年齢区分を外す」を出すか（対象に AI が足したタグか、AI が決めた年齢区分があるとき）。</summary>
    public bool HasAiTagsInTargets => AiTargetsOf(null).Any(t => HasAiResult(t.Work));

    /// <summary>
    /// フォルダー画面のファイルの右クリック: 選んだ画像がどれもライブラリに入っていない（AI のタグと年齢区分は DB の作品に残すので付けられない）。
    /// 押せない「AI でタグを付ける（ライブラリに入っていないファイルには付けられません）」で知らせる。
    /// </summary>
    public bool AiTargetsOnlyOutsideLibrary => !CanTagWithAiMenu && AiTargetsOutsideLibrary(null) > 0;

    /// <summary>フォルダー画面のファイルの右クリックに AI の項目が 1 つでも出る（その前の区切りを出す）。</summary>
    public bool ShowAiInDiskFileMenu => CanTagWithAiMenu || AiTargetsOnlyOutsideLibrary || HasAiTagsInTargets;

    /// <summary>
    /// AI の操作の相手（2026-11-22 ユーザー希望「フォルダ別でもAI分析できるようにしてほしい」）。フォルダー画面のファイル（PC のファイルの行）は、
    /// ライブラリのその作品にする。AI のタグと年齢区分は DB の作品に残すので、ライブラリに入っていないファイル（登録したフォルダーの外・まだ走査していない）は除く。
    /// フォルダー画面のフォルダー（一覧のカード・左のツリー）は、中の作品（PrepareCardMenu）。
    /// </summary>
    private IReadOnlyList<WorkRow> AiTargetsOf(WorkRow? row)
    {
        var targets = TargetsOf(row);
        return targets.Any(t => IsLoose(t.Work)) ? [.. targets.Select(t => IsLoose(t.Work) ? LibraryRowOf(t) : t).OfType<WorkRow>()] : targets;
    }

    /// <summary>フォルダー画面で選んだ画像のうち、ライブラリに入っていないファイルの数（AI のタグを付けられない）。</summary>
    private int AiTargetsOutsideLibrary(WorkRow? row) =>
        IsFolderMode ? TargetsOf(row).Count(t => IsLoose(t.Work) && IsAiTagTarget(t.Work) && LibraryRowOf(t) is null) : 0;

    private static bool HasAiResult(WorkSummary work) => work.HasAiTags || work.AiAgeRating is not null;

    /// <summary>設定の「モデルを入れる」。Hugging Face から版を固定して取り、SHA-256 で確かめる。</summary>
    [RelayCommand(CanExecute = nameof(CanInstallAiModel))]
    private async Task InstallAiModelAsync()
    {
        if (AiModelDirectory is not { } directory)
            return;
        _aiModelCancel = new CancellationTokenSource();
        IsInstallingAiModel = true;
        AiModelError = "";
        AiModelReceived = 0;
        var progress = new ThrottledProgress<long>(bytes => AiModelReceived = bytes);
        try
        {
            await Task.Run(() => AiTagModel.InstallAsync(AiModelHttp, directory, progress, _aiModelCancel.Token, AiModelFiles));
            StatusText = "AI のタグのモデルを入れました。画像を選んで右クリック →「AI でタグを付ける」で使えます";
        }
        catch (OperationCanceledException)
        {
            AiModelError = "途中で止めました";
            StatusText = "AI のタグのモデルの取得を止めました";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            AiModelError = ex.Message;
            StatusText = $"AI のタグのモデルを取れませんでした: {ex.Message}";
        }
        finally
        {
            IsInstallingAiModel = false;
            _aiModelCancel.Dispose();
            _aiModelCancel = null;
            RefreshAiModelState();
        }
    }

    private bool CanInstallAiModel() => !IsInstallingAiModel && !IsAiModelInstalled;

    [RelayCommand(CanExecute = nameof(IsInstallingAiModel))]
    private void CancelAiModelInstall() => _aiModelCancel?.Cancel();

    /// <summary>
    /// 右クリックの「AI でタグを付ける」。選んだ作品のうち画像・写真・マンガ（表紙）に、裏で 1 枚ずつ付ける（状態欄に進み具合と「中止」）。
    /// 一度付けた名前は作品ごとに覚えるので、手で外したタグは付け直さない。フォルダー画面のファイルは、ライブラリのその作品に付ける（AiTargetsOf）。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanTagWithAi))]
    private async Task TagWithAiAsync(WorkRow? row)
    {
        var targets = AiTargetsOf(row).Select(t => t.Work).Where(IsAiTagTarget).ToList();
        if (targets.Count == 0)
        {
            StatusText = AiTargetsOutsideLibrary(row) > 0
                ? "AI のタグと年齢区分はライブラリの作品に残すので、ライブラリに入っていないファイルには付けられません（フォルダーをライブラリに追加して走査すると付けられます）"
                : "AI でタグを付けられるのは、画像（GIF・写真を含む）と、ドキュメント（表紙）の作品です";
            return;
        }
        await RunAiTaggingAsync(targets, automatic: false);
    }

    /// <summary>
    /// 設定: 登録した作品（走査で新しく見つけた画像・ドキュメント）に、すぐ AI でタグを付ける（v0.79.0。2026-11-06 ユーザー希望。v0.80.0 から既定は付ける）。
    /// モデルを入れていなければ何もしない。
    /// </summary>
    [ObservableProperty]
    public partial bool AiTagWhenRegistered { get; set; }

    partial void OnAiTagWhenRegisteredChanged(bool value) => SaveSettings();

    /// <summary>走査のあとに始めた自動の AI のタグ付け（テストで待つ）。</summary>
    private Task _registeredAiTagging = Task.CompletedTask;

    public Task RegisteredAiTagging => _registeredAiTagging;

    /// <summary>走査のあと: 新しく登録した作品のうち、AI でタグを付けられるものに付ける（設定が入っていて、モデルがあるとき）。</summary>
    private async Task TagRegisteredWithAiAsync(IReadOnlySet<string> before)
    {
        if (!AiTagWhenRegistered || IsAiTagging)
            return;
        var added = _allWorks.Where(w => !before.Contains(w.Id) && IsAiTagTarget(w)).ToList();
        if (added.Count == 0)
            return;
        RefreshAiModelState();
        if (!IsAiModelInstalled)
            return;
        await RunAiTaggingAsync(added, automatic: true);
    }

    /// <summary>
    /// AI でタグを付ける本体。automatic は登録したときの自動（付け済みでも・モデルがなくても何も言わない。状態欄は「登録した作品に」）。
    /// </summary>
    private async Task RunAiTaggingAsync(IReadOnlyList<WorkSummary> targets, bool automatic)
    {
        // v0.54.0: AI のタグを付けた作品は読み直さない（2026-11-04 ユーザー決定「すでにAIタグ付けしたものは再度タグ付けしないようにしたい」）。
        // 付け直すときは「AI のタグと年齢区分を外す」（付けた覚えも消す）のあとにもう一度。
        // 2026-11-21: 年齢区分を決めた作品を「付け済み」とする（前の版で AI のタグだけを付けた作品は、もう一度読んで区分を決める。タグは増えない）
        var rated = await Task.Run(_library.GetAiRatedWorkIds);
        var works = targets.Where(w => !rated.Contains(w.Id)).ToList();
        var skipped = targets.Count - works.Count;
        if (works.Count == 0)
        {
            if (automatic)
                return;
            StatusText = targets.Count == 1
                ? "この作品は AI のタグと年齢区分を付け済みです（付け直すときは、右クリックの「AI のタグと年齢区分を外す」のあとにもう一度）"
                : $"選んだ {targets.Count:N0} 件は、すべて AI のタグと年齢区分を付け済みです（付け直すときは、右クリックの「AI のタグと年齢区分を外す」のあとにもう一度）";
            return;
        }
        RefreshAiModelState();
        if (!IsAiModelInstalled || AiModelDirectory is not { } directory)
        {
            if (!automatic)
                StatusText = $"先に設定の「タグ」の「AI で画像にタグ」でモデルを入れてください（{AiModelSizeText}）";
            return;
        }
        if (IsAiTagging)
            return;
        var names = _aiTagNames ??= AiTagNames.Create(null);
        var rootPaths = works.ToDictionary(w => w.Id, w => RootPathOf(w)); // マンガの表紙を作るのに使う（UI スレッドで読む）
        _aiTagCancel = new CancellationTokenSource();
        var cancel = _aiTagCancel.Token;
        IsAiTagging = true;
        // v0.54.0: 進み具合は AI のタグの欄に出す（走査などの進み具合と入れ替わらない）。遅れて届いた進み具合は、欄を消したあとは書かない
        var activity = BeginActivity($"AI でタグを付けています… 0 / {works.Count:N0}", CancelAiTaggingCommand);
        activity.Percent = 0;
        var progress = new Progress<(int Done, bool Waiting)>(state =>
        {
            activity.Text = state.Waiting
                ? $"AI のタグを保存するのを待っています（ライブラリが使用中・走査中など）… {state.Done:N0} / {works.Count:N0}"
                : $"AI でタグを付けています… {state.Done:N0} / {works.Count:N0}";
            activity.Percent = works.Count == 0 ? 0 : 100.0 * state.Done / works.Count;
        });
        IProgress<(int Done, bool Waiting)> report = progress;
        // 2026-11-22: 始めと終わりを crash.log に残す（11-21 22:46 に落ちたとき、AI のタグ付けと重複のごみ箱を同時に使っていた。次に何かあったときに重なりを見分ける）
        CrashLog.Write($"AI のタグ付けを始めた（{works.Count:N0} 作品{(automatic ? "・登録した作品" : "")}）");
        var (done, added, failed) = (0, 0, 0);
        var savedRatings = new Dictionary<string, AgeRating>(); // 保存した年齢区分（裏で書き、終えてから数える）
        string? error = null;
        string? saveError = null;
        string? firstFailure = null;
        try
        {
            (done, added, failed) = await Task.Run(() =>
            {
                using var tagger = AiTaggerFactory(directory);
                var pending = new Dictionary<string, IReadOnlyList<(string Name, double Score)>>();
                var ratings = new Dictionary<string, AgeRating>();
                var (done, added, failed) = (0, 0, 0);
                int Save(Action waiting)
                {
                    var count = SaveAiTags(pending, ratings, cancel, waiting);
                    foreach (var (id, rating) in ratings)
                        savedRatings[id] = rating;
                    pending.Clear();
                    ratings.Clear();
                    return count;
                }
                foreach (var work in works)
                {
                    if (cancel.IsCancellationRequested)
                        break;
                    try
                    {
                        var analysis = AnalyzeOne(tagger, work, rootPaths[work.Id]);
                        // v0.68.0: 信頼率が 60% 以下のタグは付けない。信頼率も残す
                        pending[work.Id] = analysis.Tags.Where(t => t.Score > AiTagNames.MinScore)
                            .Select(t => (names.TagFor(t.Name), (double)t.Score)).ToList();
                        // 2026-11-21: 年齢区分も決める（タグの表とモデルの年齢区分のタグから。MediaShelf Pocket と同じ決め方）
                        ratings[work.Id] = AgeRatingClassifier.Classify(analysis.Tags, analysis.Ratings);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                        or Microsoft.ML.OnnxRuntime.OnnxRuntimeException or ArgumentException or OutOfMemoryException)
                    {
                        failed++;
                        firstFailure ??= $"{Path.GetFileName(work.SourcePath)}: {ex.Message}";
                    }
                    done++;
                    var waitingAt = done; // v0.53.3: 保存を待っている間は、待っていると出す（「1 / 1」のまま止まって見えていた）
                    if (pending.Count >= AiTagBatch)
                        added += Save(() => report.Report((waitingAt, true)));
                    report.Report((done, false));
                }
                if (pending.Count > 0)
                    added += Save(() => report.Report((done, true)));
                return (done, added, failed);
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException
            or DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            error = ex.Message; // モデルを読めない（壊れた・部品がない）
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            // v0.53.2: DB が使用中のまま待ちきれない・止めた。アプリは落とさず、そこまでに保存したタグは残す
            saveError = IsDatabaseBusy(ex) ? "ライブラリが使用中（走査中など）のため保存できませんでした" : ex.Message;
        }
        finally
        {
            EndActivity(activity);
            IsAiTagging = false;
            _aiTagCancel.Dispose();
            _aiTagCancel = null;
        }
        CrashLog.Write($"AI のタグ付けを終えた（{done:N0} / {works.Count:N0} 作品・付けた {added:N0} 件"
            + (error is not null ? $"・モデルを読めなかった: {error}" : saveError is not null ? $"・保存できなかった: {saveError}" : "") + "）");
        var stopped = done < works.Count ? $"（{done:N0} / {works.Count:N0} 件で止めました）" : "";
        var failedText = failed > 0 ? $"・読めない画像 {failed:N0} 件（{firstFailure}）" : "";
        var skippedText = skipped > 0 ? $"・付け済みの {skipped:N0} 件は飛ばしました" : "";
        StatusText = error is not null ? $"AI のモデルを読めませんでした: {error}"
            : saveError is not null ? $"AI のタグを途中で保存できませんでした: {saveError}（それまでに付けたタグと年齢区分は残っています）"
            : (automatic ? $"登録した {works.Count:N0} 件に " : "") + $"AI のタグを {added:N0} 件付け{RatingsText(works, savedRatings)}{failedText}{skippedText}{stopped}";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
    }

    /// <summary>「、年齢区分を 5 件決めました（R18 1・一般 4）」。決めた作品がなければ「ました」だけ。手で決めた区分の作品は数を添える（そちらを使う）。</summary>
    private static string RatingsText(IReadOnlyList<WorkSummary> works, IReadOnlyDictionary<string, AgeRating> ratings)
    {
        if (ratings.Count == 0)
            return "ました";
        var counts = string.Join("・", new[] { AgeRating.R18, AgeRating.R15, AgeRating.General }
            .Select(r => (Rating: r, Count: ratings.Values.Count(v => v == r))).Where(c => c.Count > 0)
            .Select(c => $"{AgeLabels.For(c.Rating)} {c.Count:N0}"));
        var manual = works.Count(w => w.AgeRatingIsManual && ratings.ContainsKey(w.Id));
        return $"、年齢区分を {ratings.Count:N0} 件決めました（{counts}" + (manual > 0 ? $"。手で決めた区分のある {manual:N0} 件は、そちらを使います）" : "）");
    }

    private bool CanTagWithAi(WorkRow? row) => !IsAiTagging;

    /// <summary>
    /// 付けたタグと決めた年齢区分を保存する。DB が使用中（走査の書き込み中など）なら、空くまで 1 秒ずつ待ってやりなおす（v0.53.2: 起動時の走査し直しと
    /// 重なると「database is locked」でアプリが落ちていた）。待ちきれない・止めたときは SqliteException のまま返す。
    /// </summary>
    private int SaveAiTags(IReadOnlyDictionary<string, IReadOnlyList<(string Name, double Score)>> tags, IReadOnlyDictionary<string, AgeRating> ratings,
        CancellationToken cancel, Action? waiting = null)
    {
        var started = DateTime.UtcNow;
        var deadline = started + AiSaveWaitLimit;
        // SQLite は使用中だと中で最大 30 秒ほど待ってから例外にするので、2 秒を超えたら待っていると出す（v0.53.3）
        using var slow = waiting is null ? null : new Timer(_ => waiting(), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        while (true)
        {
            try
            {
                return _library.ApplyAiTags(tags, ratings);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (IsDatabaseBusy(ex) && Log(ex) && DateTime.UtcNow < deadline
                && Notify(waiting) && !cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
            {
            }
        }

        // 2026-11-22: 使用中で書けなかったたびに crash.log へ（開いたままの DB のつなぎも。何が DB を使っていたかを、あとで見分けるため）
        bool Log(Microsoft.Data.Sqlite.SqliteException ex)
        {
            _library.LogDatabaseFailure($"AI のタグの保存（{tags.Count:N0} 作品・待って {(DateTime.UtcNow - started).TotalSeconds:0} 秒）", ex);
            return true;
        }

        static bool Notify(Action? waiting)
        {
            waiting?.Invoke();
            return true;
        }
    }

    /// <summary>SQLITE_BUSY（5）・SQLITE_LOCKED（6）。</summary>
    private static bool IsDatabaseBusy(Microsoft.Data.Sqlite.SqliteException ex) => ex.SqliteErrorCode is 5 or 6;

    /// <summary>
    /// 1 作品を読む（タグと、モデルの年齢区分のタグ）。画像・写真はそのファイルを、マンガは表紙（サムネイルと同じ作り方）を一時ファイルにして読み、すぐ消す。
    /// SourcePath はルートからの相対パスなので、ルートの今のパスと合わせて読む（v0.53.1）。
    /// ルートがつながっていない・表紙を作れないときは IOException（「読めない画像」に数える）。
    /// </summary>
    private AiImageAnalysis AnalyzeOne(IImageTagger tagger, WorkSummary work, string? rootPath)
    {
        if (rootPath is null)
            throw new IOException("ルートがつながっていません");
        if (work.Kind != MediaKind.Manga)
            return tagger.Analyze(Path.Combine(rootPath, work.SourcePath));
        if (_thumbnails is null)
            throw new IOException("マンガの表紙を読めません");
        var cover = _thumbnails.RenderCover(work, rootPath, AiCoverWidth)
            ?? throw new IOException("マンガの表紙を作れません");
        var directory = Path.Combine(Path.GetTempPath(), "MediaShelf", "ai-covers");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".png");
        try
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(cover));
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                encoder.Save(stream);
            return tagger.Analyze(temp);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [RelayCommand(CanExecute = nameof(IsAiTagging))]
    private void CancelAiTagging() => _aiTagCancel?.Cancel();

    /// <summary>
    /// 右クリックの「AI のタグと年齢区分を外す」（選んだ作品の、AI が足したタグと AI が決めた年齢区分をまとめて外す。2026-11-21 から年齢区分も）。
    /// もう一度 AI で付ければ付く。
    /// </summary>
    [RelayCommand]
    private async Task RemoveAiTagsAsync(WorkRow? row)
    {
        var works = AiTargetsOf(row).Select(t => t.Work).Where(HasAiResult).ToList();
        if (works.Count == 0)
            return;
        var ids = works.Select(w => w.Id).ToHashSet();
        var unrated = works.Count(w => w.AiAgeRating is not null);
        var removed = await Task.Run(() => _library.RemoveAiTags(ids));
        StatusText = $"AI のタグを {removed:N0} 件外しました" + UnratedText(unrated);
        await RefreshWorksAsync(ids);
    }

    private static string UnratedText(int count) => count > 0 ? $"・AI が決めた年齢区分を {count:N0} 件外しました" : "";

    /// <summary>設定の「AI のタグと年齢区分をすべて外す」（すべての作品。確かめてから）。</summary>
    [RelayCommand]
    private async Task RemoveAllAiTagsAsync()
    {
        if (!_dialogs.Confirm("AI のタグと年齢区分をすべて外す", "すべての作品から、AI が付けたタグと、AI が決めた年齢区分を外します。ファイルには触れません。",
                ["自分で付けたタグ・自動のタグ・手で決めた年齢区分はそのままです（AI と同じ名前のタグを前から付けていた作品も、そのまま残します）。",
                 "AI が決めた年齢区分を外した作品は、フォルダーの既定の年齢区分に戻ります。",
                 "もう一度「AI でタグを付ける」を選べば、また付けます。"], "すべて外す"))
            return;
        var unrated = _allWorks.Count(w => w.AiAgeRating is not null);
        var removed = await Task.Run(() => _library.RemoveAiTags());
        StatusText = removed > 0 || unrated > 0 ? $"AI のタグを {removed:N0} 件外しました" + UnratedText(unrated) : "AI のタグは付いていませんでした";
        await ReloadAsync();
    }

    /// <summary>設定の「モデルの場所を開く」。</summary>
    [RelayCommand]
    private void OpenAiModelFolder()
    {
        if (AiModelDirectory is { } directory && Directory.Exists(directory))
            _opener.Open(directory);
    }
}
