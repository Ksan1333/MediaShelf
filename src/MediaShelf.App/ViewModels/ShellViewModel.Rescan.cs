using MediaShelf.Core.Catalog;
using MediaShelf.App.Services;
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

    /// <summary>次の走査で、ルートの中のこのフォルダーだけを読む（ルートの Id → ルートからの相対パス。v1.15.0 メディアの再走査）。</summary>
    private Dictionary<string, IReadOnlyList<string>>? _scanFolders;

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

    /// <summary>走査の範囲の版（settings.json）。1: メディアの対象フォルダーと新着の整理だけを走査する（2026-11-12）。</summary>
    private int _scanScopeVersion;

    public const int CurrentScanScopeVersion = 1;

    /// <summary>
    /// 走査の範囲を絞った版の最初の起動で、範囲の外（どのメディアの対象フォルダーにも新着の整理にもない）作品をライブラリから外す。ディスクは走査しない。
    /// 2026-11-12 ユーザー指示「あくまでも走査するのは各メディアで登録したフォルダかつ有効なメディアのみとしてください」（メディア別に「その他」が出ていた）。
    /// つながっていないルートの分は、次に走査したときに外す。
    /// </summary>
    public async Task<int> RemoveOutsideScopeOnceAsync()
    {
        if (_scanScopeVersion >= CurrentScanScopeVersion)
            return 0;
        int count;
        try
        {
            count = await Task.Run(_library.RemoveWorksOutsideScope);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return 0; // 次の起動でまた試す
        }
        _scanScopeVersion = CurrentScanScopeVersion;
        SaveSettings();
        if (count > 0)
            StatusText = $"メディアの対象フォルダーの外にあった作品 {count:N0} 件をライブラリから外しました（ファイルはそのままです）";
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

    // ---- 今の画面の再走査 ----
    // 2026-11-11 ユーザー希望「メディアごとに再捜査できるようにボタンをつけてほしい」「走査するときはそのメディアだけを対象にして。全部走査しないで」。
    // 同日「現在開いている画面に表示されてるメディアを対象にするように」: ホーム・メディア別の一番上はすべて、メディア（メディア別のカードの中も）はその対象フォルダー、
    // 作者別は作者のフォルダー（作者の画面ならその作者だけ）、フォルダーの画面は開いているフォルダー、タグから出した一覧は並んでいる作品のフォルダー。

    /// <summary>今の画面で走査し直す範囲（名前と、ルートの Id → 読むフォルダー。フォルダーが null ならルート全体）。走査できない画面なら null。</summary>
    private (string Name, Dictionary<string, IReadOnlyList<string>?> Roots)? RescanScope()
    {
        var known = _roots.Where(r => r.State == RootState.Online).Select(r => r.Root.Id).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, IReadOnlyList<string>?> All() => known.ToDictionary(id => id, _ => (IReadOnlyList<string>?)null, StringComparer.Ordinal);
        (string, Dictionary<string, IReadOnlyList<string>?>)? Folders(string name, IEnumerable<(string RootId, string Path)> folders)
        {
            var map = folders.Where(f => known.Contains(f.RootId))
                .GroupBy(f => f.RootId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>?)[.. g.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase)], StringComparer.Ordinal);
            return map.Count == 0 ? null : (name, map);
        }
        (string, Dictionary<string, IReadOnlyList<string>?>)? Media(MediaShelf.Core.Model.MediaDefinition media) =>
            Folders($"「{media.Name}」", media.Folders.Select(f => (f.RootId, f.RelativePath)));

        if (known.Count == 0 || IsInboxPage)
            return null;
        if (IsHomePage)
            return ("すべて", All());
        if (IsAuthorsPage)
            return Folders("すべての作者", AuthorFolderList(null));
        if (IsAuthorView)
            return Folders($"作者「{AuthorViewName}」", AuthorFolderList(AuthorFolders.Key(AuthorViewName)));
        if (!IsGalleryPage)
            return null;
        if (IsTagJump || IsTagView)
            return Folders("並んでいる作品", _filtered.Select(r => (r.Work.RootId, ParentFolder(r.Work.SourcePath))));
        if (CurrentMedia is { } media)
            return Media(media);
        if (IsFolderMode)
        {
            if (_location.RootId is not { } rootId)
                return ("すべて", All());
            var leaf = System.IO.Path.GetFileName(_location.Path);
            var title = leaf.Length > 0 ? leaf : _roots.FirstOrDefault(r => r.Root.Id == rootId)?.Root.DisplayName ?? "";
            return Folders($"「{title}」", [(rootId, _location.Path)]);
        }
        if (SelectedNav is { Label: MediaHubLabel })
        {
            if (_openMedia is { } id && id != OtherMediaId && ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == id)?.Media is { } open)
                return Media(open);
            return ("すべて", All());
        }
        return null;
    }

    private static string ParentFolder(string sourcePath)
    {
        var slash = sourcePath.TrimEnd('\\').LastIndexOf('\\');
        return slash < 0 ? "" : sourcePath[..slash];
    }

    /// <summary>作者のフォルダー（key が null ならすべての作者）。</summary>
    private IEnumerable<(string RootId, string Path)> AuthorFolderList(string? key) =>
        key is not null && IsTmpAuthorKey(key)
        ? (AuthorIndex().GetValueOrDefault(key) ?? []).Select(w => (w.Work.RootId, w.FolderPath)).Distinct() // まだ登録していない作者（@tmp\名前）
        : _allWorks.Select(w => (w.RootId, Folder: AuthorFolders.Find(w.SourcePath)))
            .Where(x => x.Folder is not null && (key is null || x.Folder.Key == key))
            .Select(x => (x.RootId, x.Folder!.Path))
            .Distinct();

    /// <summary>再走査のボタンを出すか（走査できる画面で、走査中でない）。</summary>
    public bool ShowRescanMedia => !IsScanning && RescanScope() is not null;

    public string RescanMediaToolTip => RescanScope() is { } scope
        ? scope.Roots.Values.All(v => v is null) ? (scope.Name == "すべて" ? "すべての登録フォルダーを走査し直す" : $"{scope.Name}の登録フォルダーを走査し直す")
        : $"{scope.Name}のフォルダーだけを走査し直す（{string.Join("・", scope.Roots.SelectMany(r => r.Value!.Take(5).Select(p => Describe(r.Key, p))).Take(5))}{(scope.Roots.Values.Sum(v => v?.Count ?? 0) > 5 ? " ほか" : "")}）"
        : "";

    private string Describe(string rootId, string path) =>
        _roots.FirstOrDefault(r => r.Root.Id == rootId) is { } root ? path.Length == 0 ? root.Root.DisplayName : root.Root.DisplayName + "\\" + path : path;

    /// <summary>今の画面に出ているものだけを走査し直す（範囲は <see cref="RescanScope"/>）。登録フォルダーのほかの場所は読まない。</summary>
    [RelayCommand]
    private async Task RescanMediaAsync()
    {
        if (IsScanning || RescanScope() is not { } scope)
            return;
        _scanOnly = [.. scope.Roots.Keys];
        _scanFolders = scope.Roots.Where(r => r.Value is not null).ToDictionary(r => r.Key, r => r.Value!, StringComparer.Ordinal);
        await ScanAllCommand.ExecuteAsync(null);
    }

    private void RaiseRescanScope()
    {
        OnPropertyChanged(nameof(ShowRescanMedia));
        OnPropertyChanged(nameof(RescanMediaToolTip));
    }
}
