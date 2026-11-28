using MediaShelf.Core.Platform;
using MediaShelf.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>作者の画面のカード 1 枚（v1.15.0）。</summary>
public sealed record AuthorItem(string Key, string Name, int Count, IReadOnlyList<string> MediaLabels)
{
    /// <summary>カードの絵にする作品（作者の最初の作品）。</summary>
    public WorkRow? Cover { get; init; }

    public string CardSubtitle => $"{Count:N0} 件 · {string.Join("・", MediaLabels)}";
}

// ---- 作者（v1.15.0。2026-11-11 ユーザー希望「作者ごとにメディアを横断して確認できる機能も欲しい」）----
// 決定: 各メディアのフォルダーの中の「作者^名前」のフォルダーを、名前ごとに 1 人の作者としてつなぐ（Core の AuthorFolders）。
// 左の一覧の「作者」で作者のカードを並べ、開くと作者の画面: メディアのフォルダー（マンガ・アニメ…）のカードが並び、その中で作品を見る。
// 作者の画面は「作者」の中の画面（NavItem.Host = "作者"。左の一覧には出さない）で、作品の一覧とグループのカードのしくみをそのまま使う。
public sealed partial class ShellViewModel
{
    public const string AuthorsLabel = "作者別";

    /// <summary>メディアのカードが並ぶ画面（2026-11-11 まで「すべて」）。</summary>
    public const string MediaHubLabel = "メディア別";

    /// <summary>タグのカードが並ぶ画面（2026-11-11 まで「タグ」）。</summary>
    public const string TagsLabel = "タグ別";

    public bool IsAuthorsPage => SelectedNav is { IsAuthors: true };

    /// <summary>作者の画面（1 人の作者の作品）を見ている。</summary>
    public bool IsAuthorView => SelectedNav is { Host: AuthorsLabel };

    /// <summary>作者のカード（名前の順）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleAuthorItems), nameof(AuthorCountText))]
    public partial IReadOnlyList<AuthorItem> AuthorItems { get; private set; } = [];

    /// <summary>作者の画面の検索。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleAuthorItems))]
    public partial string AuthorSearchText { get; set; } = "";

    /// <summary>
    /// 作者のカードの画面（集めるを引き継ぐ前の作者別）に並べる作者。ほかの画面では空（2026-11-20 フリーズ対策 #2: アーティストの画面でも、
    /// 隠れているこの画面のカード（作者 160 人で 160 枚）を作者のカードを作り直すたびに作り直していて、15 万件で保存するたびに、窓全体の組み直しで 0.2〜0.3 秒止まっていた）。
    /// </summary>
    public IReadOnlyList<AuthorItem> VisibleAuthorItems
    {
        get
        {
            if (!IsAuthorCardsPage)
                return [];
            var typed = AuthorFolders.Key(AuthorSearchText ?? "");
            var group = AuthorGroup; // 2026-11-13: 左のツリーで選んだメディアの作者だけ
            return typed.Length == 0 && group == AllAuthorsGroup ? AuthorItems
                : AuthorItems.Where(a => InAuthorGroup(a, group) && (typed.Length == 0 || a.Key.Contains(typed, StringComparison.Ordinal))).ToList();
        }
    }

    public string AuthorCountText => $"{AuthorItems.Count:N0} 人";

    /// <summary>作者のフォルダー（ルート・パス）→ 作者の画面に出すメディアの名前。読み直すたびに作り直す。</summary>
    private readonly Dictionary<(string RootId, string Path), string> _authorMediaLabels = [];

