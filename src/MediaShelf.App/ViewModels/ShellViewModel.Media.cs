using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// メディアの定義（v0.54.0。docs/design/media-definitions.md §9 の段階 1）。左の一覧の「ライブラリ」を、固定の
/// 「動画・アニメ・マンガ・音声・ゲーム・画像」から、DB のメディアの定義の並びで作る（D1: アニメは無い、D2: マンガはドキュメント、
/// D3: 写真は画像）。設定の「メディア」で名前・アイコン・並び順・左の一覧に出すかを変える。
/// v0.55.0（段階 2）: 作品は対象フォルダーと拡張子で振り分ける（MediaMatcher。複数のメディアに出る D12）。自分のメディアを足す・消す、
/// 対象フォルダー・拡張子・まとめ方（フォルダーに付ける D16）の編集。どのメディアにも入らない作品は「要確認」に出す。
/// </summary>
public partial class ShellViewModel
{
    private IReadOnlyList<MediaDefinition> _media = [];

    private IReadOnlyList<MediaMatcher> _matchers = [];

    /// <summary>どれかのメディア（隠したものも含む）に入る作品か。メディアを読めていなければ true（要確認をあふれさせない）。</summary>
    private bool IsInAnyMedia(WorkSummary work) => _matchers.Count == 0 || _matchers.Any(m => m.Contains(work));

    /// <summary>v0.48.0 の「標準の項目」（設定の LibraryItems）の名前と、基本メディアの対応。</summary>
    private static readonly (string Label, string Key)[] LegacyLibraryItems =
    [
        ("動画", BuiltinMedia.Video), ("マンガ", BuiltinMedia.Document), ("音声", BuiltinMedia.Audio),
        ("ゲーム", BuiltinMedia.Game), ("画像", BuiltinMedia.Image),
    ];

    /// <summary>設定の「メディア」の行（左の一覧と同じ並び）。</summary>
    public IReadOnlyList<MediaRow> MediaRows { get; private set; } = [];

    /// <summary>
    /// DB から読み、v0.48.0 の設定（LibraryItems）があれば「左の一覧に出す」に読み替える（一度だけ）。読み替えたら true（設定を保存し直す）。
    /// </summary>
    private bool LoadMedia(ViewSettings view)
    {
        var migrated = false;
        if (_library is null) // 画面の部品だけを試すテスト
        {
            ApplyMedia();
            return false;
        }
        try
        {
            var media = _library.GetMediaDefinitions();
            if (view.LibraryItems is { } shown)
            {
                foreach (var (label, key) in LegacyLibraryItems)
                {
                    if (media.FirstOrDefault(m => m.BuiltinKey == key) is { } definition && definition.Hidden == shown.Contains(label))
                        _library.UpdateMediaDefinition(definition.Id, definition.Name, definition.Icon, !shown.Contains(label));
                }
                media = _library.GetMediaDefinitions();
                migrated = true;
            }
            _media = media;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            _media = []; // 読めなければ「すべて」だけ（次の操作で読み直す）
        }
        ApplyMedia();
        return migrated;
    }

    /// <summary>左の一覧のメディアの項目を作り直す。開いていた項目は同じメディアを選び直す（隠したら「すべて」）。</summary>
    private void ApplyMedia()
    {
        var selected = SelectedNav;
        var names = new Dictionary<string, string>(StringComparer.Ordinal); // Id → 前の名前
        foreach (var old in _nav.Where(n => n.IsMedia).ToList())
        {
            names[old.Media!.Id] = old.Label;
            _nav.Remove(old);
        }
        var at = _nav.ToList().FindIndex(n => n.Label == MediaHubLabel) + 1;
        _matchers = _media.Select(m => new MediaMatcher(m)).ToList();
        foreach (var matcher in _matchers)
        {
            var media = matcher.Media;
            _nav.Insert(at++, new NavItem("ライブラリ", media.Name, media.Glyph, matcher.Contains, Media: media));
        }
        FollowRenamedMedia(_media.Where(m => names.TryGetValue(m.Id, out var old) && old != m.Name).ToDictionary(m => names[m.Id], m => m.Name, StringComparer.Ordinal));
        RefreshMediaRows();
        RefreshMediaFilters(); // 2026-11-13: 絞り込みバーの「メディア」も足した・隠したメディアに合わせる
        ResetMediaTree(); // 2026-11-13: メディア別の左のツリーも
        BuildDestinations(); // v0.79.0: 新着の整理の入れる先はメディアの対象フォルダー
        ResetDiskTreeIfFoldersChanged(); // 2026-11-22: フォルダー画面の左のツリーの「登録したフォルダー」も対象フォルダー
        if (_places.Count > 0)
            ShowPinned(); // ピン留めしたメディアの名前・アイコン・隠したかどうか
        OnPropertyChanged(nameof(HasNoRoots));
        NavView?.Refresh();
        if (selected is { IsMedia: true })
        {
            var again = _nav.FirstOrDefault(n => n.Media?.Id == selected.Media!.Id);
            SelectedNav = again is not null && IsNavReachable(again) ? again : _nav.First(n => n.Label == MediaHubLabel);
        }
        else if (selected is { IsHome: true })
            RefreshHome();
        else if (selected is not null)
            ApplyFilter(); // v0.72.0: 「すべて」は隠したメディアの作品を出さないので、出す・隠すで作り直す
    }

