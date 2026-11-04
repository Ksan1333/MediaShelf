using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>一括命名画面の 1 行（作品 1 件の改名案）。CustomName は「修正」で手で入れた名前。</summary>
public sealed partial class NamingRow(NamingProposal proposal) : ObservableObject
{
    public NamingProposal Proposal { get; } = proposal;

    public WorkSummary Work => Proposal.Work;

    public string CurrentName => Proposal.CurrentName;

    public string Extension => Work.Unit == WorkUnit.File ? System.IO.Path.GetExtension(Work.SourcePath) : "";

    public string Rule => Proposal.Rule;

    public string FolderText => System.IO.Path.GetDirectoryName(Work.SourcePath) is { Length: > 0 } folder ? folder : "（ルートの直下）";

    public bool IsReview => Proposal.Status == NamingStatus.NeedsReview;

    public bool IsKept => Work.IsKept;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    /// <summary>手で入れた名前（null なら案のまま）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetName), nameof(Segments), nameof(HasTarget), nameof(StatusText), nameof(IsEdited))]
    public partial string? CustomName { get; set; }

    /// <summary>実行するときの名前（拡張子を除く）。要相談で手で入れていなければ null。</summary>
    public string? TargetName => CustomName ?? Proposal.ProposedName;

    public bool HasTarget => TargetName is not null;

    public bool IsEdited => CustomName is not null;

    /// <summary>変更後の名前の部分（色分けして出す）。手で入れた名前は 1 つの部分。</summary>
    public IReadOnlyList<NameSegment> Segments => CustomName is { } custom ? [new NameSegment(custom, NamePart.Literal)] : Proposal.Segments;

    public string StatusText => IsKept ? "保管フォルダーの作品なので、案だけを出します（実行しません）"
        : CustomName is not null ? "手で入れた名前"
        : Proposal.Note ?? "規則に合わせた案";
}

/// <summary>
/// 設定の画面の「命名規則」の 1 行（媒体別のテンプレート）。書き換えると確かめて、使えるときだけ保存する（使えなければ理由を出し、前の規則のまま）。
/// </summary>
public sealed partial class NamingRuleRow : ObservableObject
{
    private readonly Action<NamingRuleKind, string> _apply;

    public NamingRuleRow(NamingRuleInfo info, string template, Action<NamingRuleKind, string> apply)
    {
        Info = info;
        _apply = apply;
        _template = template;
        Example = NamingTemplates.Example(info.Kind, template);
        Warning = WarningText(NamingTemplates.Warn(template));
    }

    /// <summary>警告を 1 つの文にする（なければ null）。</summary>
    public static string? WarningText(IReadOnlyList<string> warnings) => warnings.Count == 0 ? null : string.Join("\n", warnings.Select(w => "⚠ " + w));

    public NamingRuleInfo Info { get; }

    public string Label => Info.Label;

    public string Description => Info.Description;

    public string DefaultText => "既定: " + (Info.DefaultTemplate.Length == 0 ? "（空 = 名前を変えない）" : Info.DefaultTemplate);

    private string _template;

    public string Template
    {
        get => _template;
        set
        {
            value ??= "";
            if (!SetProperty(ref _template, value))
                return;
            Error = NamingTemplates.Validate(value);
            Warning = WarningText(NamingTemplates.Warn(value));
            if (Error is null)
            {
                Example = NamingTemplates.Example(Info.Kind, value);
                _apply(Info.Kind, value);
            }
            OnPropertyChanged(nameof(IsDefault));
        }
    }

    public bool IsDefault => Template == Info.DefaultTemplate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    /// <summary>書き間違いの警告（v0.26.0。保存は止めない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    public partial string? Warning { get; private set; }

    public bool HasWarning => Warning is not null;

    [ObservableProperty]
    public partial string Example { get; private set; }

    [RelayCommand]
    private void Reset() => Template = Info.DefaultTemplate;
}

public sealed record NamingMediaOption(string Key, string Label);