    /// <summary>作者のカードを作り直す（作者の画面を開いたとき・作品を読み直したとき）。</summary>
    /// <returns>
    /// 作り直したら true（作品もメディアの設定も前と同じなら、前のままで false）。裏で作り始めたときも false で、できたら AuthorsRebuilt で知らせる。
    /// </returns>
    private bool BuildAuthors()
    {
        // 作品もメディアの設定も前と同じなら、前の索引とカードのまま
        // （2026-11-12 ユーザー指摘「作者別ページを開くと重い」: 開くたびに全作品から作り直していた）
        if (ReferenceEquals(_authorItemsWorks, _allWorks) && ReferenceEquals(_authorItemsMedia, _media))
            return false;
        if (HasCurrentAuthorIndex)
        {
            ApplyAuthorItems(); // 索引はもうある（作者の画面などで作った）: カードだけ作る
            return true;
        }
        if (SynchronizationContext.Current is not System.Windows.Threading.DispatcherSynchronizationContext)
        {
            // テスト（画面のスレッドでない。xUnit は自分の SynchronizationContext を置く）: その場で作る
            UiActivity.Mark("BuildAuthors");
            AuthorIndex();
            ApplyAuthorItems();
            return true;
        }
        // 2026-11-20 フリーズ対策 #2（仕様書 11.7）: 全作品（15 万件）から作者の索引・カード・未登録の作者を作るのは裏で行い、できたら差し替える。
        // そのあいだは前のカードのまま（初めて開いたときは空）。前は画面のスレッドで作っていて、作者別を開くと止まっていた（記録 2026-11-20 18:59 の 0.95 秒）
        if (IsBuildingCurrentAuthors)
            return false; // 裏で作っているところ
        _authorsBuild = BuildAuthorsLaterAsync(_allWorks, _media, _roots);
        return false;
    }

    /// <summary>裏で作っている作者の索引（もとにした作品の一覧・メディアの設定と、作る処理）。作っていなければ既定値。</summary>
    private (IReadOnlyList<WorkSummary>? Works, IReadOnlyList<MediaDefinition>? Media, Task<AuthorsSnapshot>? Snapshot) _authorsBuilding;

    private Task _authorsBuild = Task.CompletedTask;

    /// <summary>作者の索引を裏で作っている（できたら AuthorsRebuilt で知らせる）。</summary>
    public bool IsBuildingAuthors => _authorsBuilding.Snapshot is not null;

    /// <summary>今の作品の一覧とメディアの設定の索引を、裏で作っている。</summary>
    private bool IsBuildingCurrentAuthors =>
        _authorsBuilding.Snapshot is not null && ReferenceEquals(_authorsBuilding.Works, _allWorks) && ReferenceEquals(_authorsBuilding.Media, _media);

    /// <summary>裏で作っている作者のカードができるまで待つ（作者別の画面・テスト用。作っていなければすぐ終わる）。</summary>
    public Task WhenAuthorsBuilt() => _authorsBuild;

    private async Task BuildAuthorsLaterAsync(IReadOnlyList<WorkSummary> works, IReadOnlyList<MediaDefinition> media, IReadOnlyList<RootStatus> roots)
    {
        UiActivity.Mark("BuildAuthors"); // 2026-11-20 フリーズ対策の見張り（裏で作り始めた。#2）
        var build = Task.Run(() => AuthorsSnapshotOf(works, media, roots));
        _authorsBuilding = (works, media, build);
        AuthorsSnapshot snapshot;
        bool latest;
        using (BeginLoading("作者の一覧を作っています…"))
        {
            try
            {
                snapshot = await build;
            }
            finally
            {
                latest = ReferenceEquals(_authorsBuilding.Snapshot, build);
                if (latest)
                    _authorsBuilding = default;
            }
        }
        if (!ReferenceEquals(works, _allWorks) || !ReferenceEquals(media, _media))
        {
            // 作っているあいだに作品・メディアの設定が変わった: 作者別を見ていれば作り直す（あとから作り始めた分があれば、そちらが差し替える）
            if (latest && IsAuthorsPage && BuildAuthors())
                RaiseAuthorsRebuilt();
            return;
        }
        if (!HasCurrentAuthorIndex) // 作っているあいだに作者の詳しい欄などが待って受け取っていれば、もう入っている
            UseAuthorIndex(snapshot);
        ApplyAuthorItems();
        RaiseAuthorsRebuilt();
    }

