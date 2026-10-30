using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.41.0: タグで整理する規則（2026-10-30 ユーザー決定: タグ → フォルダーの規則。合う作品は今の移動の計画に積む）。
/// 架空ライブラリだけを使い、ファイルは動かさない。
/// </summary>
public sealed class TagRuleTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootId;

    public TagRuleTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(App.Diagnostics.DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        _rootId = _library.GetRoots().Single().Root.Id;
    }

    public void Dispose() => _temp.Dispose();

    private WorkSummary Work(string sourceEnd) =>
        _library.ListWorks().First(w => w.SourcePath.EndsWith(sourceEnd, StringComparison.Ordinal));

    private void Tag(string sourceEnd, params string[] tags) => _library.SetWorkTags(Work(sourceEnd), tags);

    private IReadOnlyList<(WorkSummary Work, MovePreset Preset)> Matches() =>
        _library.MatchTagMoveRules(_library.ListWorks(), _library.GetTagMoveRules(), _library.GetMovePresets());

    [Fact]
    public void Rule_MatchesTaggedWorks_AndSkipsPlannedGamesKeptAndAlreadyThere()
    {
        var anime = _library.AddMovePreset(_rootId, "20_anime", "アニメ", SubfolderRule.None)!;
        var manga = _library.AddMovePreset(_rootId, "30_manga", "マンガ", SubfolderRule.None)!;
        Tag("夜明けの記録.mp4", "あとで移す");
        Tag("架空アニメ - 01.mkv", "あとで移す");      // すでに 20_anime の中
        Tag("架空のパズル.swf", "あとで移す");          // ゲーム
        Tag("架空の品番作品 (1).mp4", "あとで移す");    // すでに計画に積んである
        Tag("架空の朗読 [V0001].mp3", "あとで移す");    // 保管フォルダー
        _library.SetPlannedMove([Work("架空の品番作品 (1).mp4")], manga);
        _library.SetFolderSetting(new FolderSetting(_rootId, "40_voice", FolderHandling.Keep, null));
        _library.SetTagMoveRule("あとで移す", anime);

        var match = Assert.Single(Matches());
        Assert.EndsWith("夜明けの記録.mp4", match.Work.SourcePath, StringComparison.Ordinal);
        Assert.Equal(anime.Id, match.Preset.Id);

        // 計画に積むと、もう合わない（2 回積まない）
        _library.SetPlannedMove([match.Work], match.Preset);
        Assert.Empty(Matches());
    }

    [Fact]
    public void SameTag_ReplacesTheDestination_AndTheFirstRuleWins()
    {
        var anime = _library.AddMovePreset(_rootId, "20_anime", "アニメ", SubfolderRule.None)!;
        var manga = _library.AddMovePreset(_rootId, "30_manga", "マンガ", SubfolderRule.None)!;
        Tag("夜明けの記録.mp4", "ジャンル:SF", "お気に入り");
        _library.SetTagMoveRule("ジャンル:SF", anime);
        _library.SetTagMoveRule("お気に入り", manga);

        Assert.Equal(anime.Id, Assert.Single(Matches()).Preset.Id);

        // 同じタグ（表記の揺れも同じキー）で足すと、移動先を差し替える（規則は増えない）
        _library.SetTagMoveRule("ジャンル：ＳＦ", manga);
        Assert.Equal(2, _library.GetTagMoveRules().Count);
        Assert.Equal(manga.Id, Assert.Single(Matches()).Preset.Id);
    }

    [Fact]
    public void Rules_FollowRenameAndMerge_SurviveEmptyTags_AndGoWithThePreset()
    {
        var anime = _library.AddMovePreset(_rootId, "20_anime", "アニメ", SubfolderRule.None)!;
        Tag("夜明けの記録.mp4", "旧名");
        Tag("架空の弾幕 (sm12345678)_1080p.mp4", "統合先");
        _library.SetTagMoveRule("旧名", anime);

        // 名前を変えると規則も新しい名前になる
        Assert.Null(_library.RenameTag(_library.GetTagInfos().Single(t => t.Name == "旧名"), "新名"));
        Assert.Equal("新名", Assert.Single(_library.GetTagMoveRules()).TagName);
        Assert.Single(Matches());

        // 統合すると統合先の規則になる
        Assert.Null(_library.MergeTag(_library.GetTagInfos().Single(t => t.Name == "新名"), "統合先"));
        Assert.Equal("統合先", Assert.Single(_library.GetTagMoveRules()).TagName);
        Assert.Equal(2, Matches().Count);

        // どの作品にも付いていなくなっても規則は残る（あとで付けた作品に効く）
        foreach (var work in _library.ListWorks().Where(w => w.Tags.Count > 0))
            _library.SetWorkTags(work, []);
        Assert.Single(_library.GetTagMoveRules());
        Assert.Empty(Matches());

        // プリセットを外すと規則も消える
        _library.DeleteMovePreset(anime);
        Assert.Empty(_library.GetTagMoveRules());
    }
}
