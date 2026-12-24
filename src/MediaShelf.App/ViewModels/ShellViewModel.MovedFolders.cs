using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;

namespace MediaShelf.App.ViewModels;

// ---- 名前を変えた・移したフォルダーを指している設定（並べ方・ピン留め・探すフォルダーなど）を、新しい場所へ付け替える ----
public sealed partial class ShellViewModel
{
    /// <summary>移したフォルダー（中も）を指している、どの窓の設定も新しい場所にする。before・after は移す前と後の登録。</summary>
    private void FollowMovedFolder(string from, string to, IReadOnlyList<RootStatus> before, IReadOnlyList<RootStatus> after)
    {
        (from, to) = (Path.TrimEndingDirectorySeparator(from), Path.TrimEndingDirectorySeparator(to));
        foreach (var shell in Group?.Shells ?? [this])
            shell.TakeMovedFolder(path => CatalogStore.IsUnder(path, from) ? to + path[from.Length..] : null, before, after);
    }

    private void TakeMovedFolder(Func<string, string?> moved, IReadOnlyList<RootStatus> before, IReadOnlyList<RootStatus> after)
    {
        bool Fix(IList<string> paths)
        {
            var changed = false;
            for (var i = paths.Count - 1; i >= 0; i--)
            {
                if (moved(paths[i]) is not { } path)
                    continue;
                if (paths.Contains(path, StringComparer.OrdinalIgnoreCase) && !string.Equals(paths[i], path, StringComparison.OrdinalIgnoreCase))
                    paths.RemoveAt(i); // まとめた先が、もう入っている
                else
                    paths[i] = path;
                changed = true;
            }
            return changed;
        }
        string? PathOf(string rootId, string relative) =>
            (before.FirstOrDefault(r => r.Root.Id == rootId) ?? after.FirstOrDefault(r => r.Root.Id == rootId))?.CurrentPath is { } root ? Path.Join(root, relative).TrimEnd('\\') : null;
        // フォルダーの階層の「登録の ID | 相対パス」
        string? MovedKey(string key)
        {
            var mark = key.IndexOf(TreeRootMark);
            if (mark < 0 || PathOf(key[..mark], key[(mark + 1)..]) is not { } old || moved(old) is not { } path)
                return null;
            var root = after.Where(r => r.CurrentPath is { } at && CatalogStore.IsUnder(path, Path.TrimEndingDirectorySeparator(at))).MaxBy(r => r.CurrentPath!.Length);
            return root is null ? null : root.Root.Id + TreeRootMark + path[Path.TrimEndingDirectorySeparator(root.CurrentPath!).Length..].TrimStart('\\');
        }

        var changed = Fix(_recentFolders) | Fix(_shrinkFolders);
        if (Fix(ContentFolders) | Fix(_contentFolders) | Fix(SpeechFolders) | Fix(_speechFolders))
        {
            changed = true;
            IndexContentSoon(TimeSpan.Zero);
        }
        foreach (var key in _folderViews.Keys.ToList())
        {
            if (MovedKey(key) is not { } now)
                continue;
            _folderViews.Remove(key, out var view);
            _folderViews[now] = view!;
            changed = true;
        }
        var places = _places.Select(p => p.Group is { } group && MovedKey(group) is { } now
            ? p with { Group = now, Name = p.Name == TreeFolderName(group) ? TreeFolderName(now) : p.Name } : p).ToList();
        if (!places.SequenceEqual(_places))
        {
            _places = places;
            ShowPinned();
            changed = true;
        }
        for (var i = _recentDestinations.Count - 1; i >= 0; i--)
        {
            var recent = _recentDestinations[i];
            if (MovedKey(recent.RootId + TreeRootMark + recent.Path) is not { } now)
                continue;
            var place = new RecentDestinationState(now[..now.IndexOf(TreeRootMark)], now[(now.IndexOf(TreeRootMark) + 1)..]);
            _recentDestinations.RemoveAt(i);
            if (!_recentDestinations.Contains(place))
                _recentDestinations.Insert(Math.Min(i, _recentDestinations.Count), place);
            changed = true;
        }
        foreach (var set in _ignoredDuplicates.Values.SelectMany(v => v).Where(s => s.Any(p => moved(p) is not null)).ToList())
        {
            var paths = set.Select(p => moved(p) ?? p).ToList();
            set.Clear();
            set.UnionWith(paths);
            changed = true;
        }
        var off = _duplicateOffFolders.ToList();
        if (Fix(off))
        {
            _duplicateOffFolders.Clear();
            _duplicateOffFolders.UnionWith(off);
        }
        if (Fix(_duplicateFolders) | Fix(_duplicateKeepFolders) | Fix(_duplicateExcludedFolders))
            OnDuplicateFoldersChanged(); // 前の結果は前の場所のファイルなので消える。設定も書く
        else if (changed)
            SaveSettings();
        if (_media.Any(m => m.Folders.Concat(m.ExcludedFolders).Any(f => PathOf(f.RootId, f.RelativePath) is { } path && moved(path) is not null)))
            ReloadMedia();
        MoveFoldersInTabs(moved, MovedKey);
    }

