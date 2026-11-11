using MediaShelf.App.Services;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>統合の段階2: MediaPick の作者と、ライブラリの「作者^名前」のフォルダーをつなぐ。名前はすべて架空。</summary>
public sealed class ArtistLinksTests
{
    static CreatorSummary Creator(long id, string name) =>
        new(id, name, null, null, false, [], [], 0, 0, DateTimeOffset.UnixEpoch);

    [Fact]
    public void SameName_IsOneArtist_IgnoringWidthCaseAndSpaces()
    {
        var artists = ArtistLinks.Merge(
            [Creator(1, "Kakuu Taro"), Creator(2, "ＡＢＣ"), Creator(3, "MediaPick だけの架空の作家")],
            ["kakuutaro", "ABC", "手で分けた架空の作家"]);

        Assert.Equal(4, artists.Count);
        Assert.Equal((1L, "kakuutaro"), (artists.Single(a => a.Name == "Kakuu Taro").Creator!.Id, artists.Single(a => a.Name == "Kakuu Taro").FolderName));
        Assert.Equal("ABC", artists.Single(a => a.Creator?.Id == 2).FolderName);
        Assert.Null(artists.Single(a => a.Creator?.Id == 3).FolderName);
        Assert.Null(artists.Single(a => a.Name == "手で分けた架空の作家").Creator);
    }

    [Fact]
    public void FolderNameWithReplacedCharacters_StillMatches()
    {
        // MediaPick は作者の名前をフォルダーに使えるように直して保存する（「/」などを置き換える）
        var folder = CreatorFolders.Name("架空/作家");
        var artists = ArtistLinks.Merge([Creator(1, "架空/作家")], [folder]);
        Assert.Equal((1L, folder), (artists.Single().Creator!.Id, artists.Single().FolderName));
    }

    [Fact]
    public void EveryCreatorAndEveryFolder_Appears()
    {
        var creators = Enumerable.Range(1, 5).Select(i => Creator(i, $"架空の作家{i}")).ToList();
        string[] folders = ["架空の作家1", "架空の作家3", "架空の作家9"];
        var artists = ArtistLinks.Merge(creators, folders);
        Assert.All(creators, c => Assert.Contains(artists, a => a.Creator?.Id == c.Id));
        Assert.All(folders, f => Assert.Contains(artists, a => a.FolderName == f));
        Assert.Equal(6, artists.Count);
    }
}
