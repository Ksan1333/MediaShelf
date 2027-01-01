using System.IO;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// 作品のサムネイルを変える（2027-01-01 ユーザー希望「サムネ画像を変えられるようにしたい」）。絵はデータのフォルダーに写し、作品のファイルは変えない（WorkCovers）。
public sealed partial class WorkContentsViewModel
{
    /// <summary>サムネイルを変えられる作品か（ライブラリの外のファイルは、覚える相手がない）。</summary>
    public bool CanChangeCover { get; init; }

    /// <summary>自分で選んだ絵を出しているか。</summary>
    public bool HasOwnCover => Work.Work.ThumbnailPath is { } path && Path.IsPathRooted(path) && Path.GetFileName(Path.GetDirectoryName(path)) == Services.WorkCovers.FolderName;

    /// <summary>この絵をサムネイルにしてほしい（読む関数と、絵の名前。null なら元の絵に戻す）。</summary>
    public event Action<(Func<byte[]?> Read, string Name)?>? CoverRequested;

    /// <summary>PC の中から絵を選んでほしい。</summary>
    public event Action? CoverFileRequested;

    public bool CanUseAsCover => CanChangeCover && One is { IsImage: true };

    /// <summary>選んだ画像を、この作品のサムネイルにする。</summary>
    [RelayCommand]
    private void UseAsCover()
    {
        if (CanUseAsCover && One is { Entry: { } entry } picture)
            CoverRequested?.Invoke((() => _read(entry, MaxImageBytes), picture.Name));
    }

    /// <summary>「作品の中の画像から」: 画像の一覧を出す。</summary>
    [RelayCommand]
    private void ChooseCoverHere()
    {
        Tab = ContentTab.Pictures;
        Tell("左の一覧の画像を選び、「サムネイルにする」を押してください");
    }

    [RelayCommand]
    private void ChooseCoverFile() => CoverFileRequested?.Invoke();

    [RelayCommand]
    private void ResetCover() => CoverRequested?.Invoke(null);
}