    private void RefreshMediaRows()
    {
        OnPropertyChanged(nameof(LibraryHomePath)); // 置き場所のおまかせは、今のメディアのフォルダーで決まる
        // 開いている設定は、行を作り直しても開いたままにする
        var editing = MediaRows.Where(r => r.IsEditing).Select(r => r.Media.Id).ToHashSet(StringComparer.Ordinal);
        MediaRows = _media.Select(m => new MediaRow(m, SetMediaShown)
        {
            FolderText = FolderSummary(m), ColorChoices = TileColorChoicesFor(m.Id, Views.NavTiles.DefaultColorOfMedia(m)),
            ListText = ListViewText(ViewOfMedia(m)), IsEditing = editing.Contains(m.Id),
        }).ToList();
        OnPropertyChanged(nameof(MediaRows));
        OnPropertyChanged(nameof(HiddenMediaRows));
        OnPropertyChanged(nameof(BackgroundHasHiddenMedia));
    }

    /// <summary>設定の行に出す、一覧での分け方（2026-11-12）。</summary>
    private static string ListViewText(MediaViewSettings view) => view.GroupBy switch
    {
        GroupBy.Tree => view.GroupDisplay == GroupDisplay.Folders ? "フォルダーの階層" : "フォルダーごと（見出し）", // 2026-11-22
        GroupBy.TopFolder => "作者などのフォルダーごと",
        GroupBy.Folder or GroupBy.Root => "いちばん下のフォルダーごと",
        GroupBy.Kind => "種類ごと",
        GroupBy.Year => "年ごと（見出し）", // 2026-11-22: 日時・年齢区分はいつも見出し
        GroupBy.Month => "月ごと（見出し）",
        GroupBy.Day => "日ごと（見出し）",
        GroupBy.Age => "年齢区分ごと（見出し）",
        GroupBy.Product => "品番ごと（見出し）",
        GroupBy.None => "分けない",
        _ => "おまかせ",
    } + (view.GroupBy is GroupBy.None or GroupBy.Kind or GroupBy.Tree or GroupBy.Year or GroupBy.Month or GroupBy.Day or GroupBy.Age or GroupBy.Product ? "" : view.GroupDisplay == GroupDisplay.Folders ? "（カード）" : "（見出し）");

    /// <summary>設定の行に出す対象フォルダー（D13: 0 個なら何も出ない）。</summary>
    private string FolderSummary(MediaDefinition media) => media.Folders.Count switch
    {
        0 => "対象なし（何も出ません）",
        1 => "対象: " + DescribeMediaFolder(media.Folders[0]),
        var n => $"対象 {n} フォルダー",
    };

    // v0.66.0: タブの項目は左の一覧に出さない。2026-11-11: メディアも出さない（メディア別のカードから入る）。2026-12-16: タグの一覧も（設定の「タグ」から開く）
    private bool IsNavShown(NavItem item) => !item.IsTab && !item.IsFooter && !item.IsHome && !item.IsMedia && !item.IsTags && IsNavReachable(item);

    internal void ReloadMedia()
    {
        _media = _library.GetMediaDefinitions();
        ApplyMedia();
    }

    /// <summary>左の一覧に出す・隠す（D18。作品・設定には触れない）。</summary>
    public void SetMediaShown(string id, bool shown)
    {
        if (_media.FirstOrDefault(m => m.Id == id) is not { } media || media.Hidden != shown)
            return;
        _library.UpdateMediaDefinition(media.Id, media.Name, media.Icon, !shown);
        ReloadMedia();
        // 2026-11-12 から走査は隠していないメディアの対象フォルダーだけ: 隠したメディアだけのフォルダーは次の走査から読まず、出したらすぐ走査する
        StatusText = shown ? $"「{media.Name}」を出しました" : $"「{media.Name}」を隠しました（ファイルには触れません。次の走査から、このメディアだけの対象フォルダーは読みません）";
        if (shown)
            _ = ScanShownMediaAsync(media);
    }

    /// <summary>出したメディアの対象フォルダーを走査する（隠している間は走査しないので、作品が入っていないことがある）。作品が入っていれば走査しない。</summary>
    private async Task ScanShownMediaAsync(MediaShelf.Core.Model.MediaDefinition media)
    {
        var matcher = new MediaMatcher(media);
        if (media.Folders.Count > 0 && !_allWorks.Any(matcher.Contains))
            await ScanAsync(FoldersByRoot(media.Folders));
    }

