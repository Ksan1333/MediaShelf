using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.44.0: フォルダーの形式（2026-10-30 ユーザー決定: ファンサイトから落とした投稿を 1 作品に。投稿はフォルダーに分けるか、名前の最後に番号。
/// フォルダーに「形式」を選び、名前の型を書いて自分でも作れる）。ファイル名はすべて架空。
/// </summary>
public sealed class FolderFormatTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly LibraryService _library;

    public FolderFormatTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()),
            _recycleBin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
    }

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("2024-08-11_架空の投稿_0", "2024-08-11_架空の投稿", "架空の投稿", 0)]
    [InlineData("2024-08-11_下線_の_ある_題_12", "2024-08-11_下線_の_ある_題", "下線_の_ある_題", 12)]
    [InlineData("20230105 新年の架空の絵_3", "20230105 新年の架空の絵", "新年の架空の絵", 3)]
    [InlineData("2023-04-24 026_5", "2023-04-24 026", "026", 5)]
    [InlineData("架空の差分_3", "架空の差分", "架空の差分", 3)] // v0.48.0: 日付のない形も束ねる
    [InlineData("架空の札F310a_3a", "架空の札F310a", "架空の札F310a", 3)] // v0.52.0: 番号のあとの枝番の英字
    [InlineData("2021-07-22_架空の無題_0 (1)", "2021-07-22_架空の無題", "架空の無題", 0)] // v0.52.0: Windows の複製の印
    // v0.73.0（2026-11-05 ユーザー決定）: 括弧の番号・番号のあとの投稿 ID・pixiv の ID とページ
    [InlineData("20230911 架空の好み (3)", "20230911 架空の好み", "架空の好み", 3)]
    [InlineData("20200505 架空の差し入れ_2 (1021204)", "20200505 架空の差し入れ", "架空の差し入れ", 2)]
    [InlineData("2019-03-31 架空の絵_(73963073_p6)", "2019-03-31 架空の絵 (73963073)", "架空の絵 (73963073)", 6)]
    [InlineData("架空のまとめ_(57616819_p0)", "架空のまとめ (57616819)", "架空のまとめ (57616819)", 0)]
    [InlineData("20260102-架空の絵_p12", "20260102-架空の絵", "20260102-架空の絵", 12)] // 「集める」が保存した pixiv の名前
    public void FanPosts_ReadsTheKeyBeforeTheNumber(string stem, string key, string title, int number)
    {
        var templates = FolderFormats.FanPosts.Templates.Select(FolderFormats.Compile).OfType<System.Text.RegularExpressions.Regex>().ToList();
        var match = FolderFormats.Match(templates, stem);
        Assert.NotNull(match);
        Assert.Equal((key, title, number), (match.Key, match.Title, match.Number));
    }

    /// <summary>「集める」が保存した pixiv の何枚かの作品は、形式を付けていないフォルダーでも 1 作品（種類は画像のまま、ページの順）。</summary>
    [Fact]
    public void PixivPages_AreOneWork_InAnyFolder_AndKeepTheRecords()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var rootPath = _temp.Combine("E", "Library");
        var author = Path.Combine(rootPath, "4_picture", "@tmp", "架空作者");
        Directory.CreateDirectory(author);
        void Save(string name) => File.WriteAllBytes(Path.Combine(author, name), [1, 2, 3]);
        Save("20260102-架空の絵_p0.jpg");
        Save("20260103-一枚だけ_p0.jpg");
        Save("20260104-ふつうの絵.jpg");
        Save("IMG_p1.jpg");
        Save("IMG_p2.jpg");
        _library.AddRoot(rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var before = _library.ListWorks();
        Assert.Equal(5, before.Count); // 1 枚しかないものと、pixiv の名前でないものは 1 枚ずつ
        var first = before.Single(w => w.SourcePath.EndsWith("架空の絵_p0.jpg", StringComparison.Ordinal));
        _library.SetFavorite([first], true);

        Save("20260102-架空の絵_p10.jpg");
        Save("20260102-架空の絵_p2.png");
        _library.ScanRoot(_library.GetRoots().Single());

        var works = _library.ListWorks();
        Assert.Equal(5, works.Count);
        var post = works.Single(w => w.Unit == WorkUnit.Group);
        Assert.Equal(@"4_picture\@tmp\架空作者\20260102-架空の絵", post.SourcePath);
        Assert.Equal((MediaKind.Image, "架空の絵"), (post.Kind, post.Title));
        Assert.EndsWith("_p0.jpg", post.ThumbnailPath);
        Assert.True(LibraryService.IsPost(post));
        Assert.True(post.IsFavorite); // 1 枚だった作品の印を引き継ぐ
        Assert.Equal(first.CreatedAt, post.CreatedAt); // 追加した日も（「最近追加」に出し直さない）
        Assert.Contains(Path.Combine(author, "20260102-架空の絵_p0.jpg"), _library.SomeFilesOf(post, _library.GetRoots())); // 保存の記録から投稿者を引ける
        Assert.Equal("20260102-架空の絵", ShellViewModel.PostKey(Path.Combine(author, "20260102-架空の絵_p10.jpg")));
        var (source, error) = _library.OpenBook(post, _library.GetRoots());
        using (source)
        {
            Assert.Null(error);
            Assert.Equal(["20260102-架空の絵_p0.jpg", "20260102-架空の絵_p2.png", "20260102-架空の絵_p10.jpg"], source!.Pages.Select(p => Path.GetFileName(p)));
        }
    }

    [Theory]
    [InlineData("架空の絵1")] // 番号の前に区切りがない
    [InlineData("2024-08-11_架空の絵")] // 番号がない
    [InlineData("2024-08-11_架空の絵_abc")]
    public void FanPosts_LeavesOtherNamesAlone(string stem)
    {
        var templates = FolderFormats.FanPosts.Templates.Select(FolderFormats.Compile).OfType<System.Text.RegularExpressions.Regex>().ToList();
        Assert.Null(FolderFormats.Match(templates, stem));
    }

    [Theory]
    [InlineData("{タイトル}_{番号}", null)]
    [InlineData("{日付} {タイトル} p{番号}", null)]
    [InlineData("{タイトル} ({番号})", null)] // v0.73.0: 括弧の番号
    [InlineData("{タイトル}（{番号}）", null)]
    [InlineData("{タイトル} {番号})", "{番号} を最後に 1 つ置いてください（例: {タイトル}_{番号}）")]
    [InlineData("{番号}_{タイトル}", "{番号} を最後に 1 つ置いてください（例: {タイトル}_{番号}）")]
    [InlineData("{タイトル}{番号}", "{番号} の前に区切りの文字（_ や 空白 など）を置いてください")]
    [InlineData("_{番号}", "{タイトル} か {日付} を入れてください")]
    [InlineData("{作者}_{番号}", "「{作者}」は使えません（使えるのは {日付} {タイトル} {番号}）")]
    [InlineData(" ", "名前の型を入力してください")]
    public void Templates_AreChecked(string template, string? error)
    {
        Assert.Equal(error, FolderFormats.Validate(template));
        Assert.Equal(error is null, FolderFormats.Compile(template) is not null);
    }

    [Fact]
    public void CustomTemplate_GroupsByTheNameBeforeTheNumber()
    {
        var regex = FolderFormats.Compile("{日付} {タイトル} p{番号}")!;
        var match = FolderFormats.Match([regex], "2024.01.02 架空の本 p7");
        Assert.Equal(("2024.01.02 架空の本", 7), (match!.Key, match.Number));
        Assert.Null(FolderFormats.Match([regex], "2024.01.02 架空の本 7"));
    }

    [Fact]
    public void Detector_MakesPostsFromFoldersAndNumberedFiles_OnlyInsideTheFormatFolder()
    {
        var root = new ScannedDirectory("", "");
        var fan = Dir(root, "5_fan");
        var creator = Dir(fan, "架空作者A");
        Files(creator, "2024-08-11_架空の投稿_0.jpg", "2024-08-11_架空の投稿_1.png", "2024-08-11_架空の投稿_2.mp4", "2024-08-11_架空の投稿.txt",
            "2024-09-01_次の投稿_0.jpg", "2024-09-01_次の投稿_1.jpg", "メモ.jpg");
        var other = Dir(fan, "架空作者B");
        Files(Dir(other, "架空の投稿フォルダー"), "a.jpg", "b.jpg", "c.psd");
        var outside = Dir(root, "60_picture");
        Files(outside, "2024-08-11_外の絵_0.jpg", "2024-08-11_外の絵_1.jpg");

        var templates = FolderFormats.FanPosts.Templates.Select(FolderFormats.Compile).OfType<System.Text.RegularExpressions.Regex>().ToList();
        var works = WorkDetector.Detect(root, formatOf: path => path.StartsWith("5_fan", StringComparison.OrdinalIgnoreCase) ? templates : null)
            .ToDictionary(w => w.SourcePath);

        var post = works[@"5_fan\架空作者A\2024-08-11_架空の投稿"];
        Assert.Equal((WorkUnit.Group, MediaKind.Manga, WorkDetector.PostGroupReason), (post.Unit, post.Kind, post.Reason)); // v0.50.0: 画像の束はマンガ
        Assert.Equal("架空の投稿", post.Title); // 頭の日付は題名に入れない
        Assert.Equal(4, post.Assets.Count); // 番号の付いた 3 つ + 同じ名前の txt
        Assert.Equal(@"5_fan\架空作者A\2024-08-11_架空の投稿_0.jpg", post.ThumbnailPath);
        Assert.Equal(WorkUnit.Group, works[@"5_fan\架空作者A\2024-09-01_次の投稿"].Unit);
        Assert.Equal(WorkUnit.File, works[@"5_fan\架空作者A\メモ.jpg"].Unit); // 型に合わないものはふだんどおり
        var folder = works[@"5_fan\架空作者B\架空の投稿フォルダー"];
        Assert.Equal((WorkUnit.Folder, MediaKind.Manga, 3), (folder.Unit, folder.Kind, folder.Assets.Count));
        // 形式のないフォルダーは 1 枚ずつ
        Assert.True(works.ContainsKey(@"60_picture\2024-08-11_外の絵_0.jpg"));
        Assert.True(works.ContainsKey(@"60_picture\2024-08-11_外の絵_1.jpg"));
        Assert.Equal(6, works.Count);
    }

    /// <summary>v0.73.0（2026-11-05 ユーザー決定）: 括弧の番号・番号のあとの投稿 ID・pixiv の ID とページの形も投稿ごとに束ねる。</summary>
    [Fact]
    public void Detector_GroupsParenNumbers_PostIds_AndPixivPages()
    {
        var root = new ScannedDirectory("", "");
        var creator = Dir(root, "架空作者");
        Files(Dir(creator, "patreon"), "20230911 架空の好み (1).png", "20230911 架空の好み (2).png", "20230911 架空の好み (3).png");
        Files(Dir(creator, "fantia"), "20200505 架空の差し入れ_1 (1021204).jpg", "20200505 架空の差し入れ_2 (1021204).png");
        Files(Dir(creator, "pixiv"), "2019-03-31 架空の絵_(73963073_p0).jpg", "2019-03-31 架空の絵_(73963073_p1).jpg",
            "2019-03-31 架空の絵_(73963099_p0).jpg");
        var templates = FolderFormats.FanPosts.Templates.Select(FolderFormats.Compile).OfType<System.Text.RegularExpressions.Regex>().ToList();

        var works = WorkDetector.Detect(root, formatOf: _ => templates).ToDictionary(w => w.SourcePath);

        Assert.Equal(3, works[@"架空作者\patreon\20230911 架空の好み"].Assets.Count);
        Assert.Equal(2, works[@"架空作者\fantia\20200505 架空の差し入れ"].Assets.Count);
        var pixiv = works[@"架空作者\pixiv\2019-03-31 架空の絵 (73963073)"];
        Assert.Equal((2, "架空の絵"), (pixiv.Assets.Count, pixiv.Title)); // 題名に ID を出さない
        Assert.Single(works[@"架空作者\pixiv\2019-03-31 架空の絵 (73963099)"].Assets); // 同じ題でも ID が違えば別の投稿
        Assert.Equal(4, works.Count);
    }

    [Fact]
    public void Detector_DoesNotGroup_WhenAFolderHasThePostName()
    {
        var root = new ScannedDirectory("", "");
        var creator = Dir(root, "架空作者");
        Files(creator, "2024-08-11_架空の投稿_0.jpg", "2024-08-11_架空の投稿_1.jpg", "2024-09-01_別の投稿_0.jpg");
        Files(Dir(creator, "2024-08-11_架空の投稿"), "x.jpg");
        var templates = FolderFormats.FanPosts.Templates.Select(FolderFormats.Compile).OfType<System.Text.RegularExpressions.Regex>().ToList();

        var works = WorkDetector.Detect(root, formatOf: _ => templates);

        Assert.Contains(works, w => w.SourcePath == @"架空作者\2024-08-11_架空の投稿_0.jpg" && w.Unit == WorkUnit.File);
        Assert.Contains(works, w => w.SourcePath == @"架空作者\2024-08-11_架空の投稿" && w.Unit == WorkUnit.Folder);
        Assert.Contains(works, w => w.SourcePath == @"架空作者\2024-09-01_別の投稿" && w.Unit == WorkUnit.Group);
    }

    /// <summary>v0.48.0（2026-10-30 ユーザー決定「中身で決める」）: 動画・ZIP だけの作者のフォルダーは 1 ファイル 1 投稿、画像のあるフォルダーは 1 投稿、日付のない「タイトル_番号」も束ねる。</summary>
    [Fact]
    public void Detector_DecidesPostsByTheContents()
    {
        var root = new ScannedDirectory("", "");
        var fan = Dir(root, "5_fan");
        Files(Dir(fan, "架空作者E"), "架空の配信 その1.mp4", "架空の配信 その2.mp4", "架空の配信 その3.mp4");
        Files(Dir(fan, "架空作者Z"), "架空の本 上.zip", "架空の本 下.zip");
        Files(Dir(fan, "架空作者P"), "1.jpg", "2.jpg", "おまけ.mp4");
        var withPosts = Dir(fan, "架空作者F");
        Files(withPosts, "架空の差分_1.png", "架空の差分_2.png", "架空のラフ_1.png", "架空のラフ_2.png", "架空の動画.mp4");
        var templates = FolderFormats.FanPosts.Templates.Select(FolderFormats.Compile).OfType<System.Text.RegularExpressions.Regex>().ToList();

        var works = WorkDetector.Detect(root, formatOf: _ => templates).ToDictionary(w => w.SourcePath);

        Assert.All(["その1", "その2", "その3"], n => Assert.Equal(WorkUnit.File, works[$@"5_fan\架空作者E\架空の配信 {n}.mp4"].Unit));
        Assert.Equal(WorkUnit.File, works[@"5_fan\架空作者Z\架空の本 上.zip"].Unit);
        Assert.Equal(WorkUnit.File, works[@"5_fan\架空作者Z\架空の本 下.zip"].Unit);
        var post = works[@"5_fan\架空作者P"];
        Assert.Equal((WorkUnit.Folder, 3), (post.Unit, post.Assets.Count)); // 画像のあるフォルダーは 1 投稿（動画も入れる）
        Assert.Equal((WorkUnit.Group, 2), (works[@"5_fan\架空作者F\架空の差分"].Unit, works[@"5_fan\架空作者F\架空の差分"].Assets.Count));
        Assert.Equal(WorkUnit.Group, works[@"5_fan\架空作者F\架空のラフ"].Unit);
        Assert.Equal(WorkUnit.File, works[@"5_fan\架空作者F\架空の動画.mp4"].Unit);
        Assert.Equal(9, works.Count);
    }

    [Fact]
    public void Library_FormatOnAndOff_RenameMoveDelete()
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        var post = new[] { "2024-08-11_架空の投稿_0.jpg", "2024-08-11_架空の投稿_1.jpg", "2024-08-11_架空の投稿.txt" };
        foreach (var name in post.Append("2024-09-01_次の投稿_0.jpg").Append("2024-09-01_次の投稿_1.jpg"))
            Write(rootPath, @"5_fan\架空作者A\" + name);
        Write(rootPath, @"5_fan\架空作者B\架空の投稿フォルダー\a.jpg");
        Write(rootPath, @"5_fan\架空作者B\架空の投稿フォルダー\b.jpg");
        var root = _library.AddRoot(rootPath).Root!;
        Scan();
        Assert.Equal(6, _library.ListWorks().Count(w => w.Kind == MediaKind.Image)); // 形式なし: 画像は 1 枚ずつ

        // 形式を付けて走査し直すと、投稿ごとの作品に入れ替わる（1 枚ずつの作品は一覧から外れる）
        _library.SetFolderSetting(new FolderSetting(root.Id, "5_fan", null, null, FormatId: FolderFormats.FanPostsId));
        Scan();
        var works = _library.ListWorks();
        Assert.Equal([@"5_fan\架空作者A\2024-08-11_架空の投稿", @"5_fan\架空作者A\2024-09-01_次の投稿", @"5_fan\架空作者B\架空の投稿フォルダー"],
            works.Select(w => w.SourcePath).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(FolderFormats.FanPostsId, works[0].Policy.FormatId);
        var roots = _library.GetRoots();
        var group = works.Single(w => w.SourcePath.EndsWith("架空の投稿", StringComparison.Ordinal));
        Assert.Equal(3, _library.ListContents(group, roots).Entries!.Count);
        using (var book = _library.OpenBook(group, roots).Source)
            Assert.Equal(2, book!.Pages.Count);

        // 名前の変更: 束のファイルの「番号の前の名前」だけを変える（番号・拡張子・説明の txt も合わせる）
        var rename = _library.PlanRename(group, roots, "2024-08-11_改めた投稿");
        Assert.True(rename.IsValid, rename.Error);
        Assert.Equal(3, rename.Moves.Count);
        Assert.Null(_library.Rename(group, rename));
        Assert.True(File.Exists(Path.Combine(rootPath, @"5_fan\架空作者A\2024-08-11_改めた投稿_1.jpg")));
        Assert.True(File.Exists(Path.Combine(rootPath, @"5_fan\架空作者A\2024-08-11_改めた投稿.txt")));
        Assert.True(File.Exists(Path.Combine(rootPath, @"5_fan\架空作者A\2024-09-01_次の投稿_0.jpg"))); // ほかの投稿はそのまま
        group = _library.ListWorks().Single(w => w.Id == group.Id);
        Assert.Equal(@"5_fan\架空作者A\2024-08-11_改めた投稿", group.SourcePath);
        Assert.Equal("改めた投稿", group.Title);

        // 移動: 束のファイルだけを移す
        var preview = _library.PreviewMoveTo(group, root.Id, @"5_fan\架空作者B", roots);
        Assert.True(preview.IsValid, preview.Error);
        Assert.Equal(3, preview.Moves.Count);
        Assert.Null(_library.MoveWorkTo(group, root.Id, @"5_fan\架空作者B", roots).Error);
        Assert.True(File.Exists(Path.Combine(rootPath, @"5_fan\架空作者B\2024-08-11_改めた投稿_0.jpg")));
        Assert.True(File.Exists(Path.Combine(rootPath, @"5_fan\架空作者A\2024-09-01_次の投稿_1.jpg")));
        group = _library.ListWorks().Single(w => w.Id == group.Id);
        Assert.Equal(@"5_fan\架空作者B\2024-08-11_改めた投稿", group.SourcePath);

        // 削除: 束のファイルをまとめてごみ箱へ
        var delete = _library.PlanDelete(group, roots);
        Assert.True(delete.IsValid, delete.Error);
        Assert.Null(_library.Delete(group, delete));
        Assert.Equal(3, _recycleBin.Recycled.Count);
        Assert.DoesNotContain(_library.ListWorks(), w => w.Id == group.Id);

        // 形式なしにすると、走査で 1 枚ずつに戻る
        _library.SetFolderSetting(new FolderSetting(root.Id, "5_fan", null, null, FormatId: FolderFormats.NoneId));
        Scan();
        Assert.All(_library.ListWorks(), w => Assert.Equal(WorkUnit.File, w.Unit));
        Assert.Equal(4, _library.ListWorks().Count);
    }

    [Fact]
    public void CustomFormats_AreSavedCheckedAndRemoved()
    {
        Assert.Equal("形式の名前を入力してください", _library.AddFolderFormat(" ", ["{タイトル}_{番号}"]).Error);
        Assert.Equal("「ファンサイト（投稿ごと）」という形式はもうあります", _library.AddFolderFormat("ファンサイト（投稿ごと）", ["{タイトル}_{番号}"]).Error);
        Assert.NotNull(_library.AddFolderFormat("架空の形式", ["{タイトル}"]).Error);

        var (format, error) = _library.AddFolderFormat("架空の形式", ["{タイトル}_{番号}", " ", "{タイトル} p{番号}"]);
        Assert.Null(error);
        Assert.Equal(["{タイトル}_{番号}", "{タイトル} p{番号}"], format!.Templates);
        Assert.Equal(["ファンサイト（投稿ごと）", "架空の形式"], _library.GetFolderFormats().Select(f => f.Name));

        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        Write(rootPath, @"架空作者\架空の絵_1.jpg");
        Write(rootPath, @"架空作者\架空の絵_2.jpg");
        Write(rootPath, @"架空作者\別の絵_1.jpg");
        var root = _library.AddRoot(rootPath).Root!;
        _library.SetFolderSetting(new FolderSetting(root.Id, "架空作者", null, null, FormatId: format.Id));
        Scan();
        Assert.Equal(2, _library.ListWorks().Count);

        // 形式を消すと、付けていたフォルダーは形式なしに戻る
        _library.DeleteFolderFormat(format);
        Assert.Null(_library.GetFolderPolicies().Own(root.Id, "架空作者"));
        Scan();
        Assert.Equal(3, _library.ListWorks().Count);
        _library.DeleteFolderFormat(FolderFormats.FanPosts); // 用意した形式は消さない
        Assert.Single(_library.GetFolderFormats());
    }

    [Fact]
    public void FolderMenu_ShowsTheFormatChoices()
    {
        var own = new FolderSetting("r", "5_fan", null, null, FormatId: FolderFormats.FanPostsId);
        var item = new FolderItem(new FolderLocation("r", "5_fan"), "5_fan", 3, 0,
            new FolderPolicy(FolderHandling.Organize, AgeRating.Unrated, null, null) { FormatId = FolderFormats.FanPostsId }, own);

        Assert.Equal(["inherit", FolderFormats.NoneId, FolderFormats.FanPostsId], item.FormatChoices.Select(c => c.Id));
        Assert.Equal("親フォルダーに従う（形式なし）", item.FormatChoices[0].Name);
        Assert.True(item.FormatChoices[2].IsChecked);
        Assert.Contains("ファンサイト（投稿ごと）", item.PolicyText);
    }

    private void Scan() => _library.ScanRoot(Assert.Single(_library.GetRoots()));

    private static void Write(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3, (byte)relative.Length]);
    }

    private static ScannedDirectory Dir(ScannedDirectory parent, string name)
    {
        var dir = new ScannedDirectory(parent.RelativePath.Length == 0 ? name : parent.RelativePath + "\\" + name, name);
        parent.Directories.Add(dir);
        return dir;
    }

    private static void Files(ScannedDirectory dir, params string[] names)
    {
        foreach (var name in names)
            dir.Files.Add(new ScannedFile(dir.RelativePath + "\\" + name, name, 10, DateTime.UnixEpoch, FileClassifier.Classify(name)));
    }
}
