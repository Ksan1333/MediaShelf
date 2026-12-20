using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>コレクションの中身のいちばん上の見出し（作品と一緒にスクロールする）。</summary>
public sealed record CollectionHeaderRow(CollectionPage Page) : GalleryRow;

/// <summary>コレクションに入れた、ライブラリの外のファイル。</summary>
public sealed record OutsideFile(string ItemId, string Name, string? Path, bool IsFound, bool IsFolder)
{
    public bool IsMissing => !IsFound;
    public string Glyph => IsFolder ? "\uE8B7" : "\uE8A5";
    public string ToolTip => IsFound ? Path! : $"{Name}\n見つかりません（ドライブがつながっていないか、動かしたか、消しました）";
}

/// <summary>コレクションの見出しに出すこと。</summary>
public sealed partial class CollectionPage(string id) : ObservableObject
{
    public string Id => id;

    [ObservableProperty]
    public partial string Name { get; internal set; } = "";

    [ObservableProperty]
    public partial string Description { get; internal set; } = "";

    /// <summary>「93 件 ・ 2024/7/12 〜 7/15」。</summary>
    [ObservableProperty]
    public partial string Detail { get; internal set; } = "";

    [ObservableProperty]
    public partial string Kinds { get; internal set; } = "";

    [ObservableProperty]
    public partial WorkRow? Cover { get; internal set; }

    [ObservableProperty]
    public partial bool IsRule { get; internal set; }

    [ObservableProperty]
    public partial bool HasLock { get; internal set; }

    [ObservableProperty]
    public partial IReadOnlyList<OutsideFile> Outside { get; internal set; } = [];

    /// <summary>何も入っていないときの案内（入っていれば空）。</summary>
    [ObservableProperty]
    public partial string Empty { get; internal set; } = "";

    public bool IsByHand => !IsRule;

    partial void OnIsRuleChanged(bool value) => OnPropertyChanged(nameof(IsByHand));
}

// 1 つのコレクションの中身。タグの画面と同じく、一覧の中の画面（NavItem.Host = コレクション）にする。
public partial class ShellViewModel
{
    /// <summary>コレクションの中身の項目の名前の頭（ほかの項目と重ならない。画面のタブが覚える）。</summary>
    public const string CollectionViewPrefix = "コレクション^";

    /// <summary>コレクションの中身の並べ方を覚える名前（メディアの Id と重ならない）。</summary>
    internal const string CollectionPageView = "collection-page";

    public bool IsCollectionView => SelectedNav is { Host: CollectionsLabel };

    /// <summary>手で並べられる（手で作ったコレクションを、手で並べた順で見ている）。</summary>
    public bool CanArrangeCollection => IsCollectionView && CollectionPage is { IsRule: false } && SortBy == Services.SortBy.Manual && !SortDescending;

    /// <summary>手で作ったコレクションの中（「外す」「メモ」を出す）。</summary>
    public bool IsHandCollection => IsCollectionView && CollectionPage is { IsRule: false };

    /// <summary>見出し（ほかの画面では null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHandCollection), nameof(CanArrangeCollection))]
    public partial CollectionPage? CollectionPage { get; private set; }

    private string? OpenCollectionId => IsCollectionView ? SelectedNav!.Label[CollectionViewPrefix.Length..] : null;

    private string CollectionViewName => IsCollectionView ? CollectionPage?.Name ?? SelectedNav!.TabLabel ?? "" : "";

    /// <summary>今開いているコレクション（作品 Id → 入れた記録。条件で作ったものは、条件に合うかを見る）。</summary>
    private sealed record OpenedCollection(CollectionSummary Summary, IReadOnlyDictionary<string, CollectionItem> Items, Func<WorkSummary, bool>? Matches);

    private OpenedCollection? _collection;

    private NavItem CollectionNav(string id, string name) => new("", CollectionViewPrefix + id, "", IsInOpenCollection, Host: CollectionsLabel, TabLabel: name);

    private NavItem? CollectionNavFromLabel(string label) =>
        label.StartsWith(CollectionViewPrefix, StringComparison.Ordinal) && label.Length > CollectionViewPrefix.Length && CanCollect
            ? CollectionNav(label[CollectionViewPrefix.Length..], CollectionsLabel) : null;

    private bool IsInOpenCollection(WorkSummary work) =>
        _collection is { } open && (open.Matches is { } matches ? matches(work) : open.Items.ContainsKey(work.Id));

    private void OpenCollection(string id, string name)
    {
        if (OpenCollectionId == id)
            RefreshCollections();
        else
            SelectedNav = CollectionNav(id, name);
    }

    /// <summary>カードを押した。鍵がかかっていれば、先に PIN を聞く。</summary>
    [RelayCommand]
    private async Task OpenCollectionCardAsync(CollectionCard? card)
    {
        if (card is null)
            return;
        if (card.IsLocked)
        {
            if (await ReadOpenCollectionAsync(card.Id) is { } one)
                OpenCollection(one.Id, one.Name);
        }
        else
            OpenCollection(card.Id, card.Name);
    }

