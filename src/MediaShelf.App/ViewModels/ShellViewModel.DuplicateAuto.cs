using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 重複の画面の「自動で選ぶ」と、決まっていない組の絞り込み（2026-11-20 ユーザー希望「重複画面が操作しづらい」「日時が一番古いのを残すボタンを付けるとか、
/// フォルダごとに決定するとか」。重複画面の操作改善の仕様書の段階②）。何千組あっても数回の操作で「どれを残すか」を決め、手で決めるのは規則で決まらない組だけにする。
/// 自動で行うのは選ぶところまでで、ごみ箱へ移すのは今どおり確認画面のあと。
/// </summary>
public partial class ShellViewModel
{
    public static readonly IReadOnlyList<string> DuplicateDecisionFilters = ["すべて", "決まっていない", "決まった", DuplicateIgnoredFilter];

    /// <summary>決まっていない・決まった組だけを出す（種類の絞り込みと両方かける）。</summary>
    [ObservableProperty]
    public partial string DuplicateDecisionFilter { get; set; } = "すべて";

    partial void OnDuplicateDecisionFilterChanged(string value)
    {
        if (value == DuplicateIgnoredFilter && _duplicatePairKey is not null)
            _duplicatePairKey = null; // 無視した組はフォルダーの組で絞らない（2026-11-21）
        _duplicatePage = 0;
        ShowDuplicates();
    }

    /// <summary>操作の帯の「すべて N」「決まっていない N」「決まった N」（今の左のツリーの絞り込み（種類・フォルダーの組）の中の数）。</summary>
    public IReadOnlyList<DuplicateKindOption> DuplicateDecisionOptions
    {
        get
        {
            var rows = DuplicateFilteredRows().ToList();
            var decided = rows.Count(g => g.IsDecided);
            List<DuplicateKindOption> options =
            [
                new("すべて", DuplicateDecisionFilter == "すべて", rows.Count),
                new("決まっていない", DuplicateDecisionFilter == "決まっていない", rows.Count - decided),
                new("決まった", DuplicateDecisionFilter == "決まった", decided),
            ];
            // 2026-11-21: 無視した組（種類の絞り込みの中の数。1 組もなければ出さない）
            var ignored = DuplicateIgnoredKindRows().Count();
            if (ignored > 0 || DuplicateDecisionFilter == DuplicateIgnoredFilter)
                options.Add(new(DuplicateIgnoredFilter, DuplicateDecisionFilter == DuplicateIgnoredFilter, ignored));
            return options;
        }
    }

    /// <summary>絞り込みを選ぶ。同じものを選び直したときも、決めた組・決まらなくなった組を出し直す。</summary>
    [RelayCommand]
    private void SetDuplicateDecisionFilter(string? filter)
    {
        if (filter is null || !DuplicateDecisionFilters.Contains(filter))
            return;
        if (filter == DuplicateDecisionFilter)
            ShowDuplicates([.. _duplicateShown.Skip(_duplicatePage * DuplicatePageSize)]); // 今のページの組のうち、まだ合う最初の組から
        else
            DuplicateDecisionFilter = filter;
    }

    // ---- 規則（有効・無効は設定に覚える。保管はいつも有効） ----

    /// <summary>規則 2: 残す側のフォルダーの中のファイルを残す（2026-11-20 重複画面の段階③）。外しても、残す側のファイルは自動では選ばない。</summary>
    [ObservableProperty]
    public partial bool DuplicateRuleKeepSide { get; set; } = true;

    /// <summary>規則 3: ライブラリの中のファイルを残す（整理対象 → 新着の整理 → ライブラリの外。この順番は 2026-11-20 利用者が決めた）。</summary>
    [ObservableProperty]
    public partial bool DuplicateRuleLibrary { get; set; } = true;

    /// <summary>規則 4: 名前にコピーの印がないものを残す。</summary>
    [ObservableProperty]
    public partial bool DuplicateRuleCopyName { get; set; } = true;

