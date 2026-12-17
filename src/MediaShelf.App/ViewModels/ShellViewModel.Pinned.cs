using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Services;
using MediaShelf.Platform;

namespace MediaShelf.App.ViewModels;

// ---- サイドバーの「お気に入り」（2026-12-16 ユーザー希望「エクスプローラーのお気に入りを引っ張ってきてほしいが、並び方は縦１列がいい」）----
// エクスプローラーのクイック アクセスにピン留めしたフォルダーを、フォルダーのツリーのいちばん上に縦 1 列で出す。
// 写しは持たない: ここで付ける・外すとエクスプローラーのものが変わり、エクスプローラーで変えたものは窓に戻ったときに読み直す。
public sealed partial class ShellViewModel
{
    public const string PinnedGroup = "お気に入り";

    /// <summary>お気に入りの元（null なら出さない）。</summary>
    public IPinnedFolders? PinnedSource { get; init; }

    private IReadOnlyList<PinnedFolder> _pinned = [];

    private Task _pinnedTask = Task.CompletedTask;

    private DateTime _pinnedReadAt;

    /// <summary>お気に入りを読み終わるまで（テスト・画面の書き出し用）。</summary>
    public Task PinnedLoading => _pinnedTask;

    /// <summary>お気に入りを裏で読み直し、変わっていたらツリーに出す。窓に戻るたびに呼ばれるので、すぐ前に読んでいれば読まない。</summary>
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

    /// <summary>ツリーのお気に入りのまとまりだけを差し替える（ほかの開いた枝はそのまま）。</summary>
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

    private SideTreeNode? BuildPinnedNode() => _pinned.Count == 0 ? null
        : GroupNode(PinnedGroup, [.. _pinned.Select(p => FolderNode(p.Path, p.Name, toolTip: p.Path, glyph: PlaceGlyph(p.Path)))],
            "エクスプローラーのクイック アクセスにピン留めしたフォルダー", "\uE734");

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

    // ---- 右クリックの「お気に入りに追加・から外す」 ----

    private string? MenuFolderPath => _menuCard is FolderItem { Location: { IsDisk: true, Path.Length: > 0 } location } ? location.Path : null;

    public bool CardCanPin => PinnedSource is not null && MenuFolderPath is not null;

    public string CardPinText => IsPinned(MenuFolderPath) ? "お気に入りから外す" : "お気に入りに追加";

    private bool IsPinned(string? path) => path is not null && _pinned.Any(p => SamePath(p.Path, path));

    private async Task TogglePinAsync(string path)
    {
        if (PinnedSource is not { } source)
            return;
        var pin = !IsPinned(path);
        var done = await Task.Run(() => source.Set(path, pin));
        await _pinnedTask;
        await RefreshPinnedAsync(force: true);
        StatusText = !done ? $"「{DiskName(path)}」をお気に入り{(pin ? "に追加" : "から外すことが")}できませんでした"
            : pin ? $"「{DiskName(path)}」をお気に入りに追加しました（エクスプローラーのクイック アクセスにも出ます）"
            : $"「{DiskName(path)}」をお気に入りから外しました（エクスプローラーのクイック アクセスからも外れます）";
    }
}
