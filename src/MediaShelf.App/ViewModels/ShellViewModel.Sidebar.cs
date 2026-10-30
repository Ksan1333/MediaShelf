using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 設定で足すサイドバーの項目（v0.47.0。2026-10-30 ユーザー決定: ファンに限らず、設定からユーザーが項目を足して表示する。
/// 絞り方はフォルダー・媒体の種類・フォルダーの形式で、組み合わせられる。新しい形式を作ったときもサイドバーに足す）。
/// v0.46.0 の「形式の画面」（設定の形式ごとの「サイドバーに出す」）はこれに移した。
/// </summary>
public partial class ShellViewModel
{
    private readonly List<SidebarEntry> _sidebarItems = [];

    /// <summary>項目の絞り方で選べる媒体の種類（画像は写真も含む）。</summary>
    public static IReadOnlyList<(MediaKind Kind, string Label)> SidebarKinds { get; } =
    [
        (MediaKind.Video, "動画"),
        (MediaKind.Manga, "マンガ"),
        (MediaKind.Audio, "音声"),
        (MediaKind.Game, "ゲーム"),
        (MediaKind.Image, "画像"),
    ];

    /// <summary>設定の「サイドバーの項目」の行（並びはサイドバーと同じ）。</summary>
    public IReadOnlyList<SidebarItemRow> SidebarItemRows =>
        _sidebarItems.Select((e, i) => new SidebarItemRow(e, SidebarConditionText(e), i > 0, i < _sidebarItems.Count - 1)).ToList();

    public bool HasSidebarItems => _sidebarItems.Count > 0;

    public bool HasNoSidebarItems => _sidebarItems.Count == 0;

    public static string NewSidebarId() => Guid.NewGuid().ToString("N");

    // ---- 標準のライブラリ（v0.48.0。2026-10-30 ユーザー決定: 最初は「すべて・動画・マンガ・音声」だけ出し、ほかは設定でオンにする） ----

    /// <summary>設定で出し入れできる標準の項目（「すべて」はいつも出す）。</summary>
    public static IReadOnlyList<string> LibraryChoices { get; } = ["動画", "アニメ", "マンガ", "音声", "ゲーム", "画像"];

    public static IReadOnlyList<string> DefaultLibraryItems { get; } = ["動画", "マンガ", "音声"];

    private readonly HashSet<string> _shownLibrary = [.. DefaultLibraryItems];

    /// <summary>設定の「標準の項目」のチェック。</summary>
    public IReadOnlyList<LibraryToggle> LibraryToggles { get; private set; } = [];

    private bool IsNavShown(NavItem item) =>
        item.IsCustom || item.Section != "ライブラリ" || !LibraryChoices.Contains(item.Label) || _shownLibrary.Contains(item.Label);

    private void LoadLibraryItems(ViewSettings view)
    {
        _shownLibrary.Clear();
        _shownLibrary.UnionWith((view.LibraryItems ?? [.. DefaultLibraryItems]).Where(LibraryChoices.Contains));
        LibraryToggles = LibraryChoices.Select(label => new LibraryToggle(label, _shownLibrary.Contains(label), SetLibraryItemShown)).ToList();
        NavView.Refresh();
    }

    /// <summary>標準の項目を出す・隠す。開いていた項目を隠したら「すべて」に戻す。</summary>
    public void SetLibraryItemShown(string label, bool shown)
    {
        if (!LibraryChoices.Contains(label) || (shown ? !_shownLibrary.Add(label) : !_shownLibrary.Remove(label)))
            return;
        NavView.Refresh();
        if (SelectedNav is { } selected && !IsNavShown(selected))
            SelectedNav = _nav.First(n => n.Label == "すべて");
        SaveSettings();
        StatusText = shown ? $"サイドバーに「{label}」を出しました" : $"サイドバーの「{label}」を隠しました（作品・ファイルには触れません）";
    }

    /// <summary>設定から読む。v0.46.0 の形式の画面（SidebarFormats）は、同じ名前の項目に移す。</summary>
    private void LoadSidebarItems(ViewSettings view)
    {
        _sidebarItems.AddRange((view.SidebarItems ?? []).Where(e => e.HasCondition && e.Label.Trim().Length > 0));
        foreach (var old in view.SidebarFormats ?? [])
        {
            if (_sidebarItems.All(e => e.FormatId != old.FormatId || e.RootId is not null || e.Kinds is { Count: > 0 }))
                _sidebarItems.Add(new SidebarEntry(NewSidebarId(), old.Label, FormatId: old.FormatId));
        }
        ApplySidebarItems();
    }

