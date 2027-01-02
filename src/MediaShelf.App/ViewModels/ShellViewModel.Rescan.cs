using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.App.Services;
using System.IO;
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

    /// <summary>いちばん最後の走査が、中止も失敗もせずに終わった。</summary>
    private bool _scanFinished;

    /// <summary>
    /// 走査を頼む入口。ほかの走査をしていれば、終わるのを待ってから始める（<see cref="ScanAllCommand"/> をじかに呼ぶと、
    /// 前の走査が中止されて範囲だけが入れ替わる）。folders はルートの Id → 読むフォルダー、only は走査するルート（どちらも null ならすべて）。
    /// 終わりまで走査したら true。
    /// </summary>
    private async Task<bool> ScanAsync(Dictionary<string, IReadOnlyList<string>>? folders = null, IEnumerable<string>? only = null, string? auto = null)
    {
        while (IsScanning)
        {
            if (ScanAllCommand.ExecutionTask is { IsCompleted: false } running)
            {
                try
                {
                    await running;
                }
                catch (Exception)
                {
                    // 前の走査がどう終わっても（失敗は前の走査を始めた側が知らせる）、こちらの走査はする
                }
            }
            else
                await Task.Delay(200);
        }
        _scanFolders = folders;
        _scanOnly = only is not null ? [.. only] : folders is not null ? [.. folders.Keys] : null;
        _autoRefreshName = auto;
        await ScanAllCommand.ExecuteAsync(null);
        return _scanFinished;
    }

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

    /// <summary>フォルダーの自動のタグを外したか（settings.json の AutoTagsRemoved）。</summary>
    private bool _autoTagsRemoved;

    /// <summary>
    /// フォルダー名・ファイル名から自動で付けたタグを、最初の起動で一度だけ作品から外す（2026-11-24 ユーザー希望「フォルダーによる自動タグ付けは削除し、既存のも削除してほしい」。
    /// 自動のタグを付けるのは v2.15.0 でやめた）。一覧を読む前に呼ぶ。外した数を返す。
    /// </summary>
    public async Task<int> RemoveAutoTagsOnceAsync()
    {
        if (_autoTagsRemoved)
            return 0;
        int count;
        try
        {
            StatusText = "フォルダーから自動で付けたタグを外しています…";
            count = await Task.Run(_library.RemoveAutoTags);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            StatusText = "";
            return 0; // 次の起動でまた試す
        }
        _autoTagsRemoved = true;
        _tagOrigins = null;
        SaveSettings();
        StatusText = count > 0 ? $"フォルダーから自動で付けたタグ {count:N0} 件を作品から外しました" : "";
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

    /// <summary>メディアの拡張子の版（settings.json）。1: zip を入れたメディアに rar・7z、cbz を入れたメディアに cbr・cb7 を足した（2026-11-28）。</summary>
    private int _mediaFormatsVersion;

    public const int CurrentMediaFormatsVersion = 1;

    /// <summary>
    /// RAR・7z を ZIP と同じ書庫として読むようにした版（2026-11-28 ユーザー「MediaShelfってrarひらけない？」→「すすめて」。ADR 0009）の最初の起動で、
    /// zip を入れたメディアに rar・7z、cbz を入れたメディアに cbr・cb7 を一度だけ足す（ZIP と同じメディアに出す。要らなければメディアの設定で外せる）。
    /// 前の版では RAR・7z のファイルを作品にしていなかったので、すべてのルートに走査し直しの印も付ける（起動の最後の
    /// <see cref="ResumePendingRescansAsync"/> で走査する。途中で閉じたら次の起動で続ける）。一覧を読む前に呼ぶ。足したメディアの数を返す。
    /// </summary>
    public async Task<int> AddArchiveFormatsOnceAsync()
    {
        if (_mediaFormatsVersion >= CurrentMediaFormatsVersion)
            return 0;
        int count;
        List<string> roots;
        try
        {
            (count, roots) = await Task.Run(() => (_library.AddArchiveFormatsToMedia(), _library.GetRoots().Select(r => r.Root.Id).ToList()));
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return 0; // 次の起動でまた試す
        }
        if (roots.Count > 0)
        {
            MarkRescan(roots);
            _rescanReason = "RAR・7z のファイルを作品にするため";
        }
        _mediaFormatsVersion = CurrentMediaFormatsVersion;
        SaveSettings();
        if (count > 0)
            ReloadMedia(); // 覚えているメディアの定義を読み直す（読み直さないと、次の起動まで RAR・7z がメディアに出ない）
        return count;
    }

    /// <summary>まだ走査し終えていないルート（印のあるルートと、形式を付けたあと走査していないルート）。</summary>
    public IReadOnlyList<string> RootsNeedingRescan() =>
        [.. _pendingRescans.Union(_library.GetRootsNeedingRescan()).Distinct()];

    /// <summary>起動の最後に走査し直す理由（画面の下に出す。null ならフォルダーの形式の変更）。</summary>
    private string? _rescanReason;

    /// <summary>
    /// 起動したとき: 形式・音楽フォルダーを変えたあと（と、RAR・7z を読めるようにした版の最初の起動のあと）走査し終えていないルートだけを走査する
    /// （つながっていないルートは次に持ち越す）。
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
        if (await ScanAsync(only: roots))
            StatusText = $"{_rescanReason ?? "フォルダーの形式の変更を反映するため"}、{string.Join("・", names)}を走査しました。" + StatusText;
        _rescanReason = null;
    }

    // ---- 今の画面の再走査 ----
    // 2026-11-11 ユーザー希望「メディアごとに再捜査できるようにボタンをつけてほしい」「走査するときはそのメディアだけを対象にして。全部走査しないで」。
    // 同日「現在開いている画面に表示されてるメディアを対象にするように」: ホーム・メディア別の一番上はすべて、メディア（メディア別のカードの中も）はその対象フォルダー、
    // 作者別は作者のフォルダー（作者の画面ならその作者だけ）、フォルダーの画面は開いているフォルダー、タグから出した一覧は並んでいる作品のフォルダー。

    /// <summary>今の画面で走査し直す範囲（名前と、ルートの Id → 読むフォルダー。フォルダーが null ならルート全体）。走査できない画面なら null。</summary>
    /// <param name="few">説明に出す分だけでよい（一覧の全作品をたどらない）。</param>
    private (string Name, Dictionary<string, IReadOnlyList<string>?> Roots)? RescanScope(bool few = false)
    {
        var known = _roots.Where(r => r.State == RootState.Online).Select(r => r.Root.Id).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, IReadOnlyList<string>?> All() => known.ToDictionary(id => id, _ => (IReadOnlyList<string>?)null, StringComparer.Ordinal);
        (string, Dictionary<string, IReadOnlyList<string>?>)? Folders(string name, IEnumerable<(string RootId, string Path)> folders)
        {
            var map = folders.Where(f => known.Contains(f.RootId)).Distinct().Take(few ? 6 : int.MaxValue)
                .GroupBy(f => f.RootId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>?)[.. g.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase)], StringComparer.Ordinal);
            return map.Count == 0 ? null : (name, map);
        }
        (string, Dictionary<string, IReadOnlyList<string>?>)? Media(MediaShelf.Core.Model.MediaDefinition media) =>
            Folders($"「{media.Name}」", media.Folders.Select(f => (f.RootId, f.RelativePath)));

        if (known.Count == 0)
            return null;
        // 2026-11-21 ユーザー希望「新着の整理で走査できるようにしてほしい」: 新着の整理（要確認のタブも）は新着の整理のフォルダーだけ。
        // どのフォルダーを読むかはディスクを見て決めるので（まだ作品のない @tmp も読む）、ここでは空の一覧にしておき、走査を始めるときに InboxFolders で決める
        if (IsInboxPage || SelectedNav?.Host == "新着の整理")
            return (InboxScopeName, known.ToDictionary(id => id, _ => (IReadOnlyList<string>?)[], StringComparer.Ordinal));
        if (IsHomePage)
            return ("すべて", All());
        if (IsAuthorsPage)
            return Folders("すべての作者", AuthorFolderList(null));
        if (IsAuthorView)
            return Folders($"作者「{AuthorViewName}」", AuthorPageWorks().Select(w => (w.Work.RootId, w.FolderPath)).Distinct());
        if (!IsGalleryPage)
            return null;
        if (IsTagJump || IsTagView || IsCollectionView)
            return Folders("並んでいる作品", _filtered.Select(r => (r.Work.RootId, ParentFolder(r.Work.SourcePath))));
        if (CurrentMedia is { } media)
            return Media(media);
        if (IsFolderMode)
        {
            // 2026-11-13: PC のフォルダーを見る。登録したフォルダーの中なら、そのフォルダーをライブラリに読み直せる。
            // 2026-11-22: 走査する範囲（メディアの対象フォルダー・新着の整理）と重ならないフォルダー（R18 にしただけのフォルダーなど）では出さない
            if (!_location.IsDisk || LibraryLocationOf(_location.Path) is not { RootId: { } rootId } library || !OverlapsScanScope(rootId, library.Path))
                return null;
            return Folders($"「{DiskName(_location.Path)}」", [(rootId, library.Path)]);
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

    /// <summary>
    /// 作者のフォルダー（key が null ならすべての作者。@tmp のまだ登録していない人は、すべての作者には入れない）。
    /// shared なら、作者のフォルダーに入っていない作品の、置いてある所も（ほかの作者の作品もある）。
    /// </summary>
    private IEnumerable<(string RootId, string Path)> AuthorFolderList(string? key, bool shared = false) =>
        (key is not null ? WorksOfAuthor(FolderAuthorKey(key))
            : HasCurrentAuthorIndex ? _authorIndex!.Where(a => !IsTmpAuthorKey(a.Key)).SelectMany(a => a.Value)
            : _allWorks.Select(w => AuthorFolders.Find(w.SourcePath) is { } folder ? new AuthorWork(w, "", folder.Path) : default).Where(w => w.Work is not null))
        .Where(w => shared || !w.IsShared).Select(w => (w.Work.RootId, w.FolderPath)).Distinct();

    /// <summary>再走査のボタンを出すか（走査できる画面で、走査中でない）。</summary>
    public bool ShowRescanMedia => !IsScanning && RescanScope(few: true) is not null;

    public string RescanMediaToolTip => RescanScope(few: true) is { } scope
        ? scope.Name == InboxScopeName ? "新着の整理のフォルダー（@tmp と、新着の整理にしたフォルダー）だけを走査し直す"
        : scope.Roots.Values.All(v => v is null) ? (scope.Name == "すべて" ? "すべての登録フォルダーを走査し直す" : $"{scope.Name}の登録フォルダーを走査し直す")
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
        if (scope.Name == InboxScopeName)
        {
            await RescanInboxAsync();
            return;
        }
        await ScanAsync(scope.Roots.Where(r => r.Value is not null).ToDictionary(r => r.Key, r => r.Value!, StringComparer.Ordinal), scope.Roots.Keys);
    }

    private const string InboxScopeName = "新着の整理";

    /// <summary>
    /// 新着の整理のフォルダーだけを走査し直す（2026-11-21）。読むのは、つながっているルートの @tmp（ルートとメディアの対象フォルダーのすぐ下）・
    /// 新着の整理にしたフォルダー・すでに新着の整理の作品があるフォルダー。ディスクを見るのは画面のスレッドの外。
    /// </summary>
    private async Task RescanInboxAsync()
    {
        var known = _allWorks.Where(w => w.Policy.Handling == FolderHandling.Inbox && w.Policy.HandlingFrom is not null)
            .GroupBy(w => w.RootId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(w => w.Policy.HandlingFrom!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.Ordinal);
        var roots = _roots.Where(r => r.State == RootState.Online).ToList();
        var folders = await Task.Run(() => roots
            .Select(r => (r.Root.Id, Folders: _library.InboxFolders(r, known.GetValueOrDefault(r.Root.Id) ?? [])))
            .Where(x => x.Folders.Count > 0)
            .ToDictionary(x => x.Id, x => x.Folders, StringComparer.Ordinal));
        if (folders.Count == 0)
        {
            StatusText = "新着の整理のフォルダーが見つかりません。登録したフォルダーやメディアの対象フォルダーのすぐ下に「@tmp」フォルダーを作ると、そこが新着の整理になります";
            return;
        }
        await ScanAsync(folders);
    }

    /// <summary>
    /// 起動したとき: 前の版がまとめ方で丸ごと 1 作品にした @tmp の作者のフォルダーが残っていれば、新着の整理のフォルダーだけを走査し直して、
    /// 中の動画などを 1 つずつの作品にする（2026-12-15）。走査すれば残らないので、次の起動では何もしない。
    /// </summary>
    public async Task SplitGroupedInboxFoldersAsync()
    {
        var online = _roots.Where(r => r.State == RootState.Online).Select(r => r.Root.Id).ToHashSet(StringComparer.Ordinal);
        if (IsScanning || !_allWorks.Any(w => IsGroupedInboxFolder(w) && online.Contains(w.RootId)))
            return;
        await RescanInboxAsync();
    }

    /// <summary>作品のまとめ方の版（settings.json）。1: pixiv の何枚かの作品を 1 作品にする（2026-12-20）。2: 版のフォルダーを持つ音声作品も（2026-12-25）。3: 番号のそろった曲も（2027-01-02）。4: 本編・台本などに分かれた音声作品も（同じ日）。</summary>
    private int _postRulesVersion;

    public const int CurrentPostRulesVersion = 4;

    /// <summary>
    /// 起動したとき: 1 枚ずつの作品になっている pixiv の作品と、版のフォルダー（SEあり・なしなど）ごとに分かれている音声作品があれば、
    /// そのフォルダーだけを一度走査し直して 1 作品にする。つながっていないルートの分は、次の起動に持ち越す。
    /// </summary>
    public async Task GroupSplitWorksOnceAsync()
    {
        if (_postRulesVersion >= CurrentPostRulesVersion || IsScanning || IsDetachedWindow)
            return;
        var works = _allWorks;
        var online = _roots.Where(r => r.State == RootState.Online).Select(r => r.Root.Id).ToHashSet(StringComparer.Ordinal);
        var since = _postRulesVersion;
        var folders = await Task.Run(() => (since < 1 ? SplitPixivPosts(works) : []).Concat(since < 2 ? SplitAudioWorks(works) : []).Concat(since < 3 ? SplitTracks(works) : []).Concat(SplitParts(works)).Distinct()
            .GroupBy(x => x.RootId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(x => x.Folder)], StringComparer.Ordinal));
        var ready = folders.Where(f => online.Contains(f.Key)).ToDictionary(StringComparer.Ordinal);
        if (ready.Count > 0)
        {
            if (!await ScanAsync(ready))
                return; // 次の起動で続ける
            StatusText = "分かれていた作品を、1 つの作品にまとめました。" + StatusText;
        }
        if (ready.Count < folders.Count)
            return;
        _postRulesVersion = CurrentPostRulesVersion;
        SaveSettings();
    }

    /// <summary>1 枚ずつの作品になっている pixiv の作品のフォルダー。</summary>
    private static IEnumerable<(string RootId, string Folder)> SplitPixivPosts(IReadOnlyList<WorkSummary> works) =>
        works.Where(w => w.Unit == WorkUnit.File && w.Kind == MediaKind.Image && w.Availability == Availability.Online && w.SourcePath.Contains("_p", StringComparison.Ordinal))
            .Select(w => (w.RootId, Folder: Path.GetDirectoryName(w.SourcePath) ?? "", Saved: FolderFormats.PixivSaved(Path.GetFileNameWithoutExtension(w.SourcePath))))
            .Where(x => x.Saved is not null)
            .GroupBy(x => (x.RootId, x.Folder, x.Saved!.Value.Key))
            .Where(g => g.Skip(1).Any())
            .Select(g => (g.Key.RootId, g.Key.Folder));

    /// <summary>版のフォルダーが 2 つ以上、別々の作品（1 曲ずつか、版ごと）になっているフォルダー。音楽フォルダーの曲は、1 曲ずつのまま。</summary>
    private static IEnumerable<(string RootId, string Folder)> SplitAudioWorks(IReadOnlyList<WorkSummary> works) =>
        works.Where(w => w.Kind == MediaKind.Audio && w.Availability == Availability.Online && w.Reason != MediaShelf.Scanning.WorkDetector.MusicTrackReason)
            .Select(w => (w.RootId, Version: w.Unit == WorkUnit.File ? Path.GetDirectoryName(w.SourcePath) ?? "" : w.SourcePath)).Distinct()
            .Where(x => MediaShelf.Scanning.WorkDetector.IsVersionFolder(Path.GetFileName(x.Version)))
            .GroupBy(x => (x.RootId, Folder: Path.GetDirectoryName(x.Version) ?? ""))
            .Where(g => g.Key.Folder.Length > 0 && g.Skip(1).Any())
            .Select(g => (g.Key.RootId, g.Key.Folder));

    /// <summary>番号のそろった曲（「1引っ越し」「2初出勤」…）が、1 曲ずつの作品になっているフォルダー（2027-01-02）。</summary>
    private static IEnumerable<(string RootId, string Folder)> SplitTracks(IReadOnlyList<WorkSummary> works) =>
        works.Where(w => w.Kind == MediaKind.Audio && w.Unit == WorkUnit.File && w.Availability == Availability.Online && w.Reason != MediaShelf.Scanning.WorkDetector.MusicTrackReason)
            .GroupBy(w => (w.RootId, Folder: Path.GetDirectoryName(w.SourcePath) ?? ""))
            .Where(g => g.Key.Folder.Length > 0 && MediaShelf.Scanning.WorkDetector.HaveRunningNumbers(g.Select(w => Path.GetFileNameWithoutExtension(w.SourcePath))))
            .Select(g => (g.Key.RootId, g.Key.Folder));

    /// <summary>「本編」「台本」などのフォルダーが、外側のフォルダーの作品ではなく、別々の作品になっているフォルダー（2027-01-02）。</summary>
    private static IEnumerable<(string RootId, string Folder)> SplitParts(IReadOnlyList<WorkSummary> works)
    {
        static string FolderOf(WorkSummary w) => w.Unit == WorkUnit.File ? Path.GetDirectoryName(w.SourcePath) ?? "" : w.SourcePath;
        static string Above(string folder)
        {
            while (Path.GetFileName(folder) is { Length: > 0 } name && Path.GetDirectoryName(folder) is { Length: > 0 } parent
                && (MediaShelf.Scanning.WorkDetector.IsPartFolder(name) || MediaShelf.Scanning.WorkDetector.IsTitledWrapper(Path.GetFileName(parent), name))
                && (MediaShelf.Scanning.WorkDetector.IsPartFolder(Path.GetFileName(parent)) // 「1_wav」は、分類用のフォルダーと同じ形の名前
                    || !MediaShelf.Scanning.WorkDetector.IsShelfName(Path.GetFileName(parent)))) // 分類用・作者のフォルダーを丸ごと走査し直さない
                folder = parent;
            return folder;
        }
        var online = works.Where(w => w.Availability == Availability.Online && w.Unit != WorkUnit.Group).ToList();
        var audio = online.Where(w => w.Kind == MediaKind.Audio && w.Reason != MediaShelf.Scanning.WorkDetector.MusicTrackReason).Select(w => (w.RootId, Folder: FolderOf(w))).Distinct().ToList();
        // 曲は外側にじかにあって、台本の PDF などだけが分かれている作品
        var loose = audio.ToHashSet();
        var beside = online.Where(w => w.Kind != MediaKind.Audio && w.Unit == WorkUnit.File).Select(w => (w.RootId, Folder: FolderOf(w))).Distinct()
            .Select(x => (x.RootId, x.Folder, Above: Above(x.Folder))).Where(x => x.Above.Length < x.Folder.Length && loose.Contains((x.RootId, x.Above))).Select(x => (x.RootId, x.Above));
        return audio.Select(x => (x.RootId, x.Folder, Above: Above(x.Folder))).Where(x => x.Above.Length > 0 && x.Above.Length < x.Folder.Length).Select(x => (x.RootId, x.Above)).Concat(beside).Distinct();
    }

    private static bool IsGroupedInboxFolder(WorkSummary work) => work.Unit == WorkUnit.Folder
        && work.Reason is MediaShelf.Scanning.WorkDetector.GroupedFolderReason or MediaShelf.Scanning.WorkDetector.GroupedLeafReason
        && work.Availability == Availability.Online && MediaShelf.Scanning.WorkDetector.IsInTemp(work.SourcePath);

    private void RaiseRescanScope()
    {
        OnPropertyChanged(nameof(ShowRescanMedia));
        OnPropertyChanged(nameof(RescanMediaToolTip));
    }
}
