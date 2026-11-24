using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>フォルダーの組・フォルダーで絞っている間の、帯のボタン 1 つ（2026-11-21）。Parameter は押したときに渡すもの。</summary>
public sealed record DuplicatePairAction(string Text, string ToolTip, string Parameter);

/// <summary>
/// 重複の画面でフォルダーごとに決める（2026-11-20 ユーザー希望「フォルダごとに決定するとか」。重複画面の操作改善の仕様書の段階③）。
/// 残す側のフォルダー（探すフォルダーのチップの切り替え）、フォルダーの組（左のツリーと、帯の「『A』を残す」）、いくつもの組み合わせに出てくるフォルダー
/// （左のツリーの「フォルダー」と、帯の「『A』を残す」「『A』の重複を選ぶ」。2026-11-21）、右クリックの「このフォルダーを残す」と、まとめて選ぶ操作に共通の安全の確かめ。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>左のツリーに出すフォルダーの組み合わせ・フォルダーの数（大きい順）。残りは「ほか N 組み合わせ」「ほか N フォルダー」として数だけ出す。</summary>
    public const int MaxDuplicatePairs = 30;

    /// <summary>フォルダーの組でまとめて決めた組の理由。</summary>
    public const string DuplicatePairReason = "フォルダーの組";

    /// <summary>残すほう（組み合わせの側・フォルダー）に選んでいないファイルが 2 件以上あって、決まっていない組の訳（2026-11-21）。</summary>
    public const string DuplicateKeepManyReason = "残すほうに 2 件以上ある";

    /// <summary>「『A』の重複を選ぶ」で選んだが、ほかの場所に選んでいないファイルが 2 件以上あって、決まっていない組の訳（2026-11-21）。</summary>
    public const string DuplicatePickManyReason = "ほかの場所に 2 件以上ある";

    /// <summary>右クリックの「このフォルダーを残す」・帯の「『A』を残す」（フォルダー）で決めた組の理由。</summary>
    public const string DuplicateKeepFolderReason = "フォルダーを残す";

    /// <summary>帯の「『A』の重複を選ぶ」（フォルダー）で決めた組の理由（2026-11-21）。</summary>
    public const string DuplicatePickFolderReason = "フォルダーの重複を選ぶ";

    /// <summary>帯のボタンの「『A』を残す」（フォルダー）。組み合わせの「残す」は側の位置（0, 1, …）を渡す。</summary>
    public const string DuplicateFolderKeepAction = "folder-keep";

    /// <summary>帯のボタンの「『A』の重複を選ぶ」（フォルダー）。</summary>
    public const string DuplicateFolderPickAction = "folder-pick";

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
    private Dictionary<DuplicateGroupRow, string> _duplicatePairKeys = [];
    private int _duplicatePairsVersion;

    /// <summary>左のツリーで選んだフォルダーの組かフォルダー（「pair:」で始まる鍵。種類で絞っているときは null）。</summary>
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

    /// <summary>組が変わった（ごみ箱へ移した）: 数え直す。選んでいた組み合わせ・フォルダーがなくなったら絞り込みを外す。</summary>
    private void InvalidateDuplicatePairs()
    {
        _duplicatePairIndex = null;
        _duplicatePairsVersion++;
        if (_duplicatePairKey is { } key && key is not (DuplicateFolderPairs.AllKey or DuplicateFolderPairs.FoldersKey)
            && (key == DuplicateFolderPairs.SameFolderKey ? DuplicatePairIndex.SameFolderGroups == 0
                : IsDuplicateFolderKey(key) ? DuplicatePairIndex.FolderOf(key) is null
                : DuplicatePairIndex.PairOf(key) is null))
            _duplicatePairKey = null;
    }

    private static bool IsDuplicateFolderKey(string key) => key.StartsWith(DuplicateFolderPairs.FolderPrefix, StringComparison.Ordinal);

    /// <summary>探し直した・フォルダーを変えた: 数え直し、組み合わせの絞り込みも外す。</summary>
    private void ResetDuplicatePairs()
    {
        _duplicatePairKey = null;
        _duplicateDirKey = null;
        InvalidateDuplicatePairs();
    }

    /// <summary>
    /// 左のツリーの絞り込みに合う組か。組み合わせは、その組み合わせにちょうど入る組（組はちょうど 1 つの組み合わせに入る。2026-11-21）。
    /// フォルダーは、そのフォルダーが側に入る組み合わせの組（2026-11-21）。
    /// </summary>
    private bool MatchesDuplicatePair(DuplicateGroupRow group)
    {
        if (_duplicatePairKey is null or DuplicateFolderPairs.AllKey or DuplicateFolderPairs.FoldersKey)
            return true;
        var index = DuplicatePairIndex; // 組の鍵を作る
        if (!_duplicatePairKeys.TryGetValue(group, out var key))
            return false;
        if (IsDuplicateFolderKey(_duplicatePairKey))
            return index.FolderOf(_duplicatePairKey) is { } folder && index.PairOf(key) is { } pair
                && pair.Sides.Contains(folder.Path, StringComparer.OrdinalIgnoreCase);
        return key == _duplicatePairKey;
    }

    /// <summary>今選んでいる組み合わせ（種類・「フォルダーの組」全体・「同じフォルダーの中」・フォルダーで絞っているときは null）。</summary>
    public DuplicateFolderPair? SelectedDuplicatePair => _duplicatePairKey is { } key ? DuplicatePairIndex.PairOf(key) : null;

    /// <summary>今選んでいるフォルダー（左のツリーの「フォルダー」の子。2026-11-21。ほかで絞っているときは null）。</summary>
    public DuplicateFolderEntry? SelectedDuplicateFolder =>
        _duplicatePairKey is { } key && IsDuplicateFolderKey(key) ? DuplicatePairIndex.FolderOf(key) : null;

    /// <summary>
    /// 左のツリーでフォルダーの組かフォルダーを選んだ。その組み合わせの組（フォルダーなら、それが入る組み合わせの組）だけに絞る。ツリーで選べるのは
    /// 1 つだけなので、種類の絞り込みは「すべて」に戻す。「ほか N 組み合わせ」「ほか N フォルダー」は数を知らせるだけ。
    /// </summary>
    public void SetDuplicatePair(string key)
    {
        if (key is DuplicateFolderPairs.MoreKey or DuplicateFolderPairs.FolderMoreKey)
        {
            StatusText = key == DuplicateFolderPairs.MoreKey
                ? $"大きい順に {MaxDuplicatePairs} の組み合わせだけを出しています。ほかの組は「すべての種類」で見られます"
                : $"大きい順に {MaxDuplicatePairs} のフォルダーだけを出しています。ほかのフォルダーの組は「フォルダーの組」で見られます";
            RaiseDuplicateTree(); // 選んだ印を今の絞り込みに戻す
            return;
        }
        if (key == _duplicatePairKey && DuplicateKind == "すべて" && _duplicateDirKey is null)
            return;
        _duplicateDirKey = null; // 選んだままの行（ツリーの印を付け直したときなど）
        if (DuplicateDecisionFilter == DuplicateIgnoredFilter)
            DuplicateDecisionFilter = "すべて"; // 無視した組はフォルダーの組で絞らない（2026-11-21）
        _duplicatePairKey = key;
        _duplicatePage = 0;
        if (DuplicateKind != "すべて")
            DuplicateKind = "すべて"; // 変わると出し直す
        else
            ShowDuplicates();
    }

    /// <summary>上の帯（「重複 › …」）の 2 つ目: 左のツリーで選んだもの（種類か、フォルダーの組か、フォルダー）。</summary>
    public string DuplicateCrumbText => SelectedDuplicateDir is { } selectedDir ? DuplicateFolderPairs.NameOf(selectedDir) : _duplicatePairKey switch
    {
        null => DuplicateKind,
        DuplicateFolderPairs.AllKey => "フォルダーの組",
        DuplicateFolderPairs.SameFolderKey => "同じフォルダーの中",
        DuplicateFolderPairs.FoldersKey => "フォルダー",
        _ => SelectedDuplicatePair is { } pair ? DuplicatePairHeader(pair)
            : SelectedDuplicateFolder is { } folder ? DuplicateFolderText(folder.Path)
            : "フォルダーの組",
    };

    /// <summary>帯の 2 行目（組み合わせかフォルダーで絞っている間だけ）。</summary>
    public bool HasDuplicatePairSides => SelectedDuplicatePair is not null || SelectedDuplicateFolder is not null || SelectedDuplicateDir is not null;

    public string DuplicatePairText =>
        SelectedDuplicateDir is { } dir
            ? $"フォルダー: {DuplicateFolderText(dir)}（{_duplicateShown.Count:N0} 組）。この中（下のフォルダーも含む）にファイルがある組を全部出しています"
        : SelectedDuplicatePair is { } pair
            ? $"フォルダーの組: {string.Join(" ⇔ ", pair.Sides.Select(DuplicateFolderText))}（{pair.Groups:N0} 組）。残すほうを押すと、ほかの側のファイルを選びます"
        : SelectedDuplicateFolder is { } folder
            ? $"フォルダー: {DuplicateFolderText(folder.Path)}（{folder.Pairs:N0} の組み合わせ・{folder.Groups:N0} 組）。"
                + "「残す」はほかの場所のファイルを、「重複を選ぶ」はこのフォルダーのファイルを選びます"
        : "";

    /// <summary>
    /// 帯のボタン（2026-11-21）。組み合わせでは側ごとに「『A』を残す」（3 か所の組み合わせなら 3 つ）、フォルダーでは「『A』を残す」と「『A』の重複を選ぶ」。
    /// </summary>
    public IReadOnlyList<DuplicatePairAction> DuplicatePairActions
    {
        get
        {
            List<DuplicatePairAction> actions = [.. DuplicatePairSideActions()];
            if ((SelectedDuplicatePair ?? (object?)SelectedDuplicateFolder ?? SelectedDuplicateDir) is not null && IgnoreAllAction() is { } ignore)
                actions.Add(ignore); // 2026-11-24: 出している組をまとめて無視
            return actions;
        }
    }

    private IReadOnlyList<DuplicatePairAction> DuplicatePairSideActions()
    {
        {
            if (SelectedDuplicateDir is not null)
                return [];
            if (SelectedDuplicatePair is { } pair)
            {
                var labels = SideLabels(pair.Sides);
                return [.. labels.Select((label, i) => new DuplicatePairAction($"『{label}』を残す",
                    $"{DuplicateFolderDisplay?.Invoke(pair.Sides[i]) ?? pair.Sides[i]}\nこちらを残し、ほかの側のファイルを選ぶ（保管・残す側のファイルと、作品の一部は選ばない）",
                    i.ToString(CultureInfo.InvariantCulture)))];
            }
            if (SelectedDuplicateFolder is { } folder)
            {
                var name = DuplicateFolderPairs.NameOf(folder.Path);
                return
                [
                    new($"『{name}』を残す", "このフォルダーのファイルを残し、ほかの場所のファイルを選ぶ（保管・残す側のファイルと、作品の一部は選ばない）",
                        DuplicateFolderKeepAction),
                    new($"『{name}』の重複を選ぶ", "このフォルダーのファイルを選び、ほかの場所のファイルを残す（保管・残す側のファイルと、作品の一部は選ばない）",
                        DuplicateFolderPickAction),
                ];
            }
            return [];
        }
    }

    /// <summary>左のツリーの組み合わせの行の文字（側の名前を「 ⇔ 」でつなぐ）。</summary>
    private string DuplicatePairHeader(DuplicateFolderPair pair) => string.Join(" ⇔ ", SideLabels(pair.Sides));

    /// <summary>側の名前（末尾のフォルダー名。同じ名前の側があれば、全部を探したフォルダーの名前から見た表記にする）。</summary>
    private IReadOnlyList<string> SideLabels(IReadOnlyList<string> sides)
    {
        var names = sides.Select(DuplicateFolderPairs.NameOf).ToList();
        return names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Count ? names : [.. sides.Select(DuplicateFolderText)];
    }

    private string DuplicatePairToolTip(DuplicateFolderPair pair) =>
        string.Join("\n⇔ ", pair.Sides.Select(s => DuplicateFolderDisplay?.Invoke(s) ?? s)) + "\n"
        + $"{pair.Groups:N0} 組・{MoveExecutor.FormatBytes(pair.Size)}" + (pair.Sides.Count == 2 ? "（片方を残すと空く大きさ）" : "（組の 1 件の大きさの合計）");

    /// <summary>
    /// 左のツリーのフォルダーの行の文字（末尾のフォルダー名。出すフォルダーに同じ名前があれば、そのフォルダーは探したフォルダーの名前から見た表記）。
    /// </summary>
    private IReadOnlyList<string> DuplicateFolderLabels(IReadOnlyList<DuplicateFolderEntry> folders)
    {
        var names = folders.Select(f => DuplicateFolderPairs.NameOf(f.Path)).ToList();
        var counts = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        return [.. folders.Select((f, i) => counts[names[i]] > 1 ? DuplicateFolderText(f.Path) : names[i])];
    }

    private string DuplicateFolderToolTip(DuplicateFolderEntry folder) =>
        $"{DuplicateFolderDisplay?.Invoke(folder.Path) ?? folder.Path}\n{folder.Pairs:N0} の組み合わせ・{folder.Groups:N0} 組・{MoveExecutor.FormatBytes(folder.Size)}。"
        + "選ぶと、このフォルダーのある組をまとめて出します";

    /// <summary>
    /// フォルダーのフルパス（行の場所の列と同じ。画面書き出しでは差し替えた表記）。2026-11-21 ユーザー指摘「E:\pixiv\2025ではなく2025みたいになってる」で、
    /// 探したフォルダーの名前から見た表記（「2025\…」）をやめた。
    /// </summary>
    private string DuplicateFolderText(string folder) => DuplicateFolderDisplay?.Invoke(folder) ?? folder;

    /// <summary>帯のボタンを押した（2026-11-21 から組み合わせの側の数とフォルダーに合わせたボタン。前は「『A』を残す」「『B』を残す」の 2 つだけ）。</summary>
    [RelayCommand]
    private async Task DuplicatePairActionAsync(string? action)
    {
        if (action is null || !CanSelectDuplicates)
            return;
        if (action == DuplicateIgnoreAllAction)
            IgnoreShownDuplicates();
        else if (SelectedDuplicateFolder is { } folder)
        {
            if (action is DuplicateFolderKeepAction or DuplicateFolderPickAction)
                await DecideDuplicateFolderAsync(folder, keep: action == DuplicateFolderKeepAction);
        }
        else if (SelectedDuplicatePair is { } pair && int.TryParse(action, NumberStyles.None, CultureInfo.InvariantCulture, out var side) && side < pair.Sides.Count)
            await KeepDuplicatePairSideAsync(pair, side);
    }

    /// <summary>
    /// 帯の「『A』を残す」（2026-11-20 段階③）: 絞った組（全部のページ）のそれぞれで、ほかの側のファイルを選ぶ（2026-11-21 から組はちょうど 1 つの
    /// 組み合わせに入るので、3 つ目のフォルダーの残りはない。3 か所の組み合わせならほかの 2 か所を選ぶ）。残す側のファイルを全部選んでいた組は、
    /// はじめの 1 件を外す（2026-11-21。前は飛ばしていたので、先に行を押して選んでいた組が「手で決めた」のまま残った）。
    /// 保管・残す側のファイルは選ばず、安全の確かめを通す。決めた組は手で決めた組にし、理由は「フォルダーの組」（自動で選ぶで上書きしない）。
    /// 「この組は全部残す」にした組は変えない。
    /// </summary>
    private async Task KeepDuplicatePairSideAsync(DuplicateFolderPair pair, int keep)
    {
        var picks = new List<DuplicatePick>();
        var keptAll = 0;
        foreach (var group in _duplicateShown.Where(g => !IsUntouchable(g) && !g.IsSimilar)) // ごみ箱へ移している組は変えない（2026-11-21）。似ている画像の組も（2026-11-24）
        {
            if (group.KeepAll)
            {
                keptAll++;
                continue;
            }
            var sides = group.Files.ToDictionary(f => f, f => DuplicateFolderPairs.SideOf(f.File.FullPath, pair));
            var adding = group.Files.Where(f => sides[f] >= 0 && sides[f] != keep && !f.IsChecked && !f.IsKept && !f.IsKeepSide).ToList();
            if (DuplicatePick.Of(group, adding, [.. group.Files.Where(f => sides[f] == keep)]) is { } pick)
                picks.Add(pick);
        }
        if (await SelectDuplicatesInBulkAsync(picks, DuplicatePairReason, DuplicateKeepManyReason) is not { } result)
            return;
        // 帯のボタンでまとめて決めたので、「決まっていない」で絞っているときは決まった組をすぐ外す（自動で選ぶと同じ。行の上の操作ではないので
        // 一覧が詰まっても押し間違えるおそれがない。右クリックの操作は今どおり薄く出すだけ）
        _duplicatePage = 0;
        ShowDuplicates();
        var labels = SideLabels(pair.Sides);
        StatusText = (pair.Sides.Count == 2
                ? $"『{labels[1 - keep]}』の {result.Selected:N0} 件を選びました"
                : $"『{labels[keep]}』を残し、ほかの {pair.Sides.Count - 1:N0} か所の {result.Selected:N0} 件を選びました")
            + Notes(RestoredNote(result.Restored), result.RejectedNote, KeptAllNote(keptAll));
    }

    /// <summary>
    /// 帯の「『A』を残す」「『A』の重複を選ぶ」（フォルダー。2026-11-21 ユーザー希望「2016というフォルダが色んな組にあってめんどい。まとめてやりたい」）:
    /// そのフォルダーが側に入る全部の組み合わせの組（絞った全部のページ）で、
    /// 残すなら、ほかの側のファイルを選ぶ。重複を選ぶなら、このフォルダーのファイルを選ぶ。残すほうのファイルを全部選んでいた組は、はじめの 1 件を外す。
    /// 保管・残す側のファイルは選ばず、安全の確かめを通す。「この組は全部残す」にした組は変えない。
    /// </summary>
    private async Task DecideDuplicateFolderAsync(DuplicateFolderEntry folder, bool keep)
    {
        var index = DuplicatePairIndex;
        var picks = new List<DuplicatePick>();
        var keptAll = 0;
        foreach (var group in _duplicateShown.Where(g => !IsUntouchable(g) && !g.IsSimilar))
        {
            if (!_duplicatePairKeys.TryGetValue(group, out var key) || index.PairOf(key) is not { } pair)
                continue;
            if (group.KeepAll)
            {
                keptAll++;
                continue;
            }
            var inFolder = group.Files.ToDictionary(f => f, f => DuplicateFolderPairs.SideOf(f.File.FullPath, pair) is var side and >= 0
                && string.Equals(pair.Sides[side], folder.Path, StringComparison.OrdinalIgnoreCase));
            // 残すほうは、残すならこのフォルダー、重複を選ぶならほかの側
            var adding = group.Files.Where(f => inFolder[f] != keep && !f.IsChecked && !f.IsKept && !f.IsKeepSide).ToList();
            if (DuplicatePick.Of(group, adding, [.. group.Files.Where(f => inFolder[f] == keep)]) is { } pick)
                picks.Add(pick);
        }
        if (await SelectDuplicatesInBulkAsync(picks, keep ? DuplicateKeepFolderReason : DuplicatePickFolderReason,
                keep ? DuplicateKeepManyReason : DuplicatePickManyReason) is not { } result)
            return;
        _duplicatePage = 0;
        ShowDuplicates();
        var name = DuplicateFolderPairs.NameOf(folder.Path);
        StatusText = (keep
                ? $"『{name}』を残し、ほかの場所の {result.Selected:N0} 件を選びました"
                : $"『{name}』の重複を {result.Selected:N0} 件選びました（ほかの場所に残します）")
            + Notes(RestoredNote(result.Restored), result.RejectedNote, KeptAllNote(keptAll));
    }

    /// <summary>
    /// 右クリック「このフォルダーを残す（ほかの場所を選ぶ）」（2026-11-20 段階③。今の「消す側」だけの向きを補う）: このフォルダーにファイルがある全部の組で、
    /// ほかのフォルダーのファイルを選ぶ（このフォルダーのファイルを全部選んでいた組は 1 件外す。2026-11-21）。保管・残す側のファイルは選ばず、
    /// 安全の確かめを通す。「この組は全部残す」にした組・無視した組は変えない。
    /// </summary>
    [RelayCommand]
    private async Task KeepDuplicateFolderAsync(DuplicateFileRow? row)
    {
        if (row is null || !CanSelectDuplicates)
            return;
        var picks = new List<DuplicatePick>();
        var keptAll = 0;
        foreach (var group in _duplicateRows.Where(g => !IsUntouchable(g)))
        {
            var keeping = group.Files.Where(f => f.FolderKey == row.FolderKey).ToList();
            if (keeping.Count == 0)
                continue;
            if (group.KeepAll)
            {
                keptAll++;
                continue;
            }
            var adding = group.Files.Where(f => f.FolderKey != row.FolderKey && !f.IsChecked && !f.IsKept && !f.IsKeepSide).ToList();
            if (DuplicatePick.Of(group, adding, keeping) is { } pick)
                picks.Add(pick);
        }
        if (await SelectDuplicatesInBulkAsync(picks, DuplicateKeepFolderReason, DuplicateKeepManyReason) is not { } result)
            return;
        StatusText = $"「{row.FolderText}」を残し、ほかの場所の {result.Selected:N0} 件を選びました"
            + Notes(RestoredNote(result.Restored), result.RejectedNote, KeptAllNote(keptAll));
    }

    // ---- まとめて選ぶ操作に共通 ----

    /// <summary>
    /// まとめて選ぶ操作で 1 つの組に行うこと: 選ぶファイル（選んでいない・保管でも残す側でもないもの）と、残すほうのファイルを全部選んでいたときに外す 1 件
    /// （2026-11-21 ユーザー指摘「〇を残すを選んでるのに手で決めたとかいう謎の理由で選択されない画像がある」。前は、残すほうを全部選んでいた組
    /// （行を押した・「このフォルダーの重複をすべて選ぶ」などで先に選んでいた組）を飛ばしていた）。
    /// </summary>
    private sealed record DuplicatePick(DuplicateGroupRow Group, IReadOnlyList<DuplicateFileRow> Files, DuplicateFileRow? Restore)
    {
        /// <summary>keeping は残すほうのファイル。全部選んでいたら、はじめの 1 件を外す。選ぶものも外すものもなければ null。</summary>
        public static DuplicatePick? Of(DuplicateGroupRow group, IReadOnlyList<DuplicateFileRow> adding, IReadOnlyList<DuplicateFileRow> keeping)
        {
            var restore = keeping.Count > 0 && keeping.All(f => f.IsChecked) ? keeping[0] : null;
            return adding.Count > 0 || restore is not null ? new(group, adding, restore) : null;
        }
    }

    /// <summary>
    /// まとめて選ぶ（フォルダーの組・フォルダー・このフォルダーを残す・このフォルダーの重複をすべて選ぶ）。picks は組ごとの選ぶファイルと外す 1 件。
    /// 外すのは消さない向きなので、安全の確かめで選ばなかった組でも外す（残すと言われたほうは必ず残す）。安全の確かめで外したものは選ばない。
    /// 選んだ組と外した組は手で決めた組にする（自動で選ぶで上書きしない）。decidedReason は決まった組の理由（null なら「手で選んだ」）、
    /// undecidedReason はまだ決まっていない組の訳（null なら「手で選んだ（まだ決まっていない）」。安全の確かめで外したときはその訳）。
    /// 作品とのつながりを読めなかったときは何も選ばず null（状態の行に出す）。
    /// </summary>
    private async Task<(int Selected, int Restored, string? RejectedNote)?> SelectDuplicatesInBulkAsync(
        IReadOnlyList<DuplicatePick> picks, string? decidedReason, string? undecidedReason = null)
    {
        var picked = picks.SelectMany(p => p.Files).ToHashSet();
        var restoring = picks.Select(p => p.Restore).OfType<DuplicateFileRow>().ToHashSet();
        // 外すファイルは、作品ごと消えるかの数に入れない（外したあとの選びで確かめる）
        var otherSelected = _duplicateRows.SelectMany(g => g.Files).Where(f => f.IsChecked && !picked.Contains(f) && !restoring.Contains(f))
            .Select(f => f.File.FullPath).ToList();
        var checks = new List<(DuplicateFile File, IReadOnlyList<DuplicateFile> Group)>();
        foreach (var (group, files, _) in picks)
        {
            IReadOnlyList<DuplicateFile> groupFiles = [.. group.Files.Select(f => f.File)];
            checks.AddRange(files.Select(f => (f.File, groupFiles)));
        }
        if (await CheckDuplicatePicksAsync(checks, otherSelected) is not { } rejected)
            return null;
        int selected = 0, restored = 0;
        foreach (var (group, files, restore) in picks)
        {
            string? safety = null;
            var changed = false;
            if (restore is { IsChecked: true })
            {
                restore.SetChecked(false);
                restored++;
                changed = true;
            }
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
        return (selected, restored, RejectedNote(rejected.Values));
    }

    /// <summary>「残すほうで選んでいた 3 件は外しました」（なければ null。2026-11-21）。</summary>
    private static string? RestoredNote(int files) => files > 0 ? $"残すほうで選んでいた {files:N0} 件は外しました" : null;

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
