using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Features;

namespace MediaShelf.App.ViewModels;

/// <summary>「スマホから見る」のサーバー（別のプロセス）を、機能の入・切に合わせて止める・起こす口。</summary>
/// <param name="TurnOff">終わってもらい、Windows の起動時にも起動しないようにする。起動することにしていたら true。</param>
/// <param name="TurnOn">前に「Windows の起動時に起動」を入れていたら true で、元に戻して起こす。</param>
public sealed record PhoneServerSwitch(Func<bool> IsRunning, Func<bool> TurnOff, Action<bool> TurnOn);

// 機能の入れ外し（docs/design/features/feature-toggles.md）。切った機能は、サイドバー・ホーム・探す窓・タブの復元に出さない（IsNavReachable）。
// データは消さないので、入れ直せばそのまま使える。
public partial class ShellViewModel
{
    private FeatureFlags _features;

    /// <summary>切る前に「Windows の起動時に起動」を入れていたか（入れ直したときに戻す）。</summary>
    private bool _phoneAutostart;

    /// <summary>「スマホから見る」のサーバーを止める・起こす（アプリだけが入れる。テスト・見本では触らない）。</summary>
    internal PhoneServerSwitch? PhoneServer { get; set; }

    /// <summary>ダウンロードが動いているか（テストで差し替える）。</summary>
    internal Func<bool> IsDownloading { get; set; } = () => Collect.Downloads.DownloadService.Running > 0;

    /// <summary>切ったときに止める作業（テストで待つ）。</summary>
    internal Task FeatureStopping { get; private set; } = Task.CompletedTask;

    /// <summary>設定の「機能」の欄の入・切（キーごと）。</summary>
    public IReadOnlyDictionary<string, FeatureRow> Features => field ??= FeatureFlags.All.ToDictionary(f => f.Key, f => new FeatureRow(this, f));

    public bool IsFeatureOn(Feature feature) => _features.IsOn(feature);

    /// <summary>その画面を持つ機能（いつもある画面は null）。</summary>
    internal static Feature? FeatureOf(string label) => label switch
    {
        SitesLabel or DownloadsLabel => Feature.Collect,
        GenerateLabel or ResultsLabel or PromptsLabel or ModelsLabel or TrendsLabel or CreateSitesLabel or HeatLabel or GuideLabel => Feature.Create,
        RemoteLabel => Feature.Phone,
        ComikeLabel or EventNewsLabel or ShootLabel or ShootNewsLabel or EventGuideLabel => Feature.Comike,
        RecoveryLabel => Feature.Recovery,
        LibrarySetupLabel => Feature.LibrarySetup,
        WatchLabel => Feature.Watch,
        ShrinkLabel => Feature.Shrink,
        RecommendLabel => Feature.Recommend,
        StatsLabel => Feature.Records,
        CollectionsLabel => Feature.Collections,
        _ => null,
    };

    /// <summary>その名前の画面を出せるか（切った機能の画面・隠したメディアは出せない）。</summary>
    internal bool CanShowPage(string label) => _nav.FirstOrDefault(n => n.Label == label) is { } nav && IsNavReachable(nav);

    /// <summary>画面へ移る。切った機能の画面なら、移らずに設定の場所を知らせる。</summary>
    private void GoToNav(NavItem nav)
    {
        if (FeatureOf(nav.Label) is { } feature && !IsFeatureOn(feature))
            StatusText = $"「{FeatureFlags.InfoOf(feature).Name}」は切ってあります。設定の「{FeatureSettings}」で入れられます";
        else
            SelectedNav = nav;
    }

