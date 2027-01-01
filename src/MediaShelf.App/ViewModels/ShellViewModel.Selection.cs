using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// 複数選択（エクスプローラーと同じく Ctrl+クリックで追加・外す、Shift+クリックで範囲、Ctrl+A ですべて）。
// SelectedItem は最後に単独で選んだ項目（範囲選択の起点）。選択の印は各項目の IsSelected で持つ
public sealed partial class ShellViewModel
{
    /// <summary>SelectedItem を変えても、ほかの項目の選択を外さないとき true。</summary>
    private bool _extendingSelection;

    /// <summary>
    /// 最後に選んだ（範囲の動かしている側の）項目（2026-12-15）。キーの矢印はここから動かす。
    /// ふだんは SelectedItem と同じで、Shift で範囲を選んでいる間だけ違う（SelectedItem は起点のまま）。
    /// </summary>
    public GalleryItem? SelectionEnd { get; private set; }

    /// <summary>選択中の作品（表示順）。</summary>
    public IReadOnlyList<WorkRow> SelectedWorks => Items.OfType<WorkRow>().Where(w => w.IsSelected).ToList();

    public int SelectionCount => Items.Count(i => i.IsSelected);

    public bool IsMultiSelected => SelectionCount > 1;

    public bool IsOneSelected => SelectionCount == 1;

    /// <summary>右クリックメニューの先頭に出す「3 件を選択中」。</summary>
    public string SelectionText => $"{SelectionCount:N0} 件を選択中（まとめて変更します）";

    /// <summary>右クリックの「お気に入り」の文字。対象がすべてお気に入りなら「外す」。</summary>
    public string FavoriteMenuText
    {
        get
        {
            var targets = TargetsOf(null);
            var text = targets.Count > 0 && targets.All(t => t.Work.IsFavorite) ? "お気に入りから外す" : "お気に入りに追加";
            return targets.Count > 1 ? $"{text}（{targets.Count:N0} 件）" : text;
        }
    }

    public string DeleteMenuText => TargetsOf(null) is { Count: > 1 } targets ? $"削除（ごみ箱へ、{targets.Count:N0} 件）" : "削除（ごみ箱へ）";

    public string EditTagsMenuText => TargetsOf(null) is { Count: > 1 } targets ? $"タグを編集…（{targets.Count:N0} 件）" : "タグを編集…";

    /// <summary>右クリックの操作の対象: row が複数選択の一部なら選択中の作品すべて、そうでなければ row だけ（null なら選択中の作品）。</summary>
    private IReadOnlyList<WorkRow> TargetsOf(WorkRow? row)
    {
        if (_targetsOverride is { } viewedTargets)
            return viewedTargets; // ビューアの帯・左の一覧からの操作（ShellViewModel.ViewedOrganize）
        if (row is null && _cardTargets is { } cardTargets)
            return cardTargets; // フォルダー・作者・タグのカードの右クリック（ShellViewModel.CardMenu）
        if (row is null && SelectedItem is GroupCard)
            return WorksInSelectedGroups();
        row ??= SelectedWork;
        if (row is null)
            return [];
        // 2026-11-22: フォルダーの階層では、作品といっしょに選んだフォルダーのカードの中の作品も対象
        return row.IsSelected && IsMultiSelected ? IsTreeView || _hasAlbumCards ? WorksInSelectedGroups() : SelectedWorks : [row];
    }

    /// <summary>
    /// 「フォルダーにまとめる」で選んだグループのカード（複数選択ならすべて）の中の作品（v0.59.0。2026-11-04 ユーザー希望:
    /// グループのカードの右クリックで、中の作品をまとめてタグ・お気に入りなどに）。
    /// </summary>
    private IReadOnlyList<WorkRow> WorksInSelectedGroups()
    {
        var selected = Items.OfType<GroupCard>().Where(c => c.IsSelected).ToList();
        if (SelectedItem is GroupCard anchor && !selected.Contains(anchor))
            selected.Add(anchor);
        if (selected.Any(c => c.IsMediaCard))
        {
            // v0.69.0: 「すべて」のメディアのカード（2 つのメディアに入る作品は 1 回だけ）
            var filters = selected.Where(c => c.IsMediaCard).Select(c => MediaCardFilter(c.MediaId!)).ToList();
            return Works.Where(w => filters.Any(f => f(w.Work))).ToList();
        }
        if (_hasAlbumCards && !IsTreeView)
            return WorksInAlbumSelection(selected);
        if (IsTreeView)
            return WorksInTreeSelection(selected); // 2026-11-22: フォルダーの階層のカードは、下の階層も含めた中の作品（いっしょに選んだ作品も）
        var labels = selected.Select(c => c.Label).ToHashSet(StringComparer.Ordinal);
        return Works.Where(w => labels.Contains(w.GroupLabel)).ToList();
    }

