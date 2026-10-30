using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>移動先プリセットの 1 行（整理の画面・受信箱の帯・右クリックの「移動先を指定」）。</summary>
public sealed class MovePresetRow(MovePreset preset, string folderText, int plannedCount, ICommand planCommand, ICommand? moveNowCommand = null)
{
    public MovePreset Preset { get; } = preset;

    public int Key => Preset.Key;

    public string Name => Preset.Name;

    /// <summary>「1 マンガ」（受信箱の帯と右クリックに出す）。</summary>
    public string Label => $"{Preset.Key} {Preset.Name}";

    public string MenuHeader => $"_{Preset.Key} {Preset.Name}";

    /// <summary>移動先のフォルダー（ルート名＼相対パス）。</summary>
    public string FolderText { get; } = folderText;

    public string SubfolderText => ShellViewModel.SubfolderText(Preset.Subfolder);

    public int PlannedCount { get; } = plannedCount;

    public string PlannedText => PlannedCount > 0 ? $"計画 {PlannedCount:N0} 件" : "";

    /// <summary>このプリセットで計画に積む（ShellViewModel.PlanMoveCommand）。</summary>
    public ICommand PlanCommand { get; } = planCommand;

    /// <summary>このプリセットへすぐ移す（ShellViewModel.MoveNowCommand）。</summary>
    public ICommand? MoveNowCommand { get; } = moveNowCommand;
}

/// <summary>整理の画面の計画の 1 行（移動先のプレビュー）。</summary>
public sealed class PlanRow(WorkSummary work, string rootName, MovePreset? preset, MovePreview preview, string? toText)
{
    public WorkSummary Work { get; } = work;

    public string Title => Work.Title;

    public string KindLabel => KindLabels.For(Work.Kind);

    /// <summary>作者・サークルごとに小分けするプリセットなら、行から作者を入れられる（P3-3）。</summary>
    public bool CanEditAuthor => preset?.Subfolder == SubfolderRule.Author;

    public string PresetLabel => preset is null ? "（プリセットなし）" : $"{preset.Key} {preset.Name}";

    public string FromText { get; } = rootName + "\\" + work.SourcePath;

    /// <summary>移動先（元と同じく ルート名＼相対パス で出す。ルートの外ならフルパス）。</summary>
    public string ToText => toText ?? preview.To ?? "—";

    public bool IsValid => preview.IsValid;

    /// <summary>別ドライブへの移動（コピーして照合してから元を消す）。</summary>
    public bool IsCrossVolume => preview.IsValid && preview.CrossVolume;

    /// <summary>問題があれば理由。なければ「移動できます」（別ドライブなら P4 でのやり方も書く）。</summary>
    public string StateText => preview.Error
        ?? (preview.CrossVolume ? "別ドライブへの移動（コピーして SHA-256 で照合してから元を消します）" : "移動できます")
        + (preview.Moves.Count > 1 ? $"・付属ファイル {preview.Moves.Count - 1} 個も一緒に移します" : "");

    public string SizeText => WorkRow.FormatSize(Work.SizeBytes);
}

// 移動先プリセットと移動の計画（§5.10 / §5.11。P3-2）。2026-10-29 ユーザー決定:
// プリセットはフォルダー画面の右クリックで作る、小分けはプリセットごとに選ぶ、受信箱で 1〜9 を押すと計画に積んで受信箱から外し次の作品へ。
// ここでは計画に積んでプレビューするまで。ファイルは動かさない（実際の移動は P4 のジャーナルの仕組みで行う）。
public sealed partial class ShellViewModel
{
    private static readonly string[] SubfolderOptions = ["小分けしない（移動先の直下に入れる）", "作者・サークルごとのフォルダーに入れる", "シリーズごとのフォルダーに入れる"];

    private IReadOnlyList<MovePreset> _presets = [];

    /// <summary>移動先プリセット（キーの順）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MovePresetRow> Presets { get; private set; } = [];

    /// <summary>整理の画面: 計画に積んだ作品と移動先のプレビュー。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<PlanRow> PlanRows { get; private set; } = [];

    [ObservableProperty]
    public partial string PlanSummary { get; private set; } = "";

    public bool IsPlanPage => SelectedNav?.IsPlan == true;

    public bool HasPresets => Presets.Count > 0;

    public bool HasNoPresets => Presets.Count == 0;

    public bool HasPlan => PlanRows.Count > 0;

    public bool HasNoPlan => PlanRows.Count == 0;

    public static string SubfolderText(SubfolderRule rule) => rule switch
    {
        SubfolderRule.Author => "作者・サークルごと",
        SubfolderRule.Series => "シリーズごと",
        _ => "小分けしない",
    };

