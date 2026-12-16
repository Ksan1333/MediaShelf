using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

/// <summary>お手入れのカードに並べるフォルダー 1 つ（バックアップは「元 → 先」の組）。Key はフォルダーの場所か、組の Id。</summary>
public sealed partial class CareFolder(string key, string text, string toolTip, bool isOn, Action<CareFolder> changed) : ObservableObject
{
    public string Key { get; } = key;

    public string Text { get; } = text;

    public string ToolTip { get; } = toolTip;

    /// <summary>今回の対象にするか。</summary>
    [ObservableProperty]
    public partial bool IsOn { get; set; } = isOn;

    partial void OnIsOnChanged(bool value) => changed(this);
}

// ---- お手入れで対象のフォルダーを選ぶ（2026-12-16 ユーザー希望「バックアップ、重複はフォルダを選べるようにはしてほしい」）----
// カードにフォルダーを並べ、チェックを付けたものだけをバックアップする・探す。外しても一覧には残り、付け外しは設定に覚える。
// 完全バックアップの「組を外す」と重複の「× で外す」は、今までどおりそれぞれの細かい画面で行う。
public sealed partial class ShellViewModel
{
    /// <summary>チェックを外した、重複を探すフォルダー。</summary>
    private readonly HashSet<string> _duplicateOffFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>チェックを外した、完全バックアップの組の Id。</summary>
    private readonly HashSet<string> _mirrorOffPairs = new(StringComparer.Ordinal);

    /// <summary>前に探したときの対象（まだ探していなければ null）。</summary>
    private IReadOnlyList<string>? _duplicateScannedFolders;

    private List<string> ChosenDuplicateFolders => [.. _duplicateFolders.Where(f => !_duplicateOffFolders.Contains(f))];

    /// <summary>探さない場所: 除外したフォルダーと、チェックを外したフォルダーのうち、探すフォルダーの中にあるもの。</summary>
    private List<string> DuplicateFoldersToSkip(IReadOnlyList<string> chosen) =>
        [.. _duplicateExcludedFolders, .. _duplicateFolders.Where(f => _duplicateOffFolders.Contains(f) && LibraryService.IsInsideAny(f, chosen))];

    /// <summary>今出している結果が、今選んでいるフォルダーを探したものか。</summary>
    private bool IsDuplicateResultCurrent =>
        HasDuplicateResult && _duplicateScannedFolders is { } scanned && scanned.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(ChosenDuplicateFolders);

    /// <summary>重複の画面のチップのチェック。前の結果は消さない（次に探すときから効く）。</summary>
    [RelayCommand]
    private void ToggleDuplicateFolder(string? path)
    {
        if (path is not null && CanChangeDuplicateFolders)
            SetDuplicateFolderOn(path, _duplicateOffFolders.Contains(path));
    }

    private void SetDuplicateFolderOn(string path, bool on)
    {
        if (on ? !_duplicateOffFolders.Remove(path) : !_duplicateOffFolders.Add(path))
            return;
        OnPropertyChanged(nameof(DuplicateFolders));
        RaiseDuplicateState();
        SaveSettings();
        RefreshCare();
    }

    private void SetMirrorOn(string id, bool on)
    {
        if (on ? !_mirrorOffPairs.Remove(id) : !_mirrorOffPairs.Add(id))
            return;
        SaveSettings();
        RefreshCare();
    }

    private void RefreshCareFolders()
    {
        Fill(_backupCare, [.. Mirrors.Select(m => new CareFolder(m.Pair.Id, m.Title, $"{m.SourceText}\n→ {m.TargetText}\n{m.StateText}", !_mirrorOffPairs.Contains(m.Pair.Id),
            f => SetMirrorOn(f.Key, f.IsOn)))]);
        _backupCare.CanPick = BackupProgress is null;
        var names = SideLabels(_duplicateFolders);
        Fill(_duplicateCare, [.. _duplicateFolders.Select((path, i) => new CareFolder(path, names[i], DuplicateFolderText(path), !_duplicateOffFolders.Contains(path),
            f => SetDuplicateFolderOn(f.Key, f.IsOn)))]);
        _duplicateCare.CanPick = CanChangeDuplicateFolders;

        // 変わったときだけ入れ替える（進み具合が変わるたびに作り直すと、押している途中のチェックが消える）
        static void Fill(CareCard card, IReadOnlyList<CareFolder> folders)
        {
            if (card.Folders.Select(f => (f.Key, f.Text, f.ToolTip, f.IsOn)).SequenceEqual(folders.Select(f => (f.Key, f.Text, f.ToolTip, f.IsOn))))
                return;
            card.Folders = folders;
        }
    }

    /// <summary>カードの「＋ フォルダー…」: その場でフォルダーを選ぶ（重複は複数、バックアップは元と先）。</summary>
    [RelayCommand]
    private async Task AddCareFolderAsync(CareCard? card)
    {
        if (card == _duplicateCare)
            await AddDuplicateFolderCommand.ExecuteAsync(null);
        else if (card == _backupCare)
            await AddMirrorCommand.ExecuteAsync(null);
        RefreshCare();
    }
}
