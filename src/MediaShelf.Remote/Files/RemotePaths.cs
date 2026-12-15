namespace MediaShelf.Remote.Files;

public enum PathErrorKind { Invalid, NotFound, Outside }

public sealed class RemotePathException(PathErrorKind kind, string detail = "") : Exception(detail)
{
    public PathErrorKind Kind { get; } = kind;
}

/// <summary>
/// スマホ・ブラウザーから受け取るパスの検証（MediaRelay の設計書 8 章）。
/// パスは「公開フォルダーの id ＋ その中の相対パス（/ 区切り）」で受け取り、絶対パスは受け付けない。
/// ..・:（代替データストリーム）・Windows の予約名・末尾の . や空白（Windows が黙って削る）は断る。
/// 最後に実体のパス（シンボリックリンクやジャンクションを辿ったもの）が公開フォルダーの中にあることを確かめる。
/// </summary>
public static class RemotePaths
{
    /// <summary>受信途中のファイルを置く隠しフォルダー（公開フォルダーの直下）。一覧には出さない。</summary>
    public const string UploadDir = ".mediashelf-uploads";
    /// <summary>MediaRelay が使っていた受信途中のフォルダー（MediaRelay から移した公開フォルダーにある。開かせない）。</summary>
    public const string OldUploadDir = ".mediarelay-uploads";

    private static readonly string[] Reserved =
    [
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    private static bool BadChar(char c) => c < ' ' || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|';

    private static bool IsReserved(string name)
    {
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return Reserved.Contains(stem);
    }

    private static bool IsUploadDir(string s)
        => s.Equals(UploadDir, StringComparison.OrdinalIgnoreCase) || s.Equals(OldUploadDir, StringComparison.OrdinalIgnoreCase);

    /// <summary>パスの 1 区切り（フォルダー名・ファイル名）として使えるか。</summary>
    public static bool IsValidSegment(string s)
    {
        if (s.Length == 0 || s == "." || s == "..") return false;
        if (s.Any(BadChar) || s.EndsWith('.') || s.EndsWith(' ')) return false;
        if (IsReserved(s) || IsUploadDir(s)) return false;
        return true;
    }

    public static void CheckSegment(string s)
    {
        if (!IsValidSegment(s)) throw new RemotePathException(PathErrorKind.Invalid, s);
    }

    /// <summary>a/b/c を区切りに分けて確かめる。空文字は公開フォルダーそのもの。</summary>
    public static string[] Segments(string rel)
    {
        if (rel.Length == 0) return [];
        var segs = rel.Split('/');
        foreach (var s in segs) CheckSegment(s);
        return segs;
    }

    /// <summary>公開フォルダーと相対パスをつなぐ（存在は確かめない）。</summary>
    public static string Join(string root, string rel)
    {
        var p = root;
        foreach (var s in Segments(rel)) p = Path.Combine(p, s);
        return p;
    }

    /// <summary>
    /// 一覧で見つけたものがリンク（シンボリックリンク・ジャンクション）か。リンクの印（属性）がないものは、開かずに決める。
    /// exFAT のドライブでは、ファイルを 1 つ開くたびにフォルダーの端から名前を探すので、2 万個のフォルダーで全部開くと 2 分かかった（2026-12-16）。
    /// </summary>
    public static bool IsLink(FileSystemInfo info) => (info.Attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget is not null;

    /// <summary>実体のパス（リンクを最後まで辿ったもの）。なければ例外。</summary>
    public static string Canonical(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full)) throw new RemotePathException(PathErrorKind.NotFound);
        // 途中のフォルダーのリンクも辿るため、根元から 1 区切りずつ実体に直す
        var root = Path.GetPathRoot(full) ?? "";
        var current = root;
        foreach (var seg in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, seg);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null) throw new RemotePathException(PathErrorKind.NotFound);
                current = Path.GetFullPath(target.FullName);
            }
        }
        return current;
    }

    private static bool IsUnder(string child, string parent)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(child, parent, cmp)) return true;
        var p = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(p, cmp);
    }

    /// <summary>実在するファイル・フォルダーを開くときのパス。実体が公開フォルダーの外なら断る。</summary>
    public static string ResolveExisting(string root, string rel)
    {
        var p = Join(root, rel);
        string rootC, pC;
        try { rootC = Canonical(root); } catch (RemotePathException) { throw new RemotePathException(PathErrorKind.NotFound); }
        pC = Canonical(p);
        if (!IsUnder(pC, rootC)) throw new RemotePathException(PathErrorKind.Outside);
        return p;
    }

    /// <summary>フォルダーを（なければ作って）開く。</summary>
    public static string EnsureDir(string root, string rel)
    {
        var p = Join(root, rel);
        try { Directory.CreateDirectory(p); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RemotePathException(PathErrorKind.Invalid, $"{rel}（{e.Message}）"); }
        return ResolveExisting(root, rel);
    }

    /// <summary>相対パスにファイル名を足す。</summary>
    public static string RelJoin(string dir, string name) => dir.Length == 0 ? name : $"{dir}/{name}";

    private static (string Stem, string Ext) SplitExt(string name)
    {
        var i = name.LastIndexOf('.');
        return i > 0 ? (name[..i], name[i..]) : (name, "");
    }

    /// <summary>スマホから来た名前を、Windows で使える名前にする（使えない文字だけ _ にする）。</summary>
    public static string SanitizeName(string name)
    {
        var s = new string(name.Select(c => BadChar(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (s.Length == 0 || s == "." || s == "..") s = "file";
        if (IsReserved(s) || IsUploadDir(s)) s = "_" + s;
        const int Max = 180;
        var runes = s.EnumerateRunes().ToList();
        if (runes.Count > Max)
        {
            var (stem, ext) = SplitExt(s);
            var extLen = ext.EnumerateRunes().Count();
            var keep = Math.Max(1, Max - extLen);
            s = string.Concat(stem.EnumerateRunes().Take(keep).Select(r => r.ToString())) + ext;
        }
        return s;
    }

    /// <summary>同じ名前があれば「名前 (2).拡張子」のように連番を付ける（上書きしない）。</summary>
    public static string UniquePath(string dir, string name)
    {
        var first = Path.Combine(dir, name);
        if (!File.Exists(first) && !Directory.Exists(first)) return first;
        var (stem, ext) = SplitExt(name);
        for (var i = 2; ; i++)
        {
            var p = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
        }
    }

    /// <summary>candidate が name と同じ名前か、UniquePath が付けた連番の名前か（大文字と小文字は区別しない）。</summary>
    public static bool IsSameOrNumbered(string candidate, string name)
    {
        var c = candidate.ToLowerInvariant();
        var n = name.ToLowerInvariant();
        if (c == n) return true;
        var (stem, ext) = SplitExt(n);
        if (!c.StartsWith(stem, StringComparison.Ordinal) || !c.EndsWith(ext, StringComparison.Ordinal) || c.Length < stem.Length + ext.Length) return false;
        var rest = c[stem.Length..(c.Length - ext.Length)];
        if (!rest.StartsWith(" (", StringComparison.Ordinal) || !rest.EndsWith(')')) return false;
        var num = rest[2..^1];
        return num.Length > 0 && num.All(char.IsAsciiDigit);
    }
}
