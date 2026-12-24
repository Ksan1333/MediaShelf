using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

// ---- クイックルック・パスのコピー・プロパティ（2026-12-16 ユーザー希望「参考に出来そうな機能があれば参考にしてくれ」） ----
public sealed partial class ShellViewModel
{
    /// <summary>選んだ項目を、開かずに大きく見ている（Space）。中身は小さいビューア（HoverPreview）と同じもの。</summary>
    public bool IsQuickLook { get; private set; }

    /// <summary>Space: 大きく見る・閉じる。見られる項目を選んでいなければ false（キーは先へ流す）。</summary>
    public bool ToggleQuickLook()
    {
        if (IsQuickLook)
        {
            HideHoverPreview();
            return true;
        }
        if (!IsGalleryPage || (SelectionEnd is { IsSelected: true } end ? end : SelectedItem) is not WorkRow row)
            return false;
        HideHoverPreview();
        IsQuickLook = true;
        _ = ShowHoverPreviewAsync(row.Work, quickLook: true);
        return true;
    }

    /// <summary>右クリックの「開かずに見る」（Space と同じ）。</summary>
    [RelayCommand]
    private void QuickLook(WorkRow? row)
    {
        if (row is null || !IsGalleryPage)
            return;
        HideHoverPreview();
        IsQuickLook = true;
        _ = ShowHoverPreviewAsync(row.Work, quickLook: true);
    }

    /// <summary>選ぶ項目が変わった: 大きく見ていれば、その項目に替える（フォルダーなど見られないものなら閉じる）。</summary>
    private void FollowQuickLook(GalleryItem? item)
    {
        if (!IsQuickLook)
            return;
        if (item is WorkRow row)
            _ = ShowHoverPreviewAsync(row.Work, quickLook: true);
        else
            HideHoverPreview();
    }

    /// <summary>選んでいる項目のフルパス（何も選んでいないフォルダー画面では、開いているフォルダー）。</summary>
    internal IReadOnlyList<string> SelectedPaths()
    {
        var items = Items.Where(i => i.IsSelected).ToList();
        if (items.Count == 0 && IsFolderMode && _location is { IsDisk: true, Path.Length: > 0 })
            return [_location.Path];
        return [.. items.Select(PathOf).OfType<string>()];

        string? PathOf(GalleryItem item) => item switch
        {
            FolderItem { Location.IsDisk: true } folder => folder.Location.Path,
            WorkRow row when IsLoose(row.Work) => row.Work.SourcePath,
            WorkRow row => LibraryService.ResolveWorkPath(row.Work, _roots),
            GroupCard card => TreeFolderPaths([card]).FirstOrDefault(), // フォルダーの階層のカード・曲をまとめたカード
            _ => null,
        };
    }

    [RelayCommand]
    private void CopySelectedPaths()
    {
        if (SelectedPaths() is { Count: > 0 } paths)
            CopyPaths(paths);
    }

    /// <summary>パスの文字を、1 行に 1 つずつクリップボードに置く。</summary>
    internal void CopyPaths(IReadOnlyList<string> paths) =>
        Copy(string.Join(Environment.NewLine, paths), paths.Count == 1 ? "パス" : $"{paths.Count:N0} 件のパス");

    [RelayCommand]
    private async Task ShowSelectedPropertiesAsync()
    {
        if (SelectedPaths() is not [var path])
        {
            StatusText = "プロパティは、1 つだけ選んでから開いてください";
            return;
        }
        await ShowPropertiesOfAsync(path);
    }

    /// <summary>
    /// プロパティを、アプリの画面の上に重ねて出す（2026-12-17 ユーザー希望）。情報は裏で読む（眠っているディスクで画面を止めない）。
    /// Windows の画面でしか見られないもの（セキュリティなど）は、札の「Windows のプロパティ…」から。
    /// </summary>
    private async Task ShowPropertiesOfAsync(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } last ? last : path;
        if (await Task.Run(() => FilePropertiesViewModel.Read(path, _opener.TypeName, Copy)) is not { } properties)
        {
            StatusText = $"「{name}」が見つからないか、読めません";
            return;
        }
        if (_dialogs.ShowProperties(properties))
            StatusText = _opener.ShowProperties(path) == OpenResult.Opened ? $"「{name}」のプロパティを開きました" : $"「{name}」のプロパティを開けませんでした";
    }
}
