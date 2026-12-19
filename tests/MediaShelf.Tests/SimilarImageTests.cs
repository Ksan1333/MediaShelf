using System.IO;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>
/// 似ている画像（2026-11-24 ユーザー希望「MediaShelf の重複だが、Pocket 版のベクトル分析で一致度 90% 以上のも候補に出してほしい。あと両方の画像の
/// サムネイルを出して、サムネをタップしたら確認できるようにもしたい。あとはサイズと日付とフォルダパスとかも見れるといいね」）。
/// </summary>
public sealed class SimilarImageTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly FakeEmbedder _embedder = new();
    private readonly string _folder;

    public SimilarImageTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()), _recycleBin,
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")))
        {
            ImageEmbedderFactory = () => _embedder.Share(),
        };
        _folder = Directory.CreateDirectory(_temp.Combine("E", "架空の写真")).FullName;
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>
    /// 偽物のベクトル: ファイルの 1 バイト目がどの絵か（違う絵は一致度 0）、2 バイト目がどれだけ違う版か（1 違うごとに少しずれる。
    /// 0 と 1 は一致度 98%、1 と 5 は 83%）。読めない画像は 1 バイト目が 0xFF。呼ばれたファイルを数える。
    /// </summary>
    private sealed class FakeEmbedder : IImageEmbedder
    {
        public List<string> Calls { get; } = [];

        public string ModelName { get; set; } = "fake-1";

        public IImageEmbedder Share() => new Handle(this);

        public ImageEmbedding Embed(string imagePath)
        {
            lock (Calls)
                Calls.Add(imagePath);
            var bytes = File.ReadAllBytes(imagePath);
            if (bytes[0] == 0xFF)
                throw new InvalidDataException("読めない画像");
            var vector = new float[16];
            vector[bytes[0] % 15] = 1;
            vector[15] = 0.2f * bytes[1];
            return new(OnnxImageEmbedder.Normalize(vector), 100 + bytes[0], 50 + bytes[1]);
        }

        public float[] EmbedFrame(byte[] rgb) => throw new NotSupportedException();

        public void Dispose()
        {
        }

        /// <summary>探すたびに Dispose されるので、数えるもとは残す。</summary>
        private sealed class Handle(FakeEmbedder owner) : IImageEmbedder
        {
            public string ModelName => owner.ModelName;

            public ImageEmbedding Embed(string imagePath) => owner.Embed(imagePath);

            public float[] EmbedFrame(byte[] rgb) => owner.EmbedFrame(rgb);

            public void Dispose()
            {
            }
        }
    }

    private string Image(string relative, byte picture, byte variant, int length = 2000, byte filler = 0)
    {
        var path = Path.GetFullPath(Path.Combine(_folder, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[length];
        new Random(picture * 1000 + variant * 10 + filler).NextBytes(bytes);
        (bytes[0], bytes[1]) = (picture, variant);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // ---- 比べる部品 ----

    /// <summary>一致度 90% 以上を組にし、つながったもの（A〜B〜C）は 1 組にする。組は一致度の高い順、組の中も一致度の高い順。</summary>
    [Fact]
    public void Finder_GroupsVectorsAtOrAbove90Percent_AndChainsThem()
    {
        static float[] V(params float[] values) => OnnxImageEmbedder.Normalize(values);
        var candidates = new List<SimilarCandidate>
        {
            new("a", V(1, 0, 0)),
            new("b", V(1, 0.3f, 0)),    // a と 95.8%
            new("c", V(1, 0.75f, 0)),   // b と 93.9%、a と 80%（b を通してつながる）
            new("d", V(0, 0, 1)),       // ほかと 0%
            new("e", V(0, 0.2f, 1)),    // d と 98.1%
            new("f", V(0, 1, 0.1f)),    // どれとも 90% 未満
        };

        var groups = SimilarImageFinder.Find(candidates);

        Assert.Equal(2, groups.Count);
        Assert.Equal(["d", "e"], groups[0].Members.Select(m => m.Key).Order());
        Assert.Equal(["a", "b", "c"], groups[1].Members.Select(m => m.Key).Order());
        Assert.Equal("c", groups[1].Members[^1].Key); // c は b とだけ 93.9%（一番低い）
        Assert.InRange(groups[1].Members[^1].BestScore, 0.93f, 0.94f);
        Assert.InRange(groups[1].MinScore, 0.93f, 0.94f);
        Assert.InRange(groups[1].MaxScore, 0.95f, 0.96f);
        Assert.Empty(SimilarImageFinder.Find(candidates, threshold: 0.99f));
    }

    /// <summary>半精度で詰めても一致度はほとんど変わらない（DB に覚えるベクトル）。</summary>
    [Fact]
    public void Store_PacksVectorsAsHalf_WithoutChangingTheScore()
    {
        var random = new Random(3);
        var a = OnnxImageEmbedder.Normalize([.. Enumerable.Range(0, 1024).Select(_ => (float)random.NextDouble())]);
        var b = OnnxImageEmbedder.Normalize([.. a.Select(v => v + (float)random.NextDouble() * 0.01f)]);
        var packed = CatalogStore.UnpackVector(CatalogStore.PackVector(a));
        Assert.Equal(1024, packed.Length);
        Assert.InRange(Math.Abs(SimilarImageFinder.Dot(a, b, 1024) - SimilarImageFinder.Dot(packed, b, 1024)), 0, 0.001);
    }

    // ---- ライブラリ ----

    /// <summary>
    /// 中身が同じファイルのあとで似ている画像を探す。中身が同じファイルは 1 枚にまとめ、動画などは比べない。読めない画像は数えて飛ばす。
    /// 作ったベクトルは覚え、次は変わったファイルだけ作り直す。モデルが変わったら作り直す。ファイルは変えない。
    /// </summary>
    [Fact]
    public void Library_FindsSimilarImages_SkipsExactCopies_AndRemembersVectors()
    {
        var a = Image("カメラ/a.jpg", 1, 0);
        var aEdited = Image("編集/a_小さく.png", 1, 1);
        var aCopy = Image("写し/a.jpg", 1, 0); // a と中身がまったく同じ
        File.WriteAllBytes(aCopy, File.ReadAllBytes(a));
        var far = Image("カメラ/a_かなり違う.jpg", 1, 5); // a と 71%、a_小さく と 83%（似ていない）
        Image("カメラ/b.jpg", 2, 0);
        Image("カメラ/動画.mp4", 1, 0, filler: 7);
        Image("カメラ/壊れた.jpg", 0xFF, 0);
        var before = Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList();

        var scan = _library.FindDuplicates([_folder], [], findSimilar: true);

        Assert.Single(scan.Sets); // a と写しは中身が同じ組
        var similar = Assert.Single(scan.SimilarSets);
        Assert.Equal(2, similar.Files.Count);
        Assert.Contains(similar.Files, f => f.FullPath == aEdited);
        Assert.Contains(similar.Files, f => f.FullPath == a || f.FullPath == aCopy); // 中身が同じ 2 枚は 1 枚だけ
        Assert.DoesNotContain(similar.Files, f => f.FullPath == far);
        Assert.All(similar.Files, f => Assert.InRange(f.Similarity, 0.98f, 0.99f));
        var edited = similar.Files.Single(f => f.FullPath == aEdited);
        Assert.Equal((101, 51), (edited.PixelWidth, edited.PixelHeight));
        Assert.Equal(new FileInfo(aEdited).Length, edited.Size);
        Assert.True(scan.SearchedSimilar);
        Assert.Equal(1, scan.SimilarUnreadable);
        Assert.DoesNotContain(_embedder.Calls, c => c.EndsWith(".mp4", StringComparison.Ordinal));
        Assert.Equal(before, Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList());

        // 2 回目: 覚えたベクトルを使う（読めなかった画像だけまた試す）
        _embedder.Calls.Clear();
        Assert.Single(_library.FindDuplicates([_folder], [], findSimilar: true).SimilarSets);
        Assert.Equal([Path.Combine(_folder, "カメラ", "壊れた.jpg")], _embedder.Calls);

        // far を a に近づけた（更新日時が変わる）: far だけ作り直し、3 枚の組になる
        _embedder.Calls.Clear();
        Image("カメラ/a_かなり違う.jpg", 1, 1, filler: 1);
        File.SetLastWriteTimeUtc(far, DateTime.UtcNow.AddMinutes(1));
        var third = _library.FindDuplicates([_folder], [], findSimilar: true);
        Assert.Equal(3, Assert.Single(third.SimilarSets).Files.Count);
        Assert.Contains(far, _embedder.Calls);
        Assert.DoesNotContain(aEdited, _embedder.Calls);

        // モデルが変わったら全部作り直す
        _embedder.Calls.Clear();
        _embedder.ModelName = "fake-2";
        _library.FindDuplicates([_folder], [], findSimilar: true);
        Assert.Contains(aEdited, _embedder.Calls);

        // 探さないときは作らない
        _embedder.Calls.Clear();
        var off = _library.FindDuplicates([_folder], []);
        Assert.Empty(off.SimilarSets);
        Assert.False(off.SearchedSimilar);
        Assert.Empty(_embedder.Calls);
    }

    /// <summary>モデルがないときは、似ている画像は探さず、その訳を返す（中身が同じ組は今どおり）。</summary>
    [Fact]
    public void Library_WithoutTheModel_SaysWhyAndStillFindsExactCopies()
    {
        _library.ImageEmbedderFactory = () => null;
        var a = Image("a.jpg", 1, 0);
        File.WriteAllBytes(Path.Combine(_folder, "a のコピー.jpg"), File.ReadAllBytes(a));
        Image("a_小さく.jpg", 1, 1);

        var scan = _library.FindDuplicates([_folder], [], findSimilar: true);

        Assert.Single(scan.Sets);
        Assert.Empty(scan.SimilarSets);
        Assert.False(scan.SearchedSimilar);
        Assert.Contains("モデルが見つからない", scan.SimilarProblem);
    }

    /// <summary>
    /// 似ている画像は中身が違うので読み比べず、残す画像があることと、探したあとで変わっていないことを確かめて移す。移したらベクトルも忘れる。
    /// 組の全部・変わったファイルは移さない。
    /// </summary>
    [Fact]
    public void Recycle_SimilarImage_MovesWhenAnotherImageRemains_ButNotChangedFiles()
    {
        var a = Image("a.jpg", 1, 0);
        var b = Image("a_小さく.jpg", 1, 1);
        var c = Image("a_少し.jpg", 1, 2);
        var set = Assert.Single(_library.FindDuplicates([_folder], [], findSimilar: true).SimilarSets);
        DuplicateFile At(string path) => set.Files.Single(f => f.FullPath == path);

        // 互いを残す側にして両方を移そうとしても、どちらも移さない
        var both = _library.RecycleDuplicates([new DuplicateRemoval(At(a), [At(b)], Similar: true), new DuplicateRemoval(At(b), [At(a)], Similar: true)]);
        Assert.Empty(both.Recycled);
        Assert.All(both.Failed, f => Assert.StartsWith("残す画像が見つかりません", f.Reason));

        // 探したあとで書き換わった
        File.AppendAllText(c, "x");
        var changed = _library.RecycleDuplicates([new DuplicateRemoval(At(c), [At(a)], Similar: true)]);
        Assert.StartsWith("探したあとで変わっていました", Assert.Single(changed.Failed).Reason);

        var moved = _library.RecycleDuplicates([new DuplicateRemoval(At(b), [At(a)], Similar: true)]);
        Assert.Equal([b], moved.Recycled.Select(f => f.FullPath));
        Assert.Equal([b], _recycleBin.Recycled);
        Assert.Empty(_store.GetImageVectors(new HashSet<string>([b.ToUpperInvariant()])));
        Assert.Single(_store.GetImageVectors(new HashSet<string>([a.ToUpperInvariant()])));

        // 中身が違うのに Similar を付けずに移そうとしても、読み比べるので移さない
        var exact = _library.RecycleDuplicates([new DuplicateRemoval(At(a), [At(c)])]);
        Assert.Empty(exact.Recycled);
        Assert.True(File.Exists(a) && File.Exists(c));
    }

    /// <summary>
    /// 2026-11-24 ユーザー希望「…これは似ている画像も同様です。あと無視も出来るようにしたい」: 似ている画像の行の下にフォルダーを出し、選ぶとその中に画像がある
    /// 似ている画像の組だけを出す。似ている画像の組も無視でき、次に探しても出さない。
    /// </summary>
    [Fact]
    public void Page_ShowsSimilarImagesByFolder_AndIgnoresThem()
    {
        Image("カメラ/a.jpg", 1, 0);
        Image("編集/a_小さく.jpg", 1, 1);
        var shell = Page();
        shell.FindDuplicates();
        var similar = Assert.Single(shell.DuplicateTree, n => n.Key == ShellViewModel.SimilarKind);
        var top = Assert.Single(similar.Children);
        Assert.Equal(["カメラ", "編集"], top.Children.Select(c => c.Header).Order(StringComparer.Ordinal));

        shell.OpenSideNode(top.Children.Single(c => c.Header == "編集"));

        Assert.True(shell.IsSimilarKindShown);
        var group = Assert.Single(shell.DuplicateGroups);
        Assert.True(group.IsSimilar);

        shell.IgnoreDuplicateGroupCommand.Execute(group.Files[0]);
        Assert.True(group.IsIgnored);

        shell.FindDuplicates();
        Assert.DoesNotContain(shell.DuplicateTree, n => n.Key == ShellViewModel.SimilarKind);
        Assert.Contains(shell.DuplicateDecisionOptions, o => o.Label == ShellViewModel.DuplicateIgnoredFilter && o.Count == 1);
    }

    /// <summary>裏の作業の列に乗せても（束ごとに順番をもらう）、同じ組を見つけ、読めない画像は飛ばす。</summary>
    [Fact]
    public async Task Page_FindsSimilarImagesThroughTheQueue()
    {
        for (var i = 0; i < 100; i++)
            Image($"ほか/{i}.jpg", (byte)(3 + i % 12), (byte)(i / 12 * 25), length: 2000 + i);
        Image("カメラ/a.jpg", 1, 0);
        Image("編集/a_小さく.jpg", 1, 1);
        Image("壊れた.jpg", 0xFF, 0);
        var expected = _library.FindDuplicates([_folder], [], findSimilar: true);
        _embedder.ModelName = "fake-2"; // 覚えたベクトルを使わず、もう一度作る
        _embedder.Calls.Clear();
        var shell = Page();
        await shell.FindDuplicatesCommand.ExecuteAsync(null);
        Assert.Equal(103, _embedder.Calls.Distinct().Count());
        Assert.Equal(103, _embedder.Calls.Count);
        Assert.Contains($"{ShellViewModel.SimilarKind} {expected.SimilarSets.Count:N0} 組", shell.DuplicateTitle);
        Assert.Contains("読めなかった画像 1 枚", shell.DuplicateDetail);
    }

    // ---- 画面 ----

    private ShellViewModel Page(Dialogs? dialogs = null, Opener? opener = null)
    {
        var shell = new ShellViewModel(_library, opener ?? new Opener(), dialogs ?? new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_folder);
        return shell;
    }

    /// <summary>
    /// 似ている画像の組は「すべての種類」とは別に、左のツリーの「似ている画像」で出す。見出し・説明に数を出し、行にはサイズ・縦横・日付・一致度を出す。
    /// 自動で選ぶは似ている画像の組を選ばない（中身が違うので）。手で選んでごみ箱へ移すときは、確認に中身が違うことを書く。
    /// 「似ている画像も探す」を外すと探さない（設定に覚える）。
    /// </summary>
    [Fact]
    public async Task Page_ShowsSimilarGroupsSeparately_AndLeavesThemOutOfAutoSelect()
    {
        var a = Image("カメラ/a.jpg", 1, 0);
        Directory.CreateDirectory(Path.Combine(_folder, "写し"));
        File.WriteAllBytes(Path.Combine(_folder, "写し", "a.jpg"), File.ReadAllBytes(a));
        File.SetLastWriteTimeUtc(Path.Combine(_folder, "写し", "a.jpg"), File.GetLastWriteTimeUtc(a).AddHours(1)); // 自動で選ぶは古い a を残す
        var edited = Image("編集/a_小さく.jpg", 1, 1);
        var dialogs = new Dialogs();
        var shell = Page(dialogs);
        Assert.True(shell.FindSimilarImages);

        shell.FindDuplicates();

        Assert.Equal("重複 1 組（2 件） ・ 似ている画像 1 組", shell.DuplicateTitle);
        Assert.Contains("一致度 90% 以上の似ている画像が 1 組ありました", shell.DuplicateDetail);
        Assert.Single(shell.DuplicateGroups); // 「すべての種類」は中身が同じ組だけ
        Assert.False(shell.DuplicateGroups[0].IsSimilar);
        var node = Assert.Single(shell.DuplicateTree, n => n.Key == ShellViewModel.SimilarKind);
        Assert.Equal(1, node.Count);
        Assert.DoesNotContain(shell.DuplicateTree[0].Children, n => n.Key == ShellViewModel.SimilarKind);

        // 自動で選ぶ（すべての種類で）: 中身が同じ組だけ
        await shell.AutoSelectDuplicatesAsync();
        Assert.Equal(1, shell.DuplicateGroups[0].Files.Count(f => f.IsChecked));

        shell.SetDuplicateKindCommand.Execute(ShellViewModel.SimilarKind);
        Assert.True(shell.IsSimilarKindShown);
        var group = Assert.Single(shell.DuplicateGroups);
        Assert.True(group.IsSimilar);
        Assert.True(group.CanIgnore); // 2026-11-24 から似ている画像の組も無視できる
        Assert.StartsWith("似ている画像 2 件 ・ 一致度 98%", group.HeaderText);
        var row = group.Files.Single(f => f.File.FullPath == edited);
        Assert.Equal("2.0 KB ・ 101×51", row.SimilarSizeText);
        Assert.Matches(@"^更新 \d{4}/\d\d/\d\d \d\d:\d\d$", row.SimilarDateText);
        Assert.Equal("一致度 98%", row.SimilarScoreText);
        Assert.Equal(Path.Combine(_folder, "編集"), row.FolderText);

        // 似ている画像を出している間に自動で選んでも、選ばない
        await shell.AutoSelectDuplicatesAsync();
        Assert.DoesNotContain(group.Files, f => f.IsChecked);

        // 手で選んでごみ箱へ（中身が同じ組で自動で選んだ 1 件と一緒に）
        row.IsChecked = true;
        Assert.True(group.Files.Single(f => f != row).ShowKeepBadge);
        await shell.RecycleDuplicatesCommand.ExecuteAsync(null);
        Assert.Contains("似ている画像 1 件は中身が違うファイルです", dialogs.Message);
        Assert.Contains("読み比べ", dialogs.Message); // 中身が同じ組の分もある
        Assert.Contains(edited, _recycleBin.Recycled);
        Assert.Equal(2, _recycleBin.Recycled.Count);
        Assert.Empty(shell.DuplicateGroups); // 組は 1 件になったので消える

        // 外すと探さない
        shell.FindSimilarImages = false;
        Image("編集/a_もう1枚.jpg", 1, 1, filler: 3);
        shell.FindDuplicates();
        Assert.DoesNotContain(shell.DuplicateTree, n => n.Key == ShellViewModel.SimilarKind);
        Assert.Equal("すべて", shell.DuplicateKind);
    }

    /// <summary>
    /// 画面: 似ている画像の組は、ファイルごとに絵のカードを横に並べる（見本の絵 1 つと行の一覧は出さない）。絵を押すと開き、カードのほかの所を押すと選ぶ。
    /// 名前・フォルダーのパス・サイズ・縦横・日付・一致度を描く。MEDIASHELF_SIMILAR_PNG があれば絵を書き出す（目で確かめる用）。
    /// </summary>
    private void Page_SimilarCards_DrawBothThumbnails_ThumbnailOpens_AndCardToggles()
    {
        var a = RealImage("カメラ/IMG_0001.jpg", SKColors.SteelBlue, 1200, 900);
        var b = RealImage("スマホの写し/IMG_0001_縮小.png", SKColors.SteelBlue, 600, 450);
        _library.ImageEmbedderFactory = () => OnnxImageEmbedder.BundledModelPath() is { } path ? new OnnxImageEmbedder(path) : null;
        var opener = new Opener();
        var shell = new ShellViewModel(_library, opener, new Dialogs(), new ThumbnailService(_temp.Combine("thumbs"), new SkiaShell()));
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_folder);
        shell.FindDuplicates();
        shell.SetDuplicateKindCommand.Execute(ShellViewModel.SimilarKind);
        var group = Assert.Single(shell.DuplicateGroups);
        DuplicateFileRow Row(string path) => group.Files.Single(f => f.File.FullPath == path);

        StaRunner.Run(() =>
        {
            var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
            shell.LoadDuplicateThumbnails();
            SnapshotRenderer.Render(view, 1280, 1000);
            if (Environment.GetEnvironmentVariable("MEDIASHELF_SIMILAR_PNG") is { } png)
                SnapshotRenderer.RenderToPng(view, 1280, 1000, 1.0, png);
            var all = Descendants(view).ToList();
            Assert.DoesNotContain(all.OfType<System.Windows.Controls.Border>(), e => e.Name == "CoverBox" && e.DataContext == group && Shown(e));
            var thumbs = all.OfType<System.Windows.Controls.Border>().Where(e => e.Name == "SimilarThumb" && Shown(e)).ToList();
            Assert.Equal(2, thumbs.Count);
            Assert.All(group.Files, f => Assert.True(f.HasThumbnail));
            var texts = all.OfType<System.Windows.Controls.TextBlock>().Where(Shown).Select(t => t.Text).ToList();
            Assert.Contains("IMG_0001_縮小.png", texts);
            Assert.Contains(texts, t => t.EndsWith("600×450", StringComparison.Ordinal));
            Assert.Contains(texts, t => t.EndsWith("1,200×900", StringComparison.Ordinal));
            Assert.Equal(2, texts.Count(t => t.StartsWith("一致度 ", StringComparison.Ordinal)));
            Assert.Equal(2, texts.Count(t => t.StartsWith("更新 ", StringComparison.Ordinal)));

            void Press(System.Windows.UIElement target)
            {
                var press = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent,
                };
                target.RaiseEvent(press);
            }
            var thumbOfB = thumbs.Single(t => t.DataContext == Row(b));
            Press(thumbOfB);
            Assert.Equal([b], opener.Opened);
            Assert.False(Row(b).IsChecked);
            Press(all.OfType<System.Windows.Controls.TextBlock>().First(t => t.Text == "IMG_0001_縮小.png"));
            Assert.True(Row(b).IsChecked);
            return 0;
        });
        Assert.True(File.Exists(a));
    }

    /// <summary>
    /// 本物のモデル（Pocket と同じ MobileNetV3 を ONNX にしたもの）: 縮めて PNG にした写しは 90% 以上、違う絵は 90% 未満。
    /// </summary>
    [Fact]
    public void RealModel_FindsAResizedCopy_ButNotADifferentPicture()
    {
        var path = OnnxImageEmbedder.BundledModelPath();
        Assert.NotNull(path);
        using var embedder = new OnnxImageEmbedder(path!);
        var a = embedder.Embed(RealImage("a.jpg", SKColors.SteelBlue, 1600, 1200));
        var resized = embedder.Embed(RealImage("a_縮小.png", SKColors.SteelBlue, 400, 300));
        var other = embedder.Embed(RealImage("b.jpg", SKColors.OrangeRed, 1600, 1200, other: true));

        Assert.Equal(1024, a.Vector.Length);
        Assert.Equal((1600, 1200), (a.Width, a.Height));
        Assert.InRange(SimilarImageFinder.Dot(a.Vector, resized.Vector, 1024), 0.9f, 1f);
        Assert.InRange(SimilarImageFinder.Dot(a.Vector, other.Vector, 1024), -1f, 0.9f);
        Assert.Equal(8, OnnxImageEmbedder.SampleSize(4032, 3024)); // Pocket の inSampleSize と同じ
        Assert.Equal(1, OnnxImageEmbedder.SampleSize(300, 200));
    }

    /// <summary>絵を描いた本物の画像（空・山・太陽のような形。other は違う形）。</summary>
    private string RealImage(string relative, SKColor sky, int width, int height, bool other = false)
    {
        var path = Path.GetFullPath(Path.Combine(_folder, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            var (w, h) = (width / 100f, height / 100f);
            canvas.Clear(sky);
            using var paint = new SKPaint { IsAntialias = true };
            if (!other)
            {
                paint.Color = SKColors.ForestGreen;
                canvas.DrawOval(35 * w, 90 * h, 45 * w, 55 * h, paint);
                paint.Color = SKColors.DarkGreen;
                canvas.DrawOval(85 * w, 100 * h, 30 * w, 40 * h, paint);
                paint.Color = SKColors.Gold;
                canvas.DrawCircle(80 * w, 20 * h, 10 * w, paint);
            }
            else
            {
                for (var i = 0; i < 10; i++)
                {
                    paint.Color = i % 2 == 0 ? SKColors.White : SKColors.Black;
                    canvas.DrawRect(i * 10 * w, 0, 5 * w, 100 * h, paint);
                }
                paint.Color = SKColors.Purple;
                canvas.DrawRect(20 * w, 40 * h, 60 * w, 20 * h, paint);
            }
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(path.EndsWith(".png", StringComparison.Ordinal) ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, 90);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    /// <summary>Windows のシェルの代わりに Skia で画像を読んでサムネイルにする（絵が描かれるのを見る）。</summary>
    private sealed class SkiaShell : MediaShelf.Core.Platform.IShellThumbnailProvider
    {
        public MediaShelf.Core.Platform.RawImage? GetThumbnail(string fullPath, int size, bool iconOnly)
        {
            using var source = SKBitmap.Decode(fullPath);
            if (source is null)
                return null;
            var scale = Math.Min(1f, (float)size / Math.Max(source.Width, source.Height));
            var info = new SKImageInfo(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul);
            using var resized = source.Resize(info, new SKSamplingOptions(SKFilterMode.Linear));
            return new(info.Width, info.Height, resized.Bytes);
        }
    }

    private sealed class Opener : MediaShelf.Core.Platform.IFileOpener
    {
        public List<string> Opened { get; } = [];

        public MediaShelf.Core.Platform.OpenResult Open(string fullPath)
        {
            Opened.Add(fullPath);
            return MediaShelf.Core.Platform.OpenResult.Opened;
        }

        public MediaShelf.Core.Platform.OpenResult Reveal(string fullPath) => MediaShelf.Core.Platform.OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string Message { get; private set; } = "";

        public string? PickFolder(string title) => null;

        public IReadOnlyList<string> PickFolders(string title) => [];

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Message = message;
            return true;
        }
    }

    /// <summary>窓を出さずに描いたとき、自分と親が全部出ていて、大きさがあるか（IsVisible は窓がないと false のまま）。</summary>
    private static bool Shown(System.Windows.FrameworkElement element)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return false;
        for (System.Windows.DependencyObject? node = element; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
            if (node is System.Windows.UIElement { Visibility: not System.Windows.Visibility.Visible })
                return false;
        return true;
    }

    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject node)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var inner in Descendants(child))
                yield return inner;
        }
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly SimilarImageTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void Page_SimilarCards_DrawBothThumbnails_ThumbnailOpens_AndCardToggles() => _tests.Page_SimilarCards_DrawBothThumbnails_ThumbnailOpens_AndCardToggles();
    }
}
