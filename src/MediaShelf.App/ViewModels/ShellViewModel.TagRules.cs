using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>整理の画面の「タグの規則」の 1 行。</summary>
public sealed class TagRuleRow(TagMoveRule rule, MovePreset? preset, string folderText, int matchCount, ICommand deleteCommand)
{
    public TagMoveRule Rule { get; } = rule;

    public string TagName => Rule.TagName;

    /// <summary>「1 マンガ」（プリセットが見つからなければ「?」）。</summary>
    public string PresetLabel { get; } = preset is null ? "?" : $"{preset.Key} {preset.Name}";

    public string FolderText { get; } = folderText;

    public int MatchCount { get; } = matchCount;

    public string MatchText => MatchCount > 0 ? $"計画に積める作品 {MatchCount:N0} 件" : "計画に積める作品はありません";

    public ICommand DeleteCommand { get; } = deleteCommand;
}

// タグで整理する規則（v0.41.0。2026-10-30 ユーザー決定: タグ → フォルダーの規則。合う作品は今の移動の計画に積み、プレビュー→確認→実行で動かす）。
// 移動先は移動先プリセット（小分けもプリセットのもの）。積むのは「規則で計画に積む」を押したときだけで、ファイルはここでは動かさない。
public sealed partial class ShellViewModel
{
    private IReadOnlyList<TagMoveRule> _tagRules = [];

    /// <summary>整理の画面: タグの規則（作った順）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<TagRuleRow> TagRuleRows { get; private set; } = [];

    /// <summary>規則に合う作品の数（「規則で計画に積む」のボタン）。</summary>
    [ObservableProperty]
    public partial int TagRuleMatchCount { get; private set; }

    public bool HasTagRules => TagRuleRows.Count > 0;

    public bool HasNoTagRules => TagRuleRows.Count == 0;

    public string ApplyTagRulesText => TagRuleMatchCount > 0 ? $"規則で計画に積む（{TagRuleMatchCount:N0} 件）" : "規則で計画に積む";

    partial void OnTagRuleRowsChanged(IReadOnlyList<TagRuleRow> value)
    {
        OnPropertyChanged(nameof(HasTagRules));
        OnPropertyChanged(nameof(HasNoTagRules));
    }

    partial void OnTagRuleMatchCountChanged(int value) => OnPropertyChanged(nameof(ApplyTagRulesText));

    /// <summary>規則の行を作る（合う作品を数える）。</summary>
    private void BuildTagRuleRows()
    {
        var matches = _library.MatchTagMoveRules(_allWorks, _tagRules, _presets);
        var counts = matches.GroupBy(m => TagNames.Key(RuleOf(m.Work)?.TagName ?? "")).ToDictionary(g => g.Key, g => g.Count());
        TagRuleRows = _tagRules.Select(r =>
        {
            var preset = _presets.FirstOrDefault(p => p.Id == r.PresetId);
            return new TagRuleRow(r, preset, preset is null ? "" : PresetFolderText(preset), counts.GetValueOrDefault(TagNames.Key(r.TagName)), DeleteTagRuleCommand);
        }).ToList();
        TagRuleMatchCount = matches.Count;
    }

    /// <summary>作品に合う最初の規則（BuildTagRuleRows の数え分け用。順は MatchTagMoveRules と同じ）。</summary>
    private TagMoveRule? RuleOf(WorkSummary work)
    {
        var keys = work.Tags.Select(TagNames.Key).ToHashSet(StringComparer.Ordinal);
        return _tagRules.FirstOrDefault(r => keys.Contains(TagNames.Key(r.TagName)) && _presets.Any(p => p.Id == r.PresetId));
    }

    private async Task ReloadTagRulesAsync()
    {
        _tagRules = await Task.Run(_library.GetTagMoveRules);
        BuildTagRuleRows();
    }

