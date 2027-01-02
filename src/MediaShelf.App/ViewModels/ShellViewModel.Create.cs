using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Create;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「作る」の画面（2026-12-16。Kiln の統合。設計書は docs/design/kiln-integration）。生成・生成結果・プロンプト・モデルと、生成の中の GPU の温度・ガイド。
/// 中身は Create/ の画面で、ShellView.Create.cs が初めて開いたときに作る。生成の進み具合などは、全部の窓で 1 つの <see cref="CreateHub"/> を見る。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string CreateSection = "作る";
    public const string GenerateLabel = "生成";
    public const string ResultsLabel = "生成結果";
    public const string PromptsLabel = "プロンプト・モデル";
    public const string ModelsLabel = "モデル";

    /// <summary>「ツール › 記録」（見た時間）と名前が重ならないように、「生成の」を付ける。</summary>
    public const string TrendsLabel = "生成の記録";
    /// <summary>作る › AIのサイト（Civitai・Hugging Face）。中身は集めるのサイトの画面と同じもの（2026-12-22 ユーザー「サイトを作るに作って、AI用のサイトを見れるようにしてほしい」）。</summary>
    public const string CreateSitesLabel = "AIのサイト";
    public const string HeatLabel = "GPUの温度";
    public const string GuideLabel = "生成のコツ";

    private CreateHub? _create;

    /// <summary>「作る」のデータと生成エンジン（アプリが入れる。テスト・ほかの見本の画面では null で、画面には案内だけを出す）。</summary>
    public CreateHub? Create
    {
        get => _create;
        set
        {
            if (ReferenceEquals(_create, value))
                return;
            if (_create is { } old)
            {
                old.PropertyChanged -= OnCreateChanged;
                old.ResultsChanged -= RefreshHome;
                old.Run.PropertyChanged -= OnRunChanged;
                old.Notice -= OnCreateNotice;
            }
            _create = value;
            if (value is not null)
            {
                value.PropertyChanged += OnCreateChanged;
                value.ResultsChanged += RefreshHome;
                value.Run.PropertyChanged += OnRunChanged;
                value.Notice += OnCreateNotice;
            }
            OnPropertyChanged();
        }
    }

    /// <summary>開いている「作る」の画面の名前（ほかの画面なら null）。</summary>
    public string? CreatePageName => SelectedNav is { IsCreate: true } nav ? nav.Label : null;

    public bool IsCreatePage => SelectedNav?.IsCreate == true;

    /// <summary>左下に出す数（生成結果の枚数など。画面が入れる）。</summary>
    [ObservableProperty]
    public partial string CreateCountText { get; set; } = "";

    /// <summary>サイドバーの「生成」の右に出す進み具合（2/4）。</summary>
    public string CreateBadge => _create?.Run.Short ?? "";

    public bool HasCreateBadge => CreateBadge.Length > 0;

    /// <summary>検索欄のある作るの画面（生成結果・プロンプト・モデル）。</summary>
    public bool HasCreateSearch => CreatePageName is ResultsLabel or PromptsLabel or ModelsLabel && _create is not null;

    /// <summary>上の段に、自分だけの操作のボタンを足す画面か（生成結果の片付け）。</summary>
    public bool HasCreateTools => CreatePageName is ResultsLabel && _create is not null;

    /// <summary>生成の画面へ渡すもの（生成結果・プロンプト・モデルの「この設定で生成」）。画面が受け取ったら消す。</summary>
    public GeneratePreset? PendingPreset { get; set; }

    public void OpenGenerate(GeneratePreset preset)
    {
        PendingPreset = preset;
        if (CreatePageName == GenerateLabel)
            PresetArrived?.Invoke();
        else
            OpenCreatePage(GenerateLabel);
    }

    public event Action? PresetArrived;

    /// <summary>設定の「作る」の節を開く。</summary>
    public void OpenCreateSettings()
    {
        if (_nav.FirstOrDefault(n => n.Label == "設定") is { } settings)
            SelectedNav = settings;
        SelectSettingsSection(CreateSection);
    }

    [RelayCommand]
    public void OpenCreatePage(string? label)
    {
        if (_nav.FirstOrDefault(n => n.IsCreate && n.Label == label) is { } nav)
            GoToNav(nav);
    }

    /// <summary>プロンプトの画面を、キャラクターの一覧で開く（1 人もいない間は、ふだんタブを出していないため）。</summary>
    internal void OpenCharacters()
    {
        WantsCharacters = true;
        OpenCreatePage(PromptsLabel);
    }

    /// <summary>次に出すプロンプトの画面で、キャラクターの一覧を開く。</summary>
    internal bool WantsCharacters { get; set; }

    /// <summary>「生成のコツ」を、決まった節で開く。</summary>
    internal void OpenGuide(string part)
    {
        WantsGuidePart = part;
        OpenCreatePage(GuideLabel);
    }

    /// <summary>次に出す「生成のコツ」で開く節。</summary>
    internal string? WantsGuidePart { get; set; }

    private StatusActivity? _runActivity;
    private readonly Dictionary<CreateDownload, StatusActivity> _downloadActivities = [];
    private readonly HashSet<CreateDownload> _watchedDownloads = [];

    private void OnCreateNotice(string text)
    {
        if (!IsDetachedWindow || IsCreatePage)
            StatusText = text;
    }

    private void OnCreateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CreateHub.ActiveDownloads))
            ShowDownloads();
        if (e.PropertyName == nameof(CreateHub.Upscale))
            ShowUpscale();
    }

    private StatusActivity? _upscaleActivity;

    /// <summary>アップスケールの進み具合を「裏の作業」に出す（どの画面でも）。「中止」は待っている分をやめる（今の 1 枚は終わるまで続く）。</summary>
    private void ShowUpscale()
    {
        if (_create is not { Upscale: { } now } hub)
            return;
        if (!now.IsActive)
        {
            if (_upscaleActivity is { } done)
                EndActivity(done);
            _upscaleActivity = null;
            if (now.Error is { Length: > 0 } error)
                StatusText = "アップスケールできない画像がありました: " + error;
            return;
        }
        _upscaleActivity ??= BeginActivity("", new RelayCommand(() => _ = hub.TryAsync(() => hub.CallAsync("cancel_upscale"))));
        _upscaleActivity.Text = $"アップスケールしています　{now.Done} / {now.Total} 枚";
        _upscaleActivity.Show(now.Total > 0 ? now.Done * 100.0 / now.Total : null, null, now.Total > 1);
        _upscaleActivity.Detail = now.Waiting switch { "run" => "生成が終わるのを待っています", "heat" => "GPUが冷めるのを待っています", "comfy" => "ComfyUI につながるのを待っています", _ => "" };
    }

    /// <summary>進み具合をサイドバーと「裏の作業」に出す。パネルは、生成の画面を見ている間は出さない（同じものが画面の下に出ている）。</summary>
    private void OnRunChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RunProgress.Short))
        {
            OnPropertyChanged(nameof(CreateBadge));
            OnPropertyChanged(nameof(HasCreateBadge));
        }
        ShowRunActivity();
    }

    private void ShowRunActivity()
    {
        if (_create is not { } hub)
            return;
        var run = hub.Run;
        if (!run.IsActive || CreatePageName == GenerateLabel)
        {
            if (_runActivity is { } done)
                EndActivity(done);
            _runActivity = null;
            return;
        }
        _runActivity ??= BeginActivity(run.Title, new RelayCommand(() => _ = hub.CancelRunAsync()), new RelayCommand(() => OpenCreatePage(GenerateLabel)), "「生成」の画面を開く");
        _runActivity.Text = run.Title;
        _runActivity.Show(run.Phase == RunPhase.Preparing ? null : run.Fraction, run.StepFraction * 100, run.Target > 1);
        _runActivity.Detail = run.Message.Length > 0 ? run.Message : run.StepText;
    }

    /// <summary>モデルのダウンロード・参考画像の保存を「裏の作業」に出す。AIのサイトの右の欄に「ダウンロード」を出している間は出さない（同じものが並んでいる）。</summary>
    private void ShowDownloads()
    {
        if (_create is not { } hub)
            return;
        foreach (var item in hub.Downloads.Where(d => d.IsActive && _watchedDownloads.Add(d)).ToList())
            item.PropertyChanged += OnDownloadChanged;
        foreach (var item in _watchedDownloads.ToList())
            ShowDownload(hub, item);
    }

    /// <summary>AIのサイトの右の欄に「ダウンロード」を出している（集めるの画面が入れる）。</summary>
    public bool ListsModelDownloads
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            ShowDownloads();
        }
    }

    private void OnDownloadChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_create is { } hub && sender is CreateDownload item)
            ShowDownload(hub, item);
    }

    private void ShowDownload(CreateHub hub, CreateDownload item)
    {
        if (item.IsActive && !(ListsModelDownloads && CollectPageName == CreateSitesLabel))
        {
            if (!_downloadActivities.TryGetValue(item, out var activity))
                _downloadActivities[item] = activity = BeginActivity(item.Name, new RelayCommand(() => _ = hub.CancelDownloadAsync(item)));
            activity.Text = item.IsRefs ? $"参考画像を保存しています（{item.Name}）" : $"モデルをダウンロードしています（{item.Name}）";
            activity.Show(item.Total is > 0 ? item.Percent : null, null, item.IsRefs);
            activity.Detail = item.Detail;
        }
        else if (_downloadActivities.Remove(item, out var shown))
            EndActivity(shown);
        if (item.IsActive || !_watchedDownloads.Remove(item))
            return;
        item.PropertyChanged -= OnDownloadChanged;
        if (item.State is not ("done" or "error"))
            return; // 止めた・まだ終わっていない
        StatusText = item.State switch
        {
            "done" => item.IsRefs ? $"参考画像を{item.Received:N0}枚保存しました" : $"「{item.Name}」を ComfyUI に置きました",
            _ => $"「{item.Name}」を保存できませんでした: {item.Detail}",
        };
    }

    private void RaiseCreate()
    {
        OnPropertyChanged(nameof(IsCreatePage));
        OnPropertyChanged(nameof(CreatePageName));
        OnPropertyChanged(nameof(HasCreateSearch));
        OnPropertyChanged(nameof(HasCreateTools));
        ShowRunActivity();
        ShowDownloads();
    }
}