/// <summary>
/// 設定の画面の「自分の規則」の 1 行（v0.25.0）。書き換えるたびに保存する（使えない規則も書きかけとして残し、当てはめはしない）。
/// Trial は試しの名前（Sample）に当てた結果。
/// </summary>
public sealed partial class CustomNamingRuleRow : ObservableObject
{
    private readonly Action? _changed;

    public CustomNamingRuleRow(CustomNamingRule rule, Action changed)
    {
        Name = rule.Name;
        Media = NamingTemplates.CustomMedia.Any(m => m.Key == rule.Media) ? rule.Media : "";
        Extensions = rule.Extensions;
        FolderContains = rule.FolderContains;
        NameContains = rule.NameContains;
        Pattern = rule.Pattern;
        Template = rule.Template;
        Sample = rule.Sample;
        _changed = changed;
        Refresh();
    }

    private static readonly IReadOnlyList<NamingMediaOption> AllMediaOptions =
        [.. NamingTemplates.CustomMedia.Select(m => new NamingMediaOption(m.Key, m.Label))];

    public IReadOnlyList<NamingMediaOption> MediaOptions => AllMediaOptions;

    public CustomNamingRule Rule => new(Name, Media, Extensions, FolderContains, NameContains, Pattern, Template, Sample);

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MediaLabel))]
    public partial string Media { get; set; } = "";

    public string MediaLabel => NamingTemplates.CustomMedia.FirstOrDefault(m => m.Key == Media).Label ?? "";

    [ObservableProperty]
    public partial string Extensions { get; set; } = "";

    [ObservableProperty]
    public partial string FolderContains { get; set; } = "";

    [ObservableProperty]
    public partial string NameContains { get; set; } = "";

    [ObservableProperty]
    public partial string Pattern { get; set; } = "";

    [ObservableProperty]
    public partial string Template { get; set; } = "";

    [ObservableProperty]
    public partial string Sample { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    [ObservableProperty]
    public partial string Trial { get; private set; } = "";

    /// <summary>書き間違いの警告（v0.26.0）。上の規則との関係があるので、一覧（ShellViewModel）が入れる。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    public partial string? Warning { get; private set; }

    public bool HasWarning => Warning is not null;

    /// <summary>今のライブラリでこの規則で決まる作品の数（数えていなければ空）。</summary>
    [ObservableProperty]
    public partial string MatchText { get; private set; } = "";

    private IReadOnlyList<string> _warnings = [];

    public void SetWarnings(IReadOnlyList<string> warnings)
    {
        _warnings = warnings;
        Warning = NamingRuleRow.WarningText(warnings);
    }

    /// <summary>合う作品の数を出す（0 件なら警告に足す）。</summary>
    public void SetMatchCount(int? count)
    {
        MatchText = count is { } n ? $"今のライブラリでこの規則で決まる作品: {n:N0} 件" : "";
        Warning = NamingRuleRow.WarningText(count == 0 && Error is null
            ? [.. _warnings, "今のライブラリに、この規則で決まる作品はありません（条件か今の名前の形を確かめてください）"]
            : _warnings);
    }

    [RelayCommand]
    private void SetMedia(string key) => Media = key;

    partial void OnNameChanged(string value) => Changed();
    partial void OnMediaChanged(string value) => Changed();
    partial void OnExtensionsChanged(string value) => Changed();
    partial void OnFolderContainsChanged(string value) => Changed();
    partial void OnNameContainsChanged(string value) => Changed();
    partial void OnPatternChanged(string value) => Changed();
    partial void OnTemplateChanged(string value) => Changed();
    partial void OnSampleChanged(string value) => Changed();

    private void Changed()
    {
        if (_changed is null)
            return;
        Refresh();
        _changed();
    }

    private void Refresh()
    {
        Error = NamingTemplates.ValidateCustom(Rule);
        Trial = NamingTemplates.TryCustom(Rule);
    }
}