    /// <summary>切ると止まる作業（なければ null）。</summary>
    private string? WorkRunningIn(Feature feature) => feature switch
    {
        Feature.Create when Create is { } hub && (hub.Run.IsActive || hub.ActiveDownloads > 0) => "生成かモデルのダウンロードが動いています。止めて切ります。",
        Feature.AiTags when IsAiTagging || IsInstallingAiModel => "AI のタグ付けが動いています。止めて切ります。付け終えた分は残ります。",
        Feature.Collections when _library.HasLockedCollections() => "鍵付きのコレクションの作品は、切っても隠したままです。出すには、切る前に鍵を外してください。",
        Feature.Watch when IsWatching => "ファイルを調べています。止めて切ります。調べ終えた分は残ります。",
        Feature.Shrink when IsShrinkBusy => "容量を減らす変換が動いています。止めて切ります。変換し終えた分は残ります。",
        Feature.SimilarVideos when IsFindingSimilarVideos => "動画を調べています。止めて切ります。調べ終えた分は残ります。",
        Feature.ContentSearch when IsReadingDocuments => "書類を読んでいます。止めて切ります。読み終えた分は残ります。",
        Feature.SemanticSearch when IsReadingPictures || IsInstallingSemanticModel => "画像を調べているか、モデルを取っています。止めて切ります。調べ終えた分は残ります。",
        Feature.Transcripts when IsTranscribing || IsInstallingWhisper => "動画を文字に起こしているか、プログラムを取っています。止めて切ります。終わった分は残ります。",
        Feature.Recovery when _recovery is { CanCloseDisk: true } => "ディスクを開いています。閉じて切ります。書き出し終えたファイルは残ります。",
        Feature.Phone when PhoneServer?.IsRunning() == true => "スマホから、この PC の MediaShelf につながらなくなります。入れ直すと、また同じ端末でつながります。",
        _ => null,
    };

    /// <summary>機能を入れる・切る。動いている作業・つながっている機能があれば、先に聞く。変えなかったら false。</summary>
    public bool SetFeature(Feature feature, bool on)
    {
        if (_features.IsOn(feature) == on)
            return true;
        var name = FeatureFlags.InfoOf(feature).Name;
        IReadOnlyList<Feature> together = on ? _features.MissingFor(feature) : _features.DependentsOf(feature);
        IReadOnlyList<Feature> changed = [feature, .. together];
        if (!on && changed.Contains(Feature.Collect) && IsDownloading())
        {
            StatusText = "ダウンロードが動いています。終わるか、中止してから切ってください";
            RaiseFeatures();
            return false;
        }
        var details = on ? [] : changed.Select(WorkRunningIn).OfType<string>().ToList();
        if (together.Count > 0)
        {
            var others = string.Join("・", together.Select(f => $"「{FeatureFlags.InfoOf(f).Name}」"));
            details.Insert(0, on ? $"{others}が要るので、一緒に入れます。" : $"{others}は「{name}」を使うので、一緒に切ります。");
        }
        if (details.Count > 0 && !_dialogs.Confirm(on ? $"「{name}」を入れますか？" : $"「{name}」を切りますか？",
                string.Join("\n", details), [], on ? "入れる" : "切る"))
        {
            RaiseFeatures();
            return false;
        }
        if (!on)
            FeatureStopping = Task.WhenAll(changed.Select(StopWorkOf));
        foreach (var shell in Group?.Shells ?? [this])
            shell.UseFeatures(_features.With(feature, on));
        if (on && changed.Contains(Feature.Phone) && PhoneServer is { } phone)
        {
            var autostart = _phoneAutostart;
            FeatureStopping = Task.Run(() => phone.TurnOn(autostart));
        }
        SaveSettings();
        return true;
    }

    private async Task StopWorkOf(Feature feature)
    {
        switch (feature)
        {
            case Feature.Create when Create is { } hub:
                if (hub.Run.IsActive)
                    await hub.CancelRunAsync();
                foreach (var download in hub.Downloads.Where(d => d.IsActive).ToList())
                    await hub.CancelDownloadAsync(download);
                break;
            case Feature.AiTags:
                CancelAiTagging();
                _aiModelCancel?.Cancel();
                break;
            case Feature.Watch:
                StopWatch();
                break;
            case Feature.Shrink:
                StopShrinking();
                break;
            case Feature.SimilarVideos:
                CancelSimilarVideos();
                break;
            case Feature.ContentSearch:
                StopIndexing(_documentJob);
                break;
            case Feature.SemanticSearch:
                StopIndexing(_pictureJob);
                _semanticModelCancel?.Cancel();
                break;
            case Feature.Transcripts:
                StopTranscribing();
                _whisperCancel?.Cancel();
                break;
            case Feature.Recovery when _recovery is { CanCloseDisk: true } recovery:
                await recovery.CloseDiskCommand.ExecuteAsync(null);
                break;
            case Feature.Phone when PhoneServer is { } phone:
                _phoneAutostart = await Task.Run(phone.TurnOff);
                SaveSettings();
                break;
        }
    }