    /// <summary>規則 5: 日時が一番古いものを残す（更新日時 → 作成日時）。</summary>
    [ObservableProperty]
    public partial bool DuplicateRuleDate { get; set; } = true;

    partial void OnDuplicateRuleKeepSideChanged(bool value) => SaveSettings();

    partial void OnDuplicateRuleLibraryChanged(bool value) => SaveSettings();

    partial void OnDuplicateRuleCopyNameChanged(bool value) => SaveSettings();

    partial void OnDuplicateRuleDateChanged(bool value) => SaveSettings();

    private DuplicateRuleSet DuplicateRulesNow =>
        new(KeepSide: DuplicateRuleKeepSide, Library: DuplicateRuleLibrary, CopyName: DuplicateRuleCopyName, Date: DuplicateRuleDate);

    /// <summary>設定ファイルに書く外した規則の名前（全部有効なら null）。</summary>
    private List<string>? DuplicateRulesOff()
    {
        List<string> off = [];
        if (!DuplicateRuleKeepSide)
            off.Add("keep-side");
        if (!DuplicateRuleLibrary)
            off.Add("library");
        if (!DuplicateRuleCopyName)
            off.Add("copy-name");
        if (!DuplicateRuleDate)
            off.Add("date");
        return off.Count > 0 ? off : null;
    }

    private void LoadDuplicateRules(IReadOnlyCollection<string>? off)
    {
        DuplicateRuleKeepSide = off?.Contains("keep-side") != true;
        DuplicateRuleLibrary = off?.Contains("library") != true;
        DuplicateRuleCopyName = off?.Contains("copy-name") != true;
        DuplicateRuleDate = off?.Contains("date") != true;
    }

    /// <summary>
    /// 自動で選んでいる間・まとめて選んでいる間（作品とのつながりを読む間。2026-11-20 段階③からフォルダーでまとめて選ぶ操作も）は、
    /// 行の選び・探し直し・フォルダーの変更をさせない。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeDuplicateFolders), nameof(CanFindDuplicates), nameof(CanSelectDuplicates))]
    public partial bool IsAutoSelectingDuplicates { get; private set; }

