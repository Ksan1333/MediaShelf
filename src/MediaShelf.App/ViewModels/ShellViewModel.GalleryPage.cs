using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// ---- どのギャラリーでも同じ操作（2026-12-23 ユーザー希望「ギャラリー画面はすべて似た操作をしたい。並び替えと表示、サイズとか」）----
// 上の段のボタンと右上の切り替えは 1 組だけ。作品の一覧ではない画面（IGalleryPage）を出している間は、押したことをその画面へ渡す。
public sealed partial class ShellViewModel
{
    private IGalleryPage? _createGallery, _artistsGallery;
    private CollectionGallery? _collectionGallery;

    /// <summary>今出している、作品の一覧ではないギャラリー（なければ null）。</summary>
    public IGalleryPage? GalleryPage => IsCollectionsPage ? _collectionGallery ??= new(this)
        : IsArtistsPage ? _artistsGallery
        : IsCreatePage ? _createGallery : null;

    /// <summary>作るの画面を出した・離れた（ShellView）。</summary>
    internal void SetCreateGallery(IGalleryPage? page)
    {
        _createGallery = page;
        RefreshGalleryTools();
    }

    internal void SetArtistsGallery(IGalleryPage? page)
    {
        _artistsGallery = page;
        RefreshGalleryTools();
    }

    public bool CanSortView => GalleryPage is { } page ? page.Sorts.Count > 0 : IsGalleryPage;

    public bool CanGroupView => GalleryPage is { } page ? page.Groups.Count > 0 : CanGroup;

    /// <summary>「表示」（大きさ）を選べるか。</summary>
    public bool CanLookView => GalleryPage is { Looks.Count: > 0 } || BackgroundHasSizes;

    /// <summary>右上の リスト・カード・段組み の切り替えを使えるか。</summary>
    public bool CanSwitchLook => GalleryPage is { } page ? page.Looks.Count > 1 : IsGalleryPage;

    public bool CanFilterView => GalleryPage is { } page ? page.HasFilter : CanShowFilters;

    public bool IsFilterOn => GalleryPage is { } page ? page.IsFiltering : ShowFilterRow;

    public bool IsLookList => GalleryPage is { } page ? page.Look == GalleryLook.List : IsListView;

    public bool IsLookCards => GalleryPage is { } page ? page.Look == GalleryLook.Cards : IsPlainGrid;

    public bool IsLookFit => GalleryPage is { } page ? page.Look == GalleryLook.Fit : IsMasonryShown;

    public bool CanShowDetails => GalleryPage is { } page ? page.HasDetails : IsGalleryPage;

    public bool IsDetailsOn => GalleryPage is { } page ? page.ShowsDetails : DetailsPaneOn;

    public bool CanReloadView => GalleryPage is { CanReload: true } || ShowRescanMedia;

    public string ReloadViewTip => GalleryPage is { CanReload: true } ? "この画面を読み直す" : RescanMediaToolTip;

    /// <summary>ボタンにマウスを乗せたときの、今の並べ方。</summary>
    public string SortViewText => "並べ替え: " + (GalleryPage is { } page
        ? LabelOf(page.Sorts, page.Sort) + page.Descending switch { true => "（降順）", false => "（昇順）", null => "" }
        : SortLabel);

    /// <summary>新着の整理・フォルダー画面では、カードのまとめ方（メディア別など）も出す。</summary>
    public string GroupViewText => "グループ: " + (GalleryPage is { } page ? LabelOf(page.Groups, page.Group) : $"{CardGroupingName} {GroupByLabel}".Trim());

    public string LookViewText => "表示: " + (GalleryPage is { Looks.Count: > 0 } page ? LookLabel(page.Look, page.Size) : ViewModeLabel) + "（大きさを変える）";

    private static string LabelOf(IReadOnlyList<GalleryChoice> choices, string id) => choices.FirstOrDefault(c => c.Id == id)?.Label ?? "なし";

    private static string LookLabel(GalleryLook look, CardSize size)
    {
        var name = size switch { CardSize.Large => "大", CardSize.Small => "小", _ => "中" };
        return look switch { GalleryLook.List => "詳細（リスト）", GalleryLook.Fit => $"段組み（{name}）", _ => name + "アイコン" };
    }

    /// <summary>並べ方を今の画面へ渡す（作品の一覧なら false）。</summary>
    private bool SetPageLook(GalleryLook look, CardSize? size = null)
    {
        if (GalleryPage is not { Looks.Count: > 0 } page)
            return false;
        if (page.Looks.Contains(look))
            page.SetLook(look, size ?? page.Size);
        RefreshGalleryTools();
        return true;
    }

    /// <summary>更新のボタン: この画面を読み直す。作品の一覧では、今までどおり走査し直す。</summary>
    [RelayCommand]
    private void ReloadView()
    {
        if (GalleryPage is { CanReload: true } page)
            page.Reload();
        else
            Run(RescanMediaCommand);
    }