// P4-3: 一括命名画面（§5.16）。対象（すべて・媒体・フォルダー・選んだ作品）の名前をパターン辞書で読み、媒体別のテンプレート（§2.4）に沿った改名案を作る。
// 「規則と違うものだけ」（チェックしてまとめて実行・個別に修正）と「1 件ずつ確認」（OK / 修正 / スキップ）の 2 つの表示。
// 実行は名前の変更と同じ手順（計画 → 検証 → ジャーナル → 実行 → DB → バックアップへの反映）。保管フォルダーの作品は案だけを出す。
public sealed partial class ShellViewModel
{
    /// <summary>一度に一覧に出す行の上限（それより多いときは対象を絞るよう案内する）。</summary>
    public const int NamingRowLimit = 500;

    private static readonly (string Label, MediaKind? Kind)[] NamingKinds =
        [("すべて", null), ("動画", MediaKind.Video), ("音声", MediaKind.Audio), ("マンガ", MediaKind.Manga), ("ゲーム", MediaKind.Game)];

    private NamingRules _namingRules = NamingRules.Default;

    /// <summary>設定の画面の命名規則（媒体別のテンプレート）。</summary>
    public IReadOnlyList<NamingRuleRow> NamingRuleRows { get; }

    /// <summary>規則の書き方の説明（使える部分の一覧）。</summary>
    public static string NamingTokenHelp { get; } =
        string.Join("　", NamingTemplates.Tokens.Select(t => $"{{{t.Name}}} {t.Help}"));

    private void SetNamingTemplate(NamingRuleKind kind, string template)
    {
        _namingRules = _namingRules.With(kind, template);
        SaveSettings();
        if (IsNamingPage)
            _ = RefreshNamingAsync();
    }

    /// <summary>設定の画面の「自分の規則」（上から順に、媒体別の規則より先に当てはめる）。</summary>
    public ObservableCollection<CustomNamingRuleRow> CustomNamingRuleRows { get; } = [];

    public bool HasCustomNamingRules => CustomNamingRuleRows.Count > 0;

    public bool HasNoCustomNamingRules => CustomNamingRuleRows.Count == 0;

    private void OnCustomNamingChanged()
    {
        _namingRules = _namingRules.WithCustom(CustomNamingRuleRows.Select(r => r.Rule));
        UpdateCustomNamingWarnings();
        OnPropertyChanged(nameof(HasCustomNamingRules));
        OnPropertyChanged(nameof(HasNoCustomNamingRules));
        SaveSettings();
        if (IsNamingPage)
            _ = RefreshNamingAsync();
    }

    private int _customMatchVersion;

    /// <summary>最後に始めた「合う作品の数」の数え直し（テストで待つ）。</summary>
    public Task CustomNamingMatchTask { get; private set; } = Task.CompletedTask;

    /// <summary>自分の規則の警告（上の規則に隠れる など）と、合う作品の数（裏で数える）を出し直す。</summary>
    private void UpdateCustomNamingWarnings()
    {
        var rows = CustomNamingRuleRows.ToList();
        var rules = rows.Select(r => r.Rule).ToList();
        for (var i = 0; i < rows.Count; i++)
            rows[i].SetWarnings(NamingTemplates.WarnCustom(rules[i], rules.Take(i)));
        var works = _allWorks;
        if (rows.Count == 0 || works.Count == 0)
            return;
        var version = Interlocked.Increment(ref _customMatchVersion);
        CustomNamingMatchTask = CountCustomMatchesAsync(rows, rules, works, version);
    }

    private async Task CountCustomMatchesAsync(List<CustomNamingRuleRow> rows, List<CustomNamingRule> rules, IReadOnlyList<WorkSummary> works, int version)
    {
        var counts = await Task.Run(() =>
        {
            var result = new int[rules.Count];
            foreach (var work in works)
            {
                if (NamingTemplates.CustomRuleIndex(rules, work) is var index and >= 0)
                    result[index]++;
            }
            return result;
        });
        if (version != Volatile.Read(ref _customMatchVersion))
            return;
        for (var i = 0; i < rows.Count; i++)
            rows[i].SetMatchCount(counts[i]);
    }

