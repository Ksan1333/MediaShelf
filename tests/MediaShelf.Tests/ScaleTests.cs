using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;
using Xunit.Abstractions;

namespace MediaShelf.Tests;

/// <summary>環境変数 MEDIASHELF_SCALE（ファイル数。例 200000）があるときだけ動く大規模テスト。</summary>
public sealed class ScaleFactAttribute : FactAttribute
{
    public ScaleFactAttribute()
    {
        if (ScaleTests.FileCount <= 0)
            Skip = "MEDIASHELF_SCALE を設定したときだけ動く（例: MEDIASHELF_SCALE=200000）";
    }
}

/// <summary>
/// P1 の完了条件（§11）: 架空の混在フォルダー（20 万件規模の生成データ）で一覧・検索が操作でき、
/// ドライブ文字の変更に追従し、再走査で重複せず手動値を保持する。
/// ファイルは一時フォルダーに作る架空の名前の小さなファイルだけ。時間は出力に書き、目安を超えたら失敗にする。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class ScaleTests(ITestOutputHelper output) : IDisposable
{
    public static int FileCount =>
        int.TryParse(Environment.GetEnvironmentVariable("MEDIASHELF_SCALE"), out var n) ? n : 0;

    /// <summary>UI スレッドで行う操作（絞り込み・並べ替えなど）の目安（ミリ秒）。</summary>
    private const int UiBudgetMs = 1000;

    private readonly TempDirectory _temp = new();
    private readonly List<string> _report = [];

    public void Dispose()
    {
        // 結果は一時フォルダーの外にも残す（devlog 用）
        var reportPath = Environment.GetEnvironmentVariable("MEDIASHELF_SCALE_REPORT");
        if (reportPath is { Length: > 0 })
            File.WriteAllLines(reportPath, _report);
        _temp.Dispose();
    }

    private T Measure<T>(string label, Func<T> action, int? budgetMs = null)
    {
        GC.Collect();
        var watch = Stopwatch.StartNew();
        var result = action();
        watch.Stop();
        var line = $"{label}: {watch.ElapsedMilliseconds:N0} ms" + (budgetMs is { } b ? $"（目安 {b:N0} ms）" : "");
        _report.Add(line);
        output.WriteLine(line);
        if (budgetMs is { } budget)
            Assert.True(watch.ElapsedMilliseconds <= budget, line);
        return result;
    }

    private void Measure(string label, Action action, int? budgetMs = null) =>
        Measure(label, () => { action(); return 0; }, budgetMs);

    private void Note(string text)
    {
        _report.Add(text);
        output.WriteLine(text);
    }

    /// <summary>
    /// 媒体を混ぜた架空のライブラリを作る（F-A の構成に沿った名前）。おおよそ fileCount 個のファイル。
    /// 内訳: 動画 30% / 音声作品（RJ フォルダー）25% / マンガ ZIP 15% / 写真 20% / YouTube 5% / ゲーム 5%。
    /// </summary>
    private static void Generate(string root, int fileCount)
    {
        var zip = TinyZip();
        var made = 0;
        void Make(string relative, byte[]? content = null)
        {
            var full = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, content ?? [0x4D]);
            made++;
        }

        for (var i = 0; made < fileCount * 0.30; i++)
            Make($@"10_video\作者{i % 500:D3}\[作者{i % 500:D3}] 架空の動画 {i:D6}.mp4");
        for (var i = 0; made < fileCount * 0.55; i++)
        {
            var folder = $@"40_voice\RJ{i:D8} 架空の音声作品 {i}";
            Make($@"{folder}\cover.jpg");
            for (var t = 1; t <= 4; t++)
                Make($@"{folder}\mp3\{t:D2} トラック.mp3");
        }
        for (var i = 0; made < fileCount * 0.70; i++)
            Make($@"30_manga\架空作者{i % 300:D3} (架空サークル)\2024{i % 12 + 1:D2} 架空のまんが 第{i}巻.zip", zip);
        for (var i = 0; made < fileCount * 0.90; i++)
            Make($@"60_picture\@camera\{2020 + i % 5}{i % 12 + 1:D2}{i % 28 + 1:D2}_{i % 24:D2}{i % 60:D2}{i % 59:D2}_{i}.jpg");
        for (var i = 0; made < fileCount * 0.95; i++)
        {
            Make($@"70_youtube\{i % 30:D2} 架空の分類\20240105 - 架空の動画 {i} [id{i:D9}].mp4");
            Make($@"70_youtube\{i % 30:D2} 架空の分類\20240105 - 架空の動画 {i} [id{i:D9}].info.json");
        }
        for (var i = 0; made < fileCount; i++)
        {
            Make($@"50_game\架空のゲーム {i} [RJ{90000000 + i:D8}] v1.0\Game.exe", "NOT-A-REAL-EXE"u8.ToArray());
            Make($@"50_game\架空のゲーム {i} [RJ{90000000 + i:D8}] v1.0\data.bin");
        }
    }

    private static byte[] TinyZip()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { "001.png", "002.png" })
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write([0x89, 0x50, 0x4E, 0x47]);
            }
        }
        return stream.ToArray();
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }

    [ScaleFact]
    public void LargeLibrary_ScanBrowseSearchRescanAndDriveChange()
    {
        var files = FileCount;
        Note($"生成ファイル数: {files:N0}（{DateTime.Now:yyyy-MM-dd HH:mm}、{Environment.ProcessorCount} スレッド）");
        Measure("ファイルの生成（参考）", () => Generate(_temp.Combine("E", "lib"), files));

        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-x", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        Assert.Null(library.AddRoot(_temp.Combine("E", "lib")).Error);

        // 走査（裏のスレッドで行う）
        var first = Measure("初回の走査", () => library.ScanRoot(library.GetRoots().Single())!);
        Note($"作品数: {first.Works:N0}（追加 {first.Added:N0}・要確認などの問題 {first.Issues:N0}）");
        var works = Measure("作品一覧の読み込み（DB、裏のスレッド）", () => library.ListWorks(), 15_000);
        Assert.Equal(first.Works, works.Count);
        Note($"種類ごと: {string.Join("、", works.GroupBy(w => w.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count():N0}"))}");

        // 手動の値（タグ・お気に入り・年齢区分）を付ける
        var tagged = works.Where((_, i) => i % 10 == 0).ToList();
        Measure($"タグのまとめた変更（{tagged.Count:N0} 件）", () => Assert.Null(library.SetTagsForWorks(tagged, ["原作:架空", "ジャンル:テスト"], [])));
        var favorites = works.Where((_, i) => i % 50 == 0).ToList();
        Measure($"お気に入りのまとめた変更（{favorites.Count:N0} 件）", () => library.SetFavorite(favorites, true));
        var rated = works.Where((_, i) => i % 97 == 0).ToList();
        Measure($"年齢区分のまとめた変更（{rated.Count:N0} 件）", () => library.SetWorkAgeRatings(rated, AgeRating.R18));

        // 一覧の操作（UI スレッド）
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs()));
        Measure("画面の読み込み（DB の読み込み＋一覧の作成）", shell.Reload);
        Assert.Equal(works.Count, shell.Works.Count);
        var memory = GC.GetTotalMemory(forceFullCollection: true);
        Note($"読み込み後のメモリ: {memory / 1024 / 1024:N0} MB");

        Measure("検索（「架空のまんが 第1」）", () => shell.SearchText = "架空のまんが 第1", UiBudgetMs);
        Assert.NotEmpty(shell.Works);
        Measure("検索（ID「RJ00000123」）", () => shell.SearchText = "RJ00000123", UiBudgetMs);
        Assert.NotEmpty(shell.Works);
        Measure("検索を消す", () => shell.SearchText = "", UiBudgetMs);
        Measure("並べ替え（容量・降順）", () =>
        {
            shell.SetSortByCommand.Execute(SortBy.Size);
            shell.SortDescendingOrderCommand.Execute(null);
        }, UiBudgetMs * 2);
        Measure("並べ替え（名前）", () =>
        {
            shell.SetSortByCommand.Execute(SortBy.Name);
            shell.SortAscendingCommand.Execute(null);
        }, UiBudgetMs * 2);
        Measure("グループ（フォルダー）", () => shell.GroupBy = GroupBy.Folder, UiBudgetMs * 2);
        Measure("グループなし", () => shell.GroupBy = GroupBy.None, UiBudgetMs);
        Measure("タグで絞り込む", () => shell.IncludeTag("原作:架空"), UiBudgetMs);
        Assert.Equal(tagged.Count, shell.Works.Count);
        Measure("お気に入りのみ（タグと組み合わせ）", () => shell.FavoritesOnly = true, UiBudgetMs);
        Measure("絞り込みを解除", () => shell.ClearFiltersCommand.Execute(null), UiBudgetMs);
        Measure("画像を開く（サイドバー）", () => shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像"), UiBudgetMs);
        Measure("すべてに戻る", () => shell.SelectedNav = shell.NavItems.Single(n => n.Label == "メディア別"), UiBudgetMs);
        Measure("すべて選択（Ctrl+A）", () => shell.SelectAllCommand.Execute(null), UiBudgetMs);
        Measure("1 件を選ぶ（選択を外す）", () => shell.SelectCommand.Execute(shell.Works[10]), UiBudgetMs);
        Measure("お気に入りの切り替え（右クリック、1 件。DB への書き込みと一覧への反映）", () =>
            shell.ToggleFavoriteCommand.ExecuteAsync(shell.Works[10]).GetAwaiter().GetResult(), UiBudgetMs * 3);
        Assert.True(shell.Works.Single(w => w.IsSelected).Work.IsFavorite);
        shell.ToggleFavoriteCommand.ExecuteAsync(shell.Works.Single(w => w.IsSelected)).GetAwaiter().GetResult();
        Measure("フォルダー画面（一番上）", () => shell.SelectedNav = shell.NavItems.Single(n => n.Label == "フォルダー"), UiBudgetMs);
        Measure("フォルダー画面（ルートに入る）", () => shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().First()), UiBudgetMs);
        Measure("フォルダー画面（10_video に入る）", () => shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().First(f => f.Title == "10_video")), UiBudgetMs);

        // 再走査: 重複せず、手動の値を保つ
        var ids = works.Select(w => w.Id).ToHashSet();
        var rescan = Measure("再走査（変更なし）", () => library.ScanRoot(library.GetRoots().Single())!);
        Assert.Equal(0, rescan.Added);
        AssertKept(library, ids, tagged, favorites, rated);

        // ドライブ文字の変更（同じボリュームが別の場所にマウントされた状態）
        Directory.Move(_temp.Combine("E"), _temp.Combine("F"));
        volumes.Set("vol-x", _temp.Combine("F"));
        var moved = Measure("ドライブ文字の変更後の再走査", () => library.ScanRoot(library.GetRoots().Single())!);
        Assert.Equal(0, moved.Added);
        Assert.Equal(0, moved.Missing);
        AssertKept(library, ids, tagged, favorites, rated);
        Note("再走査・ドライブ文字の変更: 作品の追加 0、作品 ID・タグ・お気に入り・年齢区分を保持");
    }

    /// <summary>
    /// v1.4.2（2026-11-07 ユーザー「移動時の動作がもっさりしてる」）: 受信箱で 1 件ずつ入れる先へ移すときの時間（UI スレッドで待つ分）。
    /// 移したあとに一覧の全部を作り直さないことも確かめる（ほかの作品の行・サムネイルを使い回す）。
    /// </summary>
    [ScaleFact]
    public void LargeLibrary_InboxMove_IsQuick_AndKeepsOtherRows()
    {
        var files = FileCount;
        Generate(_temp.Combine("E", "lib"), files);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-x", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin(), new MediaShelf.Organizing.OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        var rootId = library.AddRoot(_temp.Combine("E", "lib")).Root!.Id;
        library.ScanRoot(library.GetRoots().Single());
        library.SetFolderSetting(new FolderSetting(rootId, "60_picture", FolderHandling.Inbox, null));
        Directory.CreateDirectory(_temp.Combine("E", "lib", "80_sorted"));
        library.AddMediaDefinition("保存先", "image", MediaKind.Image, ["jpg"], [new MediaFolder(rootId, "80_sorted")], null);
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs()));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        Note($"新着の整理: {shell.Works.Count:N0} 件（ライブラリ {library.ListWorks().Count:N0} 件）");
        var here = shell.Destinations.Single(d => d.Header.StartsWith("保存先", StringComparison.Ordinal));
        here.EnsureLoadedAsync().GetAwaiter().GetResult();
        var target = here.Children.Single(c => c.IsHere);
        for (var i = 0; i < 3; i++)
        {
            var other = shell.Works[5];
            shell.SelectedItem = shell.Works[0];
            Measure($"新着の整理で 1 件移す（{i + 1} 回目）", () => shell.MoveToCommand.ExecuteAsync(target).GetAwaiter().GetResult(), UiBudgetMs);
            Assert.Same(other, shell.Works.First(w => w.Work.Id == other.Work.Id)); // ほかの作品の行は作り直さない
        }
    }

    /// <summary>
    /// v1.4.2（2026-11-07 ユーザー「画面の要素の表示が遅い」）: 画面（ShellView）をウィンドウを出さずに並べ、左の一覧の切り替えなどで
    /// 並べ直し（Measure・Arrange・UpdateLayout）にかかる時間を測る。描いた結果は見ない（時間だけ）。
    /// </summary>
    [ScaleFact]
    public void LargeLibrary_ScreenLayout_Timings() => UiThread.Run(async () =>
    {
        Generate(_temp.Combine("E", "lib"), FileCount);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-x", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var rootId = library.AddRoot(_temp.Combine("E", "lib")).Root!.Id;
        library.ScanRoot(library.GetRoots().Single());
        library.SetFolderSetting(new FolderSetting(rootId, "60_picture", FolderHandling.Inbox, null));
        var shell = new ShellViewModel(library, new NullOpener(), new NullDialogs());
        shell.Reload();
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        void Layout()
        {
            var sw = Stopwatch.StartNew();
            view.Measure(new System.Windows.Size(1280, 800));
            var m = sw.ElapsedMilliseconds;
            view.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
            view.UpdateLayout();
            var a = sw.ElapsedMilliseconds;
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            var d = sw.ElapsedMilliseconds;
            view.UpdateLayout();
            Note($"    measure {m} / arrange {a - m} / 待ち {d - a} / 再 {sw.ElapsedMilliseconds - d}・カードの数 {CountCards(view)}");
        }
        Measure("最初の並べ（ホーム）", Layout);
        void Step(string label, Action change)
        {
            Measure(label + "（中の処理）", change);
            Measure(label + "（並べ直し）", Layout);
        }
        foreach (var label in new[] { "メディア別", "動画", "音声", "画像", "メディア別" })
            Step($"左の一覧「{label}」", () => shell.SelectedNav = shell.NavItems.First(n => n.Label == label));
        Step("新着の整理", () => shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox));
        Step("設定", () => shell.SelectedNav = shell.NavItems.Single(n => n.IsSettings));
        Step("すべてに戻る", () => shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別"));
        if (shell.Items.OfType<GroupCard>().FirstOrDefault() is { } card)
            Step("メディアのカードに入る", () => shell.OpenItemCommand.Execute(card));
        Step("お気に入りのみ", () => shell.FavoritesOnly = true);
        Step("お気に入りを外す", () => shell.FavoritesOnly = false);
        Step("1 件を選ぶ", () => shell.SelectCommand.Execute(shell.Works[3]));
        Note($"件数: {shell.Works.Count:N0}・項目 {shell.Items.Count:N0}・行 {shell.Rows.Count:N0}");
        await Task.CompletedTask;
    });

    private static int CountCards(System.Windows.DependencyObject parent)
    {
        var n = 0;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is System.Windows.FrameworkElement { DataContext: GalleryItem } fe && fe is System.Windows.Controls.ContentPresenter)
                n++;
            n += CountCards(child);
        }
        return n;
    }

    private static void AssertKept(LibraryService library, HashSet<string> ids, List<WorkSummary> tagged,
        List<WorkSummary> favorites, List<WorkSummary> rated)
    {
        var now = library.ListWorks().ToDictionary(w => w.Id);
        Assert.Equal(ids.Count, now.Count);
        Assert.True(ids.SetEquals(now.Keys));
        Assert.All(tagged, w => Assert.Contains("原作:架空", now[w.Id].Tags));
        Assert.All(favorites, w => Assert.True(now[w.Id].IsFavorite));
        Assert.All(rated, w => Assert.Equal(AgeRating.R18, now[w.Id].AgeRating));
    }
}
