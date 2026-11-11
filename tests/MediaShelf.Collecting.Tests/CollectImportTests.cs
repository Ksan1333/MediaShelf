using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting.Tests;

/// <summary>統合の段階2: MediaPick の DB を MediaShelf の collect.db へ取り込む。名前はすべて架空。</summary>
public sealed class CollectImportTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "MediaShelfCollectImport", Guid.NewGuid().ToString("N"));
    string SourceFolder => Path.Combine(dir, "MediaPick");
    string DataFolder => Path.Combine(dir, "MediaShelf");
    string Target => Path.Combine(DataFolder, CollectImport.FileName);

    public CollectImportTests() => Directory.CreateDirectory(SourceFolder);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    Store Source()
    {
        var store = new Store(Path.Combine(SourceFolder, CollectImport.SourceFileName));
        store.SetSetting(SettingKeys.SaveFolder, @"E:\架空の保存先");
        store.SaveCreator(null, new CreatorDraft("架空の作家", null, "メモ", true, ["架空のタグ"], [new AccountRef(Sources.Pixiv, "123", "https://www.pixiv.net/users/123")]));
        store.SaveCreator(null, new CreatorDraft("別の架空の作家", null, null, false, [], []));
        return store;
    }

    [Fact]
    public void NoMediaPick_DoesNothing()
    {
        var result = CollectImport.Run(SourceFolder, DataFolder);
        Assert.False(result.Imported);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void Import_CopiesEveryTable_AndKeepsTheOriginal()
    {
        Source();
        Directory.CreateDirectory(Path.Combine(SourceFolder, CollectImport.AvatarFolder));
        File.WriteAllBytes(Path.Combine(SourceFolder, CollectImport.AvatarFolder, "1.img"), [1, 2, 3]);

        var result = CollectImport.Run(SourceFolder, DataFolder);

        Assert.True(result.Imported, result.Message);
        Assert.True(result.CountsMatch);
        Assert.Equal(CollectImport.Tables.Count, result.Counts.Count);
        Assert.Equal((2L, 2L), result.Counts["creator"]);
        Assert.Equal(1, result.Avatars);
        Assert.True(File.Exists(Path.Combine(DataFolder, "collect", CollectImport.AvatarFolder, "1.img")));
        Assert.True(File.Exists(Path.Combine(SourceFolder, CollectImport.SourceFileName))); // 元の DB は残す
        Assert.False(File.Exists(Target + ".importing"));

        var copied = new Store(Target);
        var creators = copied.GetCreators();
        Assert.Equal(["別の架空の作家", "架空の作家"], creators.Select(c => c.Name).Order(StringComparer.Ordinal));
        var creator = creators.Single(c => c.Name == "架空の作家");
        Assert.Equal(("メモ", true, "123"), (creator.Memo, creator.Favorite, creator.Accounts.Single().AccountId));
        Assert.Equal(@"E:\架空の保存先", copied.GetSetting(SettingKeys.SaveFolder));
    }

    [Fact]
    public void SecondRun_IsSkipped_UntilMediaPickWritesAgain()
    {
        var source = Source();
        Assert.True(CollectImport.Run(SourceFolder, DataFolder).Imported);
        Assert.False(CollectImport.Run(SourceFolder, DataFolder).Imported); // 変わっていなければ取り込み直さない

        // MediaPick を使い続けて作者が増えたら、取り込み直す（集める画面ができるまでは MediaPick で集めるため）
        source.SaveCreator(null, new CreatorDraft("新しい架空の作家", null, null, false, [], []));
        SqliteConnection.ClearAllPools();

        var again = CollectImport.Run(SourceFolder, DataFolder);
        Assert.True(again.Imported, again.Message);
        Assert.Equal(3, new Store(Target).GetCreators().Count);
    }

    [Fact]
    public void AfterMediaShelfOwnsTheData_NeverImportsAgain()
    {
        var source = Source();
        Assert.True(CollectImport.Run(SourceFolder, DataFolder).Imported);
        var mine = new Store(Target);
        CollectImport.MarkOwned(mine);
        mine.SaveCreator(null, new CreatorDraft("MediaShelf で足した架空の作家", null, null, false, [], []));

        source.SaveCreator(null, new CreatorDraft("新しい架空の作家", null, null, false, [], []));
        SqliteConnection.ClearAllPools();

        Assert.False(CollectImport.Run(SourceFolder, DataFolder).Imported);
        Assert.Contains(new Store(Target).GetCreators(), c => c.Name == "MediaShelf で足した架空の作家");
    }

}
