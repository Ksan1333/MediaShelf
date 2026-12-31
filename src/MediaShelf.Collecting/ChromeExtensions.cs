using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>Chrome の拡張機能 1 つ（フォルダーの manifest.json から読んだもの）。</summary>
/// <param name="Id">Chrome と同じ ID（a〜p の 32 文字）。Chrome のフォルダーからでなく、鍵も書いていないものは空（入れると決まる）。</param>
/// <param name="Folder">manifest.json のあるフォルダー。</param>
/// <param name="Icon">アイコンの画像（フォルダーの中の場所）。</param>
/// <param name="Page">設定のページ。なければ、ツールバーのボタンを押すと出るページ（フォルダーの中の場所）。</param>
/// <param name="ReadsAllSites">すべてのサイトの中身を読めるか。</param>
public sealed record ChromeExtension(string Id, string Name, string Version, string Folder, string? Icon = null, string? Page = null, bool ReadsAllSites = false);

/// <summary>この PC の Chrome に入っている拡張機能を探し、アプリの中のブラウザーで使えるように写す（ADR 0025）。</summary>
public static partial class ChromeExtensions
{
    /// <summary>Chrome が自分で入れるもの（使う人が選んだものではない）: Google ドキュメント オフライン・ウェブストアの支払い。</summary>
    static readonly HashSet<string> BuiltIn = ["ghbmnnjooekpmoecnnnilnnbdlolhkhi", "nmmhkkegccagdldgiimedpiccmgmieda"];

    /// <summary>Chrome のデータの場所。</summary>
    public static string UserData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data");