    /// <summary>
    /// 規則を足す（整理の画面の「規則を足す…」、タグの管理画面の「規則…」）。parameter はタグの行（なければタグの名前を入力）。
    /// 同じタグの規則があれば移動先を差し替える。
    /// </summary>
    [RelayCommand]
    private async Task AddTagRuleAsync(TagItem? tag)
    {
        if (_presets.Count == 0)
        {
            StatusText = "移動先プリセットがありません。フォルダー画面で移動先のフォルダーを右クリックし、「移動先プリセットにする…」で作ってください";
            return;
        }
        var name = tag?.Name ?? _dialogs.PromptText("タグで整理する規則を足す",
            "このタグの付いた作品を、次に選ぶ移動先プリセットのフォルダーへ移す計画に積めるようにします。",
            "", "次へ", TagItems.Select(t => t.Name).ToList(), text => TagNames.Validate(text));
        if (name is null)
            return;
        name = TagNames.Clean(name);
        var current = _tagRules.FirstOrDefault(r => TagNames.Key(r.TagName) == TagNames.Key(name));
        var labels = _presets.Select(p => $"{p.Key} {p.Name}（{PresetFolderText(p)}・{SubfolderText(p.Subfolder)}）").ToList();
        var selected = current is null ? labels[0] : labels[Math.Max(0, _presets.ToList().FindIndex(p => p.Id == current.PresetId))];
        var choice = _dialogs.Choose($"タグ「{name}」の作品の移動先",
            "移動先プリセットを選んでください。規則を足しても、ファイルはまだ動きません。整理の画面の「規則で計画に積む」で計画に積み、プレビューを確かめてから実行します。",
            labels, selected, current is null ? "規則を足す" : "移動先を変える");
        if (choice is null)
            return;
        var preset = _presets[labels.IndexOf(choice)];
        await Task.Run(() => _library.SetTagMoveRule(name, preset));
        await ReloadTagRulesAsync();
        var count = TagRuleRows.FirstOrDefault(r => TagNames.Key(r.TagName) == TagNames.Key(name))?.MatchCount ?? 0;
        StatusText = $"規則「{name} → {preset.Key} {preset.Name}」を{(current is null ? "足しました" : "変えました")}"
            + (count > 0 ? $"（計画に積める作品 {count:N0} 件。整理の画面の「規則で計画に積む」で積めます）" : "");
    }

    [RelayCommand]
    private async Task DeleteTagRuleAsync(TagRuleRow? row)
    {
        if (row is null)
            return;
        await Task.Run(() => _library.DeleteTagMoveRule(row.Rule));
        StatusText = $"規則「{row.TagName} → {row.PresetLabel}」を外しました（計画に積んだ作品はそのままです）";
        await ReloadTagRulesAsync();
    }

    /// <summary>
    /// 整理の画面「規則で計画に積む」: 規則に合う作品を移動の計画に積む（確認してから）。ファイルは動かさない。
    /// 計画に積んである作品・保管フォルダーの作品・ゲーム・すでに移動先にある作品は積まない。
    /// </summary>
    [RelayCommand]
    private async Task ApplyTagRulesAsync()
    {
        var matches = await Task.Run(() => _library.MatchTagMoveRules(_allWorks, _tagRules, _presets));
        if (matches.Count == 0)
        {
            StatusText = _tagRules.Count == 0 ? "タグの規則がありません" : "規則に合う作品はありません（計画に積んだもの・保管フォルダーの作品・ゲーム・すでに移動先にあるものは除きます）";
            BuildTagRuleRows();
            return;
        }
        var groups = matches.GroupBy(m => m.Preset).OrderBy(g => g.Key.Key).ToList();
        var details = groups.Select(g => $"{g.Key.Key} {g.Key.Name}: {g.Count():N0} 件").ToList();
        if (!_dialogs.Confirm("規則で計画に積む",
                $"タグの規則に合う {matches.Count:N0} 件を移動の計画に積みます。ファイルはまだ動きません。計画のプレビューを確かめてから「計画を実行」で移します。",
                details, "計画に積む"))
            return;
        await Task.Run(() =>
        {
            foreach (var group in groups)
                _library.SetPlannedMove(group.Select(m => m.Work).ToList(), group.Key);
        });
        StatusText = $"タグの規則で {matches.Count:N0} 件を移動の計画に積みました（ファイルはまだ動きません）";
        await RefreshWorksAsync(matches.Select(m => m.Work.Id).ToHashSet());
        BuildPresetRows();
        await RefreshPlanAsync();
    }
}