    [RelayCommand]
    private void AddCustomNamingRule()
    {
        CustomNamingRuleRows.Add(new(new CustomNamingRule(Name: $"規則 {CustomNamingRuleRows.Count + 1}"), OnCustomNamingChanged));
        OnCustomNamingChanged();
    }

    [RelayCommand]
    private void RemoveCustomNamingRule(CustomNamingRuleRow? row)
    {
        if (row is not null && CustomNamingRuleRows.Remove(row))
            OnCustomNamingChanged();
    }

    [RelayCommand]
    private void MoveCustomNamingRuleUp(CustomNamingRuleRow? row) => MoveCustomNamingRule(row, -1);

    [RelayCommand]
    private void MoveCustomNamingRuleDown(CustomNamingRuleRow? row) => MoveCustomNamingRule(row, 1);

    private void MoveCustomNamingRule(CustomNamingRuleRow? row, int step)
    {
        var index = row is null ? -1 : CustomNamingRuleRows.IndexOf(row);
        if (index < 0 || index + step < 0 || index + step >= CustomNamingRuleRows.Count)
            return;
        CustomNamingRuleRows.Move(index, index + step);
        OnCustomNamingChanged();
    }

    private Func<WorkSummary, bool> _namingTarget = _ => true;
    private string _namingTargetLabel = "すべての作品";
    private bool _namingTargetSet;
    private List<NamingRow> _namingQueue = [];

    public bool IsNamingPage => SelectedNav?.IsNaming == true;

    /// <summary>改名案（規則と違うもの）。</summary>
    public ObservableCollection<NamingRow> NamingRows { get; } = [];

    /// <summary>要相談（名前から必要な部分を読み取れないもの）。</summary>
    public ObservableCollection<NamingRow> NamingReviewRows { get; } = [];

    public bool HasNamingRows => NamingRows.Count > 0;

    public bool HasNoNamingRows => NamingRows.Count == 0;

    public bool HasNamingReviewRows => NamingReviewRows.Count > 0;

