using System.Data.Common;
using MediaShelf.Organizing;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>サイドバーにピン留めした場所（フォルダーのほか: メディア・作者・タグ・コレクションなど）。settings.json の PinnedPlaces。</summary>
/// <param name="Page">画面の名前（タブが覚えるものと同じ。「作者^名前」など）。</param>
/// <param name="Media">メディア別で入るメディアの Id。</param>
/// <param name="Group">その中で入るグループ・フォルダー。</param>
/// <param name="Name">サイドバーに出す名前（画面から決まるものは空）。</param>
public sealed record PinnedPlace(string Page, string? Media = null, string? Group = null, string Name = "")
{
    internal bool IsSamePlace(PinnedPlace other) => (Page, Media, Group) == (other.Page, other.Media, other.Group);
}

// ---- サイドバーの「ピン留め」の、フォルダーのほか（2026-12-23 ユーザー希望「すべてのフォルダやメディア別、作者別などを登録できるようにしてほしい」）----
// フォルダーは今までどおりエクスプローラーのクイック アクセス（ShellViewModel.Pinned.cs）。そのほかは MediaShelf だけが覚え、同じ段の続きに並べる。
public sealed partial class ShellViewModel
{
    private List<PinnedPlace> _places = [];

    /// <summary>コレクションの名前（Id → 名前）。名前は設定に書かず、いつもライブラリから読む（鍵付きのものの名前を残さない）。</summary>
    private Dictionary<string, string> _collectionNames = [];

    /// <summary>コレクションの名前を読み終えるまで（テスト・見本の絵）。</summary>
    internal Task PlaceNamesLoading { get; private set; } = Task.CompletedTask;

    /// <summary>右クリックしたものの場所（ピン留めできないものと、エクスプローラーに留めるフォルダーは null）。</summary>
    internal PinnedPlace? PlaceOf(object? card) => card switch
    {
        AuthorItem author => AuthorPlace(author.Name),
        AuthorMediaCard media => new(AuthorFolders.Prefix + media.Name, Group: media.Label),
        TagItem tag => new(TagViewPrefix + tag.Name),
        CollectionCard collection => new(CollectionViewPrefix + collection.Id),
        GroupCard { MediaId: { } id } => new(MediaHubLabel, id),
        GroupCard { IsTreeFolder: true } folder when SelectedNav is { } nav => new(nav.Label, _openMedia, folder.GroupKey, folder.Title),
        _ => null,
    };

    internal static PinnedPlace AuthorPlace(string name) => new(AuthorFolders.Prefix + name);

    internal bool IsPinned(PinnedPlace place) => _places.Exists(place.IsSamePlace);

    internal const string PinText = "サイドバーにピン留め", UnpinText = "ピン留めを外す";

    internal string PinTextOf(PinnedPlace? place) => place is not null && IsPinned(place) ? UnpinText : PinText;

    /// <summary>ピン留めする・外す。</summary>
    internal void TogglePlace(PinnedPlace place)
    {
        var name = PlaceNode(place)?.Header ?? place.Name;
        var pinned = IsPinned(place);
        ChangePlaces(pinned ? [.. _places.Where(p => !p.IsSamePlace(place))] : [.. _places, place]);
        name = name.Length > 0 ? name : PlaceNode(place)?.Header ?? "";
        StatusText = pinned ? $"「{name}」のピン留めを外しました" : $"「{name}」をサイドバーにピン留めしました";
    }

    /// <summary>作者の名前の変更・統合に、ピン留めと、コレクションの条件と、作品に付けた作者と、作者のタグを付いていかせる。</summary>
    internal async Task MoveAuthorPlaceAsync(string from, string to)
    {
        MovePlace(AuthorFolders.Prefix + from, AuthorFolders.Prefix + to);
        await Task.Run(() => _library.AddAuthorToRules(from, to));
        MovePlace(TagViewPrefix + AuthorTags.Prefix + from, TagViewPrefix + AuthorTags.Prefix + to);
        var (kept, tagged) = await Task.Run(() => (_library.RenameKeptAuthor(from, to), _library.RenameAuthorTag(from, to)));
        if (tagged)
        {
            var key = AuthorFolders.Key(from);
            await MergeAsync(new WorksChange { Ids = kept, Select = w => AuthorTags.In(w.Tags).Any(n => AuthorFolders.Key(n) == key), Tags = true });
        }
        else if (kept.Count > 0)
            await MergeWorksAsync(kept);
    }

    /// <summary>なくなったメディアのピン留めを、まとめた先に付け替える（to が null なら外す）。</summary>
    private void MoveMediaPlaces(string from, string? to)
    {
        // 中のフォルダーのピン留めは、メディアの画面の名前で覚えている
        string? PageOf(string? id) => _nav.FirstOrDefault(n => n.Media?.Id == id && n.IsMedia)?.Label;
        var (page, into) = (PageOf(from), to is null ? null : PageOf(to));
        bool Is(PinnedPlace p) => p.Media == from || p.Page == page;
        if (_places.Exists(Is))
            ChangePlaces([.. _places.Where(p => !Is(p) || to is not null).Select(p => p.Media == from ? p with { Media = to } : p.Page == page && into is not null ? p with { Page = into } : p)
                .DistinctBy(p => (p.Page, p.Media, p.Group))]);
    }

