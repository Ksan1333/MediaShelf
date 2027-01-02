using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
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

    private static readonly HttpClient ModelHttp = new(new LiveHttp.AnswerLimit(new SocketsHttpHandler())) { Timeout = Timeout.InfiniteTimeSpan };

    private CancellationTokenSource? _aiModelCancel;
    private BackgroundJob? _aiTagJob;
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

    private void RefreshAiModelState() =>
        IsAiModelInstalled = AiModelDirectory is { } directory && AiTagModel.IsInstalled(directory, AiModelFiles);

    /// <summary>マンガの表紙を読む横幅（WD タガーは 448×448 に縮めて読む）。</summary>
    private const int AiCoverWidth = 448;

    /// <summary>AI でタグを付けられる作品（画像・GIF・写真の 1 枚の作品と、表紙のあるマンガ・pixiv の何枚かの作品）。</summary>
    public static bool IsAiTagTarget(WorkSummary work) =>
        (work.Kind is MediaKind.Image && work.Unit == WorkUnit.File && !MediaExtensions.IsExternalFile(work))
        || ((work.Kind == MediaKind.Manga || (work.Kind == MediaKind.Image && work.Unit == WorkUnit.Group)) && work.ThumbnailPath is not null
            && work.ThumbnailMode is ThumbnailMode.Image or ThumbnailMode.ZipFirstImage or ThumbnailMode.Shell
            && !MediaExtensions.IsExternalFile(work)); // v0.56.0: rar・psd などは Windows のサムネイル（アイコンのこともある）なので読まない

    /// <summary>
    /// ライブラリの外のファイルで AI で読めるもの（2026-11-22 ユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」）: 画像（GIF・写真を含む）と、
    /// 表紙を読めるドキュメント（ZIP・CBZ は最初の画像、PDF は 1 ページ目。ライブラリの作品と同じ読み方）。
    /// </summary>
    public static bool IsLooseAiFile(string path) => FileClassifier.Classify(path) is FileCategory.Image or FileCategory.Archive or FileCategory.Pdf;

    /// <summary>AI で読める相手（ライブラリの作品は IsAiTagTarget、ライブラリの外のファイルは IsLooseAiFile）。</summary>
    private static bool IsAiTarget(WorkSummary work) =>
        IsLoose(work) ? work.Unit == WorkUnit.File && IsLooseAiFile(work.SourcePath) : IsAiTagTarget(work);

    /// <summary>
    /// 右クリックしたフォルダー画面のフォルダー（一覧のカード・左のツリー。ドライブも。2026-11-22）。AI の相手は、押したときに中（下のフォルダーも）を裏で探す
    /// （ライブラリの作品と、ライブラリに入っていない画像・ドキュメント）。
    /// </summary>
    private FolderItem? MenuDiskFolder => IsFolderMode && _menuCard is FolderItem { Location.IsDisk: true } folder ? folder : null;

    /// <summary>右クリックの「AI でタグを付ける」を出すか（対象に画像・写真・マンガがあるとき。フォルダー画面のフォルダーはいつも）。</summary>
    public bool CanTagWithAiMenu => IsFeatureOn(Feature.AiTags) && (MenuDiskFolder is not null || AiTargetsOf(null).Any(t => IsAiTarget(t.Work)));

    /// <summary>「AI でタグを付ける（3 件）」。フォルダー画面のフォルダーは、中を探すのは押してからなので「（中の画像・ドキュメントすべて）」。</summary>
    public string TagWithAiMenuText
    {
        get
        {
            if (MenuDiskFolder is not null)
                return "AI でタグを付ける（中の画像・ドキュメントすべて）";
            var count = AiTargetsOf(null).Count(t => IsAiTarget(t.Work));
            return count > 1 ? $"AI でタグを付ける（{count:N0} 件）" : "AI でタグを付ける";
        }
    }

    /// <summary>
    /// 右クリックの「AI のタグと年齢区分を外す」を出すか（対象に AI が足したタグか、AI が決めた年齢区分があるとき。フォルダー画面のフォルダーは、
    /// 中のライブラリの外のファイルに AI で読んだ結果があるときも）。
    /// </summary>
    public bool HasAiTagsInTargets => AiTargetsOf(null).Any(t => HasAiResult(t.Work)) || MenuDiskFolder is { } folder && HasFileAiUnder(folder.Location.Path);

    /// <summary>フォルダー画面のファイルの右クリックに AI の項目が 1 つでも出る（その前の区切りを出す）。</summary>
    public bool ShowAiInDiskFileMenu => CanTagWithAiMenu || HasAiTagsInTargets;

    /// <summary>
    /// AI の操作の相手（2026-11-22 ユーザー希望「フォルダ別でもAI分析できるようにしてほしい」）。フォルダー画面のファイル（PC のファイルの行）は、
    /// ライブラリの 1 つのファイルの作品ならその作品、ライブラリに入っていないファイル（登録したフォルダーの外・まだ走査していない）はそのファイル
    /// （同日のユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」。結果はファイルの場所で残す）。
    /// フォルダー画面のフォルダー（一覧のカード・左のツリー）は、中の作品（PrepareCardMenu）と、押したときに探す中のファイル（TagDiskFolderWithAiAsync）。
    /// </summary>
    private IReadOnlyList<WorkRow> AiTargetsOf(WorkRow? row)
    {
        var targets = TargetsOf(row);
        return targets.Any(t => IsLoose(t.Work)) ? [.. targets.Select(t => IsLoose(t.Work) ? LibraryRowOf(t) ?? t : t)] : targets;
    }

    private static bool HasAiResult(WorkSummary work) => work.HasAiTags || work.AiAgeRating is not null;

    // ---- ライブラリの外のファイルの AI の結果（2026-11-22）----

    /// <summary>ライブラリの外のファイルの AI の結果があるフォルダー（フルパス。上のフォルダーも。フォルダー画面で初めて開いたとき・結果を変えたときに裏で読む）。</summary>
    private IReadOnlySet<string> _fileAiFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>_fileAiFolders を読んだか（ドライブの抜き差しで読み直す）。</summary>
    private bool _fileAiFoldersRead;

    private bool HasFileAiUnder(string folderPath) => _fileAiFolders.Contains(Path.TrimEndingDirectorySeparator(folderPath));

    /// <summary>結果があり、今のファイルと同じ（大きさと更新日時が読んだときのまま）なら、その結果。</summary>
    private static FileAiResult? MatchingAi(IReadOnlyDictionary<string, FileAiResult> results, string path, long size, DateTime modifiedUtc) =>
        results.TryGetValue(path, out var result) && result.Matches(size, modifiedUtc) ? result : null;

    /// <summary>
    /// ライブラリの外のファイルの AI の結果を変えた: 結果のあるフォルダーと、開いているフォルダーのファイルの行（年齢区分の札・ぼかし・タグ）を読み直す
    /// （行はそのまま。一覧も並べ直さない）。
    /// </summary>
    private async Task RefreshFileAiAsync()
    {
        var path = IsFolderMode && _location.IsDisk ? _diskPath : null;
        var (folders, results) = await Task.Run(() => (_library.GetFileAiFolders(), path is null ? null : _library.GetFileAiResultsIn(path)));
        (_fileAiFolders, _fileAiFoldersRead) = (folders, true);
        if (results is null || !string.Equals(_diskPath, path, StringComparison.OrdinalIgnoreCase))
            return;
        _diskEntries = [.. _diskEntries.Select(e => e.IsFolder ? e : e with { Ai = MatchingAi(results, e.Path, e.Size, e.ModifiedUtc) })];
        RefreshDiskRowValues();
    }

    /// <summary>
    /// まだ AI で読んでいない相手（裏のスレッドで）。ライブラリの作品は年齢区分を決めていないもの（2026-11-21）、ライブラリの外のファイルは
    /// 結果がないか、読んだあとにファイルが変わった（大きさ・更新日時が違う）もの。
    /// </summary>
    private (List<WorkSummary> Works, int Skipped) NotYetAnalyzed(IReadOnlyList<WorkSummary> targets)
    {
        var rated = targets.Any(t => !IsLoose(t)) ? _library.GetAiRatedWorkIds() : new HashSet<string>(StringComparer.Ordinal);
        var loose = targets.Where(IsLoose).Select(w => w.SourcePath).ToList();
        var stored = loose.Count == 0 ? new Dictionary<string, FileAiResult>() : _library.GetFileAiResults(loose);
        var works = targets.Where(w => IsLoose(w) ? MatchingAi(stored, w.SourcePath, w.SizeBytes, w.UpdatedAt) is null : !rated.Contains(w.Id)).ToList();
        return (works, targets.Count - works.Count);
    }

    /// <summary>PC のフォルダーの中（下も）にあるライブラリの部分（つながっているルートと、その中のフォルダー。"" はルート全体）。</summary>
    private List<(string RootId, string RootPath, string Folder)> LibraryPartsUnder(string path)
    {
        var parts = new List<(string, string, string)>();
        var full = path.TrimEnd('\\');
        foreach (var root in _roots)
        {
            if (root is not { State: RootState.Online, CurrentPath: { Length: > 0 } rootPath })
                continue;
            var top = rootPath.TrimEnd('\\');
            if (string.Equals(full, top, StringComparison.OrdinalIgnoreCase) || top.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase))
                parts.Add((root.Root.Id, rootPath, "")); // ルートそのもの・中にあるルート（ドライブを選んだときなど）
            else if (full.StartsWith(top + "\\", StringComparison.OrdinalIgnoreCase))
                parts.Add((root.Root.Id, rootPath, full[(top.Length + 1)..]));
        }
        return parts;
    }

    /// <summary>
    /// PC のフォルダーの中（下も）の、ライブラリの作品（そのフォルダーが入っているルート・中にあるルートの作品。フォルダーそのものが作品ならそれも。2026-11-22）。
    /// 前はフォルダーが入っているルートの作品だけで、ドライブ・登録したフォルダーの上のフォルダーでは 0 件だった。
    /// </summary>
    private List<WorkSummary> WorksUnderDiskFolder(string path)
    {
        var parts = LibraryPartsUnder(path);
        if (parts.Count == 0)
            return [];
        return [.. FilterWorks(_allWorks, w => parts.Any(p => p.RootId == w.RootId && (p.Folder.Length == 0
            || string.Equals(w.SourcePath, p.Folder, StringComparison.OrdinalIgnoreCase)
            || w.SourcePath.StartsWith(p.Folder + "\\", StringComparison.OrdinalIgnoreCase))))];
    }

    /// <summary>
    /// フォルダーの中（下も）の、ライブラリに入っていない AI で読めるファイル（裏のスレッドで）。ライブラリの作品のファイル（マンガのページ・
    /// 投稿の画像・音声作品の表紙など）は除く。隠し・システムのファイルとフォルダーは見ない（フォルダー画面と同じ）。止めたら、そこまでに見つけたもの。
    /// </summary>
    private List<WorkSummary> LooseAiTargetsUnder(string path, IReadOnlyList<(string RootId, string RootPath, string Folder)> parts, CancellationToken cancel)
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rootId, rootPath, folder) in parts)
        {
            foreach (var file in _library.GetWorkFilePathsUnder(rootId, folder))
                covered.Add(Path.Combine(rootPath, file));
        }
        var found = new List<WorkSummary>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        try
        {
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                if (cancel.IsCancellationRequested)
                    break;
                Core.Jobs.JobPause.Checkpoint(); // 探している間も休む
                if (IsLooseAiFile(file.Name) && !covered.Contains(file.FullName))
                    found.Add(LooseFileWork(file.FullName, file.Name, file.Length, file.LastWriteTimeUtc));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // 読めなくなった（抜いた・消した）: そこまでに見つけたものに付ける
        }
        catch (OperationCanceledException)
        {
            // 休んでいる間に止めた
        }
        return found;
    }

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
    /// 一度付けた名前は作品ごとに覚えるので、手で外したタグは付け直さない。フォルダー画面のファイルは、ライブラリの作品ならその作品に、
    /// ライブラリに入っていないファイルはそのファイルに付ける（AiTargetsOf）。フォルダー画面のフォルダーは中を探してから付ける。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanTagWithAi))]
    private async Task TagWithAiAsync(WorkRow? row)
    {
        if (row is null && MenuDiskFolder is { } folder)
        {
            await TagDiskFolderWithAiAsync(folder);
            return;
        }
        var targets = AiTargetsOf(row).Select(t => t.Work).Where(IsAiTarget).ToList();
        if (targets.Count == 0)
        {
            StatusText = "AI でタグを付けられるのは、画像（GIF・写真を含む）と、ドキュメント（表紙）の作品です";
            return;
        }
        await RunAiTaggingAsync(targets, automatic: false);
    }

    /// <summary>
    /// フォルダー画面のフォルダー（一覧のカード・左のツリー・ドライブ）の「AI でタグを付ける」（2026-11-22 ユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」）。
    /// 中（下のフォルダーも）の、ライブラリの作品（画像・写真・表紙のあるドキュメント）と、ライブラリに入っていない画像・ドキュメントに付ける。
    /// 中を探すのは裏で（進み具合の欄に出し、「中止」で止められる）。
    /// </summary>
    private async Task TagDiskFolderWithAiAsync(FolderItem folder)
    {
        var path = folder.Location.Path;
        var works = WorksUnderDiskFolder(path).Where(IsAiTagTarget).ToList();
        var parts = LibraryPartsUnder(path);
        await RunAiTaggingAsync(works, automatic: false, new AiSearch(folder.Title, cancel => LooseAiTargetsUnder(path, parts, cancel)));
    }

    /// <summary>フォルダーの中を探して足す相手（フォルダーの名前と、裏で探す関数）。</summary>
    private sealed record AiSearch(string Title, Func<CancellationToken, IReadOnlyList<WorkSummary>> Find);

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

    /// <summary>
    /// 走査のあと: 新しく登録した作品のうち、AI でタグを付けられるものに付ける（設定が入っていて、モデルがあるとき）。
    /// 2026-11-22: ライブラリの外だったときに AI で読んであったファイルは、設定に関わらず、その結果を作品へ移す（読み直さない）。
    /// </summary>
    private async Task TagRegisteredWithAiAsync(IReadOnlySet<string> before)
    {
        var added = _allWorks.Where(w => !before.Contains(w.Id) && IsAiTagTarget(w)).ToList();
        if (added.Count == 0)
            return;
        var carried = await Task.Run(() => _library.HasFileAiResults() ? _library.CarryFileAiResultsToWorks(added) : null);
        if (carried is not null)
        {
            if (carried.Count > 0)
            {
                added = [.. added.Where(w => !carried.Contains(w.Id))];
                await RefreshWorksAsync(carried, select: false);
            }
            await RefreshFileAiAsync();
        }
        if (!IsFeatureOn(Feature.AiTags) || !AiTagWhenRegistered || added.Count == 0)
            return;
        RefreshAiModelState();
        if (!IsAiModelInstalled)
            return;
        await RunAiTaggingAsync(added, automatic: true);
    }

    /// <summary>
    /// AI でタグを付ける本体。automatic は登録したときの自動（付け済みでも・モデルがなくても何も言わない。状態欄は「登録した作品に」）。
    /// ライブラリの作品は DB の作品に、ライブラリの外のファイルはファイルの場所で残す（2026-11-22。FileAiResult）。
    /// search はフォルダー画面のフォルダーの中を探して足す相手（2026-11-22。探すのも裏で、進み具合の欄に出す）。
    /// </summary>
    // 付けている間に登録された作品（終わったら続けて付ける）
    private readonly HashSet<string> _waitingForAiTags = new(StringComparer.Ordinal);

    private async Task RunAiTaggingAsync(IReadOnlyList<WorkSummary> targets, bool automatic, AiSearch? search = null)
    {
        await RunAiTaggingOnceAsync(targets, automatic, search);
        while (!IsAiTagging && _waitingForAiTags.Count > 0)
        {
            var waiting = IsFeatureOn(Feature.AiTags) && AiTagWhenRegistered
                ? _allWorks.Where(w => _waitingForAiTags.Contains(w.Id) && IsAiTagTarget(w)).ToList() : [];
            _waitingForAiTags.Clear();
            if (waiting.Count > 0)
                await RunAiTaggingOnceAsync(waiting, automatic: true, null);
        }
    }

    private async Task RunAiTaggingOnceAsync(IReadOnlyList<WorkSummary> targets, bool automatic, AiSearch? search)
    {
        if (IsAiTagging)
        {
            if (automatic)
                _waitingForAiTags.UnionWith(targets.Select(w => w.Id));
            return;
        }
        // v0.54.0: AI のタグを付けた作品は読み直さない（2026-11-04 ユーザー決定「すでにAIタグ付けしたものは再度タグ付けしないようにしたい」）。
        // 付け直すときは「AI のタグと年齢区分を外す」（付けた覚えも消す）のあとにもう一度。
        // 2026-11-21: 年齢区分を決めた作品を「付け済み」とする（前の版で AI のタグだけを付けた作品は、もう一度読んで区分を決める。タグは増えない）
        // 2026-11-22: ライブラリの外のファイルは、結果があって、読んだあとにファイルが変わっていなければ「付け済み」
        var works = new List<WorkSummary>();
        var skipped = 0;
        if (search is null)
        {
            (works, skipped) = await Task.Run(() => NotYetAnalyzed(targets));
            if (works.Count == 0)
            {
                if (!automatic)
                    StatusText = (targets is [var single] ? IsLoose(single) ? "このファイルは" : "この作品は" : $"選んだ {targets.Count:N0} 件は、すべて")
                        + " AI のタグと年齢区分を付け済みです（付け直すときは、右クリックの「AI のタグと年齢区分を外す」のあとにもう一度）";
                return;
            }
        }
        RefreshAiModelState();
        if (!IsAiModelInstalled || AiModelDirectory is not { } directory)
        {
            if (!automatic)
                StatusText = $"先に設定の「ライブラリ」の「タグ」で、AI のモデルを入れてください（{AiModelSizeText}）";
            return;
        }
        if (IsAiTagging)
        {
            if (automatic)
                _waitingForAiTags.UnionWith(targets.Select(w => w.Id));
            return;
        }
        var names = _aiTagNames ??= AiTagNames.Create(null);
        // マンガの表紙を作るのに使う（UI スレッドで読む）。ライブラリの外のファイルはフルパスなので要らない
        var rootPaths = targets.Where(w => !IsLoose(w)).DistinctBy(w => w.Id).ToDictionary(w => w.Id, w => RootPathOf(w));
        IsAiTagging = true;
        // v0.54.0: 進み具合は AI のタグの欄に出す（走査などの進み具合と入れ替わらない）。遅れて届いた進み具合は、欄を消したあとは書かない
        var activity = BeginActivity(search is null ? $"AI でタグを付けています… 0 / {works.Count:N0}" : $"「{search.Title}」の中の画像・ドキュメントを探しています…",
            CancelAiTaggingCommand);
        activity.Percent = 0;
        var progress = new Progress<(int Done, int Total, bool Waiting)>(state =>
        {
            activity.Text = state.Waiting
                ? $"AI のタグを保存するのを待っています（ライブラリが使用中・走査中など）… {state.Done:N0} / {state.Total:N0}"
                : $"AI でタグを付けています… {state.Done:N0} / {state.Total:N0}";
            activity.Show(state.Total == 0 ? 0 : 100.0 * state.Done / state.Total, null, state.Total > 1);
        });
        IProgress<(int Done, int Total, bool Waiting)> report = progress;
        var (done, added, failed) = (0, 0, 0);
        var savedRatings = new Dictionary<string, AgeRating>(); // 保存した年齢区分（裏で書き、終えてから数える）
        var started = false;
        string? error = null;
        string? saveError = null;
        string? firstFailure = null;
        var total = 0; // 付ける枚数（フォルダーの中を探す間は 0）
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? thrown = null;
        // 裏の作業の列に乗せる（1 枚ごとに順番をもらう。押して始めたものは休まず、登録したときの自動は、ビューアなどを使っている間は休む）
        var job = _aiTagJob = Jobs.Queue.AddOnce(automatic ? "登録した作品に AI のタグを付ける" : "AI のタグを付ける", automatic ? JobPriority.New : JobPriority.Started, async turns =>
        {
            try
            {
                JobDisks.Forget(); // 外付けのディスクは、つなぎ直すと番号が変わる
                (done, added, failed) = await RunAsync(turns, turns.Cancel);
            }
            catch (Exception ex)
            {
                thrown = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                throw new JobFailedException(ex.Message);
            }
        }, AiTagJobs, search is null ? AiTagMark(works) : null);
        activity.Job = job;
        var cancel = job.Cancel;
        try
        {
            await job.Completion;
            thrown?.Throw();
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
            _aiTagJob = null;
            if (automatic && cancel.IsCancellationRequested)
                _waitingForAiTags.Clear(); // 自動のタグ付けを止めたら、待っていた分も付けない
        }
        if (!started && error is null && saveError is null && search is not null)
        {
            // フォルダーの中に付けるものがなかった・探している途中で止めた
            StatusText = cancel.IsCancellationRequested ? $"「{search.Title}」の中を探すのを止めました"
                : skipped > 0 ? $"「{search.Title}」の中の {skipped:N0} 件は、すべて AI のタグと年齢区分を付け済みです（付け直すときは、右クリックの「AI のタグと年齢区分を外す」のあとにもう一度）"
                : $"「{search.Title}」の中に、AI でタグを付けられる画像・ドキュメントはありません";
            return;
        }
        CrashLog.Write($"AI のタグ付けを終えた（{done:N0} / {works.Count:N0} 作品・付けた {added:N0} 件"
            + (error is not null ? $"・モデルを読めなかった: {error}" : saveError is not null ? $"・保存できなかった: {saveError}" : "") + "）");
        var stopped = done < works.Count ? $"（{done:N0} / {works.Count:N0} 件で止めました）" : "";
        var failedText = failed > 0 ? $"・読めない画像 {failed:N0} 件（{firstFailure}）" : "";
        var skippedText = skipped > 0 ? $"・付け済みの {skipped:N0} 件は飛ばしました" : "";
        StatusText = error is not null ? $"AI のモデルを読めませんでした: {error}"
            : saveError is not null ? $"AI のタグを途中で保存できませんでした: {saveError}（それまでに付けたタグと年齢区分は残っています）"
            : (automatic ? $"登録した {works.Count:N0} 件に " : "") + $"AI のタグを {added:N0} 件付け{RatingsText(works, savedRatings)}{failedText}{skippedText}{stopped}";
        var libraryIds = works.Where(w => !IsLoose(w)).Select(w => w.Id).ToHashSet();
        if (libraryIds.Count > 0)
            await RefreshWorksAsync(libraryIds, select: false);
        if (works.Any(IsLoose))
            await RefreshFileAiAsync(); // フォルダー画面のファイルの行に、年齢区分の札・ぼかし・タグを出す

        async Task<(int Done, int Added, int Failed)> RunAsync(JobTurns turns, CancellationToken cancel)
        {
            if (search is not null)
            {
                // フォルダーの中を探してから（探している間も「中止」で止められる。止めたら、見つけた分にも付けない）
                var found = search.Find(cancel);
                (works, skipped) = NotYetAnalyzed([.. targets, .. found]);
                if (works.Count == 0 || cancel.IsCancellationRequested)
                    return (0, 0, 0);
                report.Report((0, works.Count, false));
            }
            started = true;
            total = works.Count;
            if (search is not null)
                turns.Keep(AiTagMark(works)); // 探し終えて、付ける作品が決まった
            // 2026-11-22: 始めと終わりを crash.log に残す（11-21 22:46 に落ちたとき、AI のタグ付けと重複のごみ箱を同時に使っていた。次に何かあったときに重なりを見分ける）
            CrashLog.Write($"AI のタグ付けを始めた（{works.Count:N0} 作品{(automatic ? "・登録した作品" : "")}"
                + (works.Count(IsLoose) is > 0 and var outside ? $"・うちライブラリの外のファイル {outside:N0}" : "") + "）");
            using var tagger = AiTaggerFactory(directory);
            var pending = new Dictionary<string, IReadOnlyList<(string Name, double Score)>>();
            var ratings = new Dictionary<string, AgeRating>();
            var loose = new List<(string FullPath, long SizeBytes, DateTime ModifiedUtc, AgeRating Rating, IReadOnlyList<(string Name, double Score)> Tags)>();
            var (done, added, failed) = (0, 0, 0);
            int Save(Action waiting)
            {
                var count = pending.Count == 0 ? 0 : SaveAiTags(pending, ratings, cancel, waiting);
                foreach (var (id, rating) in ratings)
                    savedRatings[id] = rating;
                if (loose.Count > 0)
                {
                    // ライブラリの外のファイルは、ファイルの場所で残す（数えるタグは、残したタグ）
                    WaitWhileBusy(() => { _library.SaveFileAiResults(loose); return 0; },
                        $"ライブラリの外のファイルの AI の結果の保存（{loose.Count:N0} 件", cancel, waiting);
                    foreach (var file in loose)
                        savedRatings[LooseRootId + file.FullPath] = file.Rating;
                    count += loose.Sum(f => f.Tags.Count);
                }
                pending.Clear();
                ratings.Clear();
                loose.Clear();
                return count;
            }
            foreach (var work in works)
            {
                if (cancel.IsCancellationRequested)
                    break;
                try
                {
                    var rootPath = IsLoose(work) ? "" : rootPaths.GetValueOrDefault(work.Id);
                    IReadOnlyList<JobResource> uses = rootPath is null ? [JobResource.HeavyCpu] : [.. JobDisks.For(Path.Combine(rootPath, work.SourcePath)), JobResource.HeavyCpu];
                    AiImageAnalysis? read = null;
                    await turns.RunAsync(uses, _ =>
                    {
                        read = AnalyzeOne(tagger, work, rootPath);
                        return Task.CompletedTask;
                    });
                    var analysis = read!;
                    // v0.68.0: 信頼率が 60% 以下のタグは付けない。信頼率も残す
                    IReadOnlyList<(string Name, double Score)> tags = [.. analysis.Tags.Where(t => t.Score > AiTagNames.MinScore)
                        .Select(t => (names.TagFor(t.Name), (double)t.Score))];
                    // 2026-11-21: 年齢区分も決める（タグの表とモデルの年齢区分のタグから。MediaShelf Pocket と同じ決め方）
                    var rating = AgeRatingClassifier.Classify(analysis.Tags, analysis.Ratings);
                    if (IsLoose(work))
                        loose.Add((work.SourcePath, work.SizeBytes, work.UpdatedAt, rating, tags));
                    else
                    {
                        pending[work.Id] = tags;
                        ratings[work.Id] = rating;
                    }
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    break; // 順番を待っている間に止めた（ここまでの分は、下で保存する）
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                    or Microsoft.ML.OnnxRuntime.OnnxRuntimeException or ArgumentException or OutOfMemoryException)
                {
                    failed++;
                    firstFailure ??= $"{Path.GetFileName(work.SourcePath)}: {ex.Message}";
                }
                done++;
                var waitingAt = done; // v0.53.3: 保存を待っている間は、待っていると出す（「1 / 1」のまま止まって見えていた）
                if (pending.Count + loose.Count >= AiTagBatch)
                    added += Save(() => report.Report((waitingAt, works.Count, true)));
                report.Report((done, works.Count, false));
                turns.Report(100.0 * done / total, $"{done:N0} / {total:N0} 件", null, total > 1);
            }
            if (pending.Count + loose.Count > 0)
                added += Save(() => report.Report((done, works.Count, true)));
            return (done, added, failed);
        }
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

    /// <summary>閉じても続けられるように残す、付ける作品（ライブラリの外のファイルは残さない）。</summary>
    private static string AiTagMark(IEnumerable<WorkSummary> works) =>
        System.Text.Json.JsonSerializer.Serialize(works.Where(w => !IsLoose(w)).Select(w => w.Id));

    private bool CanTagWithAi(WorkRow? row) => !IsAiTagging;

    /// <summary>付けたタグと決めた年齢区分を保存する（DB が使用中なら待つ。WaitWhileBusy）。</summary>
    private int SaveAiTags(IReadOnlyDictionary<string, IReadOnlyList<(string Name, double Score)>> tags, IReadOnlyDictionary<string, AgeRating> ratings,
        CancellationToken cancel, Action? waiting = null) =>
        WaitWhileBusy(() => _library.ApplyAiTags(tags, ratings), $"AI のタグの保存（{tags.Count:N0} 作品", cancel, waiting);

    /// <summary>
    /// DB に書く。DB が使用中（走査の書き込み中など）なら、空くまで 1 秒ずつ待ってやりなおす（v0.53.2: 起動時の走査し直しと
    /// 重なると「database is locked」でアプリが落ちていた）。待ちきれない・止めたときは SqliteException のまま返す。
    /// what は crash.log に書く何の保存か（「AI のタグの保存（20 作品」。「・待って N 秒）」を足す）。
    /// </summary>
    private T WaitWhileBusy<T>(Func<T> save, string what, CancellationToken cancel, Action? waiting)
    {
        var started = DateTime.UtcNow;
        var deadline = started + AiSaveWaitLimit;
        // SQLite は使用中だと中で最大 30 秒ほど待ってから例外にするので、2 秒を超えたら待っていると出す（v0.53.3）
        using var slow = waiting is null ? null : new Timer(_ => waiting(), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        while (true)
        {
            try
            {
                return save();
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (IsDatabaseBusy(ex) && Log(ex) && DateTime.UtcNow < deadline
                && Notify(waiting) && !cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
            {
            }
        }

        // 2026-11-22: 使用中で書けなかったたびに crash.log へ（開いたままの DB のつなぎも。何が DB を使っていたかを、あとで見分けるため）
        bool Log(Microsoft.Data.Sqlite.SqliteException ex)
        {
            _library.LogDatabaseFailure($"{what}・待って {(DateTime.UtcNow - started).TotalSeconds:0} 秒）", ex);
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
    /// SourcePath はルートからの相対パスなので、ルートの今のパスと合わせて読む（v0.53.1）。ライブラリの外のファイルはフルパス（rootPath は ""）。
    /// ルートがつながっていない・表紙を作れないときは IOException（「読めない画像」に数える）。
    /// </summary>
    private AiImageAnalysis AnalyzeOne(IImageTagger tagger, WorkSummary work, string? rootPath)
    {
        if (rootPath is null)
            throw new IOException("ルートがつながっていません");
        if (work.Kind != MediaKind.Manga && work.Unit == WorkUnit.File)
            return tagger.Analyze(Path.Combine(rootPath, work.SourcePath));
        if (_thumbnails is null)
            throw new IOException("マンガの表紙を読めません");
        if (IsLoose(work))
        {
            // ライブラリの外の ZIP・CBZ・PDF（2026-11-22）: 作品と同じく、ZIP は最初の画像、PDF は 1 ページ目を表紙にする
            work = work with
            {
                ThumbnailPath = work.SourcePath,
                ThumbnailMode = FileClassifier.Classify(work.SourcePath) == FileCategory.Pdf ? ThumbnailMode.Shell : ThumbnailMode.ZipFirstImage,
            };
        }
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
    private void CancelAiTagging()
    {
        if (_aiTagJob is { } job)
            Jobs.Queue.Stop(job);
    }

    /// <summary>
    /// 右クリックの「AI のタグと年齢区分を外す」（選んだ作品の、AI が足したタグと AI が決めた年齢区分をまとめて外す。2026-11-21 から年齢区分も）。
    /// もう一度 AI で付ければ付く。2026-11-22: ライブラリの外のファイルは、AI で読んだ結果を消す。フォルダー画面のフォルダーは、
    /// 中のライブラリの作品と、中（下も）のライブラリの外のファイルの結果。
    /// </summary>
    [RelayCommand]
    private async Task RemoveAiTagsAsync(WorkRow? row)
    {
        var folder = row is null ? MenuDiskFolder : null;
        var targets = AiTargetsOf(row).Select(t => t.Work).Where(HasAiResult).ToList();
        var works = targets.Where(w => !IsLoose(w)).ToList();
        var files = targets.Where(IsLoose).Select(w => w.SourcePath).ToList();
        if (works.Count == 0 && files.Count == 0 && folder is null)
            return;
        var ids = works.Select(w => w.Id).ToHashSet();
        var unrated = works.Count(w => w.AiAgeRating is not null);
        var (removed, forgotten) = await Task.Run(() => (ids.Count > 0 ? _library.RemoveAiTags(ids) : 0,
            folder is not null ? _library.RemoveFileAiResultsUnder(folder.Location.Path) : files.Count > 0 ? _library.RemoveFileAiResults(files) : 0));
        StatusText = RemovedAiText(ids.Count > 0, removed, unrated, forgotten);
        if (ids.Count > 0)
            await RefreshWorksAsync(ids);
        if (forgotten > 0)
            await RefreshFileAiAsync();
    }

    private static string UnratedText(int count) => count > 0 ? $"・AI が決めた年齢区分を {count:N0} 件外しました" : "";

    /// <summary>「AI のタグを 6 件外しました・AI が決めた年齢区分を 3 件外しました・ライブラリの外のファイル 2 件の AI のタグと年齢区分を外しました」。</summary>
    private static string RemovedAiText(bool fromWorks, int removed, int unrated, int files)
    {
        var works = fromWorks ? $"AI のタグを {removed:N0} 件外しました" + UnratedText(unrated) : "";
        var loose = files > 0 ? $"ライブラリの外のファイル {files:N0} 件の AI のタグと年齢区分を外しました" : "";
        return works.Length > 0 && loose.Length > 0 ? $"{works}・{loose}" : works.Length > 0 ? works : loose.Length > 0 ? loose : "AI のタグと年齢区分は付いていませんでした";
    }

    /// <summary>設定の「AI のタグと年齢区分をすべて外す」（すべての作品と、ライブラリの外のファイルの結果。確かめてから）。</summary>
    [RelayCommand]
    private async Task RemoveAllAiTagsAsync()
    {
        if (!_dialogs.Confirm("AI のタグと年齢区分をすべて外す", "すべての作品から、AI が付けたタグと、AI が決めた年齢区分を外します。ファイルには触れません。",
                ["自分で付けたタグ・自動のタグ・手で決めた年齢区分はそのままです（AI と同じ名前のタグを前から付けていた作品も、そのまま残します）。",
                 "AI が決めた年齢区分を外した作品は、フォルダーの既定の年齢区分に戻ります。",
                 "ライブラリに入っていないファイルを AI で読んだ結果（フォルダー画面で付けたもの）も消します。",
                 "もう一度「AI でタグを付ける」を選べば、また付けます。"], "すべて外す"))
            return;
        var unrated = _allWorks.Count(w => w.AiAgeRating is not null);
        var (removed, files) = await Task.Run(() => (_library.RemoveAiTags(), _library.RemoveAllFileAiResults()));
        StatusText = removed > 0 || unrated > 0 || files > 0 ? RemovedAiText(removed > 0 || unrated > 0, removed, unrated, files) : "AI のタグは付いていませんでした";
        await ReloadAsync();
        await RefreshFileAiAsync();
    }

    /// <summary>設定の「モデルの場所を開く」。</summary>
    [RelayCommand]
    private void OpenAiModelFolder()
    {
        if (AiModelDirectory is { } directory && Directory.Exists(directory))
            _opener.Open(directory);
    }
}
