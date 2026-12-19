using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

/// <summary>重複を探すときに外すフォルダー（画面のチップ）。</summary>
public sealed record DuplicateExcludedChip(string Path, string Text)
{
    public string ToolTip => $"{Text}\n除外: この中は探しません";
}

/// <summary>
/// 重複の画面の除外するフォルダーと、無視する組（2026-11-21 ユーザー希望「重複で無視する組みを選べるようにしたい。あと除外フォルダを選びたい」）。
/// 除外するフォルダーは探すフォルダーの中のフォルダーで、その中はたどらない。無視した組は覚えておき、次に探しても一覧に出さない
/// （操作の帯の「無視した」で見られ、右クリックの「無視をやめる」で戻す）。無視した組は自動で選ぶ・まとめて選ぶ・ごみ箱へ移すの対象にならない。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>操作の帯の「無視した」の絞り込み。</summary>
    public const string DuplicateIgnoredFilter = "無視した";

    // ---- 除外するフォルダー ----

    /// <summary>重複を探すときに外すフォルダー（探すフォルダーの中）。設定に覚える（DuplicateExcludedFolders）。</summary>
    private readonly List<string> _duplicateExcludedFolders = [];

    public IReadOnlyList<DuplicateExcludedChip> DuplicateExcludedFolders =>
        [.. _duplicateExcludedFolders.Select(f => new DuplicateExcludedChip(f, DuplicateFolderDisplay?.Invoke(f) ?? f))];

    public bool HasDuplicateExcludedFolders => _duplicateExcludedFolders.Count > 0;

    /// <summary>設定から読む（探すフォルダーの中にないものは捨てる）。</summary>
    private void LoadDuplicateExcludedFolders(IEnumerable<string>? folders)
    {
        _duplicateExcludedFolders.Clear();
        foreach (var folder in folders ?? [])
            if (IsStrictlyInsideDuplicateFolder(folder) && !_duplicateExcludedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                _duplicateExcludedFolders.Add(folder);
    }

    /// <summary>探すフォルダーのどれかの中（そのフォルダー自身は除く）か。</summary>
    private bool IsStrictlyInsideDuplicateFolder(string path) =>
        _duplicateFolders.Any(f => !string.Equals(f, path, StringComparison.OrdinalIgnoreCase) && LibraryService.IsInsideAny(path, [f]));

    [RelayCommand]
    private void AddDuplicateExcludedFolder()
    {
        if (!CanChangeDuplicateFolders)
            return;
        var picked = _dialogs.PickFolders("重複を探さないフォルダー（探すフォルダーの中）");
        if (picked.Count > 0)
            AddDuplicateExcludedFolderPaths(picked);
    }

    /// <summary>除外するフォルダーを足す（テスト・画面書き出し用にも使う）。探すフォルダーの中でないもの・同じものは足さない。</summary>
    public void AddDuplicateExcludedFolderPaths(IEnumerable<string> paths)
    {
        var added = 0;
        var outside = 0;
        foreach (var path in paths)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (_duplicateExcludedFolders.Contains(full, StringComparer.OrdinalIgnoreCase))
                continue;
            // 探すフォルダーそのもの（探すフォルダーの中に選んだ別の探すフォルダー）は除外にしない（足しても、そこは探す）
            if (!IsStrictlyInsideDuplicateFolder(full) || _duplicateFolders.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                outside++;
                continue;
            }
            _duplicateExcludedFolders.Add(full);
            added++;
        }
        if (outside > 0)
            StatusText = added > 0
                ? $"除外するフォルダーを {added:N0} 個足しました（探すフォルダーの中でない {outside:N0} 個は足していません）"
                : "除外するフォルダーは、探すフォルダーの中のフォルダーを選んでください";
        if (added > 0)
            OnDuplicateExcludedFoldersChanged();
    }

    [RelayCommand]
    private void RemoveDuplicateExcludedFolder(string? path)
    {
        if (path is null || !CanChangeDuplicateFolders)
            return;
        if (_duplicateExcludedFolders.RemoveAll(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) > 0)
            OnDuplicateExcludedFoldersChanged();
    }

    /// <summary>探すフォルダーを外したとき: その中の除外も消す（もう要らない）。</summary>
    private void DropDuplicateExcludedOutsideFolders() =>
        _duplicateExcludedFolders.RemoveAll(f => !IsStrictlyInsideDuplicateFolder(f));

    private void OnDuplicateExcludedFoldersChanged()
    {
        OnPropertyChanged(nameof(DuplicateExcludedFolders));
        OnPropertyChanged(nameof(HasDuplicateExcludedFolders));
        OnDuplicateFoldersChanged(); // 探す範囲が変わったので、前の結果は消す
    }

    // ---- 無視する組 ----

    /// <summary>無視した組（中身ごと。設定に覚える）。</summary>
    private readonly Dictionary<string, List<HashSet<string>>> _ignoredDuplicates = new(StringComparer.Ordinal);

    /// <summary>今の結果のうち、無視した組（_duplicateRows には入れない）。</summary>
    private readonly List<DuplicateGroupRow> _duplicateIgnoredRows = [];

    private void LoadIgnoredDuplicates(IEnumerable<IgnoredDuplicateState>? ignored)
    {
        _ignoredDuplicates.Clear();
        foreach (var state in ignored ?? [])
            if (state.Hash.Length > 0 && state.Paths.Count > 0)
                AddIgnoredEntry(state.Hash, state.Paths);
    }

    private List<IgnoredDuplicateState>? IgnoredDuplicatesState() => _ignoredDuplicates.Count == 0 ? null
        : [.. _ignoredDuplicates.SelectMany(p => p.Value.Select(paths => new IgnoredDuplicateState(p.Key, [.. paths.Order(StringComparer.OrdinalIgnoreCase)])))];

    private void AddIgnoredEntry(string hash, IEnumerable<string> paths)
    {
        if (!_ignoredDuplicates.TryGetValue(hash, out var list))
            _ignoredDuplicates[hash] = list = [];
        list.Add(new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>無視した組か（同じ中身で、ファイルがみな無視したときの組の中にある）。</summary>
    private bool IsIgnoredDuplicate(DuplicateSet set) =>
        _ignoredDuplicates.TryGetValue(IgnoreKeyOf(set), out var list) && list.Any(paths => set.Files.All(f => paths.Contains(f.FullPath)));

    /// <summary>
    /// 右クリック「この組を無視する（次から出さない）」。組の選びを外して覚え、次に探しても出さない。
    /// すぐには消さず薄く出す（ページを送るか絞り込みを選び直したときに外す。押し間違えないように。決めた組と同じ）。
    /// </summary>
    [RelayCommand]
    private void IgnoreDuplicateGroup(DuplicateFileRow? row)
    {
        if (row is null || !CanSelectDuplicates || RefuseUntouchable(row.Group))
            return;
        var group = row.Group;
        IgnoreGroupCore(group);
        InvalidateDuplicatePairs();
        StatusText = $"この組（{group.Files.Count:N0} 件）を無視しました。次に探しても出しません（「{DuplicateIgnoredFilter}」で見られます）";
        RaiseDuplicateState();
        SaveSettings();
    }

    /// <summary>右クリック「無視をやめる」: 覚えた組を忘れ、ふつうの組に戻す（未定）。</summary>
    [RelayCommand]
    private void UnignoreDuplicateGroup(DuplicateFileRow? row)
    {
        if (row is null || !CanSelectDuplicates || !row.Group.IsIgnored)
            return;
        var group = row.Group;
        if (_ignoredDuplicates.TryGetValue(IgnoreKeyOf(group.Set), out var list))
        {
            list.RemoveAll(paths => group.Set.Files.All(f => paths.Contains(f.FullPath)));
            if (list.Count == 0)
                _ignoredDuplicates.Remove(IgnoreKeyOf(group.Set));
        }
        group.SetIgnored(false);
        _duplicateIgnoredRows.Remove(group);
        if (group.IsSimilarVideo)
            _similarVideoRows.Add(group);
        else if (group.IsSimilar)
            _similarRows.Insert(SimilarRowPosition(group), group);
        else
            _duplicateRows.Insert(DuplicateRowPosition(group), group); // 探したときの並び（大きい順）の場所へ戻す
        InvalidateDuplicatePairs();
        StatusText = $"この組（{group.Files.Count:N0} 件）の無視をやめました";
        RaiseDuplicateState();
        SaveSettings();
    }

    /// <summary>
    /// 無視を覚える鍵。中身が同じ組は中身の SHA-256、似ている画像の組（2026-11-24）は「similar」（組の鍵はファイルのパスなので、
    /// 次に探して組のファイルが減っても、覚えたファイルの中に収まれば無視したまま）。
    /// </summary>
    private const string SimilarIgnoreKey = "similar";

    private static string IgnoreKeyOf(DuplicateSet set) => set.Hash.StartsWith("similar-video:", StringComparison.Ordinal) ? "similar-video" : set.Hash.StartsWith("similar:", StringComparison.Ordinal) ? SimilarIgnoreKey : set.Hash;

    /// <summary>組の選びを外して無視したことを覚え、一覧から「無視した」へ移す（状態の行・設定の保存は呼ぶ側）。</summary>
    private void IgnoreGroupCore(DuplicateGroupRow group)
    {
        foreach (var file in group.Files)
            file.SetChecked(false);
        group.SetDecision(DuplicateDecision.Open);
        group.SetIgnored(true);
        AddIgnoredEntry(IgnoreKeyOf(group.Set), group.Set.Files.Select(f => f.FullPath));
        if (!_duplicateRows.Remove(group) && !_similarRows.Remove(group))
            _similarVideoRows.Remove(group);
        _duplicateIgnoredRows.Add(group);
    }

    /// <summary>探したときの並びで、似ている画像の組を入れる場所（_similarRows の中）。</summary>
    private int SimilarRowPosition(DuplicateGroupRow group)
    {
        if (_duplicateScan is not { } scan || group.Similar is not { } similar)
            return _similarRows.Count;
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < scan.SimilarSets.Count; i++)
            order[scan.SimilarSets[i].Key] = i;
        var mine = order.GetValueOrDefault(similar.Key, int.MaxValue);
        var at = _similarRows.FindIndex(g => g.Similar is { } other && order.GetValueOrDefault(other.Key, int.MaxValue) > mine);
        return at < 0 ? _similarRows.Count : at;
    }

    /// <summary>探したときの並びで、組を入れる場所（_duplicateRows の中）。</summary>
    private int DuplicateRowPosition(DuplicateGroupRow group)
    {
        if (_duplicateScan is not { } scan)
            return _duplicateRows.Count;
        var order = new Dictionary<DuplicateSet, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < scan.Sets.Count; i++)
            order[scan.Sets[i]] = i;
        var mine = order.GetValueOrDefault(group.Set, int.MaxValue);
        var at = _duplicateRows.FindIndex(g => order.GetValueOrDefault(g.Set, int.MaxValue) > mine);
        return at < 0 ? _duplicateRows.Count : at;
    }

    /// <summary>選びを変えられない組（ごみ箱へ移している組・無視した組）。まとめて選ぶ操作では黙って飛ばす。</summary>
    private static bool IsUntouchable(DuplicateGroupRow group) => group.IsBusy || group.IsIgnored;

    /// <summary>1 組ずつの操作で、選びを変えられない組なら状態の行に訳を出して true。</summary>
    private bool RefuseUntouchable(DuplicateGroupRow group)
    {
        if (group.IsBusy)
            StatusText = "この組はごみ箱へ移しています。終わってから選んでください";
        else if (group.IsIgnored)
            StatusText = "無視した組です。右クリックの「無視をやめる」で戻してから選んでください";
        else
            return false;
        return true;
    }
}
