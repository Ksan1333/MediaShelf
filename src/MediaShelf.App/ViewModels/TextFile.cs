using System.IO;

namespace MediaShelf.App.ViewModels;

/// <summary>アプリの画面の上に重ねて読むテキストのファイル（.txt・.md など。2026-12-19 ユーザー希望）。</summary>
public sealed record TextFile(string Path, string Text, bool IsCut)
{
    /// <summary>これより大きいファイルは、頭だけ読む。</summary>
    public const int MostBytes = 2 * 1024 * 1024;

    public string Name => System.IO.Path.GetFileName(Path);

    public string Note => IsCut ? "大きいファイルなので、先頭の 2 MB だけを出しています" : Text.Length == 0 ? "中身は空です" : "";

    /// <summary>読む（書き込み中のファイルも）。読めなければ null。</summary>
    public static TextFile? Read(string path, int most = MostBytes)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[(int)Math.Min(file.Length, most)];
            var read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            var cut = file.Length > most;
            // 途中で切ったときは、字の途中にならないように最後の行の終わりまで
            if (cut && Array.LastIndexOf(bytes, (byte)'\n', read - 1) is > 0 and var line)
                read = line + 1;
            return new TextFile(path, WorkContentsViewModel.DecodeText(bytes[..read]), cut);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}