    partial void OnPresetsChanged(IReadOnlyList<MovePresetRow> value)
    {
        OnPropertyChanged(nameof(HasPresets));
        OnPropertyChanged(nameof(HasNoPresets));
    }

    partial void OnPlanRowsChanged(IReadOnlyList<PlanRow> value)
    {
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(HasNoPlan));
    }

    /// <summary>読み込んだプリセットから一覧の行を作る（計画の件数も数える）。</summary>
    private void BuildPresetRows()
    {
        var counts = _allWorks.Where(w => w.PlannedPresetId is not null)
            .GroupBy(w => w.PlannedPresetId!).ToDictionary(g => g.Key, g => g.Count());
        Presets = _presets.Select(p => new MovePresetRow(p, PresetFolderText(p), counts.GetValueOrDefault(p.Id), PlanMoveCommand, MoveNowCommand)).ToList();
    }

    private string PresetFolderText(MovePreset preset)
    {
        var root = _roots.FirstOrDefault(r => r.Root.Id == preset.RootId)?.Root.DisplayName ?? "?";
        return preset.RelativePath.Length == 0 ? root : root + "\\" + preset.RelativePath;
    }

    /// <summary>フォルダーの右クリック「移動先プリセットにする…」: 小分けを選んで、空いている番号（1〜9）で登録する。</summary>
    [RelayCommand]
    private async Task AddMovePresetAsync(FolderItem? folder)
    {
        folder ??= SelectedItem as FolderItem;
        if (folder?.Location.RootId is not { } rootId)
            return;
        var path = folder.Location.Path;
        if (_presets.FirstOrDefault(p => p.RootId == rootId && string.Equals(p.RelativePath, path, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            StatusText = $"「{folder.Title}」はすでに移動先プリセット {existing.Key} です";
            return;
        }
        if (_presets.Count >= 9)
        {
            StatusText = "移動先プリセットは 9 個までです。整理の画面で使わないプリセットを外してください";
            return;
        }
        var choice = _dialogs.Choose($"「{folder.Title}」を移動先プリセットにする",
            "受信箱で番号のキー（1〜9）を押すと、作品をこのフォルダーへ移す計画に積みます。フォルダーの中に、さらに作者などのフォルダーを作って入れるかを選んでください。",
            SubfolderOptions, SubfolderOptions[0], "プリセットにする");
        if (choice is null)
            return;
        var rule = (SubfolderRule)Array.IndexOf(SubfolderOptions, choice);
        var preset = await Task.Run(() => _library.AddMovePreset(rootId, path, folder.Title, rule));
        StatusText = preset is null
            ? "移動先プリセットは 9 個までです"
            : $"「{folder.Title}」を移動先プリセット {preset.Key} にしました（{SubfolderText(rule)}）";
        await ReloadPresetsAsync();
    }

    /// <summary>整理の画面: プリセットの名前を変える（受信箱の帯と右クリックに出る名前。フォルダー名は変えない）。</summary>
    [RelayCommand]
    private async Task RenameMovePresetAsync(MovePresetRow? row)
    {
        if (row is null)
            return;
        var name = _dialogs.PromptText($"プリセット {row.Key} の名前を変更", "受信箱の帯と右クリックに出る名前です。フォルダーの名前は変えません。",
            row.Name, "変更", [], text => text.Trim().Length == 0 ? "名前を入力してください" : null);
        if (name is null || name.Trim() == row.Name)
            return;
        await Task.Run(() => _library.UpdateMovePreset(row.Preset, name.Trim(), row.Preset.Subfolder));
        StatusText = $"プリセット {row.Key} の名前を「{name.Trim()}」にしました";
        await ReloadPresetsAsync();
    }

    /// <summary>整理の画面: プリセットの小分けを変える。</summary>
    [RelayCommand]
    private async Task ChangeMovePresetSubfolderAsync(MovePresetRow? row)
    {
        if (row is null)
            return;
        var choice = _dialogs.Choose($"プリセット {row.Key}「{row.Name}」の小分け", "移動先のフォルダーの中に、さらに作者などのフォルダーを作って入れるかを選んでください。",
            SubfolderOptions, SubfolderOptions[(int)row.Preset.Subfolder], "変更");
        if (choice is null)
            return;
        var rule = (SubfolderRule)Array.IndexOf(SubfolderOptions, choice);
        await Task.Run(() => _library.UpdateMovePreset(row.Preset, row.Name, rule));
        StatusText = $"プリセット {row.Key} の小分けを「{SubfolderText(rule)}」にしました";
        await ReloadPresetsAsync();
    }

    /// <summary>整理の画面: 番号を 1 つ上げる・下げる（その番号のプリセットと入れ替える）。parameter は行。</summary>
    [RelayCommand]
    private Task MovePresetUpAsync(MovePresetRow? row) => ShiftPresetKeyAsync(row, -1);

    [RelayCommand]
    private Task MovePresetDownAsync(MovePresetRow? row) => ShiftPresetKeyAsync(row, +1);

    private async Task ShiftPresetKeyAsync(MovePresetRow? row, int delta)
    {
        if (row is null)
            return;
        var key = row.Key + delta;
        if (key is < 1 or > 9)
            return;
        await Task.Run(() => _library.SetMovePresetKey(row.Preset, key));
        StatusText = $"「{row.Name}」の番号を {key} にしました";
        await ReloadPresetsAsync();
    }

    /// <summary>整理の画面: プリセットを外す。計画に積んでいた作品は計画から外れて受信箱に戻る（フォルダーは消さない）。</summary>
    [RelayCommand]
    private async Task DeleteMovePresetAsync(MovePresetRow? row)
    {
        if (row is null)
            return;
        if (row.PlannedCount > 0 && !_dialogs.Confirm($"プリセット {row.Key}「{row.Name}」を外す",
                $"このプリセットで計画に積んだ {row.PlannedCount:N0} 件は、計画から外れて受信箱に戻ります。フォルダーとファイルはそのままです。",
                [], "外す"))
            return;
        await Task.Run(() => _library.DeleteMovePreset(row.Preset));
        StatusText = $"プリセット {row.Key}「{row.Name}」を外しました（フォルダーはそのままです）";
        await ReloadAsync();
        await ReloadPresetsAsync();
    }

    /// <summary>
    /// 移動の計画に積む（受信箱の 1〜9、右クリックの「移動先を指定」、受信箱の帯のボタン）。parameter はキーの番号かプリセットの行。
    /// 対象は選択中の作品（複数選択ならすべて）。保管フォルダーの作品とゲームは積まない。積んだ作品は受信箱から外れ、次の作品が選ばれる。
    /// </summary>
    [RelayCommand]
    private async Task PlanMoveAsync(object? parameter)
    {
        var preset = parameter switch
        {
            MovePresetRow row => row.Preset,
            int key => _presets.FirstOrDefault(p => p.Key == key),
            string text when int.TryParse(text, out var key) => _presets.FirstOrDefault(p => p.Key == key),
            _ => null,
        };
        if (preset is null)
        {
            StatusText = parameter is int number
                ? $"移動先プリセット {number} はありません。フォルダー画面でフォルダーを右クリックし、「移動先プリセットにする」を選んでください"
                : "移動先プリセットがありません";
            return;
        }
        var targets = TargetsOf(null);
        if (targets.Count == 0)
            return;
        var blocked = await Task.Run(() => targets.Select(t => _library.MoveBlockReason(t.Work)).ToList());
        var allowed = targets.Where((_, i) => blocked[i] is null).ToList();
        if (allowed.Count == 0)
        {
            StatusText = blocked.First(b => b is not null)!;
            return;
        }
        var next = FirstIndexOf(allowed.Select(t => t.Work.Id).ToHashSet());
        var works = allowed.Select(t => t.Work).ToList();
        await Task.Run(() => _library.SetPlannedMove(works, preset));
        var skipped = targets.Count - allowed.Count;
        StatusText = (allowed.Count > 1 ? $"{allowed.Count:N0} 件" : $"「{allowed[0].Title}」") + $"を「{preset.Key} {preset.Name}」へ移す計画に積みました（整理の画面でプレビュー。ファイルはまだ動きません）"
            + (skipped > 0 ? $"。{skipped:N0} 件は積めません（保管フォルダーの作品・ゲーム）" : "");
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
        SelectNextInInbox(next);
        BuildPresetRows();
    }

    /// <summary>計画から外す（整理の画面の行、または作品の右クリック）。受信箱のフォルダーの作品は受信箱に戻る。</summary>
    [RelayCommand]
    private async Task RemoveFromPlanAsync(object? parameter)
    {
        var works = parameter switch
        {
            PlanRow row => [row.Work],
            WorkRow row => TargetsOf(row).Where(t => t.Work.PlannedPresetId is not null).Select(t => t.Work).ToList(),
            _ => TargetsOf(null).Where(t => t.Work.PlannedPresetId is not null).Select(t => t.Work).ToList(),
        };
        if (works.Count == 0)
            return;
        await Task.Run(() => _library.SetPlannedMove(works, null));
        StatusText = works.Count > 1 ? $"{works.Count:N0} 件を計画から外しました" : $"「{works[0].Title}」を計画から外しました";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
        BuildPresetRows();
        if (IsPlanPage)
            await RefreshPlanAsync();
    }

    /// <summary>整理の画面「計画をすべて外す」。</summary>
    [RelayCommand]
    private async Task ClearPlanAsync()
    {
        var works = _allWorks.Where(w => w.PlannedPresetId is not null).ToList();
        if (works.Count == 0 || !_dialogs.Confirm("計画をすべて外す", $"計画に積んだ {works.Count:N0} 件をすべて外します。ファイルはそのままです。", [], "すべて外す"))
            return;
        await Task.Run(() => _library.SetPlannedMove(works, null));
        StatusText = $"{works.Count:N0} 件を計画から外しました";
        await RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
        BuildPresetRows();
        await RefreshPlanAsync();
    }

    private async Task ReloadPresetsAsync()
    {
        _presets = await Task.Run(_library.GetMovePresets);
        BuildPresetRows();
        if (IsPlanPage)
            await RefreshPlanAsync();
    }

    /// <summary>整理の画面: 計画の移動先を作って検査する（ファイルの有無を見るので裏で行う）。</summary>
    private async Task RefreshPlanAsync()
    {
        var (planned, presets, roots) = PlanInputs();
        ShowPlan(planned, await Task.Run(() => _library.PreviewPlan(planned, presets, roots)));
        await ReloadTagRulesAsync();
    }

    /// <summary>同期で計画を作る（画面書き出し用）。</summary>
    public void LoadPlan()
    {
        var (planned, presets, roots) = PlanInputs();
        ShowPlan(planned, _library.PreviewPlan(planned, presets, roots));
        _tagRules = _library.GetTagMoveRules();
        BuildTagRuleRows();
        LoadInterrupted();
    }

    private (IReadOnlyList<WorkSummary>, IReadOnlyList<MovePreset>, IReadOnlyList<RootStatus>) PlanInputs()
    {
        var keys = _presets.ToDictionary(p => p.Id, p => p.Key);
        var planned = _allWorks.Where(w => w.PlannedPresetId is not null)
            .OrderBy(w => keys.GetValueOrDefault(w.PlannedPresetId!, int.MaxValue))
            .ThenBy(w => w.Title, Core.Model.NaturalStringComparer.Instance)
            .ToList();
        return (planned, _presets, _roots);
    }

    private void ShowPlan(IReadOnlyList<WorkSummary> planned, IReadOnlyList<MovePreview> previews)
    {
        PlanRows = planned.Select((w, i) => new PlanRow(w,
            _roots.FirstOrDefault(r => r.Root.Id == w.RootId)?.Root.DisplayName ?? "?",
            _presets.FirstOrDefault(p => p.Id == w.PlannedPresetId), previews[i], DisplayTarget(w, previews[i]))).ToList();
        var ok = PlanRows.Count(r => r.IsValid);
        PlanSummary = PlanRows.Count == 0
            ? ""
            : $"{PlanRows.Count:N0} 件・{WorkRow.FormatSize(planned.Sum(w => w.SizeBytes))}（移動できる {ok:N0} 件・問題あり {PlanRows.Count - ok:N0} 件）";
    }

    /// <summary>移動先のフルパスを「プリセットのルート名＼相対パス」にする（プリセットのフォルダーの外なら null）。</summary>
    private string? DisplayTarget(WorkSummary work, MovePreview preview)
    {
        if (preview.To is not { } to || _presets.FirstOrDefault(p => p.Id == work.PlannedPresetId) is not { } preset
            || LibraryService.PresetFolderOf(preset, _roots) is not { } folder)
            return null;
        var relative = Path.GetRelativePath(folder, to);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? null
            : PresetFolderText(preset) + "\\" + relative;
    }

    /// <summary>移動先のフォルダーをエクスプローラーで開く（整理の画面のプリセットの行）。</summary>
    [RelayCommand]
    private void OpenPresetFolder(MovePresetRow? row)
    {
        if (row is null)
            return;
        if (LibraryService.PresetFolderOf(row.Preset, _roots) is not { } path || !Directory.Exists(path))
        {
            StatusText = $"「{row.Name}」のフォルダーが見つかりません（ドライブが接続されていないか、フォルダーがありません）";
            return;
        }
        StatusText = _opener.Open(path) == OpenResult.Opened ? $"「{row.Name}」のフォルダーを開きました" : $"「{row.Name}」のフォルダーを開けませんでした";
    }
}
