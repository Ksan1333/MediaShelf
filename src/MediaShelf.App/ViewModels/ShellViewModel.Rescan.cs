using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// v0.52.0: 作品の分け方が変わる設定（フォルダーの形式・音楽フォルダー）のあとの走査を、途中で終わっても次の起動で続ける
// （2026-10-30 ユーザー指摘「ファンのやつはファイル名をもとにグルーピングしてほしい」: 形式を付けたあとの走査が終わらず、
// 5 万枚の画像が 1 枚ずつの作品のままだった）。走査し終えたルートは印を外す。
public sealed partial class ShellViewModel
{
    /// <summary>走査し直す必要のあるルート（settings.json に残し、走査を終えたら外す）。</summary>
    private readonly HashSet<string> _pendingRescans = new(StringComparer.Ordinal);

    /// <summary>次の「すべて再走査」で走査するルート（null ならすべて）。</summary>
    private HashSet<string>? _scanOnly;

    /// <summary>走査し直すまで残す印を付ける（設定を変えた直後。走査が途中で終わったら次の起動で続ける）。</summary>
    private void MarkRescan(IEnumerable<string> rootIds)
    {
        var count = _pendingRescans.Count;
        _pendingRescans.UnionWith(rootIds);
        if (_pendingRescans.Count != count)
            SaveSettings();
    }

    /// <summary>名前の読み取りの規則の版（settings.json）。上げたら起動のときに一度だけ DB の上でタイトルを読み直す。</summary>
    private int _titleRulesVersion;

    /// <summary>1: 品番をタイトルに残す（v1.14.1。2026-11-11 ユーザー指摘「タイトルからコードを消してる？やめてほしい」）。</summary>
    public const int CurrentTitleRulesVersion = 1;

    /// <summary>
    /// 読み取りの規則を変えたあとの最初の起動で、前に取り込んだ作品のタイトルを読み直す（ディスクは走査しない）。一覧を読む前に呼ぶ。
    /// 読み直した数を返す。
    /// </summary>
    public async Task<int> RefreshTitlesOnceAsync()
    {
        if (_titleRulesVersion >= CurrentTitleRulesVersion)
            return 0;
        int count;
        try
        {
            count = await Task.Run(_library.RefreshProductCodeTitles);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return 0; // 次の起動でまた試す
        }
        _titleRulesVersion = CurrentTitleRulesVersion;
        SaveSettings();
        return count;
    }

    /// <summary>まだ走査し終えていないルート（印のあるルートと、形式を付けたあと走査していないルート）。</summary>
    public IReadOnlyList<string> RootsNeedingRescan() =>
        [.. _pendingRescans.Union(_library.GetRootsNeedingRescan()).Distinct()];

    /// <summary>
    /// 起動したとき: 形式・音楽フォルダーを変えたあと走査し終えていないルートだけを走査する（つながっていないルートは次に持ち越す）。
    /// </summary>
    public async Task ResumePendingRescansAsync()
    {
        if (IsScanning)
            return;
        var roots = await Task.Run(RootsNeedingRescan);
        if (roots.Count == 0)
            return;
        MarkRescan(roots);
        var names = (await Task.Run(_library.GetRoots)).Where(r => roots.Contains(r.Root.Id)).Select(r => $"「{r.Root.DisplayName}」").ToList();
        _scanOnly = [.. roots];
        await ScanAllCommand.ExecuteAsync(null);
        if (!StatusText.StartsWith("走査を中止", StringComparison.Ordinal))
            StatusText = $"フォルダーの形式の変更を反映するため、{string.Join("・", names)}を走査しました。" + StatusText;
    }

    // ---- メディアごとの再走査（2026-11-11 ユーザー希望「メディアごとに再捜査できるようにボタンをつけてほしい」）----

    /// <summary>今見ているメディアの対象フォルダーがある登録フォルダー（ルート）。</summary>
    private HashSet<string> CurrentMediaRoots() =>
        CurrentMedia is { } media ? media.Folders.Select(f => f.RootId).Where(id => _roots.Any(r => r.Root.Id == id)).ToHashSet(StringComparer.Ordinal) : [];

    /// <summary>再走査のボタンを出すか（メディアを見ていて、対象フォルダーがあり、走査中でない）。</summary>
    public bool ShowRescanMedia => IsGalleryPage && !IsInboxPage && !IsScanning && CurrentMediaRoots().Count > 0;

    public string RescanMediaToolTip => CurrentMedia is { } media
        ? $"「{media.Name}」のフォルダーがある登録フォルダー（{string.Join("・", _roots.Where(r => CurrentMediaRoots().Contains(r.Root.Id)).Select(r => r.Root.DisplayName))}）を走査し直す"
        : "";

    /// <summary>今見ているメディアのフォルダーがある登録フォルダーだけを走査し直す。</summary>
    [RelayCommand]
    private async Task RescanMediaAsync()
    {
        var roots = CurrentMediaRoots();
        if (IsScanning || roots.Count == 0)
            return;
        _scanOnly = roots;
        await ScanAllCommand.ExecuteAsync(null);
    }
}