    private static Dictionary<string, IReadOnlyList<string>> FoldersByRoot(IEnumerable<MediaFolder> folders) => folders.GroupBy(f => f.RootId, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(f => f.RelativePath)], StringComparer.Ordinal);

    /// <summary>名前を確かめる（空・ほかのメディアや左の一覧の項目と同じは不可）。問題なければ null。</summary>
    public string? ValidateMediaName(string name, string? editingId)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return "名前を入力してください";
        if (_media.Any(m => m.Id != editingId && string.Equals(m.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            || _nav.Any(n => !n.IsMedia && string.Equals(n.Label, trimmed, StringComparison.OrdinalIgnoreCase)))
            return $"「{trimmed}」は左の一覧にもうあります。別の名前にしてください";
        return null;
    }

    /// <summary>
    /// 設定の行の「設定」（2026-11-12 ユーザー回答「その形で進めて」。前は歯車で別の窓）: 行の下にその場で設定を開く・畳む。
    /// 開くのは 1 つだけ（ほかの行は畳む）。中身は画面（MediaEditor）が BeginMediaEdit で作り、保存で ApplyMediaEditAsync を呼ぶ。
    /// </summary>
    [RelayCommand]
    private void ToggleMediaEditor(MediaRow? row)
    {
        if (row is null)
            return;
        var open = !row.IsEditing;
        foreach (var other in MediaRows.Where(r => !ReferenceEquals(r, row)))
            other.IsEditing = false;
        row.IsEditing = open;
    }

    /// <summary>メディアの設定を開く材料: 今の値・「既定に戻す」の値（基本メディア）・検査・フォルダーの選び方。消えたメディアなら null。</summary>
    public MediaEditSession? BeginMediaEdit(MediaRow? row)
    {
        if (row is null || _media.FirstOrDefault(m => m.Id == row.Media.Id) is not { } media)
            return null;
        var defaults = BuiltinMedia.Of(media.BuiltinKey) is { } d
            ? new MediaEditRequest(d.Name, d.Icon, d.OpenAs, d.Extensions, media.Folders, null, ExcludedFolders: media.ExcludedFolders)
            : null;
        return new MediaEditSession(media.Id, $"「{media.Name}」の設定", ToRequest(media), defaults,
            r => ValidateMediaEdit(r, media.Id), MediaEditOptionsFor(media));
    }

    /// <summary>メディアの設定を保存する（やめた・保存できなかったら false）。一覧での分け方は変わったときだけ覚える。</summary>
    public async Task<bool> ApplyMediaEditAsync(MediaEditSession session, MediaEditRequest request)
    {
        if (!await SaveMediaAsync(session.MediaId, request))
            return false;
        if (request.ListGroupBy != session.Initial.ListGroupBy || request.ListDisplay != session.Initial.ListDisplay)
            SetMediaListView(session.MediaId, request.ListGroupBy, request.ListDisplay);
        return true;
    }

    /// <summary>設定の「＋ メディアを足す」（D7。開き方は選べる。初期は画像ビューア・対象フォルダーなし）。</summary>
    [RelayCommand]
    private async Task AddMedia()
    {
        var initial = new MediaEditRequest(NewMediaName(), "palette", MediaKind.Image, MediaExtensions.DefaultsOf(MediaKind.Image), [], null,
            ListGroupBy: GroupBy.Tree, ListDisplay: GroupDisplay.Folders); // 2026-11-22: 新しいメディアもフォルダーの階層が既定（ほかの分け方はなくした）
        var request = _dialogs.EditMedia("メディアを足す", initial, null, r => ValidateMediaEdit(r, null), MediaEditOptionsFor(null));
        if (request is null)
            return;
        // 2026-12-17: フォルダーを選ばなければ MediaShelf が作る
        if (request.Folders is not { Count: > 0 } && LibraryHomePath is not null)
        {
            if (await CreateMediaFolderAsync(request.Name) is not { } made)
                return;
            request = request with { Folders = [made] };
        }
        if (await SaveMediaAsync(null, request)
            && _media.FirstOrDefault(m => string.Equals(m.Name, request.Name.Trim(), StringComparison.OrdinalIgnoreCase)) is { } added)
            SetMediaListView(added.Id, request.ListGroupBy, request.ListDisplay);
    }

    /// <summary>自分のメディアを消す（D18: 基本メディアは消せない。隠すだけ）。作品・ファイル・フォルダーのまとめ方には触れない。</summary>
    [RelayCommand]
    private async Task DeleteMedia(MediaRow? row)
    {
        if (row is null || _media.FirstOrDefault(m => m.Id == row.Media.Id) is not { IsBuiltin: false } media)
            return;
        if (!_dialogs.Confirm($"「{media.Name}」を消す",
                "左の一覧からこのメディアを消します。作品・ファイル・タグ・フォルダーのまとめ方はそのままです。",
                [], "消す"))
            return;
        var before = ScanFormats.From(_media);
        await Task.Run(() => _library.DeleteMediaDefinition(media.Id));
        MoveMediaPlaces(media.Id, null);
        if (_mediaViews.Remove(media.Id))
            SaveSettings(); // v0.64.0: このメディアに覚えた表示も消す
        ReloadMedia();
        if (await RescanIfFormatsChangedAsync(before))
        {
            StatusText = $"「{media.Name}」を消しました。作品にする形式が変わったので走査して反映しました（ファイルには触れません）";
            return;
        }
        await ReloadAsync();
        StatusText = $"「{media.Name}」を消しました（作品・ファイルには触れません）";
    }

    private string NewMediaName()
    {
        for (var i = 1; ; i++)
        {
            var name = i == 1 ? "新しいメディア" : $"新しいメディア {i}";
            if (ValidateMediaName(name, null) is null)
                return name;
        }
    }

    private MediaEditRequest ToRequest(MediaDefinition media)
    {
        var view = ViewOfMedia(media);
        return new(media.Name, media.Icon, media.OpenAs, media.Extensions, media.Folders, media.Grouping, media.ReadAiPrompt,
            view.GroupBy, view.GroupDisplay == GroupDisplay.Collapsed ? GroupDisplay.Sections : view.GroupDisplay, media.ExcludedFolders, media.MergeVolumes);
    }

    /// <summary>
    /// 編集画面の作り（v0.69.0: 一括命名をなくしたので、名前の形の行は出さない）。
    /// </summary>
    private MediaEditOptions MediaEditOptionsFor(MediaDefinition? media)
    {
        return new(media is not { IsBuiltin: true }, PickMediaFolder, DescribeMediaFolder,
            () => PickMediaFolders("走査から外すフォルダーを選ぶ（対象フォルダーの中）"),
            media is null ? NewMediaFolderPath : null);
    }

    /// <summary>
    /// 対象フォルダーを選ぶ。登録の中なら（登録, 相対パス）。v0.62.0: 外なら「まだ登録していない」印を付けて返し、「決める」で登録する。
    /// 除外するフォルダーも同じように選ぶ（対象フォルダーの中でなければ、保存の前の検査で知らせる）。
    /// </summary>
    private IReadOnlyList<MediaFolder> PickMediaFolder() => PickMediaFolders("メディアの対象フォルダーを選ぶ");

    /// <summary>2026-11-21: 複数選べる（見つからないフォルダーは除く）。</summary>
    private IReadOnlyList<MediaFolder> PickMediaFolders(string title) =>
        [.. _dialogs.PickFolders(title).Select(ToPickedMediaFolder).OfType<MediaFolder>()];

    private MediaFolder? ToPickedMediaFolder(string path)
    {
        if (ToMediaFolder(path) is { } folder)
            return folder;
        if (!System.IO.Path.IsPathFullyQualified(path) || !System.IO.Directory.Exists(path))
        {
            StatusText = "フォルダーが見つかりません";
            return null;
        }
        return new MediaFolder(PendingRootPrefix + System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path)), "");
    }

    /// <summary>フルパスを（ルート, 相対パス）にする。登録したルートの外なら null。</summary>
    internal MediaFolder? ToMediaFolder(string path)
    {
        var full = System.IO.Path.IsPathFullyQualified(path) ? System.IO.Path.GetFullPath(path).TrimEnd('\\') : null;
        var root = full is null ? null : _roots.FirstOrDefault(r => r.CurrentPath is { } p
            && (string.Equals(full, p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)));
        if (root is null)
            return null;
        var relative = System.IO.Path.GetRelativePath(root.CurrentPath!, full!);
        return new MediaFolder(root.Root.Id, relative == "." ? "" : relative);
    }

    /// <summary>画面に出すフォルダーの場所（ルートの名前＋相対パス。ルート全体は「（全体）」）。</summary>
    public string DescribeMediaFolder(MediaFolder folder)
    {
        if (IsPendingFolder(folder))
            return $"{folder.RootId[PendingRootPrefix.Length..]}（決めると足して走査します）";
        var root = _roots.FirstOrDefault(r => r.Root.Id == folder.RootId);
        var name = root?.Root.DisplayName ?? "（外したライブラリ）";
        return folder.RelativePath.Length == 0 ? $"{name}（全体）" : $"{name}\\{folder.RelativePath}";
    }

    private string? ValidateMediaEdit(MediaEditRequest request, string? id) =>
        ValidateMediaName(request.Name, id)
        ?? (MediaIcons.IsValid(request.Icon) ? null : "アイコンを選ぶか、絵文字を 1 文字入れてください")
        ?? ((request.Extensions ?? []).Any(e => MediaExtensions.Normalize(e) is null)
            ? "拡張子は英数字だけで書いてください（例: zip, cbz）"
            : null)
        ?? ((request.ExcludedFolders ?? []).FirstOrDefault(e => !(request.Folders ?? []).Any(e.IsInside)) is { } outside
            ? IsPendingFolder(outside) || (request.Folders ?? []).Any(IsPendingFolder)
                ? "除外するフォルダーは、登録済みの対象フォルダーの中から選んでください（新しく足した対象フォルダーの中は、保存してから選べます）"
                : $"「{DescribeMediaFolder(outside)}」は対象フォルダーの中ではありません。除外するフォルダーは対象フォルダーの中から選んでください"
            : null);

    /// <summary>
    /// メディアを保存する（id が null なら足す。v0.55.0）。まとめ方は対象フォルダーの設定に書く（D16）。
    /// - 同じフォルダーに、ほかのメディアが違うまとめ方を付けていれば、どちらに合わせるか選ぶ（§5）。
    /// - まとめ方が変わるフォルダーにタグ・お気に入りのある作品があれば確かめる（新しい作品に引き継ぐ。§6.3 の 5）。
    /// - まとめ方が変わったら走査して反映する。キャンセルしたら false。
    /// </summary>
    public async Task<bool> SaveMediaAsync(string? id, MediaEditRequest request)
    {
        // v0.62.0: 登録の外のフォルダーを登録し、まとめ直した登録・同じメディアの重なりを直す
        var newRoots = new List<RegisterFolderResult>();
        if (request.Folders is { } requested)
        {
            if (await ResolveMediaFoldersAsync(requested, newRoots) is not { } resolved)
                return false;
            request = request with { Folders = resolved };
            // 登録をまとめ直したら、除外するフォルダーの登録も DB の中で移っている（画面で選んだ値は古い登録のまま）ので、DB の値を使う
            if (newRoots.Any(r => r.Merged.Count > 0))
                request = request with { ExcludedFolders = null };
            if (newRoots.Count > 0 || requested.Any(IsPendingFolder))
            {
                ReloadMedia();
                await ReloadAsync();
            }
        }
        var before = id is null ? [] : _media.FirstOrDefault(m => m.Id == id)?.Folders.Select(f => f.RootId).ToList() ?? [];
        var saved = await SaveMediaCoreAsync(id, request, [.. newRoots.Select(r => r.Root!.Id)]);
        if (!saved)
        {
            // やめたら、作品のない新しい登録（まとめ直していないもの）は外す
            foreach (var root in newRoots.Where(r => r.Merged.Count == 0 && r.Root is not null && IsRootUnused(r.Root.Id)))
                await Task.Run(() => _library.RemoveRoot(root.Root!.Id));
            if (newRoots.Count > 0)
                await ReloadAsync();
            return false;
        }
        if (newRoots.Count > 0)
        {
            var message = StatusText;
            await ScanRootsAsync(newRoots.Select(r => r.Root!.Id));
            StatusText = $"{message}。足したフォルダーを走査しました";
        }
        await OfferRemoveUnusedRootsAsync(before);
        return true;
    }

    private async Task<bool> SaveMediaCoreAsync(string? id, MediaEditRequest request, IReadOnlyCollection<string> newRoots)
    {
        var old = id is null ? null : _media.FirstOrDefault(m => m.Id == id);
        if ((id is not null && old is null) || ValidateMediaEdit(request, id) is not null)
            return false;
        var name = request.Name.Trim();
        // 拡張子・対象フォルダーが null なら変えない（名前とアイコンだけの入力）
        var extensions = (request.Extensions ?? old?.Extensions ?? []).Select(MediaExtensions.Normalize).OfType<string>().Distinct().ToList();
        var folders = (request.Folders ?? old?.Folders ?? []).Distinct().ToList();
        // 2026-11-14: 除外するフォルダー（対象フォルダーの中だけ。null なら今のまま）
        var excluded = (request.ExcludedFolders ?? old?.ExcludedFolders ?? []).Distinct().Where(e => folders.Any(e.IsInside)).ToList();
        var excludedBefore = old?.ExcludedFolders ?? [];
        var newlyExcluded = excluded.Except(excludedBefore).ToList();
        var noLongerExcluded = excludedBefore.Except(excluded).Where(e => folders.Any(e.IsInside)).ToList();
        // 足した対象フォルダーのうち、登録済みのフォルダーの中で、まだどのメディアでも走査していない所（新しい登録は、呼び出し側が走査する）
        var unread = old?.Hidden == true || HasNoScanScope ? [] : folders.Except(old?.Folders ?? [])
            .Where(f => !newRoots.Contains(f.RootId) && !_media.Any(m => !m.Hidden && m.Folders.Any(f.IsInside) && !m.ExcludedFolders.Any(f.IsInside))).ToList();
        var openAs = old is { IsBuiltin: true } ? old.OpenAs : request.OpenAs;
        var grouping = request.Folders is null && request.Extensions is null ? old?.Grouping
            : request.Grouping is { IsAuto: true } ? null : request.Grouping;
        var readAiPrompt = request.Folders is null && request.Extensions is null ? old?.ReadAiPrompt == true : request.ReadAiPrompt;
        var formatsBefore = ScanFormats.From(_media);
        // 2026-12-01（ADR 0015）: 巻をまとめる（開き方が本のメディアだけ。名前とアイコンだけの入力では変えない）
        var mergeVolumes = openAs == MediaKind.Manga && (request.Folders is null && request.Extensions is null ? old?.MergeVolumes == true : request.MergeVolumes);
        var mergeTurnedOn = mergeVolumes && old?.MergeVolumes != true;
        if (mergeTurnedOn && !_dialogs.Confirm($"「{name}」の巻をフォルダーにまとめますか？",
                "走査のたびに、このメディアの対象フォルダーとその中のすべてのフォルダーで、同じシリーズの書庫（例: 作品名_v01.rar・作品名_v02-03.rar）を、フォルダー「作品名」にまとめます（一覧では 1 つの作品になります）。",
                [
                    "名前の最後の巻の番号（_v01・_02-03・第3巻 など）を除いた名前が同じ書庫を、同じシリーズとみなします",
                    "1 巻を 1 つの zip にします（rar などは zip に詰め替えます。画像は作り直しません。名前が重なったら「(1)」を付けます）",
                    "詰め替えた巻は、読み直して確かめてから、元の書庫をごみ箱へ移します（ごみ箱に入らないシリーズはまとめません）",
                    "元の書庫の作品のタグ・続きから・しおりは、まとめた作品には引き継ぎません",
                    "前に 1 つの zip にまとめた漫画は、PC を使っていないときに 1 つずつフォルダーの形に変えます（タグ・続きからは残ります）",
                    "除外するフォルダー・@tmp・保管のフォルダーではまとめません。フォルダーごとに決めるときは、フォルダーの右クリックの「フォルダーの設定」でも選べます",
                    "保存したらすぐ走査してまとめます（大きいフォルダーは時間がかかります）",
                ], "まとめる"))
            return false;

        var policies = _library.GetFolderPolicies();
        // 重なり: このフォルダーに、ほかのメディアが付けた違うまとめ方
        var conflict = grouping is null ? default : folders
            .Select(f => (Folder: f, Own: policies.Own(f.RootId, f.RelativePath)?.Grouping))
            .Where(x => x.Own is { IsAuto: false } own && own != grouping)
            .Select(x => (x.Folder, x.Own, Other: _media.FirstOrDefault(m => m.Id != id && m.Grouping == x.Own && m.Folders.Contains(x.Folder))))
            .FirstOrDefault(x => x.Other is not null);
        var alsoChange = new List<MediaDefinition>();
        if (conflict is { Other: { } other, Own: { } existing })
        {
            var follow = $"「{other.Name}」に合わせる";
            var change = $"こちらに変える（「{other.Name}」も変わります）";
            var choice = _dialogs.Choose("まとめ方が重なっています",
                $"「{DescribeMediaFolder(conflict.Folder)}」は「{other.Name}」で「{existing.Describe()}」になっています。"
                + "1 つのフォルダーのまとめ方は 1 つです（同じファイルはどのメディアでも同じ作品になります）。",
                [follow, change], follow, "決める");
            if (choice is null)
                return false;
            if (choice == follow)
                grouping = existing;
            else
                alsoChange.Add(other);
        }

        // フォルダーに書くまとめ方（null は外す）
        var writes = new Dictionary<MediaFolder, FolderGrouping?>();
        foreach (var folder in folders.Concat(alsoChange.SelectMany(m => m.Folders)))
        {
            var own = policies.Own(folder.RootId, folder.RelativePath)?.Grouping;
            if (grouping is not null && own != grouping)
                writes[folder] = grouping;
            else if (grouping is null && own is not null && own == old?.Grouping && !ClaimedByOther(folder, own, id))
                writes[folder] = null; // このメディアで付けたまとめ方をやめる
        }
        // 対象から外したフォルダー: このメディアで付けたまとめ方を、ほかのメディアが使っていなければ外す
        foreach (var folder in (old?.Folders ?? []).Except(folders))
        {
            if (old!.Grouping is { } mine && policies.Own(folder.RootId, folder.RelativePath)?.Grouping == mine && !ClaimedByOther(folder, mine, id))
                writes[folder] = null;
        }

        // v1.15.0: ファンサイトの対象フォルダーには「ファンサイト（投稿ごと）」の形式を付ける（形式を付けていないフォルダーだけ）。
        // 対象から外したフォルダーは、ファンサイトの形式なら外す
        var formatWrites = new Dictionary<MediaFolder, string?>();
        if (old?.BuiltinKey == BuiltinMedia.Fan)
        {
            foreach (var folder in folders)
            {
                if (policies.Own(folder.RootId, folder.RelativePath)?.FormatId is null)
                    formatWrites[folder] = FolderFormats.FanPostsId;
            }
            foreach (var folder in old.Folders.Except(folders))
            {
                if (policies.Own(folder.RootId, folder.RelativePath)?.FormatId == FolderFormats.FanPostsId)
                    formatWrites[folder] = null;
            }
        }

        if (writes.Count > 0 || formatWrites.Count > 0)
        {
            var area = new MediaMatcher(new MediaDefinition("", "", "", MediaKind.Mixed, null, 0, false, [], writes.Keys.Union(formatWrites.Keys).ToList()));
            var affected = _allWorks.Where(w => (w.IsFavorite || w.Tags.Count > 0) && area.InFolders(w.RootId, w.SourcePath)).ToList();
            if (affected.Count > 0 && !_dialogs.Confirm("作品の単位が変わります",
                    $"タグ・お気に入りがある作品 {affected.Count} 件の単位が変わることがあります（フォルダーの作品 ⇔ 中のファイルの作品）。"
                    + "タグ・お気に入りは新しい作品に引き継ぎます。変えたあと走査して反映します。",
                    affected.Take(8).Select(w => w.Title).ToList(), "変える"))
                return false;
        }

        await Task.Run(() =>
        {
            var savedId = old is null
                ? _library.AddMediaDefinition(name, request.Icon, openAs, extensions, folders, grouping, readAiPrompt, excluded).Id
                : old.Id;
            if (old is not null)
                _library.SaveMediaDefinition(old.Id, name, request.Icon, openAs, extensions, folders, grouping, readAiPrompt, excluded);
            if (mergeVolumes != (old?.MergeVolumes == true))
                _library.SetMediaMergeVolumes(savedId, mergeVolumes);
            foreach (var other in alsoChange)
                _library.SaveMediaDefinition(other.Id, other.Name, other.Icon, other.OpenAs, other.Extensions, other.Folders, grouping, other.ReadAiPrompt);
            var current = _library.GetFolderPolicies();
            foreach (var (folder, value) in writes)
            {
                var own = current.Own(folder.RootId, folder.RelativePath) ?? new FolderSetting(folder.RootId, folder.RelativePath, null, null);
                _library.SetFolderSetting(own with { Grouping = value });
            }
            foreach (var (folder, format) in formatWrites)
            {
                var own = current.Own(folder.RootId, folder.RelativePath) ?? new FolderSetting(folder.RootId, folder.RelativePath, null, null);
                _library.SetFolderSetting(own with { FormatId = format });
            }
        });
        ReloadMedia();
        var message = old is null ? $"「{name}」を足しました" : old.Name != name ? $"「{old.Name}」を「{name}」に変えました" : $"「{name}」を変えました";
        // 2026-11-14: 除外したフォルダーの作品はディスクを読まずにライブラリから外す（ファイルはそのまま。ほかのメディアの対象なら残る）
        if (newlyExcluded.Count > 0)
        {
            var removed = await Task.Run(_library.RemoveWorksOutsideScope);
            message += removed > 0 ? $"。除外したフォルダーの作品 {removed:N0} 件をライブラリから外しました（ファイルはそのままです）" : "。除外したフォルダーは次から走査しません";
        }
        if (writes.Count > 0 || formatWrites.Count > 0)
        {
            StatusText = message;
            if (!await ScanAsync())
                StatusText = $"{message}。{StatusText}";
            else
                StatusText = writes.Count > 0 ? $"{message}。まとめ方を変えたので走査して反映しました" : $"{message}。投稿ごとに束ねるので走査して反映しました";
        }
        else if (await RescanIfFormatsChangedAsync(formatsBefore))
        {
            StatusText = _scanFinished ? $"{message}。作品にする形式（rar・epub など）が変わったので走査して反映しました" : $"{message}。{StatusText}";
        }
        else if (mergeTurnedOn && folders.Count > 0)
        {
            StatusText = message;
            await ScanAsync();
            StatusText = $"{message}。{StatusText}";
        }
        else if (noLongerExcluded.Count > 0 || unread.Count > 0)
        {
            // 除外をやめたフォルダーと、足したフォルダーだけを走査する
            StatusText = message;
            StatusText = await ScanAsync(FoldersByRoot(noLongerExcluded.Concat(unread)))
                ? $"{message}。{(unread.Count > 0 ? "足した" : "除外をやめた")}フォルダーを走査しました" : $"{message}。{StatusText}";
        }
        else
        {
            await ReloadAsync();
            StatusText = folders.Count == 0 ? $"{message}（対象フォルダーがないので、何も出ません）" : message;
        }
        return true;
    }

    /// <summary>
    /// 作品にする新しい形式（メディアの拡張子の rar・epub・html など。v0.56.0）が変わっていれば、すべてのルートを走査して反映する。走査したら true。
    /// </summary>
    private async Task<bool> RescanIfFormatsChangedAsync(ScanFormats before)
    {
        if (ScanFormats.From(_media).SameAs(before))
            return false;
        await ScanAsync();
        return true;
    }

    /// <summary>ほかのメディアも、このフォルダーに同じまとめ方を付けているか。</summary>
    private bool ClaimedByOther(MediaFolder folder, FolderGrouping grouping, string? id) =>
        _media.Any(m => m.Id != id && m.Grouping == grouping && m.Folders.Contains(folder));

    /// <summary>名前とアイコンを変える（作品・設定・並び順はそのまま）。</summary>
    public void RenameMedia(string id, string name, string icon)
    {
        if (_media.FirstOrDefault(m => m.Id == id) is not { } media || ValidateMediaName(name, id) is not null || !MediaIcons.IsValid(icon))
            return;
        _library.UpdateMediaDefinition(id, name.Trim(), icon, media.Hidden);
        ReloadMedia();
        StatusText = media.Name == name.Trim() ? $"「{media.Name}」のアイコンを変えました" : $"「{media.Name}」を「{name.Trim()}」に変えました";
    }

    /// <summary>
    /// 並び順を変える（v0.65.0: 設定の行をドラッグして落とした位置。2026-11-04 ユーザー希望「上矢印下矢印ではなくドラッグアンドドロップで」）。
    /// index は動かしたあとの位置（0 が先頭）。範囲の外は端に寄せる。左の一覧も同じ順になる。
    /// </summary>
    /// <summary>落とした隙間（0 = 先頭の前、行数 = 最後の後ろ）から、動かしたあとの位置を求める（自分より後ろの隙間は 1 つ詰まる）。</summary>
    public static int DropIndex(int from, int gap) => gap > from ? gap - 1 : gap;

    public void MoveMediaTo(string id, int index)
    {
        var ids = _media.Select(m => m.Id).ToList();
        var from = ids.IndexOf(id);
        if (from < 0)
            return;
        index = Math.Clamp(index, 0, ids.Count - 1);
        if (index == from)
            return;
        ids.RemoveAt(from);
        ids.Insert(index, id);
        _library.SetMediaOrder(ids);
        ReloadMedia();
        StatusText = $"「{_media.First(m => m.Id == id).Name}」を {index + 1} 番目にしました";
    }
}

