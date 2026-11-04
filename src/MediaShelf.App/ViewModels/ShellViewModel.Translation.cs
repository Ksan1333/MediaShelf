using System.Collections.ObjectModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// v0.26.0: 外国語の名前の翻訳（2026-10-29 ユーザー希望: ローカル AI。外部の翻訳サービスには送らない）。
// 一括命名で「外国語のタイトルを訳す」を入れると、{タイトル} が訳になる（{原題} は元の題）。訳は 翻訳辞書 → 覚えている AI の訳 の順。
// AI は一括命名の画面の「AI で訳す」を押したときだけ、まだ訳していない題を 1 つずつ PC の中のサーバー（Ollama / LM Studio）に送る。
public sealed partial class ShellViewModel
{
    private static readonly HttpClient AiHttp = new() { Timeout = TimeSpan.FromMinutes(2) };

    private TranslationDictionary _dictionary = TranslationDictionary.Empty;
    private Dictionary<string, string>? _translations;
    private CancellationTokenSource? _translationCancel;

    /// <summary>ローカル AI の作り方（テストで偽のサーバーにつなぐ）。</summary>
    public Func<LocalAiKind, string, string, LocalAiTranslator> AiTranslatorFactory { get; set; } =
        (kind, url, model) => new LocalAiTranslator(AiHttp, kind, url, model);

    /// <summary>一括命名で外国語のタイトルを訳す（既定は訳さない）。</summary>
    [ObservableProperty]
    public partial bool TranslateTitles { get; set; }

    /// <summary>翻訳辞書（1 行ずつ「元 = 訳」）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TranslationDictionaryWarnings), nameof(HasTranslationDictionaryWarnings), nameof(TranslationDictionarySummary))]
    public partial string TranslationDictionaryText { get; set; } = "";

    public string TranslationDictionaryWarnings => string.Join("\n", _dictionary.Warnings.Select(w => "⚠ " + w));

    public bool HasTranslationDictionaryWarnings => _dictionary.Warnings.Count > 0;

    public string TranslationDictionarySummary => $"使える行: {_dictionary.Entries.Count:N0}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAiOllama), nameof(IsAiLmStudio))]
    public partial LocalAiKind AiKind { get; set; }

    public bool IsAiOllama => AiKind == LocalAiKind.Ollama;