    /// <summary>グループのカードの右クリックの先頭に出す「「名前」の N 件をまとめて変更」。</summary>
    public string GroupSelectionText
    {
        get
        {
            var cards = Items.OfType<GroupCard>().Where(c => c.IsSelected).ToList();
            var count = WorksInSelectedGroups().Count;
            var works = Items.OfType<WorkRow>().Count(r => r.IsSelected);
            if (cards.Count > 0 && cards.TrueForAll(c => c.IsAlbum))
                return cards.Count == 1 && works == 0 ? $"この {count:N0} 曲をまとめて変更" : $"選んだ {cards.Count + works:N0} 個（計 {count:N0} 件）をまとめて変更";
            if (IsTreeView)
            {
                return cards.Count <= 1 && works == 0 ? $"このフォルダーの {count:N0} 件をまとめて変更"
                    : works == 0 ? $"{cards.Count:N0} フォルダーの {count:N0} 件をまとめて変更"
                    : $"{cards.Count:N0} フォルダーと {works:N0} 件（計 {count:N0} 件）をまとめて変更";
            }
            return cards.Count > 1 ? $"{cards.Count:N0} グループの {count:N0} 件をまとめて変更" : $"このグループの {count:N0} 件をまとめて変更";
        }
    }

    private void ClearSelectionFlags(GalleryItem? except = null)
    {
        foreach (var item in Items)
        {
            if (item.IsSelected && !ReferenceEquals(item, except))
                item.IsSelected = false;
        }
    }

    private void SetAnchor(GalleryItem? item)
    {
        _extendingSelection = true;
        try
        {
            SelectedItem = item;
        }
        finally
        {
            _extendingSelection = false;
        }
    }

    /// <summary>Ctrl+クリック: その項目の選択を切り替える（ほかの選択は残す）。</summary>
    [RelayCommand]
    private void ToggleSelect(GalleryItem? item)
    {
        if (item is null)
            return;
        if (item.IsSelected)
        {
            item.IsSelected = false;
            if (ReferenceEquals(SelectedItem, item))
                SetAnchor(Items.FirstOrDefault(i => i.IsSelected));
        }
        else
        {
            SetAnchor(item);
        }
        SelectionEnd = item;
        OnSelectionChanged();
    }

