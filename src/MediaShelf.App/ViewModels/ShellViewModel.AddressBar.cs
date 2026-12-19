using System.IO;

namespace MediaShelf.App.ViewModels;

// ---- アドレスバーに場所を打って開く（2026-12-19 ユーザー希望「パスの部分に直接パスを入力できるようにして」）。画面の側は NavBar.Address.cs ----
public sealed partial class ShellViewModel
{
    /// <summary>アドレスバーを文字にしたときに入れておく、今の場所（フォルダー画面のほかは空）。</summary>
    public string AddressText => IsFolderMode && _location is { IsDisk: true, Path: { Length: > 0 } path } ? path : "";

    /// <summary>
    /// 打った場所を開く: フォルダーは今のタブ（作品を開いている間は、閉じずに新しいタブ）、ファイルはほかのアプリから開いたときと同じ。
    /// あるかどうかは裏で調べ、その間に isCancelled になったら開かない。開けなければ理由を状態欄に出して false。
    /// </summary>
    public async Task<bool> OpenTypedPlaceAsync(string text, Func<bool>? isCancelled = null)
    {
        text = text.Trim().Trim('"');
        if (AsPath(text) is not { } typed)
        {
            StatusText = @"場所は、C:\ のようにドライブから入れてください";
            return false;
        }
        (string Path, bool IsFolder, bool IsFile) found;
        using (BeginLoading("場所を調べています…"))
            found = await Task.Run(() => FindPlace(typed));
        if (isCancelled?.Invoke() == true)
            return false;
        if (found.IsFolder)
            OpenFolderPath(found.Path, newTab: IsMediaListVisible);
        else if (found.IsFile)
            await OpenFileAsync(found.Path);
        else
            StatusText = $"「{text}」が見つかりません";
        return found.IsFolder || found.IsFile;
    }

    private static (string Path, bool IsFolder, bool IsFile) FindPlace(string typed)
    {
        try
        {
            if (!Path.IsPathFullyQualified(typed))
                return (typed, false, false); // 「C:架空」は、アプリの今の場所からの相対になる
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(typed));
            var isFolder = Directory.Exists(full);
            return (full, isFolder, !isFolder && File.Exists(full));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return (typed, false, false);
        }
    }
}