/// <summary>メディアの設定を開く材料（ShellViewModel.BeginMediaEdit）。</summary>
public sealed record MediaEditSession(string MediaId, string Heading, MediaEditRequest Initial, MediaEditRequest? Defaults,
    Func<MediaEditRequest, string?> Validate, MediaEditOptions Options);

/// <summary>設定の「メディア」の 1 行（左の一覧に出すかのチェックつき）。</summary>
public sealed partial class MediaRow : ObservableObject
{
    /// <summary>行の下に設定を開いているか（2026-11-12）。</summary>
    [ObservableProperty]
    public partial bool IsEditing { get; set; }

    private readonly Action<string, bool> _changed;

    public MediaRow(MediaDefinition media, Action<string, bool> changed)
    {
        Media = media;
        _isShown = !media.Hidden;
        _changed = changed;
    }

    public MediaDefinition Media { get; }

    public string Name => Media.Name;

    public string Glyph => Media.Glyph;

    /// <summary>アイコンの色を選ぶメニュー（v1.12.0）。</summary>
    public IReadOnlyList<TileColorChoice> ColorChoices { get; init; } = [];

    public bool IsEmojiGlyph => Media.IsEmojiIcon;

    /// <summary>自分のメディアだけ消せる（D18）。</summary>
    public bool CanDelete => !Media.IsBuiltin;

