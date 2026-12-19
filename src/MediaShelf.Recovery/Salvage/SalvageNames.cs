namespace MediaShelf.Recovery.Salvage;

/// <summary>ディスクから読んだ名前を、書き出し先のフォルダーの中に収まる、Windows で使える名前にする。</summary>
public static class SalvageNames
{
    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })], StringComparer.OrdinalIgnoreCase);

    /// <summary>1 つの名前。「..」などで書き出し先の外へ出ない。</summary>
    public static string Safe(string name)
    {
        var chars = name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray();
        var safe = new string(chars);
        var kept = safe.TrimEnd(' ', '.');
        safe = kept + new string('_', safe.Length - kept.Length); // 終わりの空白と点は、Windows が黙って落とす
        if (safe.Length == 0)
            return "_";
        var dot = safe.IndexOf('.');
        return Reserved.Contains((dot < 0 ? safe : safe[..dot]).TrimEnd()) ? "_" + safe : safe;
    }

    /// <summary>「名前.拡張子」の拡張子の前に足す。</summary>
    public static string Insert(string path, string part)
    {
        var extension = Path.GetExtension(path);
        return path[..^extension.Length] + part + extension;
    }
}
