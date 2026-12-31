namespace MediaShelf.Core.Platform;

/// <summary>ファイルのメモ（<see cref="Catalog.FileMemo"/>）を読み書きするもの。テストでは差し替える。</summary>
public interface IFileMemos
{
    /// <summary>そのドライブのファイルに、メモを書けるか。</summary>
    bool CanWrite(string path);

    /// <summary>ファイル（フォルダーでもよい）のメモ。なければ null。</summary>
    string? Read(string path);

    /// <summary>メモを書く（前のメモは置き換える）。ファイルの中身と更新日時は変えない。</summary>
    void Write(string path, string text);

    /// <summary>そのドライブでは、名前を変えても移しても、メモがファイルに付いていくか。いかなければ（控えのファイル）、場所が変わったら書き直す。</summary>
    bool FollowsFile(string path) => true;

    /// <summary><see cref="Read"/> で読めるメモが、今の場所・今の中身で書いたものか（控えのファイルでは、移す前の場所のものを見つけて返すことがある）。</summary>
    bool IsUpToDate(string path) => true;

    /// <summary>ためてある分を書き終える。書けなければ <see cref="IOException"/>。</summary>
    void Flush() { }
}

/// <summary>名前付きストリームのないドライブで、ドライブの直下に置くメモの控え（ADR 0028）。</summary>
public static class MemoBookFile
{
    public const string Name = "MediaShelf-memos.db";

    /// <summary>控えか、書いている間だけできるファイル（-journal）。</summary>
    public static bool Is(string path) => Path.GetFileName(path).StartsWith(Name, StringComparison.OrdinalIgnoreCase);
}

public static class FileMemoCopies
{
    /// <summary>中身だけを写したファイル（フォルダーなら、中のものも）に、元のメモを付ける。付けられなくても、写したことは失敗にしない。</summary>
    public static void Carry(this IFileMemos memos, string from, string to)
    {
        if (!memos.CanWrite(from) || !memos.CanWrite(to))
            return;
        CarryOne(from, to);
        try
        {
            if (Directory.Exists(from))
                foreach (var item in Directory.EnumerateFileSystemEntries(from, "*", SearchOption.AllDirectories))
                    CarryOne(item, Path.Combine(to, Path.GetRelativePath(from, item)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        void CarryOne(string source, string target)
        {
            try
            {
                if (memos.Read(source) is { } text)
                    memos.Write(target, text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