    [ObservableProperty]
    public partial string NamingSummary { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNamingList), nameof(NamingModeText))]
    public partial bool IsNamingOneByOne { get; set; }

    public bool IsNamingList => !IsNamingOneByOne;

    public string NamingModeText => IsNamingOneByOne ? "規則と違うものだけ（一覧）にする" : "1 件ずつ確認する";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NamingKindText))]
    public partial MediaKind? NamingKind { get; set; }

    public string NamingKindText => "媒体: " + NamingKinds.First(k => k.Kind == NamingKind).Label;

    public string NamingTargetText => "対象: " + _namingTargetLabel;

    /// <summary>1 件ずつ確認で今出している行（なければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentNaming), nameof(NamingProgressText))]
    public partial NamingRow? CurrentNaming { get; private set; }

    public bool HasCurrentNaming => CurrentNaming is not null;

    private int _namingIndex;

    public string NamingProgressText => CurrentNaming is null
        ? (_namingQueue.Count == 0 ? "確かめる案はありません" : "最後まで確かめました")
        : $"{_namingIndex + 1:N0} / {_namingQueue.Count:N0}";

    [ObservableProperty]
    public partial bool IsNamingBusy { get; private set; }

    partial void OnIsNamingOneByOneChanged(bool value) => RestartNamingQueue();

    partial void OnNamingKindChanged(MediaKind? value) => _ = RefreshNamingAsync();

    [RelayCommand]
    private void ToggleNamingMode() => IsNamingOneByOne = !IsNamingOneByOne;

    [RelayCommand]
    private void SetNamingKind(string? label) => NamingKind = NamingKinds.FirstOrDefault(k => k.Label == label).Kind;

    /// <summary>対象をすべての作品に戻す。</summary>
    [RelayCommand]
    private Task NamingAllWorksAsync()
    {
        SetNamingTarget(_ => true, "すべての作品");
        return RefreshNamingAsync();
    }

    private void SetNamingTarget(Func<WorkSummary, bool> target, string label)
    {
        _namingTarget = target;
        _namingTargetLabel = label;
        _namingTargetSet = true;
        OnPropertyChanged(nameof(NamingTargetText));
    }

    /// <summary>右クリック「一括命名で確かめる…」: 選んだ作品を対象にして一括命名画面を開く。</summary>
    [RelayCommand]
    private void OpenNamingForWorks(WorkRow? row)
    {
        var ids = TargetsOf(row).Select(r => r.Work.Id).ToHashSet();
        if (ids.Count == 0)
            return;
        SetNamingTarget(w => ids.Contains(w.Id), ids.Count == 1 ? $"「{TargetsOf(row)[0].Title}」" : $"選んだ {ids.Count:N0} 件");
        OpenNamingPage();
    }

    /// <summary>フォルダーの右クリック「このフォルダーを一括命名…」: フォルダーの中（下の階層も）の作品を対象にする。</summary>
    [RelayCommand]
    private void OpenNamingForFolder(FolderItem? folder)
    {
        folder ??= SelectedItem as FolderItem;
        if (folder?.Location.RootId is not { } rootId)
            return;
        var prefix = folder.Location.Path;
        SetNamingTarget(w => w.RootId == rootId && (prefix.Length == 0
            || w.SourcePath.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)), $"フォルダー「{folder.Title}」");
        OpenNamingPage();
    }

    private void OpenNamingPage()
    {
        var nav = NavItems.First(n => n.IsNaming);
        if (SelectedNav == nav)
            _ = RefreshNamingAsync();
        else
            SelectedNav = nav;
    }

    /// <summary>改名案を作り直す（ファイルは変えない）。</summary>
    public Task RefreshNamingAsync() => NamingLoadTask = RefreshNamingCoreAsync();

    /// <summary>最後に始めた改名案の読み込み（テストで待つ）。</summary>
    public Task NamingLoadTask { get; private set; } = Task.CompletedTask;

    private int _namingLoad;

    private async Task RefreshNamingCoreAsync()
    {
        if (!_namingTargetSet)
            SetNamingTarget(_ => true, "すべての作品");
        var target = _namingTarget;
        var kind = NamingKind;
        var rules = _namingRules;
        var works = _allWorks.Where(w => target(w) && (kind is null || w.Kind == kind)).ToList();
        // あとから始めた読み込みが先に済んだら、古い結果では上書きしない
        var load = Interlocked.Increment(ref _namingLoad);
        var proposals = await Task.Run(() => NamingTemplates.MarkCollisions(works.Select(w => NamingTemplates.Propose(w, rules)).ToList()));
        if (load != Volatile.Read(ref _namingLoad))
            return;
        CollectPendingTranslations(works, rules.Translator);
        FillNaming(proposals);
    }

    /// <summary>同期で作る（画面書き出し・テスト用）。</summary>
    public void LoadNaming()
    {
        Interlocked.Increment(ref _namingLoad);
        if (!_namingTargetSet)
            SetNamingTarget(_ => true, "すべての作品");
        var works = _allWorks.Where(w => _namingTarget(w) && (NamingKind is null || w.Kind == NamingKind)).ToList();
        CollectPendingTranslations(works, _namingRules.Translator);
        FillNaming(NamingTemplates.MarkCollisions(works.Select(w => NamingTemplates.Propose(w, _namingRules)).ToList()));
    }

    private void FillNaming(IReadOnlyList<NamingProposal> proposals)
    {
        NamingRows.Clear();
        NamingReviewRows.Clear();
        var proposed = proposals.Where(p => p.Status == NamingStatus.Proposed).ToList();
        var review = proposals.Where(p => p.Status == NamingStatus.NeedsReview).ToList();
        foreach (var proposal in proposed.Take(NamingRowLimit))
            NamingRows.Add(new NamingRow(proposal) { IsChecked = !proposal.Work.IsKept });
        foreach (var proposal in review.Take(NamingRowLimit))
            NamingReviewRows.Add(new NamingRow(proposal));
        var conforming = proposals.Count(p => p.Status == NamingStatus.Conforming);
        var excluded = proposals.Count(p => p.Status == NamingStatus.Excluded);
        NamingSummary = $"{proposals.Count:N0} 件のうち、規則どおり {conforming:N0} 件・案あり {proposed.Count:N0} 件・要相談 {review.Count:N0} 件"
            + (excluded > 0 ? $"・名前を変えない（写真・画像など）{excluded:N0} 件" : "")
            + (proposed.Count > NamingRowLimit || review.Count > NamingRowLimit ? $"（多いので {NamingRowLimit:N0} 件ずつ出しています。媒体やフォルダーで絞ってください）" : "");
        OnPropertyChanged(nameof(HasNamingRows));
        OnPropertyChanged(nameof(HasNoNamingRows));
        OnPropertyChanged(nameof(HasNamingReviewRows));
        ApplyCheckedNamingCommand.NotifyCanExecuteChanged();
        RestartNamingQueue();
    }

    private void RestartNamingQueue()
    {
        _namingQueue = [.. NamingRows, .. NamingReviewRows];
        _namingIndex = 0;
        CurrentNaming = _namingQueue.FirstOrDefault();
        OnPropertyChanged(nameof(NamingProgressText));
    }

    private void NextNaming()
    {
        _namingIndex++;
        CurrentNaming = _namingIndex < _namingQueue.Count ? _namingQueue[_namingIndex] : null;
        OnPropertyChanged(nameof(NamingProgressText));
    }

    /// <summary>一覧: すべてチェックする・外す（保管フォルダーの作品は除く）。</summary>
    [RelayCommand]
    private void ToggleAllNaming()
    {
        var check = NamingRows.Any(r => !r.IsChecked && !r.IsKept);
        foreach (var row in NamingRows.Where(r => !r.IsKept))
            row.IsChecked = check;
    }

    /// <summary>「修正…」: 名前を手で入れる（要相談の作品もここで決める）。決めた行はチェックが付く。</summary>
    [RelayCommand]
    private void EditNaming(NamingRow? row)
    {
        if (row is null)
            return;
        var name = _dialogs.PromptText($"「{row.CurrentName}{row.Extension}」の新しい名前",
            $"規則: {row.Rule}。拡張子（{(row.Extension.Length > 0 ? row.Extension : "なし")}）は変えません。",
            row.TargetName ?? row.CurrentName, "決める", [],
            text => WorkFileOperations.ValidateName(text.Trim()) ?? (text.Trim() == row.CurrentName ? "名前が変わっていません" : null));
        if (name is null)
            return;
        row.CustomName = name.Trim();
        row.IsChecked = !row.IsKept;
        ApplyCheckedNamingCommand.NotifyCanExecuteChanged();
    }

    /// <summary>一覧「チェックしたものを実行」: チェックした案（と、手で名前を入れた要相談）の名前を変える。</summary>
    [RelayCommand(CanExecute = nameof(CanApplyNaming))]
    private async Task ApplyCheckedNamingAsync()
    {
        var rows = NamingRows.Concat(NamingReviewRows).Where(r => r.IsChecked && r.HasTarget && !r.IsKept).ToList();
        if (rows.Count == 0)
            return;
        if (!_dialogs.Confirm("名前をまとめて変更", $"{rows.Count:N0} 件の名前を変えます。同じ名前のファイルがあるものは変えません（上書きしません）。付属のファイル（字幕など）も同じ名前にします。",
                rows.Select(r => $"{r.CurrentName}{r.Extension}  →  {r.TargetName}{r.Extension}").ToList(), "名前を変更"))
            return;
        await ApplyNamingAsync(rows);
    }

    private bool CanApplyNaming() => !IsNamingBusy && NamingRows.Concat(NamingReviewRows).Any(r => r.IsChecked && r.HasTarget && !r.IsKept);

    /// <summary>1 件ずつ「OK」: 今の案で名前を変えて次へ。</summary>
    [RelayCommand]
    private async Task NamingOkAsync()
    {
        if (CurrentNaming is not { } row)
            return;
        if (row.IsKept || !row.HasTarget)
        {
            StatusText = row.IsKept ? "保管フォルダーの作品なので、名前を変えません" : "要相談の作品です。「修正」で名前を入れてください";
            if (row.IsKept)
                NextNaming();
            return;
        }
        await ApplyNamingAsync([row], keepQueue: true);
        NextNaming();
    }

    /// <summary>1 件ずつ「修正」: 名前を手で入れて変え、次へ。</summary>
    [RelayCommand]
    private async Task NamingEditAsync()
    {
        if (CurrentNaming is not { } row)
            return;
        EditNaming(row);
        if (row.CustomName is null || row.IsKept)
            return;
        await ApplyNamingAsync([row], keepQueue: true);
        NextNaming();
    }

    /// <summary>1 件ずつ「スキップ」: 変えずに次へ。</summary>
    [RelayCommand]
    private void NamingSkip() => NextNaming();

    private async Task ApplyNamingAsync(IReadOnlyList<NamingRow> rows, bool keepQueue = false)
    {
        IsNamingBusy = true;
        ApplyCheckedNamingCommand.NotifyCanExecuteChanged();
        List<(NamingRow Row, string? Error)> results;
        try
        {
            var roots = _roots;
            results = await Task.Run(() => rows.Select(r => (r, _library.ApplyName(r.Work, roots, r.TargetName!))).ToList());
        }
        finally
        {
            IsNamingBusy = false;
        }
        var failed = results.Where(r => r.Error is not null).ToList();
        var done = results.Count - failed.Count;
        StatusText = rows.Count == 1 && failed.Count == 0
            ? $"「{rows[0].CurrentName}」を「{rows[0].TargetName}」に変更しました"
            : $"{done:N0} 件の名前を変更しました" + (failed.Count > 0 ? $"。{failed.Count:N0} 件は変えられませんでした（「{failed[0].Row.CurrentName}」: {failed[0].Error}）" : "");
        if (rows.Count == 1 && failed.Count == 1)
            StatusText = $"「{rows[0].CurrentName}」は変えられませんでした: {failed[0].Error}";
        await ReloadAsync();
        if (keepQueue)
        {
            foreach (var (row, _) in results.Where(r => r.Error is null))
                row.IsChecked = false;
        }
        else
            await RefreshNamingAsync();
        await ProcessBackupsAsync();
    }
}

