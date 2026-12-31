namespace MediaShelf.Collecting.Tests;

/// <summary>この PC の Chrome に入っている拡張機能を探して写す（拡張機能はどれも架空のもの）。</summary>
public sealed class ChromeExtensionsTests : IDisposable
{
    private const string A = "aaaabbbbccccddddeeeeffffgggghhhh";
    private const string B = "bbbbccccddddeeeeffffgggghhhhiiii";
    private const string Theme = "ccccddddeeeeffffgggghhhhiiiijjjj";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MediaShelfExtensionTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string Write(string path, string text)
    {
        var full = Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private string Chrome => Path.Combine(_root, "User Data");

    private string Extension(string profile, string id, string version, string manifest) =>
        Path.GetDirectoryName(Write($"User Data/{profile}/Extensions/{id}/{version}_0/manifest.json", manifest))!;

    [Fact]
    public void Chromeに入っているものを_名前の順に_新しい版だけ並べる()
    {
        Extension("Default", A, "1.9.0", """{"manifest_version":3,"name":"架空の拡張機能い","version":"1.9.0"}""");
        Extension("Default", A, "1.10.0", """{"manifest_version":3,"name":"架空の拡張機能い","version":"1.10.0"}""");
        Extension("Profile 1", A, "1.8.0", """{"manifest_version":3,"name":"架空の拡張機能い","version":"1.8.0"}""");
        Extension("Profile 1", B, "2.0", """{"manifest_version":3,"name":"架空の拡張機能あ","version":"2.0"}""");
        Extension("Default", Theme, "1.0", """{"manifest_version":3,"name":"架空のテーマ","version":"1.0","theme":{}}""");
        Extension("Default", "ghbmnnjooekpmoecnnnilnnbdlolhkhi", "1.0", """{"manifest_version":3,"name":"Chrome が自分で入れるもの","version":"1.0"}""");
        Extension("Default", "Temp", "1.0", """{"manifest_version":3,"name":"入れている途中","version":"1.0"}""");
        Extension("Guest Profile", "ddddeeeeffffgggghhhhiiiijjjjkkkk", "1.0", """{"manifest_version":3,"name":"ゲストのもの","version":"1.0"}""");
        Extension("Default", "eeeeffffgggghhhhiiiijjjjkkkkllll", "1.0", "壊れた manifest");

        Assert.Equal([("架空の拡張機能あ", "2.0", B), ("架空の拡張機能い", "1.10.0", A)], ChromeExtensions.Find(Chrome).Select(e => (e.Name, e.Version, e.Id)));
        Assert.Empty(ChromeExtensions.Find(Path.Combine(_root, "ない所")));
    }

    [Fact]
    public void 名前は日本語で_なければ元の言葉で読み_設定のページとアイコンも読む()
    {
        var folder = Extension("Default", A, "1.0", """
            {
              // Chrome は、コメントのある manifest も読む
              "manifest_version": 3, "name": "__MSG_appName__", "version": "1.0", "default_locale": "en",
              "icons": { "16": "icons/16.png", "48": "/icons/48.png", "128": "icons/128.png" },
              "options_ui": { "page": "options.html?tab=1" }, "action": { "default_popup": "popup.html" },
              "content_scripts": [{ "matches": ["*://*/*"], "js": ["a.js"] }],
            }
            """);
        foreach (var file in new[] { "icons/16.png", "icons/48.png", "icons/128.png", "options.html", "popup.html" })
            Write($"User Data/Default/Extensions/{A}/1.0_0/{file}", "x");
        Write($"User Data/Default/Extensions/{A}/1.0_0/_locales/en/messages.json", """{"APPNAME":{"message":"Sample Extension"}}""");
        Assert.Equal(("Sample Extension", "icons/48.png", "options.html?tab=1", true), Read());
        Write($"User Data/Default/Extensions/{A}/1.0_0/_locales/ja/messages.json", """{"appname":{"message":"見本の拡張機能"}}""");
        Assert.Equal("見本の拡張機能", Read().Name);

        (string Name, string? Icon, string? Page, bool All) Read() => ChromeExtensions.Read(folder, A) is { } e ? (e.Name, e.Icon, e.Page, e.ReadsAllSites) : default;
    }

    [Fact]
    public void 設定のページがなければ_ボタンのページを使い_フォルダーの外は読まない()
    {
        var folder = Extension("Default", A, "1.0", """{"manifest_version":2,"name":"架空","version":"1.0","icons":{"48":"../../../secret.png"},"options_page":"../../../secret.html","browser_action":{"default_popup":"popup.html"},"permissions":["storage","https://example.com/*"]}""");
        Write($"User Data/Default/Extensions/{A}/1.0_0/popup.html", "x");
        Write("User Data/Default/secret.html", "x");
        Write("User Data/Default/secret.png", "x");
        var read = ChromeExtensions.Read(folder, A)!;
        Assert.Null(read.Icon);
        Assert.Null(read.Page); // 設定のページが外を指しているものは、開かない
        Assert.False(read.ReadsAllSites);
        Write($"User Data/Default/Extensions/{A}/1.0_0/manifest.json", """{"manifest_version":2,"name":"架空","version":"1.0","browser_action":{"default_popup":"popup.html"}}""");
        Assert.Equal("popup.html", ChromeExtensions.Read(folder, A)!.Page);
    }

    [Fact]
    public void 写すときは_Chromeが付けたフォルダーを除き_言葉は残す()
    {
        var folder = Extension("Default", A, "1.0", """{"manifest_version":3,"name":"架空","version":"1.0"}""");
        foreach (var file in new[] { "_metadata/verified_contents.json", "_locales/ja/messages.json", "js/_helper.js", "js/a.js" })
            Write($"User Data/Default/Extensions/{A}/1.0_0/{file}", "x");
        var root = Path.Combine(_root, "写す先");
        var copy = ChromeExtensions.Copy(ChromeExtensions.Read(folder, A)!, root);
        Assert.Equal(Path.Combine(root, A, "1.0"), copy.Folder);
        Assert.Equal(["_locales/ja/messages.json", "js/_helper.js", "js/a.js", "manifest.json"],
            Directory.EnumerateFiles(copy.Folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(copy.Folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
        // もう写してあれば、触らない（中身を変えると、ブラウザーが外してしまう）
        File.WriteAllText(Path.Combine(copy.Folder, "js", "a.js"), "そのまま");
        Assert.Equal(copy, ChromeExtensions.Copy(ChromeExtensions.Read(folder, A)!, root));
        Assert.Equal("そのまま", File.ReadAllText(Path.Combine(copy.Folder, "js", "a.js")));
    }

    [Fact]
    public void フォルダーから足すものは_鍵からChromeと同じIDを作る()
    {
        var folder = Path.GetDirectoryName(Write("自分で作ったもの/manifest.json", """{"manifest_version":3,"name":"架空","version":"1.0","key":"AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gISIjJCUmJygpKissLS4vMDEyMzQ1Njc4OTo7PD0+Pw=="}"""))!;
        Assert.Equal("pnokljkmpdhbadgclncgfimnmjkcjoip", ChromeExtensions.Read(folder)!.Id); // 鍵の SHA-256 の初めの 32 桁を a〜p にしたもの
        Assert.Null(ChromeExtensions.IdOf("鍵ではない"));
        Write("自分で作ったもの/manifest.json", """{"manifest_version":3,"name":"架空","version":"1.0"}""");
        var read = ChromeExtensions.Read(folder)!;
        Assert.Equal("", read.Id);
        var copy = ChromeExtensions.Copy(read, Path.Combine(_root, "写す先"));
        Assert.StartsWith("folder-", Path.GetFileName(Path.GetDirectoryName(copy.Folder)));
    }

    [Theory]
    [InlineData("1.10", "1.9", true)]
    [InlineData("1.9.0.1", "1.9", true)]
    [InlineData("1.9", "1.9.0", false)]
    [InlineData("2", "10", false)]
    public void 版の新しさは_数で比べる(string version, string than, bool newer) => Assert.Equal(newer, ChromeExtensions.IsNewer(version, than));

    private static UsedExtension Used(string id, string version, string? added = null, bool removed = false) =>
        new(id, "架空", version, Path.Combine(id.Length > 0 ? id : "folder-1", version), Added: added is null ? null : Path.Combine(id, added), IsRemoved: removed);

    [Fact]
    public void ブラウザーの中のものを_使うものに合わせる()
    {
        var (remove, add, enable) = UsedExtension.Plan(
            [Used(A, "1.0", added: "1.0"), Used(B, "2.0", added: "1.0"), Used("", "1.0"), Used(Theme, "1.0", added: "1.0", removed: true), Used("ffff", "1.0", added: "1.0")],
            [(A, false), (B, true), (Theme, true), ("mhjfbmdgcfjbbpaeojofohoefgiehjai", true)]);
        Assert.Equal([Theme], remove); // ブラウザーが自分で入れているもの（PDF の表示など）は外さない
        Assert.Equal([B, "", "ffff"], add.Select(e => e.Id)); // 新しい版・まだ入れていないもの・入っているはずなのにないもの
        Assert.Equal([A], enable);
    }

    [Fact]
    public void 使うものは_設定に書いて読み戻す()
    {
        UsedExtension[] list = [Used(A, "1.0", added: "1.0") with { Page = "options.html", ReadsAllSites = true }, Used(B, "2.0", removed: true)];
        Assert.Equal(list, UsedExtension.FromJson(UsedExtension.ToJson(list)));
        Assert.Null(UsedExtension.ToJson([]));
        Assert.Empty(UsedExtension.FromJson(null));
        Assert.Empty(UsedExtension.FromJson("壊れた"));
    }
}