    /// <summary>今の作者の索引から、作者のカードを作る（カードの絵の行は画面のスレッドで作る）。</summary>
    private void ApplyAuthorItems()
    {
        (_authorItemsWorks, _authorItemsMedia) = (_authorIndexSource, _authorIndexMedia);
        AuthorItems = [.. _authorItemSpecs.Select(a => new AuthorItem(a.Key, a.Name, a.Count, a.Labels) { Cover = RowFor(a.Cover) })];
    }

    /// <summary>作者のカード（AuthorItems）を作ったときの作品の一覧とメディアの設定（どちらも変わると別の一覧になる）。</summary>
    private IReadOnlyList<WorkSummary>? _authorItemsWorks;

    private IReadOnlyList<MediaDefinition>? _authorItemsMedia;

    /// <summary>
    /// 作者のフォルダーを、作者の画面でどのメディアとして出すか: そのフォルダーを含む、いちばん深い対象フォルダーのメディアの名前
    /// （隠していないメディア・自分のメディアを先に）。ルート全体を対象にしたメディアしかなければ、作者のフォルダーの親のフォルダーの名前（例 5_fan。
    /// Dlsite の中の「[サークル名] 作品名」は Dlsite の上のフォルダーの名前。例 6_voice）。
    /// </summary>
    private string AuthorMediaLabel(string rootId, AuthorFolder folder) => AuthorMediaLabelOf(rootId, folder, _media, _roots, _authorMediaLabels);