    /// <summary>
    /// 「この順で選ぶ」: 今の絞り込み（種類・決まっていない／決まった）に入っている全部のページの組へ、規則をまとめて当てる。手で選んだ組は飛ばし、
    /// 前に自動で選んだ組は選び直す。候補から外れたファイルを選び（決まっていない組でも、外れたものは選ぶ。保管・残す側は選ばない）、そのあと
    /// 安全の確かめ（作品ごと消えて手で付けた情報が消えるもの・作品の一部だけが外れるもの）を通す。作品とのつながりは画面のスレッドの外で DB から 1 回で読む。
    /// 終わったら状態の行に「412 組で決まりました・88 組は決まっていません（同じ日時 60・作品の一部 20・手で付けた情報 8）」のように出す。
    /// </summary>
    [RelayCommand]
    public async Task AutoSelectDuplicatesAsync()
    {
        if (!CanSelectDuplicates)
            return;
        // ごみ箱へ移している組・無視した組は変えない（2026-11-21）。似ている画像の組は中身が違うので規則では選ばない（2026-11-24）
        var shown = _duplicateShown.Where(g => !IsUntouchable(g) && !g.IsSimilar).ToList();
        var targets = shown.Where(g => g.Decision != DuplicateDecision.Manual).ToList();
        var manual = shown.Count - targets.Count;
        if (targets.Count == 0)
        {
            StatusText = shown.Count == 0 ? "自動で選ぶ組がありません" : $"手で決めた {manual:N0} 組はそのままにしました（自動で選ぶ組はありません）";
            return;
        }
        var rules = DuplicateRulesNow;
        var keepSide = _duplicateRows.SelectMany(g => g.Files).Where(f => f.IsKeepSide).Select(f => f.File).ToHashSet();
        var choices = targets.Select(g => (Group: g, Choice: DuplicateRules.Decide([.. g.Files.Select(f => f.File)], rules, keepSide.Contains))).ToList();
        var picks = choices
            .SelectMany(c => c.Group.Files
                .Where(f => !f.IsKept && !f.IsKeepSide && !c.Choice.Keep.Contains(f.File))
                .Select(f => (f.File, Group: (IReadOnlyList<DuplicateFile>)[.. c.Group.Files.Select(x => x.File)])))
            .ToList();
        var targetSet = targets.ToHashSet();
        var otherSelected = _duplicateRows.Where(g => !targetSet.Contains(g)).SelectMany(g => g.Files).Where(f => f.IsChecked).Select(f => f.File.FullPath).ToList();

        // 作品が作品ごと消えるかを確かめられないときは選ばない（状態の行に出る）
        if (await CheckDuplicatePicksAsync(picks, otherSelected) is not { } rejected)
            return;

        var selected = 0;
        foreach (var (group, choice) in choices)
        {
            string? unsafeReason = null;
            var keepSideLeft = false;
            foreach (var file in group.Files)
            {
                var wanted = !file.IsKept && !choice.Keep.Contains(file.File);
                var pick = wanted && !file.IsKeepSide; // 残す側のファイルは、まとめては選ばない（規則 2 を外していても）
                keepSideLeft |= wanted && file.IsKeepSide;
                if (pick && rejected.TryGetValue(file.File.FullPath, out var reason))
                {
                    // 手で付けた情報が消えるほうを先に知らせる
                    unsafeReason = unsafeReason == DuplicateRules.ManualInfoReason ? unsafeReason : reason;
                    pick = false;
                }
                if (pick && !file.IsChecked)
                    selected++;
                file.SetChecked(pick);
            }
            // 安全の確かめで選びを外した組（残す側で選ばなかった組も）は、ふつうは決まっていない組になり、その訳を出す。残す候補が保管のファイルだけで、
            // 外したファイルが 1 件なら選べるものが残らないので決まった組のまま（理由は規則と確かめの両方。「保管・作品の一部」）
            var skipped = unsafeReason ?? (keepSideLeft ? DuplicateRules.KeepSideReason : null);
            group.SetDecision(DuplicateDecision.Auto, DecisionReason(group.IsDecidedBySelection, choice.Reason, skipped));
            group.MoveKeptFirst();
        }
        // まとめて決めたので、「決まっていない」で絞っているときは決まった組をすぐ外す（1 組ずつ決めたときと違い、押し間違えるおそれがない）
        _duplicatePage = 0;
        ShowDuplicates();
        StatusText = AutoSelectSummary(choices.Select(c => c.Group).ToList(), selected, manual, shown.Count > DuplicatePageSize);
    }

    /// <summary>状態の行: 決まった組と決まっていない組の数（決まっていない訳ごと）・選んだ件数・飛ばした手の組。</summary>
    private static string AutoSelectSummary(IReadOnlyList<DuplicateGroupRow> groups, int selected, int manual, bool manyPages)
    {
        var undecided = groups.Where(g => !g.IsDecided).ToList();
        var text = $"{groups.Count - undecided.Count:N0} 組で決まりました";
        if (undecided.Count > 0)
        {
            var reasons = undecided.GroupBy(g => g.Reason ?? "").OrderByDescending(r => r.Count()).Select(r => $"{r.Key} {r.Count():N0}");
            text += $"・{undecided.Count:N0} 組は決まっていません（{string.Join("・", reasons)}）";
        }
        text += manyPages ? $"。ほかのページを含めて {selected:N0} 件を選びました" : $"。{selected:N0} 件を選びました";
        if (manual > 0)
            text += $"（手で決めた {manual:N0} 組はそのまま）";
        return text;
    }
}