    /// <summary>Shift+クリック: 起点（最後に単独で選んだ項目）から、その項目までを選ぶ。</summary>
    [RelayCommand]
    private void SelectRange(GalleryItem? item)
    {
        if (item is null)
            return;
        var items = Items;
        var from = IndexOf(items, SelectedItem);
        var to = IndexOf(items, item);
        if (from < 0 || to < 0)
        {
            SelectedItem = item;
            return;
        }
        ClearSelectionFlags();
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++)
            items[i].IsSelected = true;
        SelectionEnd = item;
        OnSelectionChanged();
    }

    /// <summary>右クリック: 選択中の項目ならそのまま（まとめて操作できる）、そうでなければその項目だけを選ぶ。</summary>
    [RelayCommand]
    private void ContextSelect(GalleryItem? item)
    {
        if (item is null)
            return;
        if (item.IsSelected && IsMultiSelected)
        {
            OnSelectionChanged();
            return;
        }
        SelectedItem = item;
    }

    /// <summary>Ctrl+A: 表示中の項目をすべて選ぶ。</summary>
    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items)
            item.IsSelected = true;
        if (SelectedItem is null)
            SetAnchor(Items.FirstOrDefault());
        OnSelectionChanged();
    }

    /// <summary>リスト表示で選択が変わったとき（Ctrl / Shift はリストが処理し、印だけが変わる）。</summary>
    public void NotifyListSelectionChanged()
    {
        if (_areaBase is null) // 囲んでいる間は、離したときに 1 回だけ
            OnSelectionChanged();
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(IsMultiSelected));
        OnPropertyChanged(nameof(IsOneSelected));
        OnPropertyChanged(nameof(SelectionText));
        NotifyLookupMenus();
        OnPropertyChanged(nameof(FavoriteMenuText));
        OnPropertyChanged(nameof(EditTagsMenuText));
        OnPropertyChanged(nameof(TagWithAiMenuText));
        OnPropertyChanged(nameof(CanTagWithAiMenu));
        OnPropertyChanged(nameof(TranscribeMenuText));
        OnPropertyChanged(nameof(TranscribeEnglishMenuText));
        OnPropertyChanged(nameof(CanTranscribeMenu));
        OnPropertyChanged(nameof(CanShowAiPromptMenu));
        OnPropertyChanged(nameof(HasAiTagsInTargets));
        OnPropertyChanged(nameof(ShowAiInDiskFileMenu));
        OnPropertyChanged(nameof(DeleteMenuText));
        OnPropertyChanged(nameof(BulkRenameMenuText));
        OnPropertyChanged(nameof(CanBulkRename));
        OnPropertyChanged(nameof(GroupSelectionText));
        OnPropertyChanged(nameof(CountText));
        RenameCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        RefreshDetails(); // 2026-11-22: 詳細ペイン
        if (IsInboxPage || AuthorDestinations.Count > 0)
            RefreshAuthorDestinations(); // 2026-11-24: 入れる先の先頭に、選んだ作品の作者のフォルダー
    }

    /// <summary>選んでいる作品（カードなら、その中の作品）の ID。</summary>
    private IReadOnlyCollection<string> SelectedWorkIds() => [.. (SelectedItem is GroupCard ? WorksInSelectedGroups() : SelectedWorks).Select(r => r.Work.Id)];

    /// <summary>再読み込みのあと、同じ作品を選び直す（最初の 1 件が起点）。</summary>
    private void RestoreSelection(IReadOnlyCollection<string> workIds)
    {
        var rows = ShownRowsOf(workIds); // 2026-11-20 #2: 差分で直せる画面では、行の参照で探す（ID の文字列を 1 件ずつ読まない）
        if (IsFolderMode && rows.Count == 0)
        {
            // 2026-11-22: フォルダー画面の一覧は PC のファイルの行（ライブラリの作品の行は出ない）。ライブラリの作品を変えたとき（フォルダー画面から AI で
            // タグを付けたなど）は、そのファイルの行を選び直す。今のフォルダーのファイルでなければ（フォルダーのカードの中の作品など）、選んでいたものをそのままにする
            // （前は選びが外れていた）
            rows = DiskRowsOfWorks(workIds);
            if (rows.Count == 0)
            {
                OnSelectionChanged();
                return;
            }
        }
        if (IsTreeView)
        {
            // 2026-11-22 フォルダーの階層: 今のフォルダーにじかにある作品はその作品、下の階層の作品はそこへ向かうフォルダーのカードを選び直す
            var items = TreeItemsOf(rows);
            SelectedItem = items.FirstOrDefault();
            foreach (var item in items)
                item.IsSelected = true;
            OnSelectionChanged();
            return;
        }
        if (_hasAlbumCards)
        {
            var shown = AlbumItemsOf(rows);
            SelectedItem = shown.FirstOrDefault();
            foreach (var item in shown)
                item.IsSelected = true;
            OnSelectionChanged();
            return;
        }
        if (Items.Count > 0 && Items[0] is GroupCard { IsMediaCard: true })
        {
            // v0.69.0: メディアのカードからまとめて変えたときは、その作品が入るメディアのカードを選び直す
            var mediaCards = Items.OfType<GroupCard>().Where(c => rows.Any(r => MediaCardFilter(c.MediaId!)(r.Work))).ToList();
            SelectedItem = mediaCards.FirstOrDefault();
            foreach (var card in mediaCards)
                card.IsSelected = true;
            OnSelectionChanged();
            return;
        }
        if (Items.Count > 0 && Items[0] is GroupCard)
        {
            // v0.59.0: グループのカードからまとめて変えたときは、同じグループのカードを選び直す
            var labels = rows.Select(r => r.GroupLabel).ToHashSet(StringComparer.Ordinal);
            var cards = Items.OfType<GroupCard>().Where(c => labels.Contains(c.Label)).ToList();
            SelectedItem = cards.FirstOrDefault();
            foreach (var card in cards)
                card.IsSelected = true;
            OnSelectionChanged();
            return;
        }
        SelectedItem = rows.FirstOrDefault();
        foreach (var row in rows)
            row.IsSelected = true;
        OnSelectionChanged();
    }

    private static int IndexOf(IReadOnlyList<GalleryItem> items, GalleryItem? item)
    {
        if (item is null)
            return -1;
        for (var i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], item))
                return i;
        }
        return -1;
    }
}