    /// <summary>名前が変わった画面（タグの名前の変更・統合）に、ピン留めを付け替える。</summary>
    private void MovePlace(string page, string to)
    {
        if (_places.Exists(p => p.Page == page))
            ChangePlaces([.. _places.Select(p => p.Page == page ? p with { Page = to } : p).DistinctBy(p => (p.Page, p.Media, p.Group))]);
        foreach (var shell in Group?.Shells ?? [this])
            shell.RenamePageInTabs(page, to);
    }

    internal void ChangePlaces(List<PinnedPlace> places)
    {
        foreach (var shell in Group?.Shells ?? [this])
        {
            shell._places = places;
            shell.ShowPinned();
            shell.ReadPlaceNames();
            shell.SaveSettings();
        }
    }

    private static string? CollectionIdOf(PinnedPlace place) =>
        place.Page.StartsWith(CollectionViewPrefix, StringComparison.Ordinal) ? place.Page[CollectionViewPrefix.Length..] : null;

    /// <summary>コレクションの名前を裏で読み直し、変わっていたら出し直す（名前・鍵・伏せる設定が変わったとき）。</summary>
    internal void ReadPlaceNames()
    {
        if (_places.Exists(p => CollectionIdOf(p) is not null))
            PlaceNamesLoading = Run(HideLockedNames);

        async Task Run(bool hide)
        {
            try
            {
                var names = await Task.Run(() =>
                {
                    var opened = _library.OpenedLocks;
                    return _library.ListCollections().ToDictionary(c => c.Id, c => c.IsLocked && hide && !opened.Contains(c.Id) ? LockedName : c.Name, StringComparer.Ordinal);
                });
                if (names.Count == _collectionNames.Count && names.All(n => _collectionNames.GetValueOrDefault(n.Key) == n.Value))
                    return;
                _collectionNames = names;
                ShowPinned();
            }
            catch (DbException)
            {
                // 読めない間は、前の名前のまま
            }
        }
    }

    /// <summary>サイドバーの行（なくなった・切った機能の画面なら null。設定には残し、戻ればまた出す）。</summary>
    private SideTreeNode? PlaceNode(PinnedPlace place)
    {
        if (NavOf(place.Page) is not { } nav)
            return null;
        (string Name, string Glyph)? shown =
            place.Name.Length > 0 ? (place.Name, "\uE8B7")
            : place.Media == OtherMediaId ? (OtherMediaLabel, "\uE8B7")
            : place.Media is { } id ? ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == id) is { } media ? (media.Label, media.Glyph) : null
            : CollectionIdOf(place) is { } collection ? _collectionNames.TryGetValue(collection, out var name) ? (name, "\uE81E") : null
            : place.Group is { Length: > 0 } inside ? ($"{nav.TabLabel}（{inside}）", nav.Glyph)
            : (nav.TabLabel ?? nav.Label, nav.Glyph.Length > 0 ? nav.Glyph : "\uE8EC"); // タグの画面にはアイコンがない
        return shown is { } row ? new(SideNodeKind.Pin, row.Name, toolTip: row.Name) { Glyph = row.Glyph, Place = place } : null;
    }

    /// <summary>ピン留めした場所を開く。鍵付きのコレクションは、先に PIN を聞く。</summary>
    internal async Task OpenPlaceAsync(PinnedPlace place, bool newTab = false)
    {
        if (CollectionIdOf(place) is { } collection && await ReadOpenCollectionAsync(collection) is null)
            return;
        var to = new ScreenTab { NavLabel = place.Page, OpenMedia = place.Media, OpenGroup = place.Group };
        if (newTab)
        {
            AddTab(to);
            return;
        }
        if (NavOf(place.Page) is null)
            return;
        _activeTab.PagesBack.Add(PlaceNow());
        if (_activeTab.PagesBack.Count > MaxPages)
            _activeTab.PagesBack.RemoveAt(0);
        _activeTab.PagesForward.Clear();
        ApplyTabState(to);
        RaisePageArrows();
    }

    /// <summary>「ピン留め」の行か（中に開いたフォルダーは除く）。</summary>
    internal bool IsPinRow(SideTreeNode node) => PinnedFolders.Contains(node);

    internal void OpenPin(SideTreeNode node, bool newTab)
    {
        if (node.Place is { } place)
            _ = OpenPlaceAsync(place, newTab);
        else if (node.FolderPath is { } path)
            OpenFolderPath(path, newTab);
    }

    internal void RemovePin(SideTreeNode node)
    {
        if (node.Place is { } place)
            TogglePlace(place);
        else if (node.FolderPath is { } path)
            _ = TogglePinAsync(path);
    }
}