    private void CloseCollectionView() => SelectedNav = _nav.First(n => n.IsCollections);

    /// <summary>ほかの画面へ移った・別のコレクションを開いた。</summary>
    private void LeaveCollectionView()
    {
        if (_collection is null && CollectionPage is null)
            return;
        foreach (var row in _rowCache.Values)
            row.CollectionNote = "";
        _collection = null;
        CollectionPage = null;
    }

    private async Task LoadCollectionViewAsync()
    {
        var version = ++_collectionsVersion;
        if (OpenCollectionId is not { } id || !_worksRead)
            return;
        var isInMedia = MediaCheck();
        try
        {
            var read = await Task.Run(() =>
            {
                if (_library.ListCollections().FirstOrDefault(c => c.Id == id) is not { } one || (one.IsLocked && !_library.OpenedLocks.Contains(id)))
                    return null;
                var items = _library.ListCollectionItems(id);
                var pathOf = _library.CollectionFilePaths();
                var outside = items.Where(i => i.WorkId is null).Select(i =>
                {
                    var path = pathOf(i);
                    var isFolder = Directory.Exists(path);
                    return new OutsideFile(i.Id, Path.GetFileName(i.Path!), path, isFolder || File.Exists(path), isFolder);
                }).ToList();
                return new
                {
                    Open = new OpenedCollection(one, items.Where(i => i.WorkId is not null).ToDictionary(i => i.WorkId!, StringComparer.Ordinal),
                        one.Rule is { } rule ? Recommender.Matcher(rule, isInMedia) : null),
                    Outside = outside,
                };
            });
            if (version != _collectionsVersion || OpenCollectionId != id)
                return;
            if (read is null)
            {
                CloseCollectionView(); // 消した・鍵を閉じた
                return;
            }
            _collection = read.Open;
            var page = CollectionPage?.Id == id ? CollectionPage : new CollectionPage(id);
            var one = read.Open.Summary;
            (page.Name, page.Description, page.IsRule, page.HasLock, page.Outside) = (one.Name, one.Description, one.Rule is not null, one.IsLocked, read.Outside);
            CollectionPage = page;
            OnPropertyChanged(nameof(IsHandCollection));
            ApplyFilter();
            UpdateTabTitle();
            RaiseTopBar();
        }
        catch (DbException ex)
        {
            if (version == _collectionsVersion)
                StatusText = $"コレクションを読めませんでした: {ex.Message}";
        }
    }

    /// <summary>見出しの数・期間・表紙を、今の一覧に合わせる（絞り込みの前の、コレクションの全部から）。</summary>
    private void UpdateCollectionPage()
    {
        if (_collection is not { } open || CollectionPage is not { } page)
            return;
        var works = FilterWorks(_allWorks, IsInOpenCollection).ToList();
        if (open.Matches is null)
            works.Sort((a, b) => open.Items[a.Id].Position.CompareTo(open.Items[b.Id].Position));
        page.Detail = DetailOf(open.Summary, works, page.Outside.Count);
        page.Kinds = KindsOf(works, page.Outside.Count);
        page.Cover = CoverOf(open.Summary, works) is { } cover ? RowFor(cover) : null;
        page.Empty = works.Count + page.Outside.Count > 0 ? ""
            : open.Matches is not null ? "条件に合う作品がありません。「…」の「条件を変える…」で直せます。"
            : "まだ何も入っていません。作品の右クリック「コレクションに入れる…」で入れます。";
    }

    /// <summary>手で並べた順（条件で作ったものは、名前の順のまま）。</summary>
    private List<WorkRow> ByHand(IEnumerable<WorkRow> rows)
    {
        if (_collection is not { Matches: null } open)
            return [.. rows];
        var list = rows.OrderBy(r => open.Items.TryGetValue(r.Work.Id, out var item) ? item.Position : int.MaxValue).ToList();
        foreach (var row in list)
            row.CollectionNote = open.Items.GetValueOrDefault(row.Work.Id)?.Note ?? "";
        return list;
    }

    // ---- 中の作品への操作 ----

    /// <summary>選んだ作品をコレクションから外す（作品とファイルはそのまま）。</summary>
    [RelayCommand]
    private async Task RemoveFromCollectionAsync(WorkRow? row)
    {
        if (_collection is not { Matches: null } open)
            return;
        var items = TargetsOf(row).Select(r => open.Items.GetValueOrDefault(r.Work.Id)?.Id).OfType<string>().ToList();
        await RemoveItemsAsync(open.Summary, items);
    }

    [RelayCommand]
    private async Task RemoveOutsideFileAsync(OutsideFile? file)
    {
        if (file is not null && _collection is { } open)
            await RemoveItemsAsync(open.Summary, [file.ItemId]);
    }

