namespace MediaShelf.Organizing;

/// <summary>読み取り専用・隠し・システムの印の扱い。Windows は、読み取り専用の印のあるファイルをそのままでは消せない。</summary>
public static class FileMarks
{
    private const FileAttributes Kept = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

    /// <summary>ファイルを完全に消す。読み取り専用なら、印を外してから消す。</summary>
    public static void DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (UnauthorizedAccessException) when (File.GetAttributes(path) is var marks && marks.HasFlag(FileAttributes.ReadOnly))
        {
            File.SetAttributes(path, marks & ~FileAttributes.ReadOnly);
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                File.SetAttributes(path, marks);
                throw;
            }
        }
    }

    /// <summary>フォルダーを中身ごと完全に消す。読み取り専用のものがあって消せなければ、印を外してもう一度だけ試す。</summary>
    public static void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ClearReadOnly(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool ClearReadOnly(string folder)
    {
        var cleared = false;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options).Prepend(new DirectoryInfo(folder)))
        {
            if (!item.Attributes.HasFlag(FileAttributes.ReadOnly))
                continue;
            item.Attributes &= ~FileAttributes.ReadOnly;
            cleared = true;
        }
        return cleared;
    }

    /// <summary>写した先のファイル・フォルダーに、元と同じ印を付ける。付けられなくても、写したことは失敗にしない。</summary>
    internal static void CopyTo(string from, string to)
    {
        try
        {
            if (!Directory.Exists(from))
            {
                Mark(File.GetAttributes(from), to);
                return;
            }
            foreach (var item in new DirectoryInfo(from).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
                Mark(item.Attributes, Path.Combine(to, Path.GetRelativePath(from, item.FullName)));
            Mark(File.GetAttributes(from), to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        static void Mark(FileAttributes source, string path)
        {
            if ((source & Kept) != 0)
                File.SetAttributes(path, File.GetAttributes(path) | (source & Kept));
        }
    }
}