    /// <summary>
    /// 隠す・出すの目のボタンを出す（v0.65.0。2026-11-04 ユーザー決定: 基本のメディアは消さずに隠す。自分のメディアは消す）。
    /// 前の版で隠した自分のメディアは、戻せるように目のボタンを出す。
    /// v0.65.1: チェックが見えにくい（2026-11-04 ユーザー指摘「チェックボックスがちゃんと出ない」）ので目のボタンにし、ごみ箱と同じ場所に置く。
    /// </summary>
    public bool CanHide => Media.IsBuiltin || Media.Hidden;

    /// <summary>行の右の 2 つ目のボタンがごみ箱か（目のボタンを出す行は出さない。どの行もボタンは 2 つで、歯車の位置がそろう）。</summary>
    public bool ShowsDelete => CanDelete && !CanHide;

    /// <summary>目のボタンの説明。</summary>
    public string ShownToolTip => IsShown ? "メディア別に出しています（押すと隠す。作品・設定はそのまま）" : "メディア別から隠しています（押すと出す）";

    /// <summary>目のボタン: 出す・隠すを切り替える。</summary>
    [RelayCommand]
    private void ToggleShown() => IsShown = !IsShown;

    /// <summary>対象フォルダー（v0.55.0）。</summary>
    public string FolderText { get; init; } = "";

    /// <summary>まとめ方（v0.55.0）。</summary>
    public string GroupingText => Media.Grouping?.Describe() ?? "おまかせ";

    /// <summary>一覧での分け方（2026-11-12）。</summary>
    public string ListText { get; init; } = "";

    /// <summary>「基本」（アプリが用意したメディア。消せない）か「自分」（v0.55.0 から足せる・消せる）。</summary>
    public string Origin => Media.IsBuiltin ? "基本" : "自分";

    /// <summary>開き方（設計 §3）。</summary>
    public string OpenAsText => OpenAsLabel(Media.OpenAs);

    public static string OpenAsLabel(MediaKind openAs) => openAs switch
    {
        MediaKind.Video => "動画プレイヤー",
        MediaKind.Manga => "読む（ドキュメント）",
        MediaKind.Audio => "音声プレイヤー",
        MediaKind.Game => "起動（ゲーム）",
        MediaKind.Image => "画像ビューア",
        _ => "既定のアプリ",
    };

    private bool _isShown;

    public bool IsShown
    {
        get => _isShown;
        set
        {
            if (!SetProperty(ref _isShown, value))
                return;
            OnPropertyChanged(nameof(ShownToolTip));
            _changed(Media.Id, value);
        }
    }
}
