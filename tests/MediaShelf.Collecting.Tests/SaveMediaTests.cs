namespace MediaShelf.Collecting.Tests;

/// <summary>保存先を「入れるメディア」で決める（2026-12-17 ユーザー希望「保存先のフォルダ指定もこちらで一切考慮せずやりたい。ただ例外的に指定することもできる」）。</summary>
public class SaveMediaTests
{
    static TestDb Db()
    {
        var db = new TestDb();
        db.Store.MediaFolder = (source, media) => media switch { "gone" => null, null => @"X:\おまかせ\" + source, _ => @"X:\" + media };
        return db;
    }

    [Fact]
    public void WithoutAnySetting_MediaShelfDecides()
    {
        using var db = Db();
        Assert.Equal(@"X:\おまかせ\hitomi", FileNames.ResolveFolder(db.Store, Sources.Hitomi));
        Assert.Equal(@"X:\おまかせ\dlsite_manga", CreatorFolders.DlsiteRoot(db.Store, Dlsite.Manga));
        db.Store.MediaFolder = null;
        Assert.Null(FileNames.ResolveFolder(db.Store, Sources.Hitomi)); // 答えるものがなければ、前と同じく未設定
    }

    [Fact]
    public void TheOldCommonFolder_StillWorks_UntilAMediaIsChosen()
    {
        using var db = Db();
        db.Store.SetSetting(SettingKeys.SaveFolder, @"X:\共通");
        Assert.Equal(@"X:\共通", FileNames.ResolveFolder(db.Store, Sources.Pixiv));
        db.Store.SetSetting(SettingKeys.SaveMediaFor(Sources.Pixiv), SettingKeys.AutoMedia);
        Assert.Equal(@"X:\おまかせ\pixiv", FileNames.ResolveFolder(db.Store, Sources.Pixiv));
        db.Store.SetSetting(SettingKeys.SaveMediaFor(Sources.Pixiv), "絵");
        Assert.Equal(@"X:\絵", FileNames.ResolveFolder(db.Store, Sources.Pixiv));
    }

    [Fact]
    public void AFolderChosenAsAnException_ComesFirst_AndADeletedMediaFallsBack()
    {
        using var db = Db();
        db.Store.SetSetting(SettingKeys.SaveMediaFor(Sources.Pixiv), "gone");
        Assert.Equal(@"X:\おまかせ\pixiv", FileNames.ResolveFolder(db.Store, Sources.Pixiv));
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Pixiv), @"Y:\例外");
        Assert.Equal(@"Y:\例外", FileNames.ResolveFolder(db.Store, Sources.Pixiv));
    }

    [Fact]
    public void AsmrOnlineAndTheDlsiteKinds_FollowDlsite_WhenTheyHaveNoPlaceOfTheirOwn()
    {
        using var db = Db();
        db.Store.SetSetting(SettingKeys.SaveMediaFor(Sources.Dlsite), "声");
        Assert.Equal(@"X:\声", CreatorFolders.AsmrOneRoot(db.Store));
        Assert.Equal(@"X:\声", CreatorFolders.DlsiteRoot(db.Store, Dlsite.Video));
        db.Store.SetSetting(SettingKeys.SaveMediaFor(Sources.AsmrOne), "別の声");
        Assert.Equal(@"X:\別の声", CreatorFolders.AsmrOneRoot(db.Store));
    }
}