    private async Task RemoveItemsAsync(CollectionSummary one, IReadOnlyList<string> items)
    {
        if (items.Count == 0)
            return;
        // 戻すときは、メモと並びごと戻す（今あるものは触らない）
        var backup = await Task.Run(() =>
        {
            var read = _library.ReadCollection(one.Id);
            _library.RemoveFromCollection(items);
            return read;
        });
        await AfterItemsChangedAsync(one.Id);
        if (backup is not null)
        {
            PushUndo(new UndoStep($"「{one.Name}」から外す", $"「{one.Name}」に戻しました", async () =>
            {
                await Task.Run(() => _library.RestoreCollection(backup));
                await AfterItemsChangedAsync(one.Id);
                return null;
            }));
        }
        StatusText = $"{items.Count:N0} 件を「{one.Name}」から外しました（作品はそのままです）。Ctrl+Z で元に戻せます";
    }

    [RelayCommand]
    private async Task EditCollectionNoteAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is null || _collection is not { Matches: null } open || open.Items.GetValueOrDefault(row.Work.Id) is not { } item)
            return;
        if (_dialogs.PromptText($"「{row.DisplayName}」のメモ", "このコレクションの中だけで、絵の下に出します。空にすると消えます。", item.Note, "保存", [],
                text => text.Trim().Length > 200 ? "200 文字までにしてください" : null) is not { } note || note.Trim() == item.Note)
            return;
        await SaveNoteAsync(item.Id, note.Trim());
        PushUndo(new UndoStep("メモの変更", "メモを元に戻しました", async () =>
        {
            await SaveNoteAsync(item.Id, item.Note);
            return null;
        }));
        StatusText = "メモを保存しました。Ctrl+Z で元に戻せます";
    }

    private async Task SaveNoteAsync(string itemId, string note)
    {
        await Task.Run(() => _library.SetCollectionNote(itemId, note));
        RefreshCollectionsEverywhere();
    }

    [RelayCommand]
    private async Task SetCollectionCoverAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is not null && _collection is { } open)
            await ChangeCollectionAsync(open.Summary, open.Summary with { Cover = row.Work.Id }, $"表紙を「{row.DisplayName}」にしました");
    }

    /// <summary>「先頭へ」「最後へ」。</summary>
    [RelayCommand]
    private Task MoveInCollectionToStartAsync(WorkRow? row) => ArrangeAsync(TargetsOf(row), ShownOrder().FirstOrDefault(r => !TargetsOf(row).Contains(r)));

    [RelayCommand]
    private Task MoveInCollectionToEndAsync(WorkRow? row) => ArrangeAsync(TargetsOf(row), null);

    private IReadOnlyList<WorkRow> ShownOrder() => [.. Items.OfType<WorkRow>()];

    /// <summary>rows を before の前へ並べ直す（null なら最後へ）。絞り込みで見えていない作品の並びは変えない。</summary>
    public async Task ArrangeAsync(IReadOnlyList<WorkRow> rows, WorkRow? before)
    {
        if (!CanArrangeCollection || _collection is not { } open || rows.Count == 0 || (before is not null && rows.Contains(before)))
            return;
        var moved = rows.Select(r => r.Work.Id).Where(open.Items.ContainsKey).ToHashSet(StringComparer.Ordinal);
        var old = open.Items.Values.OrderBy(i => i.Position).ThenBy(i => i.AddedUtc).ToList();
        var next = old.Where(i => !moved.Contains(i.WorkId!)).ToList();
        var at = before is null ? next.Count : next.FindIndex(i => i.WorkId == before.Work.Id);
        next.InsertRange(at < 0 ? next.Count : at, old.Where(i => moved.Contains(i.WorkId!)));
        if (next.SequenceEqual(old))
            return;
        async Task Save(IReadOnlyList<CollectionItem> order)
        {
            await Task.Run(() => _library.ReorderCollection([.. order.Select(i => i.Id)]));
            RefreshCollectionsEverywhere();
        }
        await Save(next);
        PushUndo(new UndoStep("並べ替え", "並びを元に戻しました", async () =>
        {
            await Save(old);
            return null;
        }));
        StatusText = $"{moved.Count:N0} 件を動かしました。Ctrl+Z で元に戻せます";
    }

    [RelayCommand]
    private async Task OpenOutsideFileAsync(OutsideFile? file)
    {
        if (file is not { IsFound: true, Path: { } path })
            return;
        if (file.IsFolder)
            OpenDiskNodeFromSidebar(FolderLocation.OnDisk(path));
        else
            await OpenFileAsync(path);
    }

    /// <summary>ライブラリの外のファイルを、フォルダー画面で見る。</summary>
    [RelayCommand]
    private async Task ShowOutsideFileAsync(OutsideFile? file)
    {
        if (file?.Path is { } path && Path.GetDirectoryName(path) is { } folder && await _drives.QueryAsync(() => Directory.Exists(folder)))
            OpenDiskNodeFromSidebar(FolderLocation.OnDisk(folder));
    }
}
