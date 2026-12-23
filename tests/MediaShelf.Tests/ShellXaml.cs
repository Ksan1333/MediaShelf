using System.IO;

namespace MediaShelf.Tests;

/// <summary>メインの画面の XAML（ShellView と、そこから分けた資源・部品・画面）をつないで読む。書いてあること・ないことを文字で確かめるテスト用。</summary>
internal static class ShellXaml
{
    private static readonly string[] Files =
    [
        "ShellView", "ShellMenus", "ShellTemplates", "TopBar", "NavBar", "SidebarPane", "ScreenTreePane", "ActivityPanel", "StatusLine", "Toast", "PageBar", "WorkListPane",
        "SettingsPage", "TagsPage", "AuthorCardsPage", "BackupPage", "DuplicatesPage", "HomePage",
    ];

    public static string Read()
    {
        var views = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", "Views");
        return string.Join(Environment.NewLine, Files.Select(f => Path.Combine(views, f + ".xaml")).Select(File.ReadAllText));
    }
}