    /// <summary>
    /// Chrome に入っている拡張機能（名前の順）。プロフィールがいくつもあれば全部から、同じものはいちばん新しい版を 1 つだけ。テーマとアプリは除く。
    /// </summary>
    public static IReadOnlyList<ChromeExtension> Find(string userData, string language = "ja")
    {
        var found = new Dictionary<string, ChromeExtension>();
        foreach (var profile in Folders(userData).Where(p => Path.GetFileName(p) is "Default" || Path.GetFileName(p).StartsWith("Profile ", StringComparison.Ordinal)))
        {
            foreach (var folder in Folders(Path.Combine(profile, "Extensions")))
            {
                var id = Path.GetFileName(folder);
                if (!IdForm().IsMatch(id) || BuiltIn.Contains(id)) continue;
                foreach (var version in Folders(folder))
                    if (Read(version, id, language) is { } extension && (!found.TryGetValue(id, out var before) || IsNewer(extension.Version, before.Version)))
                        found[id] = extension;
            }
        }
        return [.. found.Values.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    static IEnumerable<string> Folders(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetDirectories(folder) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>フォルダーの拡張機能を読む。拡張機能のフォルダーでないもの・テーマ・Chrome アプリは null。</summary>
    public static ChromeExtension? Read(string folder, string? id = null, string language = "ja")
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "manifest.json")), Lenient);
            var manifest = doc.RootElement;
            if (manifest.ValueKind != JsonValueKind.Object || manifest.TryGetProperty("theme", out _) || manifest.TryGetProperty("app", out _)
                || Text(manifest, "version") is not { } version || Text(manifest, "name") is not { } name) return null;
            var button = Child(manifest, "action") ?? Child(manifest, "browser_action") ?? Child(manifest, "page_action");
            return new(id ?? IdOf(Text(manifest, "key")) ?? "", Translate(name, folder, Text(manifest, "default_locale"), language), version, folder,
                Inside(folder, IconOf(manifest)),
                Inside(folder, Text(Child(manifest, "options_ui"), "page") ?? Text(manifest, "options_page") ?? Text(button, "default_popup")),
                Hosts(manifest).Any(h => h is "<all_urls>" or "*://*/*" or "https://*/*" or "http://*/*"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }; // Chrome も、コメントのある manifest を読む

    static IEnumerable<string> Hosts(JsonElement manifest) =>
        new[] { "host_permissions", "permissions" }.SelectMany(name => Texts(manifest, name))
            .Concat(manifest.TryGetProperty("content_scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Array ? scripts.EnumerateArray().SelectMany(s => Texts(s, "matches")) : []);

    /// <summary>32px にいちばん近い、それ以上の大きさのアイコン（なければいちばん大きいもの）。</summary>
    static string? IconOf(JsonElement manifest) =>
        Child(manifest, "icons")?.EnumerateObject().Where(i => i.Value.ValueKind == JsonValueKind.String && int.TryParse(i.Name, out _))
            .Select(i => (Size: int.Parse(i.Name), Path: i.Value.GetString())).OrderBy(i => i.Size >= 32 ? 0 : 1).ThenBy(i => i.Size >= 32 ? i.Size : -i.Size).Select(i => i.Path).FirstOrDefault();

    /// <summary>フォルダーの中のファイルだけを使う（「../」などで外を指すものは null）。「?」「#」の後ろは残す。</summary>
    static string? Inside(string folder, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = path.TrimStart('/');
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(folder, path.Split('?', '#')[0]));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? path : null;
    }

    /// <summary>「__MSG_名前__」を、_locales の文に置き換える（日本語 → 拡張機能の元の言葉 → 英語の順）。</summary>
    static string Translate(string text, string folder, string? fallback, string language)
    {
        if (MessageName().Match(text) is not { Success: true } m) return text.Trim();
        foreach (var locale in new[] { language, fallback, "en" }.OfType<string>())
        {
            var file = Path.Combine(folder, "_locales", locale, "messages.json");
            if (!LocaleForm().IsMatch(locale) || !File.Exists(file)) continue;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file), Lenient);
            foreach (var message in doc.RootElement.EnumerateObject())
                if (message.Name.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase) && Text(message.Value, "message") is { Length: > 0 } found) return found.Trim();
        }
        return m.Groups[1].Value;
    }

    /// <summary>manifest の鍵（公開鍵の Base64）から、Chrome と同じ ID を作る（SHA-256 の初めの 16 バイトを、a〜p の 32 文字にしたもの）。</summary>
    public static string? IdOf(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        try { return string.Concat(Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(string.Concat(key.Where(c => !char.IsWhiteSpace(c))))), 0, 16).Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16)))); }
        catch (FormatException) { return null; }
    }

    /// <summary>版（「1.2.3」。数は 4 つまで）が新しいか。</summary>
    public static bool IsNewer(string version, string than)
    {
        var (a, b) = (Numbers(version), Numbers(than));
        for (var i = 0; i < 4; i++)
            if (a[i] != b[i]) return a[i] > b[i];
        return false;

        static long[] Numbers(string text) => [.. text.Split('.', '_').Select(p => long.TryParse(p, out var n) ? n : 0).Concat([0, 0, 0, 0]).Take(4)];
    }

    /// <summary>
    /// 拡張機能を root の中の「ID\版」へ写す（もう写してあれば、そのまま使う）。
    /// 「_」で始まるもの（Chrome が付ける _metadata）は、アプリのブラウザーが受け付けないので写さない。言葉の _locales だけは要る。
    /// </summary>
    public static ChromeExtension Copy(ChromeExtension extension, string root)
    {
        var target = Path.Combine(root, FolderName(extension), VersionForm().Replace(extension.Version, "_"));
        if (!File.Exists(Path.Combine(target, "manifest.json")))
        {
            var temp = target + ".new";
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            CopyFolder(new DirectoryInfo(extension.Folder), temp, top: true);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true); // manifest のない、途中までのもの
            Directory.Move(temp, target);
        }
        return extension with { Folder = target };
    }

    /// <summary>写す先のフォルダーの名前（ID。なければ、元の場所から作った決まった名前）。</summary>
    static string FolderName(ChromeExtension extension) =>
        extension.Id.Length > 0 ? extension.Id : "folder-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(extension.Folder).ToLowerInvariant())), 0, 8).ToLowerInvariant();

    static void CopyFolder(DirectoryInfo source, string to, bool top)
    {
        Directory.CreateDirectory(to);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            if (top && entry.Name.StartsWith('_') && entry.Name != "_locales" || entry.LinkTarget is not null) continue;
            if (entry is DirectoryInfo folder) CopyFolder(folder, Path.Combine(to, folder.Name), top: false);
            else ((FileInfo)entry).CopyTo(Path.Combine(to, entry.Name));
        }
    }

    static JsonElement? Child(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    static string? Text(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static IEnumerable<string> Texts(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!) : [];

    [GeneratedRegex("^[a-p]{32}$")]
    private static partial Regex IdForm();

    [GeneratedRegex(@"^__MSG_(\w+)__$")]
    private static partial Regex MessageName();

    [GeneratedRegex(@"^[A-Za-z]{2,3}(?:_[A-Za-z0-9]+)*$")]
    private static partial Regex LocaleForm();

    [GeneratedRegex(@"[^0-9A-Za-z.]")]
    private static partial Regex VersionForm();
}