    private void UseFeatures(FeatureFlags features)
    {
        var (hadEvents, collected) = (IsFeatureOn(Feature.Comike), IsFeatureOn(Feature.Collect));
        _features = features;
        if (IsFeatureOn(Feature.Collect) != collected)
            FollowCollectFeature();
        if (IsFeatureOn(Feature.Comike) != hadEvents)
        {
            RestartEvents();
            RestartShoots();
        }
        if (!IsFeatureOn(Feature.Records))
            (_viewing, _playing) = (null, null); // 切ったら、途中の分も書かない
        NavView.Refresh();
        if (SelectedNav is { } shown && !IsNavReachable(shown))
            SelectedNav = _nav.First(n => n.IsHome);
        RaisePageTabs();
        if (_places.Count > 0)
            ShowPinned(); // 切った機能の画面のピン留めは出さない
        _settingsTree = null;
        OnPropertyChanged(nameof(SettingsTree));
        Home.RaiseFeatures();
        OnPropertyChanged(nameof(CanTagWithAiMenu));
        OnPropertyChanged(nameof(CanCollect));
        OnPropertyChanged(nameof(CareCards));
        OnPropertyChanged(nameof(HasSimilarVideos));
        RefreshCare();
        IndexContentSoon(TimeSpan.Zero);
        RefreshContentSearch();
        RefreshTranscript();
        OnPropertyChanged(nameof(CanFilterSpeech));
        if (!CanFilterSpeech)
            SpeechFilter = SpeechFilter.All;
        ApplyMarks();
        _ = LoadSpeechMarksAsync();
        RaiseFeatures();
    }

    private void RaiseFeatures()
    {
        foreach (var row in Features.Values)
            row.Refresh();
    }

    // ---- 前から使っている人: 足した機能は切で始まるので、1 回だけ知らせる ----

    /// <summary>起動して一覧を読んだあとに呼ぶ。前に開いたときになかった機能があれば、「裏の作業」に 1 回だけ出す。</summary>
    internal void AnnounceNewFeatures()
    {
        if (_settings is not { Exists: true } || IsChoosingFeatures || IsViewerOnly)
            return;
        var known = _settings.Load().Features;
        var added = FeatureFlags.All.Where(f => !f.OnForExisting && known?.ContainsKey(f.Key) != true).ToList();
        if (added.Count == 0)
            return;
        SaveSettings(); // どの機能も書かれるので、次からは出ない
        StatusActivity? notice = null;
        void Close() => EndActivity(notice!);
        notice = BeginActivity("新しく使える機能があります", new RelayCommand(Close), new RelayCommand(() =>
        {
            Close();
            SelectedNav = _nav.First(n => n.IsSettings);
            SelectSettingsSection(FeatureSettings);
        }), "設定の「機能」を開く");
        notice.Detail = string.Join("・", added.Select(f => f.Name));
        notice.IsNotice = true;
    }

    // ---- はじめての人: ホームの「ようこそ」で、使う機能の型を選ぶ（あとから設定で変えられる） ----

    /// <summary>使う機能をまだ選んでいない（新しく入れた人だけ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHomeIntro))]
    public partial bool IsChoosingFeatures { get; internal set; }

    /// <summary>「見て整理する」（look）・「イベント・作る・集めるも」（make）・「全部」（all）。</summary>
    [RelayCommand]
    private void ChooseFeatures(string? set)
    {
        IReadOnlyList<Feature> add = set switch
        {
            "all" => [.. FeatureFlags.All.Select(f => f.Id)],
            "make" => [Feature.Comike, Feature.Create, Feature.Collect, Feature.AiTags],
            _ => [],
        };
        var features = add.Aggregate(new FeatureFlags(null, existing: false), (f, id) => f.With(id, true));
        IsChoosingFeatures = false;
        foreach (var shell in Group?.Shells ?? [this])
            shell.UseFeatures(features);
        SaveSettings();
        StatusText = $"使う機能を決めました。設定の「{FeatureSettings}」で、いつでも変えられます";
    }
}

/// <summary>設定の「機能」の 1 行。</summary>
public sealed class FeatureRow(ShellViewModel shell, FeatureInfo info) : ObservableObject
{
    public bool IsOn
    {
        get => shell.IsFeatureOn(info.Id);
        set => shell.SetFeature(info.Id, value);
    }

    public bool IsOff => !IsOn;

    internal void Refresh()
    {
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsOff));
    }
}
