using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Core.Platform;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Creating;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>温度の 1 点（グラフ用）。</summary>
public readonly record struct HeatPoint(DateTime At, int TempC);

/// <summary>止める・続ける温度（設定の「GPUの温度」。決めていなければ、GPU の減速温度から計算する）。</summary>
public sealed record HeatLimits(int Warn, int Pause, int Resume, int Emergency)
{
    /// <summary>生成エンジンの ThermalConfig::from_slowdown と同じ計算。</summary>
    public static HeatLimits Of(int? slowdown) => slowdown is { } s ? new(s - 9, s - 5, s - 17, s) : new(83, 87, 75, 92);
}

/// <summary>
/// 「作る」の全部の画面で使うもの（生成の記録・モデル・生成エンジン・進み具合）。アプリに 1 つで、分けた窓も同じものを見る。
/// 生成エンジンは、生成や LLM を頼むときだけ起動する。見る・★・整理は、エンジンがなくても C# で行う。
/// </summary>
public sealed partial class CreateHub : ObservableObject
{
    private static readonly TimeSpan HeatEvery = TimeSpan.FromSeconds(2), HeatKept = TimeSpan.FromMinutes(3);

    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _heat;
    private readonly DispatcherTimer _schedule;
    private readonly Func<GpuReading?> _readGpu;
    private readonly string _uiFile;
    private readonly string _ksanHome;
    private JsonObject _uiState;
    private int _watchers;