    private static readonly string[] GalleryTools =
    [
        nameof(GalleryPage), nameof(CanSortView), nameof(CanGroupView), nameof(CanLookView), nameof(CanSwitchLook), nameof(CanFilterView), nameof(IsFilterOn),
        nameof(IsLookList), nameof(IsLookCards), nameof(IsLookFit), nameof(CanShowDetails), nameof(IsDetailsOn), nameof(CanReloadView), nameof(ReloadViewTip),
        nameof(SortViewText), nameof(GroupViewText), nameof(LookViewText), nameof(CanCopySelection), nameof(CanCutSelection), nameof(CanDeleteSelection),
    ];

    /// <summary>ギャラリーの画面の並べ方・絞り込み・選んだものが変わった。</summary>
    public void RefreshGalleryTools() => RaiseAll(GalleryTools);

    /// <summary>一覧の側のプロパティが変わったとき、一緒に変わるボタン。</summary>
    private static string[] GalleryToolsAfter(string? name) => name switch
    {
        nameof(IsGalleryPage) => [nameof(CanSortView), nameof(CanLookView), nameof(CanSwitchLook), nameof(CanShowDetails)],
        nameof(CanGroup) => [nameof(CanGroupView)],
        nameof(BackgroundHasSizes) => [nameof(CanLookView)],
        nameof(CanShowFilters) => [nameof(CanFilterView)],
        nameof(ShowFilterRow) => [nameof(IsFilterOn)],
        nameof(ShowRescanMedia) => [nameof(CanReloadView)],
        nameof(RescanMediaToolTip) => [nameof(ReloadViewTip)],
        nameof(DetailsPaneOn) => [nameof(IsDetailsOn)],
        nameof(IsListView) => [nameof(IsLookList)],
        nameof(IsPlainGrid) => [nameof(IsLookCards)],
        nameof(IsMasonryShown) => [nameof(IsLookFit)],
        nameof(SortLabel) => [nameof(SortViewText)],
        nameof(GroupByLabel) or nameof(CardGroupingName) => [nameof(GroupViewText)],
        nameof(ViewModeLabel) => [nameof(LookViewText)],
        nameof(IsCollectionsPage) or nameof(IsArtistsPage) or nameof(CreatePageName) => GalleryTools,
        _ => [],
    };

    private void RaiseAll(string[] names)
    {
        foreach (var name in names)
            OnPropertyChanged(name);
    }

    // ---- 絵だけを横に並べる画面（おすすめ・検索の結果）と、コレクションのカードの大きさ ----

    public double ShelfTileWidth => CardSize switch { CardSize.Small => 84, CardSize.Large => 160, _ => 112 };

    public double ShelfTileHeight => Math.Round(ShelfTileWidth * 158 / 112);

    /// <summary>1 列だけ出す段の高さ。</summary>
    public double ShelfRowHeight => ShelfTileHeight + 7;

    /// <summary>コレクションの一覧を、ドラッグで並べ替えられるか（名前の順などにしている間はしない）。</summary>
    public bool CanDragCollections => _collectionSort == ByHandOrder;

    public double CollectionCardWidth => CardSize switch { CardSize.Small => 200, CardSize.Large => 360, _ => 272 };

    public double CollectionPictureHeight => Math.Round(CollectionCardWidth * 9 / 16);

    // ---- コレクションの一覧の並べ替え ----

    private const string ByHandOrder = "hand";

    /// <summary>コレクションの一覧の並べ方（設定に覚える）。</summary>
    private string _collectionSort = ByHandOrder;

    private bool _collectionSortDescending;

    private sealed class CollectionGallery(ShellViewModel shell) : IGalleryPage
    {
        public IReadOnlyList<GalleryChoice> Sorts { get; } = [new(ByHandOrder, "手で並べた順"), new("name", "名前"), new("date", "日付（中の作品の新しさ）", Down: true), new("count", "件数", Down: true)];

        public string Sort => shell._collectionSort;

        public bool? Descending => Sort == ByHandOrder ? null : shell._collectionSortDescending;

        public void SetSort(string id, bool descending)
        {
            (shell._collectionSort, shell._collectionSortDescending) = (id, id != ByHandOrder && descending);
            shell.SaveSettings();
            shell.RefreshCollections();
            shell.RefreshGalleryTools();
        }
    }

    /// <summary>選んだ並べ方にする（同じ値なら、手で並べた順）。</summary>
    private List<CollectionCard> SortCollections(List<CollectionCard> cards)
    {
        IEnumerable<CollectionCard> By<T>(Func<CollectionCard, T> key, IComparer<T>? comparer = null) =>
            _collectionSortDescending ? cards.OrderByDescending(key, comparer) : cards.OrderBy(key, comparer);
        return _collectionSort switch
        {
            "name" => [.. By(c => c.Name, StringComparer.CurrentCultureIgnoreCase)],
            "date" => [.. By(c => c.Latest ?? DateOnly.MinValue)],
            "count" => [.. By(c => c.Count)],
            _ => cards,
        };
    }
}
