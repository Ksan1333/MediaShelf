namespace MediaShelf.Core.Model;

/// <summary>容量を減らす変換の、元のファイルを残しておくフォルダー（同じドライブのいちばん上）。走査・重複探し・見張りの対象にしない。</summary>
public static class KeptOriginals
{
    /// <summary>1 つ目が埋まっていたら（持ち主が同じ名前のフォルダーを使っていたら）、2 つ目を使う。</summary>
    public static IReadOnlyList<string> FolderNames { get; } = ["変換前", "変換前（MediaShelf）"];

    /// <summary>MediaShelf が作ったフォルダーの印。</summary>
    public const string Marker = ".mediashelf-shrink";

    public static bool IsHere(string folder) =>
        FolderNames.Contains(Path.GetFileName(folder), StringComparer.OrdinalIgnoreCase) && File.Exists(Path.Combine(folder, Marker));

    /// <summary>ドライブのいちばん上に作る（あればそれ）。</summary>
    public static string Prepare(string driveRoot)
    {
        foreach (var name in FolderNames)
        {
            var folder = Path.Combine(driveRoot, name);
            if (IsHere(folder))
                return folder;
            if (Directory.Exists(folder))
                continue;
            Directory.CreateDirectory(folder);
            var marker = Path.Combine(folder, Marker);
            File.WriteAllText(marker, "MediaShelf の「容量を減らす」が、変換する前のファイルを置くフォルダーです。元に戻すときは、MediaShelf の「お手入れ」の「容量を減らす」で戻します。\r\n");
            File.SetAttributes(marker, FileAttributes.Hidden);
            return folder;
        }
        throw new IOException($"{driveRoot} に「{FolderNames[0]}」フォルダーを作れません（同じ名前のフォルダーがあります）");
    }
}
