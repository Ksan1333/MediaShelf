using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 重複の画面でフォルダーごとに決める（2026-11-20 ユーザー希望「フォルダごとに決定するとか」。重複画面の操作改善の仕様書の段階③）。
/// 残す側のフォルダー（探すフォルダーのチップの切り替え）、フォルダーの組（左のツリーと、帯の「『A』を残す」）、右クリックの「このフォルダーを残す」と、
/// まとめて選ぶ操作に共通の安全の確かめ。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>左のツリーに出すフォルダーの組み合わせの数（大きい順）。残りは「ほか N 組み合わせ」として数だけ出す。</summary>
    public const int MaxDuplicatePairs = 30;

    /// <summary>フォルダーの組でまとめて決めた組の理由。</summary>
    public const string DuplicatePairReason = "フォルダーの組";

    /// <summary>フォルダーの組で選んだが、3 つ目のフォルダーにもあって決まっていない組の訳。</summary>
    public const string DuplicatePairElsewhereReason = "ほかのフォルダーにもある";

    /// <summary>右クリックの「このフォルダーを残す」で決めた組の理由。</summary>
    public const string DuplicateKeepFolderReason = "フォルダーを残す";

    // ---- 残す側のフォルダー ----

    /// <summary>残す側にした探すフォルダー（チップ）。設定に覚える（DuplicateKeepFolders）。</summary>
    private readonly List<string> _duplicateKeepFolders = [];

    private bool IsDuplicateKeepFolder(string folder) => _duplicateKeepFolders.Contains(folder, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ファイルが残す側のフォルダーの中か。探すときは重なったフォルダーの内側を外してたどるが、残す側はそれとは別にパスで見る
    /// （「E:\Lib を探し、中の E:\Lib\作者^A だけ残す側」もできる）。
    /// </summary>
    private bool IsInDuplicateKeepFolder(string path) => _duplicateKeepFolders.Count > 0 && LibraryService.IsInsideAny(path, _duplicateKeepFolders);

    /// <summary>設定から読む（探すフォルダーにないものは捨てる。チップを外したら残す側の印も消す決まり）。</summary>
    private void LoadDuplicateKeepFolders(IEnumerable<string>? folders)
    {
        _duplicateKeepFolders.Clear();
        _duplicateKeepFolders.AddRange((folders ?? []).Where(f => _duplicateFolders.Contains(f, StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// チップの左の切り替え「残す側」（2026-11-20 段階③）。残す側にしたときは、その中で選んでいたファイルの選択を全部外し、外した件数を状態の行に出す
    /// （ほかの選びは変えない。外した組は未定に戻し、もう一度「自動で選ぶ」を押したときに効く）。切り替えても探し直さない。
    /// </summary>
    [RelayCommand]
    private void ToggleDuplicateKeepFolder(string? path)
    {
        if (path is null || !CanChangeDuplicateFolders || !_duplicateFolders.Contains(path, StringComparer.OrdinalIgnoreCase))
            return;
        var name = DuplicateFolderPairs.NameOf(DuplicateFolderDisplay?.Invoke(path) ?? path);
        if (_duplicateKeepFolders.RemoveAll(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) > 0)
            StatusText = $"「{name}」を残す側から外しました";
        else
        {
            _duplicateKeepFolders.Add(path);
            var cleared = 0;
            foreach (var group in _duplicateRows)
            {
                var inside = group.Files.Where(f => f.IsChecked && LibraryService.IsInsideAny(f.File.FullPath, [path])).ToList();
                if (inside.Count == 0)
                    continue;
                foreach (var file in inside)
                    file.SetChecked(false);
                cleared += inside.Count;
                group.SetDecision(DuplicateDecision.Open);
            }
            StatusText = cleared > 0 ? $"「{name}」を残す側にしました（この中で選んでいた {cleared:N0} 件の選択を外しました）" : $"「{name}」を残す側にしました";
        }
        foreach (var file in _duplicateRows.SelectMany(g => g.Files))
            file.SetKeepSide(IsInDuplicateKeepFolder(file.File.FullPath));
        OnPropertyChanged(nameof(DuplicateFolders));
        RaiseDuplicateSelection();
        SaveSettings();
    }

    // ---- フォルダーの組 ----

    private DuplicateFolderPairIndex? _duplicatePairIndex;
    private Dictionary<DuplicateGroupRow, IReadOnlySet<string>> _duplicatePairKeys = [];
    private int _duplicatePairsVersion;

    /// <summary>左のツリーで選んだフォルダーの組（「pair:」で始まる鍵。種類で絞っているときは null）。</summary>
    private string? _duplicatePairKey;

    /// <summary>今の組をフォルダーの組み合わせに分けたもの（組が変わるまで使い回す）。</summary>
    private DuplicateFolderPairIndex DuplicatePairIndex
    {
        get
        {
            if (_duplicatePairIndex is null)
            {
                var rows = _duplicateRows.ToList();
                var index = DuplicateFolderPairs.Of(
                    [.. rows.Select(g => ((IReadOnlyList<string>)[.. g.Files.Select(f => f.File.FullPath)], g.Set.Size))], _duplicateFolders);
                _duplicatePairKeys = rows.Zip(index.KeysOf).ToDictionary(p => p.First, p => p.Second);
                _duplicatePairIndex = index;
            }
            return _duplicatePairIndex;
        }
    }

    /// <summary>組が変わった（ごみ箱へ移した）: 数え直す。選んでいた組み合わせがなくなったら絞り込みを外す。</summary>
    private void InvalidateDuplicatePairs()
    {
        _duplicatePairIndex = null;
        _duplicatePairsVersion++;
        if (_duplicatePairKey is { } key && key != DuplicateFolderPairs.AllKey
            && (key == DuplicateFolderPairs.SameFolderKey ? DuplicatePairIndex.SameFolderGroups == 0 : DuplicatePairIndex.Pairs.All(p => p.Key != key)))
            _duplicatePairKey = null;
    }

    /// <summary>探し直した・フォルダーを変えた: 数え直し、組み合わせの絞り込みも外す。</summary>
    private void ResetDuplicatePairs()
    {
        _duplicatePairKey = null;
        InvalidateDuplicatePairs();
    }

    private bool MatchesDuplicatePair(DuplicateGroupRow group)
    {
        if (_duplicatePairKey is null or DuplicateFolderPairs.AllKey)
            return true;
        _ = DuplicatePairIndex; // 組の鍵を作る
        return _duplicatePairKeys.TryGetValue(group, out var keys) && keys.Contains(_duplicatePairKey);
    }

    /// <summary>今選んでいる組み合わせ（種類・「フォルダーの組」全体・「同じフォルダーの中」で絞っているときは null）。</summary>
    public DuplicateFolderPair? SelectedDuplicatePair =>
        _duplicatePairKey is { } key ? DuplicatePairIndex.Pairs.FirstOrDefault(p => p.Key == key) : null;

    /// <summary>
    /// 左のツリーでフォルダーの組を選んだ。その組み合わせの両方にファイルがある組だけに絞る。ツリーで選べるのは 1 つだけなので、種類の絞り込みは
    /// 「すべて」に戻す。「ほか N 組み合わせ」は数を知らせるだけ。
    /// </summary>
    public void SetDuplicatePair(string key)
    {
        if (key == DuplicateFolderPairs.MoreKey)
        {
            StatusText = $"大きい順に {MaxDuplicatePairs} の組み合わせだけを出しています。ほかの組は「すべての種類」で見られます";
            RaiseDuplicateTree(); // 選んだ印を今の絞り込みに戻す
            return;
        }
        if (key == _duplicatePairKey && DuplicateKind == "すべて")
            return; // 選んだままの行（ツリーの印を付け直したときなど）
        if (DuplicateDecisionFilter == DuplicateIgnoredFilter)
            DuplicateDecisionFilter = "すべて"; // 無視した組はフォルダーの組で絞らない（2026-11-21）
        _duplicatePairKey = key;
        _duplicatePage = 0;
        if (DuplicateKind != "すべて")
            DuplicateKind = "すべて"; // 変わると出し直す
        else
            ShowDuplicates();
    }

    /// <summary>上の帯（「重複 › …」）の 2 つ目: 左のツリーで選んだもの（種類か、フォルダーの組）。</summary>
    public string DuplicateCrumbText => _duplicatePairKey switch
    {
        null => DuplicateKind,
        DuplicateFolderPairs.AllKey => "フォルダーの組",
        DuplicateFolderPairs.SameFolderKey => "同じフォルダーの中",
        _ => SelectedDuplicatePair is { } pair ? DuplicatePairHeader(pair) : "フォルダーの組",
    };

    /// <summary>帯の 2 行目（組み合わせで絞っている間だけ）。</summary>
    public bool HasDuplicatePairSides => SelectedDuplicatePair is not null;

    public string DuplicatePairText => SelectedDuplicatePair is { } pair
        ? $"フォルダーの組: {DuplicateFolderText(pair.A)} ⇔ {DuplicateFolderText(pair.B)}（{pair.Groups:N0} 組）。残すほうを押すと、もう片方の側のファイルを選びます（3 つ目のフォルダーのファイルは変えません）"
        : "";

    public string DuplicatePairKeepAText => SelectedDuplicatePair is { } pair ? $"『{DuplicateFolderPairs.NameOf(pair.A)}』を残す" : "";

    public string DuplicatePairKeepBText => SelectedDuplicatePair is { } pair ? $"『{DuplicateFolderPairs.NameOf(pair.B)}』を残す" : "";

    /// <summary>左のツリーの組み合わせの行の文字（末尾のフォルダー名。同じ名前なら探したフォルダーから見た表記）。</summary>
    private string DuplicatePairHeader(DuplicateFolderPair pair)
    {
        var (a, b) = (DuplicateFolderPairs.NameOf(pair.A), DuplicateFolderPairs.NameOf(pair.B));
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            ? $"{DuplicateFolderText(pair.A)} ⇔ {DuplicateFolderText(pair.B)}"
            : $"{a} ⇔ {b}";
    }

    private string DuplicatePairToolTip(DuplicateFolderPair pair) =>
        $"{DuplicateFolderDisplay?.Invoke(pair.A) ?? pair.A}\n⇔ {DuplicateFolderDisplay?.Invoke(pair.B) ?? pair.B}\n"
        + $"{pair.Groups:N0} 組・{MoveExecutor.FormatBytes(pair.Size)}（片方を残すと空く大きさ）";

    /// <summary>
    /// フォルダーを、探したフォルダーの名前から見た表記にする（行の場所の列と同じ作り。「スマホ\100ANDRO」）。探すときは重なったフォルダーの内側を外して
    /// 外側からたどるので、外側（短いほう）の探したフォルダーから見る。
    /// </summary>
    private string DuplicateFolderText(string folder)
    {
        var root = _duplicateFolders.Where(f => LibraryService.IsInsideAny(folder, [f])).OrderBy(f => f.Length).FirstOrDefault();
        if (root is null)
            return DuplicateFolderDisplay?.Invoke(folder) ?? folder;
        var name = DuplicateFolderPairs.NameOf(root);
        var relative = Path.GetRelativePath(root, folder);
        return relative == "." ? name : name + Path.DirectorySeparatorChar + relative;
    }

    /// <summary>
    /// 帯の「『A』を残す」「『B』を残す」（2026-11-20 段階③）: 絞った組（全部のページ）のそれぞれで、残す側の下に選ばれていないファイルが 1 件以上あれば、
    /// もう片方の側のファイルを選ぶ。どちらの側でもないファイル（3 つ目のフォルダー）は変えない。保管・残す側のファイルは選ばず、安全の確かめを通す。
    /// 決めた組は手で決めた組にし、理由は「フォルダーの組」（自動で選ぶで上書きしない）。「この組は全部残す」にした組は変えない。
    /// </summary>
    [RelayCommand]
    private async Task KeepDuplicatePairSideAsync(string? side)
    {
        if (SelectedDuplicatePair is not { } pair || side is not ("A" or "B") || !CanSelectDuplicates)
            return;
        var keep = side == "A" ? 0 : 1;
        var picks = new List<(DuplicateGroupRow Group, IReadOnlyList<DuplicateFileRow> Files)>();
        var keptAll = 0;
        foreach (var group in _duplicateShown.Where(g => !IsUntouchable(g))) // ごみ箱へ移している組は変えない（2026-11-21）
        {
            if (group.KeepAll)
            {
                keptAll++;
                continue;
            }
            var sides = group.Files.ToDictionary(f => f, f => DuplicateFolderPairs.SideOf(f.File.FullPath, pair));
            if (!group.Files.Any(f => sides[f] == keep && !f.IsChecked))
                continue;
            if (group.Files.Where(f => sides[f] == 1 - keep && !f.IsChecked && !f.IsKept && !f.IsKeepSide).ToList() is { Count: > 0 } adding)
                picks.Add((group, adding));
        }
        if (await SelectDuplicatesInBulkAsync(picks, DuplicatePairReason, DuplicatePairElsewhereReason) is not { } result)
            return;
        // 帯のボタンでまとめて決めたので、「決まっていない」で絞っているときは決まった組をすぐ外す（自動で選ぶと同じ。行の上の操作ではないので
        // 一覧が詰まっても押し間違えるおそれがない。右クリックの操作は今どおり薄く出すだけ）
        _duplicatePage = 0;
        ShowDuplicates();
        StatusText = $"『{DuplicateFolderPairs.NameOf(keep == 0 ? pair.B : pair.A)}』の {result.Selected:N0} 件を選びました" + Notes(result.RejectedNote, KeptAllNote(keptAll));
    }

    /// <summary>
    /// 右クリック「このフォルダーを残す（ほかの場所を選ぶ）」（2026-11-20 段階③。今の「消す側」だけの向きを補う）: このフォルダーに選ばれていないファイルが
    /// ある全部の組で、ほかのフォルダーのファイルを選ぶ。保管・残す側のファイルは選ばず、安全の確かめを通す。「この組は全部残す」にした組は変えない。
    /// </summary>
    [RelayCommand]
    private async Task KeepDuplicateFolderAsync(DuplicateFileRow? row)
    {
        if (row is null || !CanSelectDuplicates)
            return;
        var picks = new List<(DuplicateGroupRow Group, IReadOnlyList<DuplicateFileRow> Files)>();
        var keptAll = 0;
        foreach (var group in _duplicateRows.Where(g => !g.IsBusy))
        {
            if (!group.Files.Any(f => f.FolderKey == row.FolderKey && !f.IsChecked))
                continue;
            if (group.KeepAll)
            {
                keptAll++;
                continue;
            }
            if (group.Files.Where(f => f.FolderKey != row.FolderKey && !f.IsChecked && !f.IsKept && !f.IsKeepSide).ToList() is { Count: > 0 } adding)
                picks.Add((group, adding));
        }
        if (await SelectDuplicatesInBulkAsync(picks, DuplicateKeepFolderReason) is not { } result)
            return;
        StatusText = $"「{row.FolderText}」を残し、ほかの場所の {result.Selected:N0} 件を選びました" + Notes(result.RejectedNote, KeptAllNote(keptAll));
    }

    // ---- まとめて選ぶ操作に共通 ----

    /// <summary>
    /// まとめて選ぶ（フォルダーの組・このフォルダーを残す・このフォルダーの重複をすべて選ぶ）。picks は組ごとの選ぶファイル（選んでいない・保管でも残す側でもないもの）。
    /// 安全の確かめで外したものは選ばない。選んだ組と外した組は手で決めた組にする（自動で選ぶで上書きしない）。decidedReason は決まった組の理由（null なら「手で決めた」）、
    /// undecidedReason はまだ決まっていない組の訳（null なら「手で選んだ（まだ決まっていない）」。安全の確かめで外したときはその訳）。
    /// 作品とのつながりを読めなかったときは何も選ばず null（状態の行に出す）。
    /// </summary>
    private async Task<(int Selected, string? RejectedNote)?> SelectDuplicatesInBulkAsync(
        IReadOnlyList<(DuplicateGroupRow Group, IReadOnlyList<DuplicateFileRow> Files)> picks, string? decidedReason, string? undecidedReason = null)
    {
        var picked = picks.SelectMany(p => p.Files).ToHashSet();
        var otherSelected = _duplicateRows.SelectMany(g => g.Files).Where(f => f.IsChecked && !picked.Contains(f)).Select(f => f.File.FullPath).ToList();
        var checks = new List<(DuplicateFile File, IReadOnlyList<DuplicateFile> Group)>();
        foreach (var (group, files) in picks)
        {
            IReadOnlyList<DuplicateFile> groupFiles = [.. group.Files.Select(f => f.File)];
            checks.AddRange(files.Select(f => (f.File, groupFiles)));
        }
        if (await CheckDuplicatePicksAsync(checks, otherSelected) is not { } rejected)
            return null;
        var selected = 0;
        foreach (var (group, files) in picks)
        {
            string? safety = null;
            var changed = false;
            foreach (var file in files)
            {
                if (rejected.TryGetValue(file.File.FullPath, out var why))
                {
                    safety = safety == DuplicateRules.ManualInfoReason ? safety : why; // 手で付けた情報が消えるほうを先に知らせる
                    continue;
                }
                file.SetChecked(true);
                selected++;
                changed = true;
            }
            if (changed || safety is not null)
            {
                var decided = group.IsDecidedBySelection;
                group.SetDecision(DuplicateDecision.Manual, DecisionReason(decided, decided ? decidedReason : undecidedReason, safety));
            }
        }
        RaiseDuplicateSelection();
        return (selected, RejectedNote(rejected.Values));
    }

    /// <summary>
    /// まとめて選ぶ操作の安全の確かめ（DuplicateRules.Unsafe）。作品とのつながりを画面のスレッドの外で DB からまとめて 1 回で読む。otherSelected は今回の操作で
    /// 変えない選んだファイル（作品ごと消えるかの数に入れる）。読めなかったら null を返して状態の行に出す（そのときは何も選ばない）。
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>?> CheckDuplicatePicksAsync(
        IReadOnlyList<(DuplicateFile File, IReadOnlyList<DuplicateFile> Group)> picks, IReadOnlyList<string> otherSelected)
    {
        if (picks.Count == 0)
            return new Dictionary<string, string>();
        IsAutoSelectingDuplicates = true;
        try
        {
            var paths = picks.SelectMany(p => p.Group).Select(f => f.FullPath).Concat(otherSelected).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var links = await Task.Run(() => _library.ReadDuplicateWorkLinks(paths));
            return DuplicateRules.Unsafe(picks, otherSelected, links);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            StatusText = $"作品とのつながりを読めなかったので、選んでいません: {ex.Message}";
            return null;
        }
        finally
        {
            IsAutoSelectingDuplicates = false;
        }
    }

    /// <summary>
    /// 決めた組の理由。安全の確かめで外したものがあれば、組が決まったなら規則と確かめの両方（「保管・作品の一部」）、決まっていなければ確かめの訳。
    /// </summary>
    private static string? DecisionReason(bool decided, string? ruleReason, string? safetyReason) =>
        safetyReason is null ? ruleReason
        : decided && ruleReason is not null ? $"{ruleReason}・{safetyReason}"
        : safetyReason;

    /// <summary>「作品の一部のため 4 件・手で付けた情報のため 1 件は選んでいません」（なければ null）。</summary>
    private static string? RejectedNote(IEnumerable<string> reasons)
    {
        var parts = reasons.GroupBy(r => r).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}のため {g.Count():N0} 件").ToList();
        return parts.Count == 0 ? null : string.Join("・", parts) + "は選んでいません";
    }

    /// <summary>「「全部残す」にした 2 組はそのまま」（なければ null）。</summary>
    private static string? KeptAllNote(int groups) => groups > 0 ? $"「全部残す」にした {groups:N0} 組はそのまま" : null;

    /// <summary>状態の行のうしろに付ける「（…）」（空のものは除く）。</summary>
    private static string Notes(params string?[] notes) =>
        notes.Where(n => !string.IsNullOrEmpty(n)).ToList() is { Count: > 0 } list ? $"（{string.Join("・", list)}）" : "";
}
