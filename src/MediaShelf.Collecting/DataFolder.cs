namespace MediaShelf.Collecting;

/// <summary>
/// データの置き場。自作アプリのデータをまとめる場所（%USERPROFILE%\.ksanhub\MediaPick）に置く。
/// 前の場所（改名前の %USERPROFILE%\.ksanhub\Hiroi、その前の .ksanhub\Glean、さらに前の %LOCALAPPDATA%\MediaDesk）にあれば、
/// 新しいものから順に探して、フォルダーごと移す（同じドライブなので名前を変えるだけ）。
/// 使用中などで移せなければ、今回は前の場所を使い、次に開いたときにまた試す。
/// </summary>
public static class DataFolder
{
    public static string NewPath(string home) => Path.Combine(KsanHome.Of(home), "MediaPick");

    /// <summary>改名前（Hiroi）の置き場。</summary>
    public static string HiroiPath(string home) => Path.Combine(KsanHome.Of(home), "Hiroi");

    /// <summary>改名前（Glean）の置き場。</summary>
    public static string GleanPath(string home) => Path.Combine(KsanHome.Of(home), "Glean");

    /// <returns>使う場所と、移したときは移す前の場所（設定に入っている道具の場所を付け替えるため）</returns>
    public static (string Folder, string? MovedFrom) Resolve(string home, string legacy)
    {
        var dir = NewPath(home);
        if (Directory.Exists(dir)) return (dir, null);
        foreach (var old in new[] { HiroiPath(home), GleanPath(home), legacy })
        {
            if (!Directory.Exists(old)) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
                Directory.Move(old, dir);
                return (dir, old);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return (old, null);
            }
        }
        return (dir, null);
    }
}
