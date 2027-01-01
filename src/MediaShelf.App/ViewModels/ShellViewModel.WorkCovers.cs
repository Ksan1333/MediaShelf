using System.IO;

namespace MediaShelf.App.ViewModels;

// 音声の作品のサムネイルを、自分で選んだ絵にする（2027-01-01 ユーザー希望「サムネ画像を変えられるようにしたい」。WorkCovers）。
public sealed partial class ShellViewModel
{
    private async Task PickCoverAsync(WorkContentsViewModel contents)
    {
        if (_dialogs.SelectPicture($"「{contents.Title}」のサムネイルにする画像を選ぶ") is { } path)
            await SetCoverAsync(contents, (() => File.ReadAllBytes(path), Path.GetFileName(path)));
    }

    /// <summary>picture をサムネイルにする（null なら元の絵に戻す）。一覧・再生バー・音声の画面に、すぐ出す。</summary>
    private async Task SetCoverAsync(WorkContentsViewModel contents, (Func<byte[]?> Read, string Name)? picture)
    {
        if (_library.Covers is not { } covers)
            return;
        var work = contents.Work.Work;
        string[] ids = AlbumOf(work) is { } album ? [.. album.Tracks.Select(t => t.Id)] : [work.Id];
        var error = await Task.Run(() =>
        {
            try
            {
                if (picture is not { } chosen)
                    covers.Clear(ids);
                else if (chosen.Read() is not { } bytes || !covers.Set(ids, bytes))
                    return "画像として読めませんでした";
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
            {
                return ex.Message;
            }
        });
        if (error is not null)
        {
            StatusText = $"サムネイルを変えられませんでした: {error}";
            return;
        }
        await RefreshWorksAsync(ids, select: false);
        RebindViewedRows();
        StatusText = picture is { } shown ? $"「{contents.Title}」のサムネイルを「{shown.Name}」にしました" : $"「{contents.Title}」のサムネイルを元の絵に戻しました";
    }
}
