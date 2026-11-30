namespace MediaShelf.Remote.Files;

/// <summary>作成日時と更新日時（エポックミリ秒）。</summary>
public readonly record struct Times(long? Created, long? Modified);

/// <summary>
/// ファイルの作成日時・更新日時の読み書き（MediaRelay の設計書 3 章。いちばん大事な要件は「転送しても日時が変わらない」）。
/// Windows は作成日時と更新日時の両方を書く（.NET の File.SetCreationTimeUtc が SetFileTime を呼ぶ）。
/// それ以外（開発用に Linux で動かすとき）は更新日時だけを書き、作成日時は書けない。
/// </summary>
public static class FileTimes
{
    /// <summary>作成日時を書けるか（Windows だけ）。</summary>
    public static bool CanWriteCreated => OperatingSystem.IsWindows();

    public static long ToMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public static DateTime FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    public static Times Of(FileSystemInfo info)
    {
        long? created = null;
        try
        {
            // Linux では作成日時がない（ない時は更新日時が返ることがある）ので、Windows のときだけ使う
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) created = ToMs(info.CreationTimeUtc);
        }
        catch (IOException) { }
        return new Times(created, ToMs(info.LastWriteTimeUtc));
    }

    public static Times Read(string path)
    {
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException(path);
        return Of(info);
    }

    /// <summary>Windows の FILETIME の値（1601-01-01 UTC からの 100 ナノ秒単位）。</summary>
    public static ulong WindowsTicks(long ms)
    {
        const long EpochDiff100Ns = 116_444_736_000_000_000;
        return (ulong)Math.Max(0, ms * 10_000 + EpochDiff100Ns);
    }

    /// <summary>日時を書く。null の日時は変えない。</summary>
    public static void Write(string path, long? created, long? modified)
    {
        if (created is long c && CanWriteCreated) File.SetCreationTimeUtc(path, FromMs(c));
        if (modified is long m) File.SetLastWriteTimeUtc(path, FromMs(m));
    }

    /// <summary>フォルダーを隠す（Windows だけ。受信途中のファイルを置くフォルダー用）。</summary>
    public static void SetHidden(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        var info = new DirectoryInfo(path);
        info.Attributes |= FileAttributes.Hidden;
    }

    /// <summary>一覧に出さないファイル（隠し・システム属性、ドットで始まる名前、OS が作る管理用ファイル）。</summary>
    public static bool IsHidden(string name, FileSystemInfo info)
    {
        if (name.StartsWith('.') || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
            return true;
        if (OperatingSystem.IsWindows() && (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) return true;
        return false;
    }
}