    public bool IsAiLmStudio => AiKind == LocalAiKind.LmStudio;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiUrlError), nameof(HasAiUrlError))]
    public partial string AiUrl { get; set; } = LocalAiTranslator.DefaultUrl(LocalAiKind.Ollama);

    public string? AiUrlError => LocalAiTranslator.ValidateEndpoint(AiUrl);

    public bool HasAiUrlError => AiUrlError is not null;

    [ObservableProperty]
    public partial string AiModel { get; set; } = "";

    /// <summary>「接続を試す」で読んだモデルの一覧。</summary>
    public ObservableCollection<string> AiModels { get; } = [];

    [ObservableProperty]
    public partial string AiStatus { get; private set; } = "まだつないでいません";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotTranslating))]
    [NotifyCanExecuteChangedFor(nameof(TranslateWithAiCommand), nameof(TestAiCommand))]
    public partial bool IsTranslating { get; private set; }

    public bool IsNotTranslating => !IsTranslating;

    /// <summary>一括命名の対象のうち、辞書でも覚えている訳でも訳せていない外国語の題（AI に送る文字）。</summary>
    private List<string> _pendingTranslations = [];

    public int PendingTranslationCount => _pendingTranslations.Count;

    public bool HasPendingTranslations => TranslateTitles && _pendingTranslations.Count > 0;

    public string PendingTranslationText => TranslateTitles
        ? _pendingTranslations.Count > 0 ? $"まだ訳していない外国語のタイトル {_pendingTranslations.Count:N0} 件" : "外国語のタイトルはすべて訳しました"
        : "";

    [ObservableProperty]
    public partial int RememberedTranslationCount { get; private set; }

    private bool _loadingTranslationSettings;

    private void LoadTranslationSettings(ViewSettings view)
    {
        _loadingTranslationSettings = true;
        TranslateTitles = false; // v0.61.0: 翻訳の設定と一括命名の「訳す」はやめた（前に入れていても訳さない）
        TranslationDictionaryText = view.TranslationDictionary ?? "";
        AiKind = view.AiKind;
        AiUrl = view.AiUrl ?? LocalAiTranslator.DefaultUrl(view.AiKind);
        AiModel = view.AiModel ?? "";
        _loadingTranslationSettings = false;
        UpdateTranslator();
    }

    partial void OnTranslateTitlesChanged(bool value) => TranslationSettingChanged(refresh: true);

    partial void OnTranslationDictionaryTextChanging(string value) => _dictionary = TranslationDictionary.Parse(value);

    partial void OnTranslationDictionaryTextChanged(string value) => TranslationSettingChanged(refresh: true);

    partial void OnAiKindChanged(LocalAiKind oldValue, LocalAiKind newValue)
    {
        // 既定の URL のままなら、種類の既定の URL に替える
        if (!_loadingTranslationSettings && AiUrl.TrimEnd('/') == LocalAiTranslator.DefaultUrl(oldValue))
            AiUrl = LocalAiTranslator.DefaultUrl(newValue);
        AiModels.Clear();
        TranslationSettingChanged(refresh: false);
    }

    partial void OnAiUrlChanged(string value) => TranslationSettingChanged(refresh: false);

    partial void OnAiModelChanged(string value) => TranslationSettingChanged(refresh: false);

    private void TranslationSettingChanged(bool refresh)
    {
        if (_loadingTranslationSettings)
            return;
        SaveSettings();
        if (!refresh)
            return;
        UpdateTranslator();
        if (IsNamingPage)
            _ = RefreshNamingAsync();
    }

    [RelayCommand]
    private void SetAiKind(string? value)
    {
        if (Enum.TryParse<LocalAiKind>(value, out var kind))
            AiKind = kind;
    }

    [RelayCommand]
    private void SelectAiModel(string? model)
    {
        if (model is not null)
            AiModel = model;
    }

    /// <summary>覚えている AI の訳を読む（初めて使うときだけ DB から）。</summary>
    private Dictionary<string, string> Translations()
    {
        if (_translations is null)
        {
            _translations = new(_library.GetTranslations(), StringComparer.Ordinal);
            RememberedTranslationCount = _translations.Count;
        }
        return _translations;
    }

    /// <summary>命名の規則に訳し方を付け直す（訳さないなら外す）。</summary>
    private void UpdateTranslator() =>
        _namingRules = _namingRules.WithTranslator(TranslateTitles ? new TitleTranslator(_dictionary, Translations()) : null);

    /// <summary>一括命名の対象の作品から、AI に送る文字を集める（重なりは 1 つ）。</summary>
    private void CollectPendingTranslations(IEnumerable<WorkSummary> works, TitleTranslator? translator)
    {
        _pendingTranslations = translator is null ? []
            : works.Select(w => translator.PendingSource(NamingTemplates.NamingTitle(w))).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        OnPropertyChanged(nameof(PendingTranslationCount));
        OnPropertyChanged(nameof(HasPendingTranslations));
        OnPropertyChanged(nameof(PendingTranslationText));
        TranslateWithAiCommand.NotifyCanExecuteChanged();
    }

    private LocalAiTranslator CreateAi() => AiTranslatorFactory(AiKind, AiUrl, AiModel);

    /// <summary>設定「接続を試す」: サーバーのモデルの一覧を読む（名前は送らない）。</summary>
    [RelayCommand(CanExecute = nameof(IsNotTranslating))]
    private async Task TestAiAsync()
    {
        if (AiUrlError is { } error)
        {
            AiStatus = error;
            return;
        }
        AiStatus = "つないでいます…";
        try
        {
            var models = await CreateAi().ListModelsAsync();
            AiModels.Clear();
            foreach (var model in models)
                AiModels.Add(model);
            if (AiModel.Length == 0 && models.Count > 0)
                AiModel = models[0];
            AiStatus = models.Count > 0
                ? $"つながりました（モデル {models.Count:N0} 個）"
                : "つながりましたが、モデルがありません（Ollama なら ollama pull でモデルを入れてください）";
        }
        catch (LocalAiException ex)
        {
            AiStatus = ex.Message;
        }
    }

    private bool CanTranslateWithAi() => !IsTranslating && HasPendingTranslations;

    /// <summary>一括命名「AI で訳す」: まだ訳していない題を 1 つずつ訳して覚え、案を作り直す。中止できる。</summary>
    [RelayCommand(CanExecute = nameof(CanTranslateWithAi))]
    private async Task TranslateWithAiAsync()
    {
        if (AiUrlError is { } urlError)
        {
            StatusText = $"AI で訳せません: {urlError}（設定の「翻訳」で直してください）";
            return;
        }
        if (AiModel.Trim().Length == 0)
        {
            StatusText = "AI で訳せません: 設定の「翻訳」で「接続を試す」を押し、モデルを選んでください";
            return;
        }
        var sources = _pendingTranslations.ToList();
        var ai = CreateAi();
        var remembered = Translations();
        using var cancel = _translationCancel = new CancellationTokenSource();
        IsTranslating = true;
        var done = 0;
        var activity = BeginActivity($"AI で訳しています… 0 / {sources.Count:N0}"); // v0.54.0: 進み具合は訳の欄に出す
        try
        {
            foreach (var source in sources)
            {
                activity.Text = $"AI で訳しています… {done + 1:N0} / {sources.Count:N0}「{source}」";
                var translated = await ai.TranslateAsync(source, cancel.Token);
                await Task.Run(() => _library.SetTranslation(source, translated, ai.Engine));
                remembered[source] = translated;
                done++;
            }
            StatusText = $"AI で {done:N0} 件を訳しました。案を確かめてから実行してください";
        }
        catch (OperationCanceledException)
        {
            StatusText = $"AI の翻訳を中止しました（{done:N0} 件は訳して覚えました）";
        }
        catch (LocalAiException ex)
        {
            StatusText = $"AI の翻訳を止めました（{done:N0} 件は訳しました）: {ex.Message}";
        }
        finally
        {
            _translationCancel = null;
            EndActivity(activity);
            IsTranslating = false;
            RememberedTranslationCount = remembered.Count;
            UpdateTranslator();
        }
        await RefreshNamingAsync();
    }

    [RelayCommand]
    private void CancelTranslation() => _translationCancel?.Cancel();

    /// <summary>設定「覚えた訳を消す」: AI の訳をすべて消す（辞書は残す）。</summary>
    [RelayCommand]
    private async Task ClearTranslationsAsync()
    {
        var count = Translations().Count;
        if (count == 0 || !_dialogs.Confirm("覚えた訳を消す", $"AI で訳して覚えた {count:N0} 件の訳を消します。翻訳辞書は消しません。",
                [], "消す"))
            return;
        await Task.Run(_library.ClearTranslations);
        Translations().Clear();
        RememberedTranslationCount = 0;
        UpdateTranslator();
        StatusText = $"覚えた訳 {count:N0} 件を消しました";
        if (IsNamingPage)
            await RefreshNamingAsync();
    }
}