    /// <summary>絞り方の説明（設定の行・空のときの案内）。</summary>
    public string SidebarConditionText(SidebarEntry entry)
    {
        var parts = new List<string>();
        if (entry.RootId is { } rootId)
        {
            var root = _roots.FirstOrDefault(r => r.Root.Id == rootId)?.Root.DisplayName ?? "（登録していないルート）";
            parts.Add("フォルダー: " + (entry.Folder is { Length: > 0 } folder ? $@"{root}\{folder}" : root));
        }
        if (entry.Kinds is { Count: > 0 } kinds)
            parts.Add("種類: " + string.Join("・", SidebarKinds.Where(k => kinds.Contains(k.Kind)).Select(k => k.Label)));
        if (entry.FormatId is { } formatId)
            parts.Add("形式: " + (FolderFormatList.FirstOrDefault(f => f.Id == formatId)?.Name ?? "（消した形式）"));
        return string.Join(" ・ ", parts);
    }

    /// <summary>絞り方に合うか（すべての条件に合う作品）。</summary>
    public static Func<WorkSummary, bool> SidebarFilter(SidebarEntry entry)
    {
        HashSet<MediaKind>? kinds = null;
        if (entry.Kinds is { Count: > 0 } list)
        {
            kinds = [.. list];
            if (kinds.Contains(MediaKind.Image))
                kinds.Add(MediaKind.Photo);
        }
        var prefix = entry.Folder is { Length: > 0 } folder ? folder.TrimEnd('\\') + "\\" : "";
        return w =>
            (entry.FormatId is null || w.Policy.FormatId == entry.FormatId)
            && (kinds is null || kinds.Contains(w.Kind))
            && (entry.RootId is null || (w.RootId == entry.RootId
                && (prefix.Length == 0 || w.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>設定どおりに、サイドバーの「画像」のあとへ項目を並べ直す。開いていた項目はそのまま（消えたら「すべて」）。</summary>
    private void ApplySidebarItems()
    {
        if (_nav is null)
            return;
        var selected = SelectedNav;
        foreach (var old in _nav.Where(n => n.IsCustom).ToList())
            _nav.Remove(old);
        var at = _nav.ToList().FindIndex(n => n.Label == "画像") + 1;
        foreach (var entry in _sidebarItems)
            _nav.Insert(at++, new NavItem("ライブラリ", entry.Label, "", SidebarFilter(entry), Custom: entry));
        if (selected is { IsCustom: true })
            SelectedNav = _nav.FirstOrDefault(n => n.Custom?.Id == selected.Custom!.Id) ?? _nav.First(n => n.Label == "すべて");
        OnPropertyChanged(nameof(HasSidebarItems));
        OnPropertyChanged(nameof(HasNoSidebarItems));
    }

    private void SidebarItemsChanged()
    {
        ApplySidebarItems();
        SaveSettings();
        OnPropertyChanged(nameof(SidebarItemRows));
    }

    /// <summary>項目を足す（名前がほかの項目と重なれば「名前 (2)」のようにする）。付けた名前を返す。</summary>
    public string AddSidebarItem(SidebarEntry entry)
    {
        var label = entry.Label.Trim();
        for (var n = 2; IsSidebarLabelTaken(label, null); n++)
            label = $"{entry.Label.Trim()} ({n})";
        _sidebarItems.Add(entry with { Label = label });
        SidebarItemsChanged();
        return label;
    }

    private void RemoveSidebarItemsOfFormat(string formatId)
    {
        if (_sidebarItems.RemoveAll(e => e.FormatId == formatId) > 0)
            SidebarItemsChanged();
    }

    private bool IsSidebarLabelTaken(string label, string? exceptId) =>
        _nav.Any(n => !n.IsCustom && n.Label == label) || _sidebarItems.Any(e => e.Id != exceptId && e.Label == label);

    /// <summary>設定の「項目を足す…」。</summary>
    [RelayCommand]
    private void NewSidebarItem()
    {
        var request = _dialogs.EditSidebarItem("サイドバーに項目を足す", new SidebarItemRequest("", null, [], null), FolderFormatList,
            r => ValidateSidebarItem(r, null).Error);
        if (request is null || ValidateSidebarItem(request, null) is not { Entry: { } entry })
            return;
        var label = AddSidebarItem(entry);
        StatusText = $"サイドバーの「ライブラリ」に「{label}」を足しました";
    }

    /// <summary>設定の行の「変える…」。</summary>
    [RelayCommand]
    private void EditSidebarItem(SidebarItemRow? row)
    {
        var index = row is null ? -1 : _sidebarItems.FindIndex(e => e.Id == row.Entry.Id);
        if (row is null || index < 0)
            return;
        var old = row.Entry;
        var request = _dialogs.EditSidebarItem($"「{old.Label}」を変える", ToRequest(old), FolderFormatList, r => ValidateSidebarItem(r, old).Error);
        if (request is null || ValidateSidebarItem(request, old) is not { Entry: { } entry })
            return;
        _sidebarItems[index] = entry;
        SidebarItemsChanged();
        StatusText = $"サイドバーの「{entry.Label}」を変えました";
    }

    [RelayCommand]
    private void RemoveSidebarItem(SidebarItemRow? row)
    {
        if (row is null || _sidebarItems.RemoveAll(e => e.Id == row.Entry.Id) == 0)
            return;
        SidebarItemsChanged();
        StatusText = $"サイドバーから「{row.Entry.Label}」を外しました（作品・ファイルには触れません）";
    }

    [RelayCommand]
    private void MoveSidebarItemUp(SidebarItemRow? row) => MoveSidebarItem(row, -1);

    [RelayCommand]
    private void MoveSidebarItemDown(SidebarItemRow? row) => MoveSidebarItem(row, 1);

    private void MoveSidebarItem(SidebarItemRow? row, int step)
    {
        var index = row is null ? -1 : _sidebarItems.FindIndex(e => e.Id == row.Entry.Id);
        if (index < 0 || index + step < 0 || index + step >= _sidebarItems.Count)
            return;
        (_sidebarItems[index], _sidebarItems[index + step]) = (_sidebarItems[index + step], _sidebarItems[index]);
        SidebarItemsChanged();
    }

    /// <summary>入力の画面に出す値。フォルダーはルートの今の場所（つながっていなければ「ルート名\フォルダー」のまま）。</summary>
    private SidebarItemRequest ToRequest(SidebarEntry entry) =>
        new(entry.Label, entry.RootId is null ? null : FolderDisplayPath(entry), entry.Kinds ?? [], entry.FormatId);

    private string FolderDisplayPath(SidebarEntry entry)
    {
        var root = _roots.FirstOrDefault(r => r.Root.Id == entry.RootId);
        var folder = entry.Folder ?? "";
        return root?.CurrentPath is { } path
            ? (folder.Length == 0 ? path : Path.Combine(path, folder))
            : $@"{root?.Root.DisplayName ?? "?"}\{folder}".TrimEnd('\\');
    }

    /// <summary>入力を検査し、項目にする。名前（空・ほかの項目と同じは不可）、絞り方 1 つ以上、フォルダーは登録したルートの中。</summary>
    public (SidebarEntry? Entry, string? Error) ValidateSidebarItem(SidebarItemRequest request, SidebarEntry? editing)
    {
        var label = request.Label.Trim();
        if (label.Length == 0)
            return (null, "サイドバーに出す名前を入力してください");
        if (IsSidebarLabelTaken(label, editing?.Id))
            return (null, $"「{label}」はサイドバーにもうあります。別の名前にしてください");
        string? rootId = null, folder = null;
        if (request.FolderPath?.Trim() is { Length: > 0 } path)
        {
            if (editing is { RootId: not null } && path == FolderDisplayPath(editing))
            {
                (rootId, folder) = (editing.RootId, editing.Folder); // 変えていない（ルートがつながっていなくてもよい）
            }
            else
            {
                var full = Path.IsPathFullyQualified(path) ? Path.GetFullPath(path).TrimEnd('\\') : null;
                var root = full is null ? null : _roots.FirstOrDefault(r => r.CurrentPath is { } p
                    && (string.Equals(full, p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                        || full.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)));
                if (root is null)
                    return (null, "フォルダーは、登録したライブラリ（ルート）の中から選んでください");
                (rootId, folder) = (root.Root.Id, Path.GetRelativePath(root.CurrentPath!, full!) is "." ? "" : Path.GetRelativePath(root.CurrentPath!, full!));
            }
        }
        var kinds = request.Kinds.Distinct().ToList();
        var entry = new SidebarEntry(editing?.Id ?? NewSidebarId(), label, request.FormatId, rootId, folder, kinds.Count > 0 ? kinds : null);
        return entry.HasCondition ? (entry, null) : (null, "絞り方（フォルダー・種類・形式）を 1 つ以上選んでください");
    }
}

/// <summary>設定の「標準の項目」の 1 つ（チェックで出す・隠す）。</summary>
public sealed partial class LibraryToggle : ObservableObject
{
    private readonly Action<string, bool> _changed;

    public LibraryToggle(string label, bool isShown, Action<string, bool> changed)
    {
        Label = label;
        _isShown = isShown;
        _changed = changed;
    }

    public string Label { get; }

    private bool _isShown;

    public bool IsShown
    {
        get => _isShown;
        set
        {
            if (SetProperty(ref _isShown, value))
                _changed(Label, value);
        }
    }
}

/// <summary>設定の「サイドバーの項目」の 1 行。</summary>
public sealed record SidebarItemRow(SidebarEntry Entry, string ConditionText, bool CanMoveUp, bool CanMoveDown)
{
    public string Label => Entry.Label;
}