    /// <summary>AuthorMediaLabel を、メディアの設定・ルート・覚える先を渡して求める（裏のスレッドで作者の索引を作るときにも使う）。</summary>
    private static string AuthorMediaLabelOf(string rootId, AuthorFolder folder, IReadOnlyList<MediaDefinition> allMedia,
        IReadOnlyList<RootStatus> roots, Dictionary<(string RootId, string Path), string> labels)
    {
        if (labels.TryGetValue((rootId, folder.Path), out var cached))
            return cached;
        MediaDefinition? best = null;
        var bestLength = -1;
        foreach (var media in allMedia.OrderBy(m => m.Hidden).ThenBy(m => m.IsBuiltin))
        {
            foreach (var target in media.Folders)
            {
                var path = target.RelativePath.Trim('\\', '/');
                if (target.RootId != rootId || path.Length <= bestLength)
                    continue;
                if (path.Length == 0 || folder.Path.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))
                    (best, bestLength) = (media, path.Length);
            }
        }
        // 作者のフォルダーの親（Dlsite の中の「[サークル名] 作品名」は Dlsite の上。2026-11-29 ADR 0011）
        var holder = AuthorFolders.HolderOf(folder.Path);
        var parent = holder.Length == 0 ? "" : System.IO.Path.GetFileName(holder);
        var label = best is not null && (bestLength > 0 || parent.Length == 0) ? best.Name
            : parent.Length > 0 ? parent
            : roots.FirstOrDefault(r => r.Root.Id == rootId)?.Root.DisplayName ?? "";
        labels[(rootId, folder.Path)] = label;
        return label;
    }

    /// <summary>作者のカードを開く（ダブルクリック・Enter・「作品を見る」）: その作者の画面にする。</summary>
    [RelayCommand]
    private void OpenAuthor(AuthorItem? author)
    {
        if (author is null)
            return;
        OpenAuthorView(author.Key, author.Name);
    }

    /// <summary>作者のカードの右クリック「新しいタブで開く」。</summary>
    [RelayCommand]
    private void OpenAuthorInNewTab(AuthorItem? author)
    {
        if (author is not null)
            OpenAuthorNameInNewTab(author.Name);
    }

    /// <summary>作者の画面を新しいタブで開く（作者のカード・登録した作者の一覧の右クリック）。</summary>
    public void OpenAuthorNameInNewTab(string name) => AddTab(new ScreenTab { NavLabel = AuthorFolders.Prefix + name });

    /// <summary>作者のカードの右クリック「フォルダーを開く」: その作者のフォルダー（メディアごと。多くても 5 つまで）をエクスプローラーで開く。</summary>
    [RelayCommand]
    private void RevealAuthor(AuthorItem? author)
    {
        if (author is null)
            return;
        var (name, paths) = (author.Name, OnlineFolderPaths(AuthorFolderList(author.Key).Take(5)));
        // 2026-11-20 フリーズ対策 #3: 確かめと起動は裏で
        OpenInBackground(() => paths.Count(p => _opener.Open(p) == OpenResult.Opened),
            opened => opened > 0 ? $"「{name}」のフォルダーを開きました" : $"「{name}」のフォルダーを開けませんでした（ドライブが接続されていないかもしれません）");
    }

    /// <summary>作者のカードの右クリック「この作者を再走査」: その作者のフォルダーだけを走査し直す。</summary>
    [RelayCommand]
    private async Task RescanAuthorAsync(AuthorItem? author)
    {
        if (author is null || IsScanning)
            return;
        var online = _roots.Where(r => r.State == RootState.Online).Select(r => r.Root.Id).ToHashSet(StringComparer.Ordinal);
        var folders = AuthorFolderList(author.Key).Where(f => online.Contains(f.RootId))
            .GroupBy(f => f.RootId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(f => f.Path)], StringComparer.Ordinal);
        if (folders.Count == 0)
            return;
        _scanOnly = [.. folders.Keys];
        _scanFolders = folders;
        await ScanAllCommand.ExecuteAsync(null);
    }

    private void OpenAuthorView(string key, string name)
    {
        SelectedNav = AuthorNav(key, name);
    }

    /// <summary>作者の画面の項目。Label は「作者^名前」（ほかの項目の名前と重ならない。画面のタブが覚える）、TabLabel が名前。</summary>
    private static NavItem AuthorNav(string key, string name) =>
        new("", AuthorFolders.Prefix + name, "", w => AuthorFolders.Find(w.SourcePath) is { } folder && folder.Key == key,
            Host: AuthorsLabel, TabLabel: name);

    /// <summary>画面のタブが覚えた項目の名前（「作者^名前」）から作者の画面の項目を作る。作者の名前でなければ null。</summary>
    private static NavItem? AuthorNavFromLabel(string label) =>
        AuthorFolders.NameOf(label) is { } name ? AuthorNav(AuthorFolders.Key(name), name) : null;

    /// <summary>作者の画面の作者の名前（作者の画面でなければ空）。</summary>
    private string AuthorViewName => IsAuthorView ? SelectedNav!.TabLabel ?? "" : "";

    /// <summary>作者の画面の作品を、メディアのフォルダーのグループに分ける（いつもフォルダーにまとめる）。</summary>
    private void ApplyAuthorGrouping()
    {
        _effectiveGroupBy = MediaShelf.App.Services.GroupBy.Folder;
        foreach (var row in _filtered)
            row.GroupLabel = AuthorFolders.Find(row.Work.SourcePath) is { } folder ? AuthorMediaLabel(row.Work.RootId, folder) : "";
        Works = GroupInOrder(_filtered);
        if (_openGroup is not null && Works.Any(r => r.GroupLabel == _openGroup))
            Items = [.. Works.Where(r => r.GroupLabel == _openGroup)];
        else
        {
            _openGroup = null;
            Items = BuildGroupCards();
        }
        RaiseGroupState();
    }

    /// <summary>作者の名前で作者の画面を開く（画面書き出し・テスト用）。</summary>
    public void OpenAuthorByName(string name) => OpenAuthorView(AuthorFolders.Key(name), name.Trim());

    /// <summary>作者の画面から作者のカードへ戻る。</summary>
    private void CloseAuthorView()
    {
        if (_nav.FirstOrDefault(n => n.IsAuthors) is { } authors)
            SelectedNav = authors;
    }
}
