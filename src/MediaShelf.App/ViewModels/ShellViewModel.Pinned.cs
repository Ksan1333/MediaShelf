using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

// ---- サイドバーの「ピン留め」（前は「お気に入り」。作品のお気に入りと紛らわしいので 2026-12-23 に名前を変えた）。2026-12-16 ユーザー希望「エクスプローラーのお気に入りを引っ張ってきてほしいが、並び方は縦１列がいい」 ----
// エクスプローラーのクイック アクセスにピン留めしたフォルダーを、フォルダーのツリーのいちばん上に縦 1 列で出す。
// 写しは持たない: ここで付ける・外すとエクスプローラーのものが変わり、エクスプローラーで変えたものは窓に戻ったときに読み直す。
public sealed partial class ShellViewModel
{
    public const string PinnedGroup = "ピン留め";

    /// <summary>フォルダーのピン留めの元（null なら出さない）。</summary>
    public IPinnedFolders? PinnedSource { get; init; }

    private IReadOnlyList<PinnedFolder> _pinned = [];

    private Task _pinnedTask = Task.CompletedTask;

    private DateTime _pinnedReadAt;

    /// <summary>フォルダーのピン留めを読み終わるまで（テスト・画面の書き出し用）。</summary>
    public Task PinnedLoading => _pinnedTask;

    /// <summary>フォルダーのピン留めを裏で読み直し、変わっていたらツリーに出す。窓に戻るたびに呼ばれるので、すぐ前に読んでいれば読まない。</summary>
    public Task RefreshPinnedAsync(bool force = false)
    {
        if (PinnedSource is not { } source || !_pinnedTask.IsCompleted || (!force && DateTime.UtcNow - _pinnedReadAt < TimeSpan.FromSeconds(5)))
            return _pinnedTask;
        return _pinnedTask = Run();

        async Task Run()
        {
            var read = await Task.Run(source.Read);
            _pinnedReadAt = DateTime.UtcNow;
            if (read is null || read.SequenceEqual(_pinned))
                return;
            _pinned = read;
            ShowPinned();
        }
    }

    /// <summary>ツリーのピン留めのまとまりだけを差し替える（ほかの開いた枝はそのまま）。</summary>
    private void ShowPinned()
    {
        if (_diskTree is null)
            return;
        var at = -1;
        for (var i = 0; i < _diskTree.Count; i++)
            if (_diskTree[i].Key == PinnedGroup)
                at = i;
        var group = BuildPinnedNode();
        if (at >= 0 && group is not null)
            _diskTree[at] = group;
        else if (at >= 0)
            _diskTree.RemoveAt(at);
        else if (group is not null)
            _diskTree.Insert(0, group);
        RaiseSideFolders();
    }

    private SideTreeNode? BuildPinnedNode()
    {
        List<SideTreeNode> rows = [.. _pinned.Select(p => FolderNode(p.Path, p.Name, toolTip: p.Path, glyph: PlaceGlyph(p.Path))), .. _places.Select(PlaceNode).OfType<SideTreeNode>()];
        return rows.Count == 0 ? null : GroupNode(PinnedGroup, rows, "ピン留めした場所（フォルダーは、エクスプローラーのクイック アクセスと同じもの）", "\uE718");
    }

    /// <summary>デスクトップ・ダウンロードなどの、決まった場所のアイコン（ほかはフォルダー）。</summary>
    internal static string? PlaceGlyph(string path)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        (string Path, string Glyph)[] places =
        [
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "\uE7F4"),
            (Path.Combine(profile, "Downloads"), "\uE896"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "\uE8B9"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "\uE714"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "\uE8D6"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "\uE8A5"),
        ];
        return places.FirstOrDefault(p => p.Path.Length > 0 && SamePath(p.Path, path)).Glyph;
    }

    // ---- 右クリックの「サイドバーにピン留め」「ピン留めを外す」 ----

    private string? MenuFolderPath => _menuCard is FolderItem { Location: { IsDisk: true, Path.Length: > 0 } location } ? location.Path : null;

    public bool CardCanPin => PlaceOf(_menuCard) is not null || (PinnedSource is not null && MenuFolderPath is not null);

    public string CardPinText => PlaceOf(_menuCard) is { } place ? PinTextOf(place) : IsPinned(MenuFolderPath) ? UnpinText : PinText;

    internal bool IsPinned(string? path) => path is not null && _pinned.Any(p => SamePath(p.Path, path));

    private async Task TogglePinAsync(string path)
    {
        if (PinnedSource is not { } source)
            return;
        var pin = !IsPinned(path);
        var done = await Task.Run(() => source.Set(path, pin));
        await _pinnedTask;
        await RefreshPinnedAsync(force: true);
        StatusText = !done ? $"「{DiskName(path)}」{(pin ? "をピン留め" : "のピン留めを外すことが")}できませんでした"
            : pin ? $"「{DiskName(path)}」をサイドバーにピン留めしました（エクスプローラーのクイック アクセスにも出ます）"
            : $"「{DiskName(path)}」のピン留めを外しました（エクスプローラーのクイック アクセスからも外れます）";
    }
}
