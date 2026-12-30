using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// 入れる先の「新しいフォルダーを作って入れる…」（2026-12-30 ユーザー希望「新着の整理でフォルダを追加できるようにしたい」）:
// 作る場所と名前を聞き、作ったフォルダーへ作品を移す。フォルダーは移すときに作るので、移せなければ空のフォルダーは残らない。
public sealed partial class ShellViewModel
{
    /// <summary>場所を決めずに出す「新しいフォルダーを作って入れる…」（選んだ作品）。</summary>
    public MoveDestination NewFolderDestination => field ??= MoveDestination.NewFolder(MoveToCommand);

    /// <summary>場所を決めずに出す「新しいフォルダーを作って入れる…」（ビューアで見ている作品）。</summary>
    public MoveDestination ActionNewFolderDestination => field ??= MoveDestination.NewFolder(ActionMoveToCommand);

    /// <summary>メニューの終わりに出す項目（作る場所がなければ出さない）。</summary>
    private IEnumerable<MoveDestination> NewFolderItems(MoveDestination item) => HasDestinations ? [item] : [];

    /// <summary>作る場所と名前を聞き、作るフォルダーを入れる先にして move で移す。やめたときは何もしない。</summary>
    private async Task MoveToNewFolderAsync(MoveDestination asked, IReadOnlyList<WorkRow> targets, Func<MoveDestination, Task> move)
    {
        if (targets.Count == 0)
        {
            StatusText = "移す作品を選んでください";
            return;
        }
        var places = NewFolderPlaces(asked, targets[0]);
        if (places.Count == 0)
            return;
        var what = targets.Count == 1 ? $"「{targets[0].DisplayName}」" : $"{targets.Count:N0} 件";
        var ideas = await FolderIdeasAsync(targets[0]);
        if (_dialogs.AskNewFolder(new NewFolderRequest(what, [.. places.Select(p => p.PathText)], 0, DestinationQuery.Trim()) { Ideas = ideas }) is not { } answer
            || answer.Place < 0 || answer.Place >= places.Count)
            return;
        var place = places[answer.Place];
        var relative = place.RelativePath.Length == 0 ? answer.Name : place.RelativePath + "\\" + answer.Name;
        await move(MoveDestination.Leaf(DestinationKind.Found, place.PathText + " › " + answer.Name, place.RootId, relative,
            place.FolderText + "\\" + answer.Name, asked.Command));
        _destinationIndex = null; // 作ったフォルダーも探せるように、次に探すときに読み直す
        _foldersByName = null;
    }

    /// <summary>
    /// 作れる場所（先頭がはじめに選ぶ場所）: 押したメニューのフォルダー → 作品のメディアのフォルダー → 最近使った先のすぐ上のフォルダー → 残りの入れる先。
    /// </summary>
    private List<(string RootId, string RelativePath, string FolderText, string PathText)> NewFolderPlaces(MoveDestination asked, WorkRow row)
    {
        var places = new List<(string RootId, string RelativePath, string FolderText, string PathText)>();
        if (asked.RootId.Length > 0)
            places.Add((asked.RootId, asked.RelativePath, asked.FolderText, asked.PathText));
        if (AuthorFolderTarget(row) is { } own)
            Add(own.RootId, own.RelativePath);
        foreach (var recent in _recentDestinations)
        {
            if (System.IO.Path.GetDirectoryName(recent.Path) is { } parent && Core.Catalog.AuthorFolders.Find(parent) is null)
                Add(recent.RootId, parent);
        }
        foreach (var top in Destinations)
            Add(top.RootId, top.RelativePath);
        return [.. places.DistinctBy(p => (p.RootId, p.RelativePath.ToUpperInvariant()))];

        void Add(string rootId, string path)
        {
            if (DescribeDestination(Destinations, rootId, path) is { } text)
                places.Add((rootId, path, text.FolderText, text.PathText));
        }
    }
}
