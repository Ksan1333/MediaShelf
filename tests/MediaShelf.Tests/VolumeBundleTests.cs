using System.IO;
using System.IO.Compression;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Reading;
using MediaShelf.Scanning;
using static MediaShelf.Tests.TestArchives;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-12-01（ADR 0015）: 同じシリーズの巻の書庫を 1 つの zip にまとめる・まとめた zip の巻の名前を変える・消す。
/// ユーザー「同じ種類だけど巻が違うものが別のrarとしてばらばらになっているが、走査するたびに1つのファイルにまとめることは可能か？
/// rarではなくzipにするのは？同名のがあれば(1)とかつけて」「サイドバーから巻の削除や名前変更もできるようにしたい」。名前はすべて架空のもの。
/// </summary>
public sealed class VolumeBundleTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Folder => _temp.Combine("shelf");

    /// <summary>巻の番号のあとの印の見方（推測）。印のない名前・意味の分からない印では出さない。</summary>
    [Theory]
    [InlineData("Kakuu_Hon_v01s.rar", "s は")]
    [InlineData("Kakuu_Hon_v02-04s.zip", "s は")]
    [InlineData("Kakuu_Hon_v01b", "b は")]
    [InlineData("Kakuu_Hon_01-03w1.zip", "w は")]
    [InlineData("Kakuu_Hon_v11_fix.rar", "fix は")]
    [InlineData("Kakuu_Hon_04_fixw (1).rar", "fix は、ページの抜けなどを直した版。w は")]
    [InlineData("Kakuu_Hon_v01.rar", null)]
    [InlineData("Kakuu_Hon_v01r.rar", null)]
    [InlineData("架空の本 第01巻.zip", null)]
    [InlineData("Kakuu Books.zip", null)]
    public void VolumeMarks_AreExplained(string name, string? expected)
    {
        var said = VolumeMarks.Describe(name);
        if (expected is null)
            Assert.Null(said);
        else
            Assert.StartsWith("巻の印：" + expected, said, StringComparison.Ordinal);
    }

    /// <summary>何分か前に入った書庫にする（フォルダーに入った時刻は、作った日時と更新日時の新しいほう）。</summary>
    private static void Age(string file, int minutes)
    {
        var at = DateTime.UtcNow.AddMinutes(-minutes);
        File.SetCreationTimeUtc(file, at);
        File.SetLastWriteTimeUtc(file, at);
    }

    private string Volume(string name, int pages, string tag = "")
    {
        Directory.CreateDirectory(Folder);
        return Rar(Path.Combine(Folder, name), [.. Enumerable.Range(1, pages).Select(p => Text($"{Path.GetFileNameWithoutExtension(name)}/{p:000}.png", $"{name}{tag}-{p}"))]);
    }

    [Theory]
    [InlineData("Kakuu_Hon_v01", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_v02-03", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_01-08_", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_v02-04s", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_01b-07b", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_01-03w1", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_11_fix", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_12 (1)", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_v10A", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_Complete_01-04", "Kakuu_Hon_Complete")]
    [InlineData("架空の本 第3巻", "架空の本")]
    [InlineData("架空の本 1~12巻", "架空の本")]
    [InlineData("Kakuu_Hon_02_06-10_14-16r", "Kakuu_Hon")] // 2026-12-01: 番号がいくつも並ぶ名前
    [InlineData("Kakuu_Hon_01_07w", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_04_fixw", "Kakuu_Hon")] // 番号の後ろの文字が長い名前
    [InlineData("Kakuu_Hon_05s-06sbsz", "Kakuu_Hon")]
    [InlineData("Kakuu_Hon_2_01", "Kakuu_Hon_2")] // 1 桁の番号（続編の番号）は前に残す
    [InlineData("Kakuu_Hon_x2", null)]
    [InlineData("Kakuu_Hon", null)]
    [InlineData("Kakuu_Hon_vOfficial_Fanbook", null)]
    [InlineData("Kakuu_coffee_break", null)]
    public void SeriesKey_DropsVolumeNumbers(string stem, string? expected) => Assert.Equal(expected, VolumeBundles.SeriesKey(stem));

    [Fact]
    public void Merge_PutsVolumesIntoOneZip_VerifiesThenRecyclesOriginals()
    {
        var v1 = Volume("Kakuu_Hon_v01.rar", 2);
        var v23 = Volume("Kakuu_Hon_v02-03.rar", 3);
        var v4 = Volume("Kakuu_Hon_v04.rar", 1);
        var other = Path.Combine(Folder, "Betsu_no_Hon_v01.zip"); // zip の巻 1 つだけのシリーズはまとめない（rar は下の SingleRar_IsRepackedIntoZip）
        using (var single = ZipFile.Open(other, ZipArchiveMode.Create))
            single.CreateEntry("001.png");
        var originals = new[] { v1, v23, v4 }.ToDictionary(p => Path.GetFileName(p)!, File.ReadAllBytes);
        var bin = new FakeRecycleBin();

        var plan = Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero));
        Assert.Equal("Kakuu_Hon", plan.Key);
        Assert.Equal(Path.Combine(Folder, "Kakuu_Hon.zip"), plan.Target);
        var result = VolumeBundles.Execute(plan, bin);

        Assert.Null(result.Error);
        Assert.Equal(3, result.AddedEntries);
        Assert.Equal([v1, v23, v4], bin.Recycled);
        Assert.False(File.Exists(v1));
        Assert.True(File.Exists(other));
        using (var zip = ZipFile.OpenRead(plan.Target))
        {
            // 巻は画像を無圧縮で入れた zip に詰め替える（2026-12-01。rar の目録は読むのが遅く、zip は zip の中から取り出さずに読める）
            Assert.Equal(["Kakuu_Hon_v01.zip", "Kakuu_Hon_v02-03.zip", "Kakuu_Hon_v04.zip"], zip.Entries.Select(e => e.FullName));
            Assert.Equal(VolumeBundles.CurrentComment, zip.Comment);
            Assert.All(zip.Entries, e => Assert.StartsWith("sha256:", e.Comment)); // 元の書庫の印（同じ巻を二度入れない）
            using var inner = new ZipArchive(zip.GetEntry("Kakuu_Hon_v02-03.zip")!.Open());
            Assert.Equal(["Kakuu_Hon_v02-03/001.png", "Kakuu_Hon_v02-03/002.png", "Kakuu_Hon_v02-03/003.png"], inner.Entries.Select(e => e.FullName));
            Assert.All(inner.Entries, e => Assert.Equal(e.Length, e.CompressedLength)); // 無圧縮
            using var page = new StreamReader(inner.Entries[1].Open());
            Assert.Equal("Kakuu_Hon_v02-03.rar-2", page.ReadToEnd()); // 画像は作り直さない
        }
        Assert.Equal(3, originals.Count);
        // 書きかけのファイルは残らない
        Assert.DoesNotContain(Directory.GetFiles(Folder), f => f.EndsWith(VolumeBundles.TempSuffix, StringComparison.Ordinal));

        // まとめた zip は、ADR 0012 のまとめた書庫として 1 巻ずつ読める
        using var book = NestedArchivePageSource.TryOpen(plan.Target, cacheRoot: _temp.Combine("cache"));
        Assert.NotNull(book);
        Assert.Equal(["Kakuu_Hon_v01.zip", "Kakuu_Hon_v02-03.zip", "Kakuu_Hon_v04.zip"], book.Volumes.Select(v => v.Name));
        Assert.Equal([2, 3, 1], book.Volumes.Select(v => v.PageCount));
        Assert.False(Directory.Exists(_temp.Combine("cache")) && Directory.EnumerateFiles(_temp.Combine("cache"), "*", SearchOption.AllDirectories).Any()); // 取り出さない
        var inspector = new ZipInspector(_temp.Combine("inspect"));
        Assert.Equal(2, inspector.Inspect(plan.Target).Inner!.Images); // 走査も巻を取り出さずに中を見る
        Assert.Equal(0, inspector.InnerReads);
        using var volume = book.OpenVolume(1);
        Assert.Equal("Kakuu_Hon_v02-03.rar-3", System.Text.Encoding.UTF8.GetString(volume.ReadPage(2)));
    }

    /// <summary>
    /// 2026-12-01 ユーザー「走査をすると同時に rar を zip 化して。そうしないと開くのが遅いから」: 巻が 1 つだけの rar・巻の番号のない rar も、
    /// その名前の zip（巻は画像を無圧縮で入れた zip）に詰め替える。番号の付き方が違う巻（「_04_fixw」）も同じシリーズにまとめる。
    /// </summary>
    [Fact]
    public void SingleRars_AreRepackedIntoZip_OddNumberedVolumesJoinTheirSeries()
    {
        var single = Volume("Kakuu_Hon_v01.rar", 2);
        var plain = Volume("Betsu_no_Hon_Fanbook.rar", 1);
        var a = Volume("Sanbanme_01.rar", 1);
        var b = Volume("Sanbanme_04_fixw.rar", 1);
        var bin = new FakeRecycleBin();

        var plans = VolumeBundles.Plan(Folder, TimeSpan.Zero).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        Assert.Equal(["Betsu_no_Hon_Fanbook", "Kakuu_Hon", "Sanbanme"], plans.Select(p => p.Key));
        foreach (var plan in plans)
            Assert.Null(VolumeBundles.Execute(plan, bin).Error);

        Assert.Equal([plain, single, a, b], bin.Recycled.Order(StringComparer.Ordinal));
        Assert.Equal(["Kakuu_Hon_v01.zip"], VolumeBundles.EntryNames(Path.Combine(Folder, "Kakuu_Hon.zip")));
        Assert.Equal(["Betsu_no_Hon_Fanbook.zip"], VolumeBundles.EntryNames(Path.Combine(Folder, "Betsu_no_Hon_Fanbook.zip")));
        Assert.Equal(["Sanbanme_01.zip", "Sanbanme_04_fixw.zip"], VolumeBundles.EntryNames(Path.Combine(Folder, "Sanbanme.zip")));
        using (var book = NestedArchivePageSource.TryOpen(Path.Combine(Folder, "Kakuu_Hon.zip"), cacheRoot: _temp.Combine("cache")))
            Assert.Equal([2], book!.Volumes.Select(v => v.PageCount));

        // 詰め替えたあとは、次の走査でまた詰め替えない
        Assert.Empty(VolumeBundles.Plan(Folder, TimeSpan.Zero));
    }

    [Fact]
    public void NextScan_AddsNewVolumesToTheBundle_SameNameGetsNumber_IdenticalIsSkipped()
    {
        Volume("Kakuu_Hon_v01.rar", 1);
        Volume("Kakuu_Hon_v02.rar", 1);
        var bin = new FakeRecycleBin();
        VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), bin);
        var bundle = Path.Combine(Folder, "Kakuu_Hon.zip");

        // 次の走査: 新しい巻・同じ名前で中身の違う巻・同じ名前で中身も同じ巻
        Volume("Kakuu_Hon_v03.rar", 1);
        Volume("Kakuu_Hon_v02.rar", 1, tag: "-別の版");
        var plan = Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero));
        Assert.True(plan.TargetExists);
        Assert.Equal(bundle, plan.Target);
        var result = VolumeBundles.Execute(plan, bin);

        Assert.Null(result.Error);
        Assert.Equal(["Kakuu_Hon_v01.zip", "Kakuu_Hon_v02.zip", "Kakuu_Hon_v02 (1).zip", "Kakuu_Hon_v03.zip"], VolumeBundles.EntryNames(bundle));
        Assert.True(File.Exists(bundle));
        Assert.Equal([bundle], Directory.GetFiles(Folder));

        // ごみ箱から戻した巻（中身が同じ）は、もう一度は入れない（戻したファイルはまたごみ箱へ）
        Volume("Kakuu_Hon_v03.rar", 1);
        var again = VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), bin);
        Assert.Null(again.Error);
        Assert.Equal(0, again.AddedEntries);
        Assert.Equal(4, VolumeBundles.EntryNames(bundle).Count);
        Assert.Equal([bundle], Directory.GetFiles(Folder));
    }

    [Fact]
    public void TargetNameTaken_ByAnotherZip_GetsNumber_AndLaterVolumesGoThere()
    {
        Directory.CreateDirectory(Folder);
        using (var zip = ZipFile.Open(Path.Combine(Folder, "Kakuu_Hon.zip"), ZipArchiveMode.Create))
            zip.CreateEntry("1.png"); // 画像の zip（まとめた zip ではない）
        Volume("Kakuu_Hon_v01.rar", 1);
        Volume("Kakuu_Hon_v02.rar", 1);
        var bin = new FakeRecycleBin();

        var plan = Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero));
        Assert.Equal(Path.Combine(Folder, "Kakuu_Hon (1).zip"), plan.Target);
        Assert.Null(VolumeBundles.Execute(plan, bin).Error);
        Assert.True(File.Exists(Path.Combine(Folder, "Kakuu_Hon.zip")));

        Volume("Kakuu_Hon_v03.rar", 1);
        var next = Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero));
        Assert.Equal(Path.Combine(Folder, "Kakuu_Hon (1).zip"), next.Target);
        Assert.True(next.TargetExists);
    }

    [Fact]
    public void RecycleBinTooSmall_LeavesEverythingAsIs()
    {
        var v1 = Volume("Kakuu_Hon_v01.rar", 1);
        var v2 = Volume("Kakuu_Hon_v02.rar", 1);
        var bin = new TinyRecycleBin();

        var result = VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), bin);

        Assert.Contains("ごみ箱", result.Error);
        Assert.True(File.Exists(v1) && File.Exists(v2));
        Assert.False(File.Exists(Path.Combine(Folder, "Kakuu_Hon.zip")));
        Assert.Empty(bin.Recycled);
    }

    [Fact]
    public void RecentlyWrittenVolumes_AreLeftForLater()
    {
        Volume("Kakuu_Hon_v01.rar", 1);
        Volume("Kakuu_Hon_v02.rar", 1); // いま書いたばかり（コピー中かもしれない）

        Assert.Empty(VolumeBundles.Plan(Folder));
        foreach (var file in Directory.GetFiles(Folder))
            Age(file, 2);
        Assert.Single(VolumeBundles.Plan(Folder));

        // 2026-12-18: 次々に入れている途中のフォルダーは、入れ終わるまでまとめない（同じディスクの取り合いで、どちらも遅くなる）
        Assert.True(VolumeBundles.IsReceiving(Folder, TimeSpan.FromMinutes(5)));
        foreach (var file in Directory.GetFiles(Folder))
            Age(file, 10);
        Assert.False(VolumeBundles.IsReceiving(Folder, TimeSpan.FromMinutes(5)));
        Assert.Null(VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder)), new FakeRecycleBin()).Error);
        Assert.False(VolumeBundles.IsReceiving(Folder, TimeSpan.FromMinutes(5))); // 今まとめた zip は、入れたものに数えない

        // 元の更新日時を引き継いだコピーも、入った時刻で見る
        File.SetLastWriteTimeUtc(Volume("Kakuu_Hon_v03.rar", 1), DateTime.UtcNow.AddYears(-1));
        Assert.Empty(VolumeBundles.Plan(Folder));
        Assert.True(VolumeBundles.IsReceiving(Folder, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void LeftoverTempFile_IsRemovedByPlan()
    {
        Directory.CreateDirectory(Folder);
        var leftover = Path.Combine(Folder, "Kakuu_Hon.zip" + VolumeBundles.TempSuffix);
        File.WriteAllText(leftover, "partial");

        Assert.Empty(VolumeBundles.Plan(Folder, TimeSpan.Zero));
        Assert.False(File.Exists(leftover));
    }

    [Fact]
    public void RenameEntry_KeepsExtension_RejectsDuplicates()
    {
        Volume("Kakuu_Hon_v01.rar", 1);
        Volume("Kakuu_Hon_v02.rar", 2);
        VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), new FakeRecycleBin());
        var bundle = Path.Combine(Folder, "Kakuu_Hon.zip");
        var before = Read(bundle, "Kakuu_Hon_v02.zip");

        Assert.Null(VolumeBundles.RenameEntry(bundle, "Kakuu_Hon_v02.zip", "第2巻"));
        Assert.Equal(["Kakuu_Hon_v01.zip", "第2巻.zip"], VolumeBundles.EntryNames(bundle));
        Assert.Equal(before, Read(bundle, "第2巻.zip"));
        Assert.False(VolumeBundles.NeedsRework(bundle)); // 名前を変えても作り直さない

        Assert.Contains("もうあります", VolumeBundles.RenameEntry(bundle, "第2巻.zip", "Kakuu_Hon_v01"));
        Assert.NotNull(VolumeBundles.RenameEntry(bundle, "第2巻.zip", "a/b"));
        Assert.Contains("見つかりません", VolumeBundles.RenameEntry(bundle, "ない巻.zip", "x"));
    }

    [Fact]
    public void DeleteEntry_ExtractsToRecycleBin_KeepsLastVolume()
    {
        Volume("Kakuu_Hon_v01.rar", 1);
        Volume("Kakuu_Hon_v02.rar", 1);
        VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), new FakeRecycleBin());
        var bundle = Path.Combine(Folder, "Kakuu_Hon.zip");
        var bytes = Read(bundle, "Kakuu_Hon_v01.zip");
        var holding = _temp.Combine("bin");
        var bin = new FakeRecycleBin { Holding = holding };

        Assert.Null(VolumeBundles.DeleteEntry(bundle, "Kakuu_Hon_v01.zip", bin));

        Assert.Equal(["Kakuu_Hon_v02.zip"], VolumeBundles.EntryNames(bundle));
        var recycled = Assert.Single(bin.Recycled);
        Assert.Equal(Path.Combine(Folder, "Kakuu_Hon_v01.zip"), recycled);
        Assert.Equal(bytes, File.ReadAllBytes(Directory.GetFiles(holding, "*.zip", SearchOption.AllDirectories).Single())); // ごみ箱から戻せる
        Assert.Contains("最後の巻", VolumeBundles.DeleteEntry(bundle, "Kakuu_Hon_v02.zip", bin));
    }

    /// <summary>2026-12-19: 何巻でもまとめて消す。1 つでもだめなら何も消さず、取り出したものも残さない。</summary>
    [Fact]
    public void DeleteEntries_DeletesTogether_OrNotAtAll()
    {
        foreach (var n in Enumerable.Range(1, 4))
            Volume($"Kakuu_Hon_v0{n}.rar", n);
        VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), new FakeRecycleBin());
        var bundle = Path.Combine(Folder, "Kakuu_Hon.zip");
        var all = VolumeBundles.EntryNames(bundle);
        var before = File.ReadAllBytes(bundle);
        var bin = new FakeRecycleBin { Holding = _temp.Combine("bin") };

        Assert.Contains("見つかりません", VolumeBundles.DeleteEntries(bundle, [all[0], "ない巻.zip"], bin));
        Assert.Contains("すべての巻", VolumeBundles.DeleteEntries(bundle, [.. all], bin));
        Assert.Contains("ごみ箱", VolumeBundles.DeleteEntries(bundle, [all[0]], new FakeRecycleBin { Unavailable = "ありません" }));
        Assert.Throws<OperationCanceledException>(() => { VolumeBundles.DeleteEntries(bundle, [all[0], all[1]], bin, new CancellationToken(true)); });
        Assert.Equal(before, File.ReadAllBytes(bundle));
        Assert.Equal([bundle], Directory.GetFiles(Folder));
        Assert.Empty(bin.Recycled);

        byte[][] bytes = [Read(bundle, all[1]), Read(bundle, all[3])];
        Assert.Null(VolumeBundles.DeleteEntries(bundle, [all[3], all[1]], bin));
        Assert.Equal([all[0], all[2]], VolumeBundles.EntryNames(bundle));
        Assert.Equal([Path.Combine(Folder, all[1]), Path.Combine(Folder, all[3])], bin.Recycled.Order());
        Assert.Equal(bytes, Directory.GetFiles(_temp.Combine("bin"), "*", SearchOption.AllDirectories).OrderBy(Path.GetFileName).Select(File.ReadAllBytes));
        Assert.Equal([bundle], Directory.GetFiles(Folder));
    }

    [Fact]
    public void Library_MergesOnlyMarkedFolders_BeforeScan_AndDropsOriginalWorks()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var bin = new FakeRecycleBin();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), bin,
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        var marked = _temp.Combine("E", "lib", "商業");
        var plain = _temp.Combine("E", "lib", "ほか");
        foreach (var folder in new[] { marked, plain })
        {
            Directory.CreateDirectory(folder);
            foreach (var name in new[] { "Kakuu_Hon_v01.rar", "Kakuu_Hon_v02.rar" })
                Rar(Path.Combine(folder, name), [Text("001.png", folder + name)]);
        }
        foreach (var file in Directory.GetFiles(_temp.Combine("E", "lib"), "*", SearchOption.AllDirectories))
            Age(file, 10); // 走査のときは、更新から 1 分たった書庫だけまとめる
        var rootId = library.AddRoot(_temp.Combine("E", "lib")).Root!.Id;
        library.ScanRoot(library.GetRoots().Single());
        Assert.Equal(4, library.ListWorks().Count(w => w.Availability == MediaShelf.Core.Model.Availability.Online));

        library.SetFolderSetting(new FolderSetting(rootId, "商業", null, null, MergeVolumes: true));
        Assert.True(library.GetFolderPolicies().Own(rootId, "商業")!.MergeVolumes);
        var root = library.GetRoots().Single();
        var plans = library.PlanVolumeMerges(root, null);
        Assert.Equal(Path.Combine(marked, "Kakuu_Hon.zip"), Assert.Single(plans).Target);
        Assert.Empty(library.PlanVolumeMerges(root, ["ほか"])); // フォルダーだけの走査では、その中だけ
        var arriving = Rar(Path.Combine(marked, "Kakuu_Hon_v09.rar"), [Text("001.png", "v9")]);
        var receiving = new List<string>();
        Assert.Empty(library.PlanVolumeMerges(root, null, receiving)); // 入れている途中
        Assert.Equal([marked], receiving);
        File.Delete(arriving);
        var summary = library.MergeVolumes([.. plans.Select(plan => (root, plan))], null, CancellationToken.None);
        library.ScanRoot(root);

        Assert.Equal((1, 2), (summary.Bundles, summary.Volumes));
        Assert.Empty(summary.Errors);
        var works = library.ListWorks();
        Assert.Equal([@"ほか\Kakuu_Hon_v01.rar", @"ほか\Kakuu_Hon_v02.rar", @"商業\Kakuu_Hon.zip"],
            works.Select(w => w.SourcePath).Order(StringComparer.Ordinal)); // 元の書庫の作品は「見つからない」にも残さない

        // 保管のフォルダーはまとめない
        Rar(Path.Combine(marked, "Kakuu_Hon_v03.rar"), [Text("001.png", "v3")]);
        Rar(Path.Combine(marked, "Betsu_v01.rar"), [Text("001.png", "b1")]);
        Rar(Path.Combine(marked, "Betsu_v02.rar"), [Text("001.png", "b2")]);
        library.SetFolderSetting(new FolderSetting(rootId, "商業", FolderHandling.Keep, null, MergeVolumes: true));
        Assert.Empty(library.PlanVolumeMerges(library.GetRoots().Single(), null));
    }

    [Fact]
    public void Library_RenamesAndDeletesVolumes_OnlyInZipBooks()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin { Holding = _temp.Combine("bin") }, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        Volume("Kakuu_Hon_v01.rar", 1);
        Volume("Kakuu_Hon_v02.rar", 2);
        VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), new FakeRecycleBin());
        var lib = _temp.Combine("E", "lib");
        Directory.CreateDirectory(lib);
        var bundle = Path.Combine(lib, "Kakuu_Hon.zip");
        File.Move(Path.Combine(Folder, "Kakuu_Hon.zip"), bundle);
        Rar(Path.Combine(lib, "Betsu.rar"), [Text("001.png", "b")]);
        library.AddRoot(lib);
        library.ScanRoot(library.GetRoots().Single());
        var roots = library.GetRoots();
        var book = library.ListWorks().Single(w => w.SourcePath == "Kakuu_Hon.zip");
        var rar = library.ListWorks().Single(w => w.SourcePath == "Betsu.rar");

        Assert.Null(library.RenameBookVolume(book, roots, "Kakuu_Hon_v02.zip", "第2巻"));
        Assert.Equal(["Kakuu_Hon_v01.zip", "第2巻.zip"], VolumeBundles.EntryNames(bundle));
        Assert.Null(library.DeleteBookVolumes(book, roots, ["Kakuu_Hon_v01.zip"]));
        Assert.Equal(["第2巻.zip"], VolumeBundles.EntryNames(bundle));

        Assert.Contains("zip の巻だけ", library.RenameBookVolume(rar, roots, "001", "x"));
        Assert.Contains("接続されていません", library.DeleteBookVolumes(book, [], ["第2巻.zip"]));
        File.Delete(bundle);
        Assert.Equal("ファイルが見つかりません", library.RenameBookVolume(book, roots, "第2巻.zip", "x"));
    }

    [Fact]
    public void BookMediaSetting_MergesInEveryFolderBelowTheTargets_ExceptExcludedAndTemp()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        var lib = _temp.Combine("E", "lib");
        foreach (var folder in new[] { "manga", @"manga\商業", @"manga\商業\連載", @"manga\除外", @"manga\@tmp", "other" })
        {
            Directory.CreateDirectory(Path.Combine(lib, folder));
            foreach (var name in new[] { "Kakuu_Hon_v01.rar", "Kakuu_Hon_v02.rar" })
                Rar(Path.Combine(lib, folder, name), [Text("001.png", folder + name)]);
        }
        foreach (var file in Directory.GetFiles(lib, "*", SearchOption.AllDirectories))
            Age(file, 10);
        var rootId = library.AddRoot(lib).Root!.Id;
        var book = library.GetMediaDefinitions().First(m => m.OpenAs == MediaShelf.Core.Model.MediaKind.Manga);
        library.SaveMediaDefinition(book.Id, book.Name, book.Icon, book.OpenAs, book.Extensions,
            [new MediaShelf.Core.Model.MediaFolder(rootId, "manga")], book.Grouping, false, [new MediaShelf.Core.Model.MediaFolder(rootId, @"manga\除外")]);
        var root = library.GetRoots().Single();
        Assert.Empty(library.PlanVolumeMerges(root, null)); // 初期はまとめない
        Assert.False(library.GetMediaDefinitions().First(m => m.Id == book.Id).MergeVolumes);

        library.SetMediaMergeVolumes(book.Id, true);

        Assert.True(library.GetMediaDefinitions().First(m => m.Id == book.Id).MergeVolumes);
        var targets = library.PlanVolumeMerges(root, null).Select(p => Path.GetRelativePath(lib, p.Target)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal([@"manga\Kakuu_Hon.zip", @"manga\商業\Kakuu_Hon.zip", @"manga\商業\連載\Kakuu_Hon.zip"], targets);
    }

    /// <summary>巻の書庫の中身（ほかの書庫に入れる）。</summary>
    private byte[] VolumeBytes(string name, int pages)
    {
        var path = Rar(_temp.Combine("parts", Guid.NewGuid().ToString("N"), name),
            [.. Enumerable.Range(1, pages).Select(p => Text($"{Path.GetFileNameWithoutExtension(name)}/{p:000}.png", $"{name}-{p}"))]);
        return File.ReadAllBytes(path);
    }

    [Fact]
    public void Execute_UnpacksAVolumeThatHoldsOnlyVolumes()
    {
        // 2026-12-01: 「作品名_01-02.rar」の中に 1・2 巻の rar だけが入っているものは、ほどいて中の巻を並べる（zip・rar・rar の 3 段にしない）
        Directory.CreateDirectory(Folder);
        var one = VolumeBytes("Kakuu_Hon_01.rar", 2);
        var two = VolumeBytes("Kakuu_Hon_02.rar", 3);
        Rar(Path.Combine(Folder, "Kakuu_Hon_01-02.rar"), [new RarEntry("Kakuu_Hon_01.rar", one), new RarEntry("Kakuu_Hon_02.rar", two)]);
        Volume("Kakuu_Hon_03.rar", 1);

        var result = VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), new FakeRecycleBin());

        Assert.Null(result.Error);
        var bundle = Path.Combine(Folder, "Kakuu_Hon.zip");
        Assert.Equal(["Kakuu_Hon_01.zip", "Kakuu_Hon_02.zip", "Kakuu_Hon_03.zip"], VolumeBundles.EntryNames(bundle));
        Assert.False(VolumeBundles.NeedsRework(bundle));
        using var book = NestedArchivePageSource.TryOpen(bundle, cacheRoot: _temp.Combine("cache"));
        Assert.Equal([2, 3, 1], book!.Volumes.Select(v => v.PageCount));
    }

    [Fact]
    public void Plan_UnpacksVolumesInsideABundleMadeBefore_Once()
    {
        // 前の版でまとめた zip（ほどいていない）: 次の走査でほどき直し、そのあとは調べ直さない
        Directory.CreateDirectory(Folder);
        var one = VolumeBytes("Kakuu_Hon_01.rar", 2);
        var two = VolumeBytes("Kakuu_Hon_02.rar", 1);
        var nested = Rar(_temp.Combine("parts", "Kakuu_Hon_01-02.rar"), [new RarEntry("Kakuu_Hon_01.rar", one), new RarEntry("Kakuu_Hon_02.rar", two)]);
        var three = VolumeBytes("Kakuu_Hon_03.rar", 1);
        var bundle = Path.Combine(Folder, "Kakuu_Hon.zip");
        using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(nested, "Kakuu_Hon_01-02.rar", CompressionLevel.NoCompression);
            using var entry = zip.CreateEntry("Kakuu_Hon_03.rar", CompressionLevel.NoCompression).Open();
            entry.Write(three);
        }
        Age(bundle, 10);
        Assert.True(VolumeBundles.NeedsRework(bundle));

        var plan = Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero));
        var recycleBin = new FakeRecycleBin();
        var result = VolumeBundles.Execute(plan, recycleBin);

        Assert.Null(result.Error);
        Assert.Empty(recycleBin.Recycled); // ほどき直すだけ（zip はそのまま置き換える）
        Assert.Equal(["Kakuu_Hon_01.zip", "Kakuu_Hon_02.zip", "Kakuu_Hon_03.zip"], VolumeBundles.EntryNames(bundle));
        using (var book = NestedArchivePageSource.TryOpen(bundle, cacheRoot: _temp.Combine("cache")))
            Assert.Equal([2, 1, 1], book!.Volumes.Select(v => v.PageCount));
        Assert.Empty(VolumeBundles.Plan(Folder, TimeSpan.Zero));
        Assert.Empty(Directory.GetFiles(Folder, "*" + VolumeBundles.TempSuffix + "*")); // 取り出した一時のファイルは残さない
    }

    [Fact]
    public void Plan_VolumeWithAVolumeAndOtherFiles_IsCheckedOnlyOnce()
    {
        // 中に書庫とほかのファイルが入った巻（ほどけない）は、そのまま入れ、次からは調べ直さない（走査のたびに書き直さない）
        Directory.CreateDirectory(Folder);
        var mixed = Rar(_temp.Combine("parts", "Kakuu_Hon_01.rar"), [new RarEntry("Kakuu_Hon_01a.rar", VolumeBytes("Kakuu_Hon_01a.rar", 1)), Text("readme.txt", "架空の説明")]);
        var bundle = Path.Combine(Folder, "Kakuu_Hon.zip");
        using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(mixed, "Kakuu_Hon_01.rar", CompressionLevel.NoCompression);
            zip.CreateEntryFromFile(Volume("Kakuu_Hon_02.rar", 1), "Kakuu_Hon_02.rar", CompressionLevel.NoCompression);
        }
        File.Delete(Path.Combine(Folder, "Kakuu_Hon_02.rar"));
        Age(bundle, 10);

        Assert.Null(VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), new FakeRecycleBin()).Error);

        Assert.Equal(["Kakuu_Hon_01.zip", "Kakuu_Hon_02.zip"], VolumeBundles.EntryNames(bundle));
        Assert.Empty(VolumeBundles.Plan(Folder, TimeSpan.Zero));
    }

    [Fact]
    public void Execute_SplitsARangeVolumeIntoOneZipPerVolumeFolder()
    {
        // 2026-12-01 ユーザー「たまに2-4のような巻がある。多分2-4.rarの中に更に巻があると思うので、それも全部解きほぐしてほしい」
        Directory.CreateDirectory(Folder);
        Rar(Path.Combine(Folder, "Kakuu_Hon_v02-04.rar"), [
            Text("Kakuu_Hon v02-04/架空の本 第02巻/001.png", "2-1"), Text("Kakuu_Hon v02-04/架空の本 第02巻/002.png", "2-2"),
            Text("Kakuu_Hon v02-04/架空の本 第03巻/第1話/001.png", "3-1"), Text("Kakuu_Hon v02-04/架空の本 第03巻/第2話/001.png", "3-2"),
            Text("Kakuu_Hon v02-04/架空の本 第04巻/001.png", "4-1"), Text("Kakuu_Hon v02-04/readme.txt", "架空の説明")]);
        Volume("Kakuu_Hon_v01.rar", 1);

        Assert.Null(VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), new FakeRecycleBin()).Error);

        var bundle = Path.Combine(Folder, "Kakuu_Hon.zip");
        Assert.Equal(["Kakuu_Hon_v01.zip", "Kakuu_Hon_v02.zip", "Kakuu_Hon_v03.zip", "Kakuu_Hon_v04.zip"], VolumeBundles.EntryNames(bundle)); // 元の名前の番号（並び順がそろう）
        using var book = NestedArchivePageSource.TryOpen(bundle, cacheRoot: _temp.Combine("cache"));
        Assert.Equal([1, 2, 2, 1], book!.Volumes.Select(v => v.PageCount));
        using var third = book.OpenVolume(2);
        Assert.Equal(["第1話/001.png", "第2話/001.png"], third.Pages);
    }

    [Theory]
    [InlineData("Kakuu_Hon_v01", 3)] // 名前に範囲がない（1 巻の中の話ごとのフォルダー）
    [InlineData("Kakuu_Hon_v01-02", 3)] // フォルダーが範囲の巻の数より多い
    public void SplitFolders_KeepsChapterFoldersTogether(string stem, int chapters)
    {
        var paths = Enumerable.Range(1, chapters).Select(c => $"{stem}/第{c}話/001.png").ToList();
        Assert.Null(VolumeBundles.SplitFolders(paths, stem));
    }

    [Fact]
    public void SplitFolders_ImagesBesideTheFolders_AreNotSplit()
    {
        Assert.Null(VolumeBundles.SplitFolders(["表紙.png", "第02巻/001.png", "第03巻/001.png"], "Kakuu_Hon_02-03"));
        Assert.Equal([("Kakuu_Hon_02", "x/第02巻"), ("Kakuu_Hon_03", "x/第03巻")], VolumeBundles.SplitFolders(["x/第02巻/001.png", "x/第03巻/001.png"], "Kakuu_Hon_02-03"));
        // フォルダーが範囲の巻の数より少ない: 元の名前とフォルダーの名前
        Assert.Equal([("Kakuu_Hon_02-04 - 上", "上"), ("Kakuu_Hon_02-04 - 下", "下")], VolumeBundles.SplitFolders(["上/001.png", "下/001.png"], "Kakuu_Hon_02-04"));
    }

    [Fact]
    public void Progress_TellsWhichVolumeAndStep_AndReachesTheEnd()
    {
        Volume("Kakuu_Hon_v01.rar", 2);
        Volume("Kakuu_Hon_v02.rar", 3);
        var reports = new List<VolumeBundleProgress>();

        var result = VolumeBundles.Execute(Assert.Single(VolumeBundles.Plan(Folder, TimeSpan.Zero)), new FakeRecycleBin(),
            new ListProgress<VolumeBundleProgress>(reports));

        Assert.Null(result.Error);
        Assert.Equal(["書き込み", "確認", "ごみ箱へ"], reports.Select(r => r.Step).Distinct());
        Assert.Contains(reports, r => r.Step == "書き込み" && r.Entry == "Kakuu_Hon_v02.zip");
        Assert.Contains(reports, r => r.Step == "確認" && r.Entry == "Kakuu_Hon_v01.zip");
        Assert.True(reports.Zip(reports.Skip(1)).All(pair => pair.First.Done <= pair.Second.Done)); // 戻らない
        Assert.Equal(reports[^1].Total, reports[^1].Done);
    }

    [Fact]
    public void Detail_ShowsStepVolumeAndSizes()
    {
        var mb = 1024L * 1024;
        // 2 GB のシリーズを 500 MB まで書いた・全体 4 GB 中
        var writing = new MediaShelf.App.Services.VolumeMergeProgress(2, 27, "架空の本", "書き込み", "架空の本_v02-03.rar", 500 * mb, 4096 * mb, 500 * mb, 8192 * mb);
        Assert.Equal("書き込み中: v02-03.rar（500.0 MB / 2.0 GB）",
            MediaShelf.App.ViewModels.ShellViewModel.VolumeMergeDetail(writing));
        // 書き終えて読み直しを 1 GB まで
        var checking = writing with { Step = "確認", Done = 3072 * mb };
        Assert.Equal("読み直して確認中: v02-03.rar（1.0 GB / 2.0 GB）",
            MediaShelf.App.ViewModels.ShellViewModel.VolumeMergeDetail(checking));
    }

    [Fact]
    public void LibraryProgress_ReportsEachFinishedSeries()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        var shelf = _temp.Combine("E", "lib", "商業");
        Directory.CreateDirectory(shelf);
        foreach (var name in new[] { "Aaa_v01.rar", "Aaa_v02.rar", "Bbb_v01.rar", "Bbb_v02.rar" })
            Rar(Path.Combine(shelf, name), [Text("001.png", name)]);
        foreach (var file in Directory.GetFiles(shelf))
            Age(file, 10);
        var rootId = library.AddRoot(_temp.Combine("E", "lib")).Root!.Id;
        library.SetFolderSetting(new FolderSetting(rootId, "商業", null, null, MergeVolumes: true));
        var root = library.GetRoots().Single();
        var reports = new List<MediaShelf.App.Services.VolumeMergeProgress>();

        library.MergeVolumes([.. library.PlanVolumeMerges(root, null).Select(plan => (root, plan))],
            new ListProgress<MediaShelf.App.Services.VolumeMergeProgress>(reports), CancellationToken.None);

        var finished = reports.Where(r => r.Finished).ToList();
        Assert.Equal([("Aaa", 0, "Aaa.zip"), ("Bbb", 1, "Bbb.zip")], finished.Select(r => (r.Series, r.Index, r.Entry)));
        Assert.All(finished, r => Assert.Null(r.Error));
        Assert.All(reports, r => Assert.Equal(2, r.Count));
        Assert.Equal(finished[^1].OverallTotal, finished[^1].OverallDone);
        Assert.True(reports.Zip(reports.Skip(1)).All(pair => pair.First.OverallDone <= pair.Second.OverallDone));
    }

    [Fact]
    public void Scan_ShowsEachBundleRightAfterMergingIt() => UiThread.Run(async () =>
    {
        // 2026-12-01 ユーザー指摘「巻まとめても再捜査しないとすぐ反映されない」: 1 シリーズまとめたら、次のシリーズにかかる前に一覧に出す
        var recycleBin = new FakeRecycleBin();
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), recycleBin,
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        var shelf = _temp.Combine("E", "lib", "商業");
        Directory.CreateDirectory(shelf);
        foreach (var name in new[] { "Aaa_v01.rar", "Aaa_v02.rar", "Bbb_v01.rar", "Bbb_v02.rar" })
            Rar(Path.Combine(shelf, name), [Text("001.png", name)]);
        foreach (var file in Directory.GetFiles(shelf))
            Age(file, 10);
        var rootId = library.AddRoot(_temp.Combine("E", "lib")).Root!.Id;
        library.SetFolderSetting(new FolderSetting(rootId, "商業", null, null, MergeVolumes: true));
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new Dialogs(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        // このテストの画面のスレッド（Application.Current はほかのテストが作った別のスレッドのことがあり、そこへ Invoke すると止まる）
        var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        List<string>? seenWhileMergingB = null;
        recycleBin.BeforeMove = path =>
        {
            if (seenWhileMergingB is null && Path.GetFileName(path).StartsWith("Bbb", StringComparison.Ordinal))
                seenWhileMergingB = ui.Invoke(() => shell.Works.Select(r => Path.GetFileName(r.Work.SourcePath)).ToList());
        };

        await shell.ScanAllCommand.ExecuteAsync(null);

        Assert.NotNull(seenWhileMergingB);
        Assert.Contains("Aaa.zip", seenWhileMergingB);
        Assert.DoesNotContain("Aaa_v01.rar", seenWhileMergingB);
        Assert.Equal(["Aaa.zip", "Bbb.zip"], shell.Works.Select(r => Path.GetFileName(r.Work.SourcePath)).Order(StringComparer.Ordinal));
    });

    [Fact]
    public void Scan_MediaMerge_AddsTheBundleToTheLibrary() => UiThread.Run(async () =>
    {
        // 実際の使い方: ルートは上のフォルダー、本のメディアの対象フォルダーで「巻をまとめる」、前の走査で rar が作品になっている
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        var lib = _temp.Combine("E", "lib");
        var shelf = Path.Combine(lib, "商業");
        Directory.CreateDirectory(shelf);
        foreach (var name in new[] { "Aaa_v01.rar", "Aaa_v02.rar", "Bbb_v01.rar", "Bbb_v02.rar", "Ccc.rar" })
            Rar(Path.Combine(shelf, name), [Text("001.png", name)]);
        foreach (var file in Directory.GetFiles(shelf))
            Age(file, 10);
        var rootId = library.AddRoot(lib).Root!.Id;
        var book = library.GetMediaDefinitions().First(m => m.OpenAs == MediaShelf.Core.Model.MediaKind.Manga);
        library.SaveMediaDefinition(book.Id, book.Name, book.Icon, book.OpenAs, book.Extensions,
            [new MediaShelf.Core.Model.MediaFolder(rootId, "商業")], book.Grouping, false, []);
        library.ScanRoot(library.GetRoots().Single());
        library.SetMediaMergeVolumes(book.Id, true);
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new Dialogs(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();

        await shell.ScanAllCommand.ExecuteAsync(null);

        var store = new CatalogStore(database);
        // 2026-12-01: 巻の番号のない rar も zip に詰め替える
        Assert.Equal(["Aaa.zip", "Bbb.zip", "Ccc.zip"], shell.Works.Select(r => Path.GetFileName(r.Work.SourcePath)).Order(StringComparer.Ordinal));
    });

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, MediaShelf.App.Services.RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }

    private sealed class ListProgress<T>(List<T> list) : IProgress<T>
    {
        public void Report(T value) => list.Add(value);
    }

    private static byte[] Read(string zipPath, string entryName)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        using var stream = zip.GetEntry(entryName)!.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>上限が 0 のごみ箱（入らないので、まとめない）。</summary>
    private sealed class TinyRecycleBin : IRecycleBin
    {
        public List<string> Recycled { get; } = [];

        public string? CheckAvailable(string fullPath) => null;

        public string? CheckFits(string fullPath, long bytes) => "ごみ箱の上限より大きいため";

        public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths)
        {
            Recycled.AddRange(fullPaths);
            return null;
        }

        public string? Restore(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc) => null;
    }
}
