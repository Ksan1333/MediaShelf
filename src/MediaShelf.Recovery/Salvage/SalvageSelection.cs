using MediaShelf.Core.Model;

namespace MediaShelf.Recovery.Salvage;

/// <summary>まとめて選ぶ型（docs/design/data-recovery.md の R2）。</summary>
public enum SalvagePreset
{
    UserFolders,
    MediaOnly,
    Everything,
}

/// <summary>
/// 取り出すものの選び方。パーティションごとに「このパスから下は選ぶ・外す」の決まりを持ち、いちばん近い上の決まりに従う
/// （何十万件あっても、1 件ずつの印を持たない）。パスは <c>\</c> 区切りで、一番上は空。大文字と小文字は区別しない。
/// </summary>
public sealed class SalvageSelection
{
    private static readonly string[] UserFolderNames = ["Pictures", "Videos", "Documents", "Desktop", "Downloads", "Music"];

    /// <summary>「メディアだけ」で見ない、Windows とアプリのフォルダー（アイコンや効果音が何万個も入っている）。</summary>
    private static readonly string[] SystemFolders =
    [
        "Windows", "Windows.old", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery", "$WinREAgent", "MSOCache",
    ];

    /// <summary>「全部」でも取り出さない、Windows が作り直すもの。</summary>
    private static readonly string[] Regenerated = ["pagefile.sys", "hiberfil.sys", "swapfile.sys", "System Volume Information"];

    private readonly Dictionary<string, bool> rules;

    private SalvageSelection(Dictionary<string, bool> rules, SalvagePreset? preset)
    {
        this.rules = rules;
        Preset = preset;
    }

    public static SalvageSelection None { get; } = new(new(StringComparer.OrdinalIgnoreCase), null);

    /// <summary>選んだ型（手で変えても残る。メディアだけのときは、フォルダーの中のメディアのファイルだけを選ぶ）。</summary>
    public SalvagePreset? Preset { get; }

    public bool IsEmpty => !rules.ContainsValue(true);

    /// <summary>型から作る。users は <c>Users</c> の下のフォルダーと、その中のフォルダーの名前（「ユーザーのフォルダー」でだけ使う）。</summary>
    public static SalvageSelection From(SalvagePreset preset, IEnumerable<(string User, IReadOnlyList<string> Folders)> users)
    {
        var rules = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        switch (preset)
        {
            case SalvagePreset.UserFolders:
                foreach (var (user, folders) in users)
                    foreach (var folder in folders.Where(IsUserFolder))
                        rules[$@"Users\{user}\{folder}"] = true;
                break;
            case SalvagePreset.MediaOnly:
                rules[""] = true;
                foreach (var folder in SystemFolders)
                    rules[folder] = false;
                break;
            default:
                rules[""] = true;
                foreach (var name in Regenerated)
                    rules[name] = false;
                break;
        }
        return new(rules, preset);
    }

    /// <summary>「OneDrive」「OneDrive - 会社の名前」も入れる。</summary>
    public static bool IsUserFolder(string name) =>
        UserFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase);

    /// <summary>path から下を選ぶ・外す（下の決まりは消える）。</summary>
    public SalvageSelection With(string path, bool selected)
    {
        var next = new Dictionary<string, bool>(rules.Where(r => !IsUnder(r.Key, path)), StringComparer.OrdinalIgnoreCase) { [path] = selected };
        // 上と同じなら、決まりを置かない。「メディアだけ」でファイルを手で選んだときは、上と同じでも意味があるので残す
        if (Nearest(next, Parent(path)) == selected && path.Length > 0 && !(selected && Preset == SalvagePreset.MediaOnly))
            next.Remove(path);
        return new(next, Preset);
    }

    /// <summary>画面のチェック。下に違うものが混じっていれば null（一部だけ）。</summary>
    public bool? StateOf(string path, bool isDirectory)
    {
        if (!isDirectory)
            return Includes(path);
        var own = Nearest(rules, path);
        return rules.Any(r => r.Value != own && !r.Key.Equals(path, StringComparison.OrdinalIgnoreCase) && IsUnder(r.Key, path)) ? null : own;
    }

    /// <summary>このファイルを取り出すか。</summary>
    public bool Includes(string path)
    {
        if (!Nearest(rules, path))
            return false;
        return Preset != SalvagePreset.MediaOnly || rules.ContainsKey(path) || IsMedia(path);
    }

    /// <summary>このフォルダーの中に、取り出すものがありうるか（なければ中を読まない）。</summary>
    public bool MayContain(string folder) => Nearest(rules, folder) || rules.Any(r => r.Value && IsUnder(r.Key, folder));

    public static bool IsMedia(string path) =>
        FileClassifier.Classify(NameOf(path)) is FileCategory.Image or FileCategory.Video or FileCategory.Audio or FileCategory.Archive or FileCategory.Pdf;

    private static bool Nearest(Dictionary<string, bool> rules, string? path)
    {
        for (; path is not null; path = Parent(path))
            if (rules.TryGetValue(path, out var selected))
                return selected;
        return false;
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('\\') + 1)..];

    /// <summary>1 つ上（一番上の上は null）。</summary>
    private static string? Parent(string path) => path.Length == 0 ? null : path.LastIndexOf('\\') is > 0 and var at ? path[..at] : "";

    private static bool IsUnder(string path, string folder) =>
        folder.Length == 0 || path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || path.Length > folder.Length && path[folder.Length] == '\\' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
}