    // ---- 開いているタブと、戻る・進むの場所 ----

    /// <summary>タブが覚えている場所（裏のタブの今の場所と、戻る・進むの場所）。前に出ているタブの今の場所は、この窓が持っている。</summary>
    private List<ScreenTab> RememberedPlaces()
    {
        var places = ScreenTabs.Where(t => !ReferenceEquals(t, _activeTab)).ToList();
        places.AddRange(ScreenTabs.SelectMany(t => t.PagesBack.Concat(t.PagesForward)));
        return places;
    }

    /// <summary>名前の変わったタグ・作者の画面を開いているタブを、新しい名前の画面にする（残すと、開き直したときに空になる）。</summary>
    private void RenamePageInTabs(string page, string to)
    {
        bool Is(string? label) => string.Equals(label, page, StringComparison.OrdinalIgnoreCase);
        if (NavOf(to) is not { TabLabel: { } name, Host: { } host } nav)
            return;
        foreach (var place in RememberedPlaces().Where(p => Is(p.NavLabel)))
        {
            place.NavLabel = to;
            Retitle(place, name, $"{host} › {name}");
        }
        if (Is(SelectedNav?.Label))
            ReturnTo(nav);
    }

    /// <summary>名前の変わったメディア（前の名前 → 今の名前）の画面を覚えているタブと、その中のフォルダーのピン留めを、今の名前にする。</summary>
    private void FollowRenamedMedia(Dictionary<string, string> renamed)
    {
        if (renamed.Count == 0)
            return;
        // 作者の画面は、メディアの名前の札で絞る
        string? Tab(string page, string? group) =>
            group is not null && page.StartsWith(AuthorFolders.Prefix, StringComparison.Ordinal) && renamed.TryGetValue(group, out var now) ? now : group;
        _openGroup = Tab(SelectedNav?.Label ?? "", _openGroup);
        foreach (var place in RememberedPlaces())
        {
            place.OpenGroup = Tab(place.NavLabel, place.OpenGroup);
            if (!renamed.TryGetValue(place.NavLabel, out var to))
                continue;
            if (place.Place is { } shown)
                Retitle(place, shown.Title == place.NavLabel ? to : shown.Title,
                    shown.Path == place.NavLabel || shown.Path.StartsWith(place.NavLabel + " › ", StringComparison.Ordinal) ? to + shown.Path[place.NavLabel.Length..] : shown.Path);
            place.NavLabel = to;
        }
        var places = _places.Select(p => p with { Page = renamed.GetValueOrDefault(p.Page, p.Page), Group = Tab(p.Page, p.Group) }).ToList();
        if (places.SequenceEqual(_places))
            return;
        _places = places;
        SaveSettings();
    }

    private void MoveFoldersInTabs(Func<string, string?> moved, Func<string, string?> movedKey)
    {
        FolderLocation? Moved(FolderLocation at)
        {
            if (at.RootId is null)
                return null;
            if (at.IsDisk)
                return moved(at.Path) is { } path ? FolderLocation.OnDisk(path) : null;
            return movedKey(at.RootId + TreeRootMark + at.Path) is { } key ? new(key[..key.IndexOf(TreeRootMark)], key[(key.IndexOf(TreeRootMark) + 1)..]) : null;
        }
        List<FolderLocation> All(IEnumerable<FolderLocation> places) => [.. places.Select(p => Moved(p) ?? p)];
        string? Key(string? key) => key is null ? null : movedKey(key) ?? key;

        foreach (var place in RememberedPlaces())
        {
            (place.Back, place.Forward) = (All(place.Back), All(place.Forward));
            (place.OpenGroup, place.ScopeFolder) = (Key(place.OpenGroup), Key(place.ScopeFolder));
            if (Moved(place.Location) is not { } location)
                continue;
            place.Location = location;
            if (location.IsDisk && FindNav(place.NavLabel) is { IsFolderBrowser: true } folders)
                Retitle(place, DiskName(location.Path), string.Join(" › ", [folders.Label, .. CrumbsOf(location).Skip(1).Select(c => c.Label)]));
        }
        var (back, forward) = (All(_back.Reverse()), All(_forward.Reverse()));
        _back.Clear();
        back.ForEach(_back.Push);
        _forward.Clear();
        forward.ForEach(_forward.Push);
        (_openGroup, _scopeFolder) = (Key(_openGroup), Key(_scopeFolder));
        if (Moved(_location) is not { } now)
            return;
        _location = now;
        ReloadFolder();
    }

    /// <summary>しまってあるタブの名前を直す（作品を開いているタブの名前は、その作品のまま）。</summary>
    private static void Retitle(ScreenTab tab, string title, string path)
    {
        if (tab.Place is not { } place)
            return;
        if (tab.Title == place.Title)
            (tab.Title, tab.Path) = (title, path);
        tab.Place = (title, place.Glyph, place.TileKey, path);
    }
}