    /// <param name="ksanHome">&lt;.ksanhub&gt;（生成のデータは、この下の <see cref="CreateFolder"/>）。</param>
    /// <param name="uiFolder">画面の前回の設定を覚えるフォルダー（MediaShelf のデータの場所）。</param>
    public CreateHub(string ksanHome, string uiFolder, IRecycleBin trash, string? engineExe = null, Func<GpuReading?>? readGpu = null)
    {
        _ui = Dispatcher.CurrentDispatcher;
        _readGpu = readGpu ?? Gpu.Read;
        _ksanHome = ksanHome;
        _uiFile = Path.Combine(uiFolder, "create.json");
        _uiState = ReadUi();
        Store = new KilnStore(CreateFolder.Current(ksanHome));
        Models = new ModelFiles(Store, trash);
        Files = new KilnFiles(Store, trash);
        Engine = new EngineHost(engineExe ?? EngineHost.DefaultExe, ksanHome, TimeSpan.FromMinutes(UiNumber("idleMinutes", 10)));
        Engine.StateChanged += () => Post(OnEngineState);
        Engine.Event += (name, data) => Post(() => OnEngineEvent(name, data));
        Engine.Notice += text => Post(() => Notice?.Invoke(text));
        _heat = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = HeatEvery };
        _heat.Tick += async (_, _) => await ReadHeatAsync();
        _schedule = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(30) };
        _schedule.Tick += async (_, _) => await StartScheduledAsync();
        Run.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RunProgress.IsActive))
                UpdateHeatTimer();
        };
        EngineState = Engine.State;
    }

    /// <summary>
    /// ほかのアプリの受け口の鍵（あれば受ける）。スマホから見るサーバーと、頼むアプリも同じ場所を見る。
    /// 生成のデータの中に置く（MediaShelf のデータの写し・書き戻しに混ざらない）。
    /// </summary>
    public static string AppRequestsFile => Path.Combine(
        CreateFolder.NewPath(MediaShelf.Collecting.KsanHome.Of(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))), MediaShelf.Remote.Desk.AppDoor.FileName);

    public KilnStore Store { get; }

    /// <summary>前の場所（.ksanhub\Kiln）のころに取ったバックアップを戻したあと、記録の絶対パスを今の場所に直す。</summary>
    public Task RepairPathsAsync() => Task.Run(() => CreateFolder.RepairPaths(_ksanHome));

    public ModelFiles Models { get; }

    public KilnFiles Files { get; }

    public EngineHost Engine { get; }

    public RunProgress Run { get; } = new();

    /// <summary>アップスケールの順番待ちのようす（まだなければ null）。</summary>
    [ObservableProperty]
    public partial UpscaleStatus? Upscale { get; set; }

    /// <summary>進んでいる・終わったばかりのダウンロード（モデル・参考画像）。</summary>
    public ObservableCollection<CreateDownload> Downloads { get; } = [];

    /// <summary>状態の行に出す知らせ。</summary>
    public event Action<string>? Notice;

    /// <summary>生成結果が変わった（新しい画像・アップスケール・保存した参考画像・★）。</summary>
    public event Action? ResultsChanged;

    /// <summary>モデルのファイルが変わった（ダウンロード・ON/OFF）。</summary>
    public event Action? ModelsChanged;

    /// <summary>モデルのダウンロード・参考画像の保存が進んだ。</summary>
    public event Action? DownloadsChanged;

    /// <summary>生成の予約が変わった。</summary>
    public event Action? QueueChanged;

    /// <summary>エンジンの知らせをそのまま見る（準備の画面など）。</summary>
    public event Action<string, JsonElement>? EngineEvent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEngine), nameof(EngineText), nameof(EngineDetail), nameof(EngineLight))]
    public partial EngineState EngineState { get; set; }

    /// <summary>ComfyUI のようす（stopped・starting・running・stopping・crashed。まだ分からなければ空）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EngineDetail))]
    public partial string ComfyState { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EngineDetail))]
    public partial int QueueCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EngineDetail), nameof(HeatText), nameof(HeatLevel), nameof(HeatSteps))]
    public partial GpuReading? Reading { get; set; }

    public bool HasEngine => EngineState is not EngineState.Missing;

    /// <summary>「生成」の画面の欄（HeatCard）の 1 行目。</summary>
    public string EngineText => EngineState switch
    {
        EngineState.Missing => "生成エンジン 見つかりません",
        EngineState.Starting => "生成エンジン 起動中",
        EngineState.Running => "生成エンジン 実行中",
        EngineState.Incompatible => "生成エンジン 版が合いません",
        _ => "生成エンジン 停止中",
    };

    public string EngineLight => EngineState switch { EngineState.Running => "on", EngineState.Starting => "wait", EngineState.Incompatible => "bad", _ => "off" };

    public string EngineDetail => EngineState switch
    {
        EngineState.Missing => "MediaShelfを入れ直してください",
        EngineState.Incompatible => "MediaShelfを入れ直してください",
        EngineState.Running => (Reading is { } r ? $"VRAM {Gb(r.VramUsed)} / {Gb(r.VramTotal)} GB" : "ComfyUI " + ComfyText) + (QueueCount > 0 ? $"・予約{QueueCount}件" : ""),
        EngineState.Starting => "少し待ってください",
        _ => "生成を始めると起動します",
    };

    public string ComfyText => ComfyState switch { "running" => "実行中", "starting" => "起動中", "stopping" => "止めています", "crashed" => "止まりました", _ => "停止中" };

    private static string Gb(long bytes) => (bytes / (double)(1L << 30)).ToString("0.#");

    // ---- 設定 ----

    /// <summary>生成エンジンの設定を読む（kiln.db。項目がなければ既定の値）。読めないときは既定の値。</summary>
    public T Setting<T>(string name, T fallback)
    {
        try
        {
            if (!IsReady)
                return fallback;
            JsonNode? node = Store.Settings();
            foreach (var part in name.Split('.'))
                node = (node as JsonObject)?[part];
            return node is null ? fallback : node.Deserialize<T>(Snake) ?? fallback;
        }
        catch (Exception e) when (e is KilnSettingsBrokenException or SqliteException or JsonException or InvalidOperationException)
        {
            return fallback;
        }
    }

    internal static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>設定の 1 項目を書く（「llm.model」のように中の項目も書ける）。書けなければ理由を返す。</summary>
    public string? SetSetting(string name, JsonNode? value)
    {
        try
        {
            var parts = name.Split('.');
            if (parts.Length == 1)
                Store.SetSetting(name, value);
            else
            {
                // 中の項目だけを書くと、ほかの項目のない入れ物ができて、生成エンジンが読めなくなることがある。入れ物ごと書く
                var root = Store.Settings()[parts[0]]?.DeepClone() as JsonObject ?? EngineDefaults.Of(parts[0]);
                var at = root;
                foreach (var part in parts[1..^1])
                {
                    if (at[part] is not JsonObject next)
                        at[part] = next = [];
                    at = next;
                }
                at[parts[^1]] = value;
                Store.SetSetting(parts[0], root);
            }
            SettingsChanged?.Invoke(name);
            return null;
        }
        catch (Exception e) when (e is KilnSettingsBrokenException or SqliteException or IOException)
        {
            return e.Message;
        }
    }

    /// <summary>名前ごとの表の設定（lora_words・lora_genres）の 1 つを書く（空なら消す）。名前に「.」が入るので、<see cref="SetSetting"/> とは別にする。</summary>
    public string? SetMapSetting(string name, string key, string value)
    {
        try
        {
            var map = Store.Settings()[name]?.DeepClone() as JsonObject ?? [];
            if (value.Length == 0)
                map.Remove(key);
            else
                map[key] = value;
            return SetSetting(name, map);
        }
        catch (Exception e) when (e is KilnSettingsBrokenException or SqliteException) { return e.Message; }
    }

    /// <summary>LoRA の名前を、設定の表のキーにする（小文字・区切りは /）。</summary>
    public static string LoraKey(string name) => name.Replace('\\', '/').ToLowerInvariant();

    public event Action<string>? SettingsChanged;

    public string ComfyUrl => Setting("comfy_url", "http://127.0.0.1:8188");

    public bool HasLlm => Setting("llm.model", "").Length > 0;

    // ---- 画面の前回の設定（create.json。生成の記録とは別に、MediaShelf のデータの場所に置く） ----

    private JsonObject ReadUi()
    {
        Services.ViewSettingsStore.Flush();
        // 一瞬読めない・壊れているだけで空にすると、次の保存で、決めたことが全部消える
        return Read(_uiFile) ?? Read(Services.ViewSettingsStore.PreviousOf(_uiFile)) ?? [];

        static JsonObject? Read(string file)
        {
            try { return Services.ViewSettingsStore.ReadText(file) is { } text ? JsonNode.Parse(text) as JsonObject : null; }
            catch (JsonException) { return null; }
        }
    }

    public T? Ui<T>(string name)
    {
        try { return _uiState[name] is { } node ? node.Deserialize<T>(JsonSerializerOptions.Web) : default; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return default; }
    }

    private double UiNumber(string name, double fallback) => Ui<double?>(name) ?? fallback;

    public void SaveUi<T>(string name, T value)
    {
        _uiState[name] = JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web);
        Services.ViewSettingsStore.SaveText(_uiFile, _uiState.ToJsonString());
    }

    /// <summary>生成が終わってから生成エンジンを止めるまでの分（0 なら MediaShelf を閉じるまで動かしておく）。</summary>
    public int IdleMinutes
    {
        get => (int)UiNumber("idleMinutes", 10);
        set
        {
            SaveUi("idleMinutes", value);
            Engine.Idle = TimeSpan.FromMinutes(value);
            if (Engine.Running is { } running)
                _ = IgnoreAsync(running.CallAsync("engine_set_idle", new { secs = value * 60 }));
            OnPropertyChanged();
        }
    }

    // ---- 生成の記録の状態 ----

    private KilnDbState? _dbState;
    private long _dbReadAt;

    /// <summary>使えると分かったら、もう調べない。使えない間は 2 秒おきに調べ直す（起動の直後に一度開けなかっただけで、ずっと「準備がまだ」と出さない）。</summary>
    public KilnDbState DbState
    {
        get
        {
            if (_dbState is not { } known || known != KilnDbState.Ready && Environment.TickCount64 - _dbReadAt > 2000)
                (_dbState, _dbReadAt) = (known = ReadState(), Environment.TickCount64);
            return known;
        }
    }

    /// <summary>退避先を読み終わるまでの一覧: 今の ON と、前に読んだ OFF（ON に戻したものは除く。同じモデルを 2 行にしない）。</summary>
    internal static List<LocalModel> WithArchived(List<LocalModel> on, List<LocalModel> before)
    {
        var names = on.Select(m => (m.Kind, LoraKey(m.Name))).ToHashSet();
        return [.. on, .. before.Where(m => m.Archived && !names.Contains((m.Kind, LoraKey(m.Name))))];
    }

    /// <summary>生成の記録が前の形なら、新しくする（ComfyUI は起動しない）。「生成」を開かなくても、プロンプト・モデル・生成結果を見られるように。</summary>
    public async Task UpgradeDatabaseAsync()
    {
        if (DbState == KilnDbState.Old && HasEngine && await TryAsync(PrepareDatabaseAsync) is { } error)
            Say(error);
    }

    private KilnDbState ReadState()
    {
        try { return Store.State(); }
        catch (SqliteException) { return KilnDbState.Missing; }
    }

    /// <summary>生成の記録を読める（エンジンがなくてもよい）。</summary>
    public bool IsReady => DbState == KilnDbState.Ready;

    /// <summary>生成の記録がなければ作り、前の形なら新しくする（生成エンジンに頼む）。</summary>
    public async Task PrepareDatabaseAsync()
    {
        _dbState = null;
        if (DbState is KilnDbState.Missing or KilnDbState.Old && Engine.State is not EngineState.Missing)
        {
            await Engine.MigrateAsync();
            _dbState = null;
        }
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(DbState));
        ResultsChanged?.Invoke();
    }

    // ---- 頼む ----

    /// <summary>生成エンジンに頼む（動いていなければ起動する）。失敗したら <see cref="EngineException"/>（画面に出せる文）。</summary>
    public async Task<T> CallAsync<T>(string command, object? args = null, CancellationToken cancel = default)
    {
        if (DbState is KilnDbState.Newer)
            throw new EngineException("生成の記録が、この MediaShelf より新しい形です。MediaShelf を更新してください");
        if (FakeEngine is { } fake)
            return JsonSerializer.SerializeToElement(await fake(command, JsonSerializer.SerializeToElement(args, EngineProtocol.Json), cancel), EngineProtocol.Json).Deserialize<T>(EngineProtocol.Json)!;
        try { return await Engine.CallAsync<T>(command, args, cancel); }
        catch (EngineGoneException) { throw new EngineException("生成エンジンが途中で終わりました。もう一度試してください"); }
        catch (Exception e) when (e is IOException or TimeoutException or System.ComponentModel.Win32Exception) { throw new EngineException("生成エンジンとやり取りできませんでした: " + e.Message); }
    }

    public Task CallAsync(string command, object? args = null, CancellationToken cancel = default) => CallAsync<JsonElement>(command, args, cancel);

    /// <summary>生成エンジンの代わりに答えるもの（テスト用。頼みごとの名前と引数から、答えを返す）。</summary>
    internal Func<string, JsonElement, CancellationToken, Task<object?>>? FakeEngine { get; set; }

    /// <summary>ComfyUI に接続できるまで待つ（動いていなければ起動する）。</summary>
    /// <param name="asked">
    /// 利用者がボタンを押して頼んだ。前に落ちた・止めた ComfyUI も、1 回だけ起動し直す（2026-12-23。それまでは、一度落ちると
    /// 「必要なときに自動で起動する」が ON でも、設定から起動するまで動かなかった）。待つ間にまた落ちたら、繰り返さずに理由を出す。
    /// </param>
    public async Task EnsureComfyAsync(CancellationToken cancel = default, bool asked = false)
    {
        var until = DateTime.UtcNow.AddMinutes(5);
        while (true)
        {
            var state = await CallAsync<string>("comfy_demand", new { start = true, asked }, cancel);
            asked = false;
            switch (state)
            {
                case "ready":
                    ComfyState = "running";
                    return;
                case "off" when ComfyState == "crashed":
                    throw new EngineException("ComfyUI が止まりました" + (_comfyProblem.Length > 0 ? $"（{_comfyProblem}）" : "") + "。設定の「作る」の「動作の確認」で、くわしい理由を見られます");
                case "off":
                    throw new EngineException("ComfyUI に接続できません。設定の「作る」で、ComfyUI の場所と「必要なときに自動で起動する」を確かめてください");
                default:
                    Run.Message = "ComfyUI を起動しています（初めは1分ほどかかります）";
                    break;
            }
            if (DateTime.UtcNow > until)
                throw new EngineException("ComfyUI の起動を待ちましたが、つながりませんでした。設定の「作る」の「動作の確認」で理由を見られます");
            await Task.Delay(1500, cancel);
        }
    }

    /// <summary>ComfyUI が落ちた理由（分からなければ空）。</summary>
    private string _comfyProblem = "";

    private CancellationTokenSource? _preparing;

    /// <summary>生成を始める。始められなければ理由を返す。</summary>
    /// <param name="prepare">ComfyUI につながってから、頼む内容を仕上げる（別に読み込むものを当てはめるなど）。</param>
    public async Task<string?> StartRunAsync(RunRequest request, Func<RunRequest, CancellationToken, Task<RunRequest>>? prepare = null)
    {
        if (Run.IsActive)
            return "今の生成が終わってから始めるか、「予約に入れる」を使ってください";
        return await StartAsync(() => Run.Reset(request.Target, request.MaxAttempts ?? request.Target, clip: false, explore: request.Explore is not null),
            async cancel => await CallAsync<long>("start_run", new { req = (prepare is null ? request : await prepare(request, cancel)) with { BaseUrl = ComfyUrl } }, cancel));
    }

    /// <summary>動画を作り始める。</summary>
    public async Task<string?> StartClipsAsync(ClipRequest request, string? label)
    {
        if (Run.IsActive)
            return "今の生成が終わってから始めるか、「予約に入れる」を使ってください";
        return await StartAsync(() => Run.Reset(request.Items.Count * request.Count, request.Items.Count * request.Count, clip: true, explore: false),
            cancel => CallAsync<long>("rokuro_start", new { req = request, label }, cancel));
    }

    private async Task<string?> StartAsync(Action reset, Func<CancellationToken, Task<long>> start)
    {
        reset();
        _preparing = new CancellationTokenSource();
        try
        {
            Run.Message = "生成エンジンを起動しています";
            await EnsureComfyAsync(_preparing.Token, asked: true);
            Run.Message = "";
            Run.RunId = await start(_preparing.Token);
            if (Run.Phase == RunPhase.Preparing)
                Run.Phase = RunPhase.Running;
            return null;
        }
        catch (OperationCanceledException)
        {
            Run.Phase = RunPhase.Cancelled;
            return null;
        }
        catch (Exception e) // どんな理由でも「準備中」のまま残さない（残すと、閉じるまで次の生成を始められない）
        {
            (Run.Message, Run.Phase) = (e.Message, RunPhase.Failed);
            return e.Message;
        }
        finally
        {
            _preparing.Dispose();
            _preparing = null;
        }
    }

    /// <summary>今の生成を止める（準備中なら、準備をやめる）。</summary>
    public async Task CancelRunAsync()
    {
        if (_preparing is { } preparing)
        {
            await preparing.CancelAsync();
            return;
        }
        if (Engine.Running is not null)
            await IgnoreAsync(CallAsync("cancel_run", new { baseUrl = ComfyUrl }));
    }

    /// <summary>生成の予約に入れる（時刻を決めれば、それまで始めない）。失敗したら理由。</summary>
    public async Task<string?> EnqueueAsync(RunRequest request, string label, DateTimeOffset? at)
    {
        try
        {
            await CallAsync("enqueue_run", new { req = request with { BaseUrl = ComfyUrl }, label, scheduledAt = at?.ToUnixTimeSeconds() });
            RefreshQueue();
            return null;
        }
        catch (EngineException e) { return e.Message; }
    }

    public async Task<string?> TryAsync(Func<Task> work)
    {
        try { await work(); return null; }
        catch (EngineException e) { return e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or KilnSettingsBrokenException) { return e.Message; }
    }

    private static async Task IgnoreAsync(Task work)
    {
        try { await work; }
        catch (Exception e) when (e is EngineException or IOException or OperationCanceledException) { }
    }

    // ---- 知らせ ----

    private void Post(Action action)
    {
        if (!_ui.HasShutdownStarted)
            _ui.BeginInvoke(action);
    }

    private void OnEngineState()
    {
        EngineState = Engine.State;
        if (EngineState is EngineState.Stopped or EngineState.Missing)
        {
            ComfyState = "";
            if (Run.IsActive && Run.Phase != RunPhase.Preparing)
                (Run.Message, Run.Phase) = ("生成エンジンが終わったため、生成が止まりました", RunPhase.Failed);
            LetGoOfWork();
        }
        if (EngineState == EngineState.Running)
            RefreshQueue();
        UpdateHeatTimer();
    }

    // 生成エンジンが止まると、ダウンロードと拡大の知らせはもう来ない（残すと、ずっと「ダウンロード中」のままで、入れ直すこともできない）
    internal void LetGoOfWork()
    {
        foreach (var item in Downloads.Where(d => d.IsActive).ToList())
            (item.Message, item.State) = ("生成エンジンが止まったため、途中で終わりました。もう一度押すと入れ直せます", "error");
        if (Upscale is { IsActive: true } now)
            Upscale = now with { Current = null, Pending = [], Waiting = null };
        OnPropertyChanged(nameof(ActiveDownloads));
        DownloadsChanged?.Invoke();
    }

    internal void OnEngineEvent(string name, JsonElement data)
    {
        T? As<T>() where T : class
        {
            try { return data.Deserialize<T>(EngineProtocol.Json); }
            catch (JsonException) { return null; }
        }
        switch (name)
        {
            case "run-update" when As<RunUpdate>() is { } run:
                Run.Apply(run);
                if (run.Last is not null || !Run.IsActive)
                    ResultsChanged?.Invoke();
                break;
            case "rokuro-update" when As<ClipUpdate>() is { } clip:
                Run.Apply(clip);
                if (clip.Phase is "clip" || !Run.IsActive)
                    ResultsChanged?.Invoke();
                break;
            case "run-progress" or "rokuro-progress" when As<StepProgress>() is { } step:
                Run.Apply(step);
                break;
            case "comfy-process" when As<ProcStatus>() is { } comfy:
                (_comfyProblem, ComfyState) = (comfy.Reason ?? "", comfy.State);
                break;
            case "queue-update":
                RefreshQueue();
                break;
            case "upscale-queue" when As<UpscaleStatus>() is { } upscale:
                Upscale = upscale;
                break;
            case "upscale-done":
                ResultsChanged?.Invoke();
                break;
            case "download-update" when As<DownloadUpdate>() is { } download:
                Track(download);
                if (download.State == "done")
                    ModelsChanged?.Invoke();
                break;
            case "refs-save" when As<RefsSaveUpdate>() is { } refs:
                Track(refs.AsDownload()).ImageIds = refs.ImageIds ?? [];
                foreach (var id in refs.SavedIds ?? [])
                    SavedImages.Add(id);
                if (refs.State is "done" or "running")
                    ResultsChanged?.Invoke();
                break;
            case "model-move":
                ModelsChanged?.Invoke();
                break;
        }
        EngineEvent?.Invoke(name, data);
    }

    /// <summary>参考画像に保存した Civitai の画像の番号（開いてから保存したもの。前からのものは <see cref="LoadSavedImagesAsync"/> で足す）。</summary>
    public HashSet<long> SavedImages { get; private set; } = [];

    /// <summary>参考画像に保存済みの画像を、生成の記録から読み直す。</summary>
    public async Task LoadSavedImagesAsync()
    {
        if (!IsReady)
            return;
        try { SavedImages = await Task.Run(() => Store.Refs().Where(r => r.Source == "civitai").Select(r => long.TryParse(r.SourceId, out var id) ? id : 0).Where(id => id > 0).ToHashSet()); }
        catch (SqliteException) { } // 読めない間は、「保存」のまま出す（保存済みの画像は、生成エンジンが飛ばす）
    }

    /// <summary>モデルのダウンロード・参考画像の保存をやめる。</summary>
    public Task<string?> CancelDownloadAsync(CreateDownload item) => TryAsync(() => CallAsync(item.IsRefs ? "refs_cancel" : "civitai_cancel", new { key = item.Key }));

    /// <summary>終わったダウンロードを一覧から消す（ファイルは残る）。</summary>
    public void ClearFinishedDownloads()
    {
        foreach (var item in Downloads.Where(d => !d.IsActive).ToList())
            Downloads.Remove(item);
        DownloadsChanged?.Invoke();
    }

    internal CreateDownload Track(DownloadUpdate update)
    {
        if (Downloads.FirstOrDefault(d => d.Key == update.Key) is not { } item)
            Downloads.Insert(0, item = new CreateDownload(update.Key));
        item.Apply(update);
        OnPropertyChanged(nameof(ActiveDownloads));
        DownloadsChanged?.Invoke();
        return item;
    }

    public int ActiveDownloads => Downloads.Count(d => d.IsActive);

    /// <summary>生成エンジンを止めると途中で終わるもの（なければ null）。止める・閉じる前に確かめる。</summary>
    internal (string Now, string Lost)? Unfinished => Run.IsActive
        ? (ActiveDownloads > 0 ? "生成とダウンロードの途中です。" : "生成中です。", "今の生成は途中で終わります。できた画像は残ります。")
        : ActiveDownloads > 0 ? ("モデルか参考画像のダウンロード中です。", "ダウンロードは途中で止まります。もう一度ダウンロードすると続きから始まります。") : null;

    public void RaiseResults() => ResultsChanged?.Invoke();

    public void RaiseModels() => ModelsChanged?.Invoke();

    public void Say(string text) => Notice?.Invoke(text);

    public void RefreshQueue()
    {
        try { QueueCount = IsReady ? Store.Queue(0).Count(q => q.Status == "pending") : 0; }
        catch (SqliteException) { }
        QueueChanged?.Invoke();
    }

    // ---- GPU の温度 ----

    private readonly List<HeatPoint> _points = [];

    /// <summary>直近 3 分の温度（古い順）。</summary>
    public IReadOnlyList<HeatPoint> HeatPoints => _points;

    public event Action? HeatRead;

    public HeatLimits Limits => Setting<Dictionary<string, double>?>("thermal", null) is { } t && t.TryGetValue("pause_c", out var pause)
        ? new((int)t.GetValueOrDefault("warn_c", pause - 4), (int)pause, (int)t.GetValueOrDefault("resume_c", pause - 12), (int)t.GetValueOrDefault("emergency_c", pause + 5))
        : HeatLimits.Of(Reading?.SlowdownC);

    public string HeatText => Reading is { } r ? $"{r.TempC}°C" : "—";

    /// <summary>平常・注意・一時停止・緊急停止（読めなければ空）。</summary>
    public string HeatLevel => Reading is not { } r ? "" : Limits is var l && r.TempC >= l.Emergency ? "緊急停止" : r.TempC >= l.Pause ? "一時停止" : r.TempC >= l.Warn ? "注意" : "平常";

    /// <summary>「生成」の画面の欄の目盛り（10 個のうち、光らせる数）。30°C から緊急停止の温度までを 10 等分する。</summary>
    public int HeatSteps => Reading is { } r ? Math.Clamp((int)Math.Round((r.TempC - 30) * 10.0 / Math.Max(1, Limits.Emergency - 30)), 1, 10) : 0;

    /// <summary>温度を見ている画面が増えた・減った（見ていない間は読まない）。</summary>
    public void Watch(bool on)
    {
        _watchers = Math.Max(0, _watchers + (on ? 1 : -1));
        UpdateHeatTimer();
    }

    private void UpdateHeatTimer()
    {
        var on = _watchers > 0 || Run.IsActive;
        if (on == _heat.IsEnabled)
            return;
        _heat.IsEnabled = on;
        if (on)
            _ = ReadHeatAsync();
    }

    private bool _readingHeat;

    internal async Task ReadHeatAsync()
    {
        if (_readingHeat)
            return;
        _readingHeat = true;
        try
        {
            var reading = await Task.Run(_readGpu);
            Reading = reading;
            AddHeat(reading, DateTime.Now);
        }
        finally { _readingHeat = false; }
    }

    internal void AddHeat(GpuReading? reading, DateTime at)
    {
        _points.RemoveAll(p => p.At < at - HeatKept);
        if (reading is not null)
            _points.Add(new HeatPoint(at, reading.TempC));
        HeatRead?.Invoke();
    }

    // ---- 時刻を決めた予約 ----

    /// <summary>時刻を決めた予約の見張りを始める（アプリだけ。テスト・見本の画面では動かさない）。</summary>
    public void StartSchedule()
    {
        _schedule.Start();
        _ = StartScheduledAsync();
    }

    /// <summary>時刻の来た予約があれば、生成エンジンを起こす（あとはエンジンが順に生成する）。</summary>
    internal async Task StartScheduledAsync()
    {
        if (Engine.Running is not null || Engine.State is EngineState.Missing or EngineState.Incompatible or EngineState.Starting || !IsReady)
            return;
        var next = await Task.Run(() =>
        {
            try { return Store.QueuePaused ? null : Store.NextScheduled(); }
            catch (SqliteException) { return null; }
        });
        if (!(next <= DateTimeOffset.Now))
            return;
        var error = await TryAsync(() => Engine.EnsureAsync());
        _schedule.Interval = error is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(5); // 起動できない間、30 秒ごとに知らせない
        if (error is not null)
            Say("予約の生成を始められませんでした: " + error);
    }

    /// <summary>閉じる前に、生成エンジンを止める（途中の生成は「中断」として残り、次に続けられる）。</summary>
    public Task StopForExitAsync() => Engine.StopAsync(TimeSpan.FromSeconds(6));

    /// <summary>温度・予約の見張りをやめる。</summary>
    public void StopTimers()
    {
        _schedule.Stop();
        _heat.Stop();
    }
}