/// <summary>
/// v0.61.0: 名前の形（媒体別のテンプレート）は設定の「命名規則」ではなく、メディアの「変える…」で決める。
/// 自分の規則とパターン辞書は、一括命名の画面の「細かい設定」（たたんである）へ移した。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>一括命名の画面の「細かい設定」を開いているか（初めはたたむ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NamingAdvancedButtonText))]
    public partial bool ShowNamingAdvanced { get; set; }

    public string NamingAdvancedButtonText => ShowNamingAdvanced ? "たたむ" : "開く";

    [RelayCommand]
    private void ToggleNamingAdvanced() => ShowNamingAdvanced = !ShowNamingAdvanced;

    /// <summary>開き方ごとの名前の形（動画は YouTube・アニメ・そのほか、音声はフォルダー・RJ の ZIP・単体・音楽）。画像は名前を変えない。</summary>
    public static IReadOnlyList<NamingRuleKind> NamingKindsOf(MediaKind openAs) => openAs switch
    {
        MediaKind.Video => [NamingRuleKind.YouTube, NamingRuleKind.Anime, NamingRuleKind.Video],
        MediaKind.Manga => [NamingRuleKind.Manga],
        MediaKind.Audio => [NamingRuleKind.VoiceFolder, NamingRuleKind.VoiceZip, NamingRuleKind.VoiceFile, NamingRuleKind.Music],
        MediaKind.Game => [NamingRuleKind.Game],
        _ => [],
    };

    /// <summary>メディアの編集画面に出す名前の形の行（設定の行と同じもの。書き換えるとすぐ使う）。</summary>
    public IReadOnlyList<NamingRuleRow> NamingRowsFor(MediaKind openAs) =>
        [.. NamingKindsOf(openAs).Select(k => NamingRuleRows.First(r => r.Info.Kind == k))];
}
