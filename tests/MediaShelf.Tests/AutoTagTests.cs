using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.40.0: 走査のときの自動タグ（2026-10-30 ユーザー決定: 走査のときに自動で付ける。手で外したものは再び付けない）。
/// 架空ライブラリだけを使う。
/// </summary>
public sealed class AutoTagTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private LibraryService DemoLibrary(bool autoTagging = true)
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()))
        {
            AutoTagging = autoTagging,
        };
        library.AddRoot(App.Diagnostics.DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single());
        return library;
    }

    private static WorkSummary Work(LibraryService library, string sourceEnd) =>
        library.ListWorks().First(w => w.SourcePath.EndsWith(sourceEnd, StringComparison.Ordinal));

    [Fact]
    public void Scan_TagsAuthorsSeriesFoldersAndCandidates()
    {
        var library = DemoLibrary();

        // 作者・サークル（親フォルダー「架空作者 (架空サークル)」は作者と同じなのでフォルダーのタグにしない）、シリーズ（巻数のある作品）
        var manga = Work(library, "架空のまんが 第1巻.zip").Tags;
        Assert.Contains("作者:架空作者", manga);
        Assert.Contains("サークル:架空サークル", manga);
        Assert.Contains("シリーズ:架空のまんが", manga);
        Assert.DoesNotContain(manga, t => t.StartsWith("フォルダー:", StringComparison.Ordinal));

        // 名前から読み取ったタグ候補（@軸^値 のフォルダー・原作）
        var touhou = Work(library, "架空の弾幕 (sm12345678)_1080p.mp4").Tags;
        Assert.Contains("ジャンル:ほのぼの", touhou);
        Assert.Contains("原作:Touhou", touhou);

        // 親フォルダー（頭の番号を除く）。カテゴリとして読んだ名前は重ねない。[] の ID は付けない
        Assert.Contains("フォルダー:架空のCG集", Work(library, @"60_picture\架空のCG集\001.png").Tags);
        var travel = Work(library, "架空の旅行記 [abcDEF12345].mp4").Tags;
        Assert.Contains("カテゴリ:旅行", travel);
        Assert.DoesNotContain("フォルダー:旅行", travel);
        Assert.DoesNotContain(travel, t => t.Contains("abcDEF12345"));
        Assert.DoesNotContain(Work(library, @"[RJ00000001] 架空の音声作品").Tags, t => t.Contains("RJ00000001"));
    }

    [Fact]
    public void For_ReadsBracketsAndSkipsIdsVersionsAndNumbers()
    {
        var work = new WorkSummary("w", "r", @"10_動画\【ASMR】架空の作品 [耳かき][RJ01234567][v1.2][1080p][2024-01-01][123].mp4",
            WorkUnit.File, MediaKind.Video, "架空の作品", AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UtcNow);

        var tags = AutoTags.For(work);

        Assert.Contains("ASMR", tags);
        Assert.Contains("耳かき", tags);
        Assert.Contains("フォルダー:動画", tags);
        Assert.DoesNotContain(tags, t => t.Contains("RJ") || t.Contains("v1.2") || t.Contains("1080") || t.Contains("2024") || t == "123");
    }

    [Fact]
    public void RemovedOrRenamedTags_AreNotAddedAgain()
    {
        var library = DemoLibrary();
        var cg = Work(library, @"60_picture\架空のCG集\001.png");
        Assert.Contains("フォルダー:架空のCG集", cg.Tags);

        // 手で外す → 走査し直しても付けない
        Assert.Null(library.SetWorkTags(cg, cg.Tags.Where(t => t != "フォルダー:架空のCG集").ToList()));
        library.ScanRoot(library.GetRoots().Single());
        Assert.DoesNotContain("フォルダー:架空のCG集", Work(library, @"60_picture\架空のCG集\001.png").Tags);

        // 名前を変えたタグも、元の名前で付け直さない
        var manga = library.GetTagInfos().Single(t => t.Name == "作者:架空作者");
        Assert.Null(library.RenameTag(manga, "架空作者"));
        Assert.Equal(0, library.ApplyAutoTags());
        Assert.DoesNotContain(library.GetTagInfos(), t => t.Name == "作者:架空作者");
        Assert.Contains("架空作者", Work(library, "架空のまんが 第1巻.zip").Tags);
    }

    [Fact]
    public void NewWorks_GetTagsOnTheNextScan_AndOffMeansNoTags()
    {
        var library = DemoLibrary(autoTagging: false);
        Assert.All(library.ListWorks(), w => Assert.Empty(w.Tags));

        // 入れると、今の作品にまとめて付く（起動時・設定を入れたとき）。2 回目は何も足さない
        library.AutoTagging = true;
        var added = library.ApplyAutoTags();
        Assert.True(added > 10);
        Assert.Equal(0, library.ApplyAutoTags());

        // 新しく入れた作品は次の走査で付く
        File.WriteAllText(Path.Combine(library.GetRoots().Single().CurrentPath!, "10_video", "【ASMR】架空の新作.mp4"), "x");
        library.ScanRoot(library.GetRoots().Single());
        Assert.Contains("ASMR", Work(library, "架空の新作.mp4").Tags);
    }

    [Fact]
    public void FolderScan_TagsTheNewWorksInThatFolder_WithoutTouchingOtherFolders()
    {
        // 2026-11-12 軽量化: フォルダーだけの走査（ダウンロードの取り込みなど）では、そのフォルダーの作品だけに付ける
        var library = DemoLibrary(autoTagging: false);
        library.AutoTagging = true;
        var root = library.GetRoots().Single();
        File.WriteAllText(Path.Combine(root.CurrentPath!, "10_video", "【ASMR】架空の取り込み.mp4"), "x");
        library.ScanFolders(root, ["10_video"]);

        Assert.Contains("ASMR", Work(library, "架空の取り込み.mp4").Tags);
        Assert.Empty(Work(library, "架空のまんが 第1巻.zip").Tags); // 走査していないフォルダーの作品はそのまま
    }
}
