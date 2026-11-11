using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using System.Windows.Threading;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Platform;
using MediaShelf.Playback;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 画面書き出しの手順。一時フォルダーに DB（と --demo なら架空ライブラリ）を作り、
/// 本物の走査・保存・一覧・サムネイル生成を通してから描画する。ユーザーのライブラリ DB には触れない。STA スレッドで呼ぶ。
/// </summary>
public static class SnapshotScenario
{
    public static void Run(SnapshotOptions options)
    {
        var temp = Path.Combine(Path.GetTempPath(), "MediaShelf.Snapshot", Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(temp, "data");
            var library = AppComposition.CreateLibrary(data);
            if (options.Demo)
            {
                var root = DemoLibrary.Create(temp);
                if (options.Translate)
                    DemoLibrary.AddForeignTitles(root);
                var added = library.AddRoot(root);
                if (added.Error is not null)
                    throw new InvalidOperationException(added.Error);
                foreach (var status in library.GetRoots())
                    library.ScanRoot(status);
                // フォルダー設定の見本（§5.1）: CG 集は R18（ぼかしの見本）、ゲームは保管
                library.SetFolderSetting(new FolderSetting(added.Root!.Id, @"60_picture\架空のCG集", null, AgeRating.R18));
                library.SetFolderSetting(new FolderSetting(added.Root.Id, "50_game", FolderHandling.Keep, null));
                if (options.Page == "設定") // v0.61.0: 設定の「新着の整理にするフォルダー」の見本
                    library.SetFolderSetting(new FolderSetting(added.Root.Id, "70_youtube", FolderHandling.Inbox, null));
                // 受信箱の見本（§5.10）: 受信箱の画面を描くときだけ、YouTube と動画のフォルダーを受信箱にする
                if (options.Page is "新着の整理" or "バックアップ")
                {
                    if (options.Page == "新着の整理")
                    {
                        library.SetFolderSetting(new FolderSetting(added.Root.Id, "70_youtube", FolderHandling.Inbox, null));
                        library.SetFolderSetting(new FolderSetting(added.Root.Id, "10_video", FolderHandling.Inbox, null));
                        // v1.4.0: 受信箱でビューアを開いた画面の見本（--open）。写真のフォルダーも受信箱にする
                        if (options.Open is not null)
                            library.SetFolderSetting(new FolderSetting(added.Root.Id, @"60_picture\@camera", FolderHandling.Inbox, null));
                        // v0.81.0: 入れる先の見本。基本メディアの対象フォルダーを 動画 = 20_anime・ドキュメント = 30_manga・音声 = 40_voice にし、
                        // 中のフォルダー（最近使った先・探した先の見本）を作る
                        foreach (var (id, folder) in new[] { (BuiltinMedia.Video, "20_anime"), (BuiltinMedia.Document, "30_manga"), (BuiltinMedia.Audio, "40_voice") })
                        {
                            var media = library.GetMediaDefinitions().Single(m => m.Id == id);
                            library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, [new MediaFolder(added.Root.Id, folder)], null);
                        }
                        Directory.CreateDirectory(Path.Combine(root, @"20_anime\架空の監督\秋の架空作品"));
                        Directory.CreateDirectory(Path.Combine(root, @"30_manga\架空作者 (架空サークル)\秋の短編集"));
                    }
                    if (options.Page == "バックアップ")
                    {
                        // 中断した操作の見本（P4-1）: 別ドライブへのコピーの途中で止まり、途中のコピーが残っている
                        var from = Path.Combine(root, @"70_youtube\27 旅行\20240105 - 架空の旅行記 [abcDEF12345].mp4");
                        var to = Path.Combine(root, @"20_anime\20240105 - 架空の旅行記 [abcDEF12345].mp4");
                        File.WriteAllText(to + Organizing.MoveExecutor.PartialSuffix, "途中まで");
                        new Organizing.OperationJournal(Path.Combine(data, "journal", "operations.jsonl")).Append(
                            new Organizing.JournalEntry("demo", new DateTime(2026, 10, 29, 10, 30, 0, DateTimeKind.Utc), "copy-move", "planned",
                                [new Organizing.PlannedMove(from, to)]));
                    }
                }
                // タグとお気に入りの見本（§5.3）
                foreach (var work in library.ListWorks())
                {
                    string[] tags = work.Title switch
                    {
                        var t when t.Contains("夜明けの記録") => ["ジャンル:SF", "お気に入りの声"],
                        var t when t.Contains("架空の弾幕") => ["原作:東方", "ジャンル:ほのぼの"],
                        var t when t.Contains("架空の音声作品") => ["ジャンル:ほのぼの", "お気に入りの声"],
                        var t when t.Contains("第2巻") => ["SF"],
                        var t when t.Contains("架空のまんが") => ["ジャンル:SF"],
                        var t when t.Contains("架空の旅行記") => ["旅行"],
                        _ => [],
                    };
                    if (tags.Length > 0)
                        library.SetWorkTags(work, tags);
                }
                // 表記の違う「SF」を「ジャンル:SF」に統合した見本（別名が残る）
                library.MergeTag(library.GetTagInfos().Single(t => t.Name == "SF"), "ジャンル:SF");

                // 「ライブラリから解除」の見本（§5.13。P3-3）: 壊れた ZIP を一覧から外す（ファイルは残す）
                if (options.Page == "設定")
                    library.ExcludeWorks(library.ListWorks().Where(w => w.SourcePath.EndsWith("壊れた.zip", StringComparison.Ordinal)).ToList());
                // 完全バックアップの見本（ライブラリの外の架空のフォルダー → 架空のバックアップ先）。v1.3.0: 進み具合の見本では作らない（場所に利用者名が入る）
                if (options.Page == "バックアップ" && options.Dialog != "backup-progress")
                {
                    var mirrorSource = Directory.CreateDirectory(Path.Combine(temp, "mirror", "架空のゲームのセーブ")).FullName;
                    var mirrorTarget = Directory.CreateDirectory(Path.Combine(temp, "mirror-backup", "セーブの写し")).FullName;
                    File.WriteAllText(Path.Combine(mirrorSource, "slot1.sav"), "架空のセーブ 1");
                    File.WriteAllText(Path.Combine(mirrorSource, "slot2.sav"), "架空のセーブ 2（新しい）");
                    File.WriteAllText(Path.Combine(mirrorTarget, "slot2.sav"), "古い");
                    File.WriteAllText(Path.Combine(mirrorTarget, "消したセーブ.sav"), "バックアップ元にはもうない");
                    // 中身の照合の見本: 大きさも更新日時も同じなのに中身が違う（壊れた）ファイル
                    var intact = Path.Combine(mirrorSource, "slot3.sav");
                    var damaged = Path.Combine(mirrorTarget, "slot3.sav");
                    File.WriteAllText(intact, "架空のセーブ 3");
                    File.WriteAllText(damaged, "架空のセーブ X");
                    File.SetLastWriteTimeUtc(damaged, File.GetLastWriteTimeUtc(intact));
                    if (library.AddMirrorPair(mirrorSource, mirrorTarget) is { } mirrorError)
                        throw new InvalidOperationException(mirrorError);
                    library.RunMirrorVerify(library.PlanMirrorVerify(library.GetMirrorPairs().Single()));
                }
                // 重複ファイルの見本（v1.12.0）: 写真を別のフォルダーへ写し、CG を 3 か所に置く（1 つは保管のゲームのフォルダー）
                if (options.Page == "重複")
                {
                    void CopyDemo(string from, string to)
                    {
                        var target = Path.Combine(root, to);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(Path.Combine(root, from), target);
                    }
                    CopyDemo(@"60_picture\@camera\20240101_120000_1.jpg", @"60_picture\スマホの写し\20240101_120000_1.jpg");
                    CopyDemo(@"60_picture\@camera\20240101_120005_2.jpg", @"60_picture\スマホの写し\20240101_120005_2.jpg");
                    CopyDemo(@"60_picture\架空のCG集\001.png", @"60_picture\スマホの写し\CG_001.png");
                    CopyDemo(@"60_picture\架空のCG集\001.png", @"50_game\おまけ\001.png");
                    library.ScanRoot(library.GetRoots().Single());
                }
                // 音楽フォルダーの見本（v0.25.0）: 音楽のフォルダーを開いて描くときだけ、架空のアルバムを足して音楽フォルダーにする
                if (options.Folder?.StartsWith(DemoLibrary.MusicFolder, StringComparison.Ordinal) == true)
                {
                    DemoLibrary.AddMusicAlbum(root);
                    library.SetFolderSetting(new FolderSetting(added.Root.Id, DemoLibrary.MusicFolder, null, null, IsMusic: true));
                    library.ScanRoot(library.GetRoots().Single());
                }
                // ファンサイトの見本（v1.15.0）: 架空の投稿を足し、基本メディア「ファンサイト」の対象フォルダーにする（投稿ごとの形式も付ける）
                if (options.Page == "ファンサイト")
                {
                    DemoLibrary.AddFanPosts(root);
                    var fan = library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Fan);
                    library.SaveMediaDefinition(fan.Id, fan.Name, fan.Icon, fan.OpenAs, fan.Extensions, [new MediaFolder(added.Root.Id, DemoLibrary.FanFolder)], fan.Grouping);
                    library.SetFolderSetting(new FolderSetting(added.Root.Id, DemoLibrary.FanFolder, null, null, FormatId: FolderFormats.FanPostsId));
                    library.ScanRoot(library.GetRoots().Single());
                }
                // 作者の見本（v1.15.0）: マンガ・アニメ・ファンサイトのフォルダーに同じ「作者^名前」のフォルダーを足す
                if (options.Page is { } authorPage && (authorPage == "作者" || authorPage.StartsWith("作者^", StringComparison.Ordinal)))
                {
                    DemoLibrary.AddAuthorFolders(root);
                    library.ScanRoot(library.GetRoots().Single());
                }
                // フォルダーの形式の見本（v0.44.0）: ファンサイトのフォルダーを開いて描くときだけ、架空の投稿を足して形式を付ける
                if (options.Folder?.StartsWith(DemoLibrary.FanFolder, StringComparison.Ordinal) == true || options.Page == "ファン" || options.Page == "設定")
                {
                    DemoLibrary.AddFanPosts(root);
                    library.SetFolderSetting(new FolderSetting(added.Root.Id, DemoLibrary.FanFolder, null, null, FormatId: FolderFormats.FanPostsId));
                    library.ScanRoot(library.GetRoots().Single());
                }
                // 自分のメディアの見本（v0.55.0）: 「CG」（絵文字のアイコン）を足し、60_picture を 1 階層目のフォルダーごとにまとめる
                if (options.Page is "設定" or "CG" || options.Dialog is "media" or "media-builtin" or "media-folders" or "media-grouping")
                {
                    var grouping = new FolderGrouping(GroupingRules.Folder, 1);
                    library.AddMediaDefinition("CG", "🎨", MediaKind.Image, ["jpg", "png", "zip"], [new MediaFolder(added.Root.Id, "60_picture")], grouping);
                    library.SetFolderSetting((library.GetFolderPolicies().Own(added.Root.Id, "60_picture")
                        ?? new FolderSetting(added.Root.Id, "60_picture", null, null)) with { Grouping = grouping });
                    if (options.Dialog == "media-builtin")
                    {
                        // v0.56.0: 画像に psd を入れ、プロンプトを読む見本
                        var image = library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Image);
                        library.SaveMediaDefinition(image.Id, image.Name, image.Icon, image.OpenAs, [.. image.Extensions, "psd"], image.Folders, null, readAiPrompt: true);
                    }
                    library.ScanRoot(library.GetRoots().Single());
                }
                // 名前の履歴の見本（v0.25.0）: 「夜明けの記録」の名前を一度変える
                if (options.History)
                {
                    var dawn = library.ListWorks().First(w => w.SourcePath.EndsWith("夜明けの記録.mp4", StringComparison.Ordinal));
                    if (library.ApplyName(dawn, library.GetRoots(), "星見サークル - 夜明けの記録") is { } historyError)
                        throw new InvalidOperationException(historyError);
                }
                // 翻訳の見本（v0.26.0）: AI で訳して覚えた訳を 1 件（本物の AI にはつながない）
                if (options.Translate)
                    library.SetTranslation("Silent Forest", "静かな森", "Ollama: 架空のモデル");
                library.SetFavorite(library.ListWorks().Where(w => w.Title.Contains("夜明けの記録") || w.Title.Contains("架空の音声作品") || w.Title.Contains("旅行記")).ToList(), true);
                // 自動のタグの見本（v0.40.0）: タグの管理画面だけ
                if (options.Page == "タグ")
                    library.ApplyAutoTags();
                // AI のタグの見本（v0.51.0）: 画像・写真に、AI が読み取った形のタグ（本物のモデルは動かさない。表にない 1 つは英語のまま）
                // v0.68.0: 「AI:」は付けない。信頼率つき。--info でも付ける（情報の欄のメーター）
                if (options.Page is "タグ" or "画像" || options.Tag is not null || options.Info)
                {
                    var names = AiTagging.AiTagNames.Create(null);
                    (string Name, double Score)[] sample = [("no_humans", 0.97), ("outdoors", 0.88), ("sky", 0.74), ("scenery", 0.66), ("red_theme", 0.92)];
                    library.ApplyAiTags(library.ListWorks().Where(ShellViewModel.IsAiTagTarget)
                        .Select((w, i) => (w.Id, Tags: (IReadOnlyList<(string, double)>)[.. sample.Skip(i % 2).Take(4).Select(s => (names.TagFor(s.Name), s.Score))]))
                        .ToDictionary(p => p.Id, p => p.Tags));
                }
                // ホームの見本（v0.57.0）: 途中まで観た動画・読んだマンガ・聴いた音声
                if (options.Page == "ホーム")
                {
                    foreach (var (title, resumePage, position) in new[] { ("夜明けの記録", (int?)0, (long?)754_000), ("架空のまんが 第2巻", 12, null), ("架空の音声作品", 2, 95_000) })
                    {
                        if (library.ListWorks().FirstOrDefault(w => w.Title.Contains(title, StringComparison.Ordinal)) is { } work)
                            library.SaveProgress(work, resumePage, position);
                    }
                }
                // 遊んだ時間の見本（v0.37.0）
                if (library.ListWorks().FirstOrDefault(w => w.Title.Contains("架空のゲーム", StringComparison.Ordinal)) is { } game)
                    library.AddPlayTime(game, TimeSpan.FromMinutes(192));
            }

            using var shellThumbnails = new WindowsShellThumbnailProvider();
            var dialogs = options.Dialog switch
            {
                "rename" => new SnapshotDialogs("星見サークル; 夜明けの記録 完全版"),
                "rename-error" => new SnapshotDialogs("ABC-123 架空の品番作品 (1)"), // 同じフォルダーにある名前（上書きしない）
                "delete" or "tags" or "game-exe" or "zip-extract" or "practice" or "practice-structure" or "practice-keep" or "plan-practice" or "media" or "media-builtin" or "media-folders" or "media-grouping" or "media-video" or "ai-prompt" => new SnapshotDialogs(null),
                "practice-done" => new SnapshotDialogs(null) { PreparePractice = PracticeAllSteps }, // 新着の整理の練習を 4 段とも済ませた見本（v0.43.0。v0.45.0 から章ごと）
                "plan-practice-stopped" => new SnapshotDialogs(null) { PrepareDestinationPractice = p => { p.MoveCommand.Execute(p.Presets[0]); p.Query = "架空作者"; } }, // v1.0.1: ▾ で 1 件移し、最近使った先が出て、探す欄に言葉を入れた見本
                "plan-practice-done" => new SnapshotDialogs(null) { PrepareDestinationPractice = DestinationPracticeAllSteps }, // 入れる先の練習を 4 段とも済ませた見本（v1.0.1）
                "open-practice" or "grouping-practice" or "backup-sync" or "mirror" => new SnapshotDialogs(null),
                // v0.75.0: まとめ方の練習で、番号・拡張子・形式を付けて「いちばん上のフォルダー」で並べた見本
                "grouping-practice-top" => new SnapshotDialogs(null)
                {
                    PrepareGroupingPractice = p => { p.Numbered = true; p.Siblings = true; p.FanFormat = true; p.Group = p.GroupChoices.Single(c => c.Value == GroupBy.TopFolder); },
                },
                // v0.76.0: 木の右クリック（番号を付けたところ）と、一覧の右クリック（いちばん上のフォルダー）の見本
                "grouping-practice-menu" => new SnapshotDialogs(null) { PrepareGroupingPractice = p => p.Numbered = true, GroupingMenuPreview = "tree" },
                "grouping-practice-cards" => new SnapshotDialogs(null)
                {
                    PrepareGroupingPractice = p => p.Group = p.GroupChoices.Single(c => c.Value == GroupBy.TopFolder),
                    GroupingMenuPreview = "cards",
                },
                "open-practice-video" => new SnapshotDialogs(null) { PrepareOpenPractice = p => { p.OpenCommand.Execute(p.Works[0]); p.Tick(30); p.SeekForwardCommand.Execute(null); } }, // 動画を開いて 10 秒進めた見本（v0.49.0）
                "open-practice-audio" => new SnapshotDialogs(null) { PrepareOpenPractice = p => { p.OpenCommand.Execute(p.Works[1]); p.SelectedVersion = "wav"; p.PlayTrackCommand.Execute(p.Tracks[1]); } },
                "open-practice-manga" => new SnapshotDialogs(null) { PrepareOpenPractice = p => { p.OpenCommand.Execute(p.Works[2]); for (var i = 0; i < 4; i++) p.NextPageCommand.Execute(null); p.ToggleBookmarkCommand.Execute(null); } },
                "open-practice-game" => new SnapshotDialogs(null) { PrepareOpenPractice = p => p.OpenCommand.Execute(p.Works[3]) },
                "open-practice-done" => new SnapshotDialogs(null) { PrepareOpenPractice = OpenPracticeAllSteps },
                "tag-merge" => new SnapshotDialogs("ジャンル:"),
                "tag-rename-error" => new SnapshotDialogs("原作:東方"), // ほかのタグと同じ名前（統合を案内する）
                _ => null,
            };
            var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), dialogs ?? (IDialogService)new WpfDialogService(),
                new ThumbnailService(Path.Combine(data, "thumbs"), shellThumbnails), players: new HeadlessPlayers());
            shell.CardSize = options.CardSize;
            shell.GroupBy = options.GroupBy;
            shell.GroupDisplay = options.GroupDisplay;
            shell.IsGridView = !options.List;
            shell.SortBy = options.SortBy;
            shell.SortDescending = options.SortDescending;
            shell.Reload();
            shell.FavoritesOnly = options.FavoritesOnly;
            if (options.Tag is { } tag)
                shell.IncludeTag(tag);
            if (options.Tabs)
            {
                // v0.71.0: 画面のタブの見本。右に「動画」「受信箱」のタブを足し、1 つ目のタブに戻ってから --page を開く
                var firstTab = shell.ActiveTab;
                foreach (var label in new[] { "動画", "新着の整理" })
                    shell.OpenNavInNewTabCommand.Execute(shell.NavItems.FirstOrDefault(n => n.Label == label));
                shell.ActiveTab = firstTab;
            }
            if (options.Page is { } page)
            {
                if (MediaShelf.Core.Catalog.AuthorFolders.NameOf(page) is { } author)
                    shell.OpenAuthorByName(author); // v1.15.0: 「作者^名前」は作者の画面
                else
                    shell.SelectedNav = shell.NavItems.FirstOrDefault(n => n.Label == page)
                        ?? throw new InvalidOperationException("サイドバーにない項目: " + page);
                shell.LoadPatterns();
                if (shell.IsFolderMode && options.Folder is { } folder && library.GetRoots().FirstOrDefault() is { } first)
                    shell.NavigateTo(new FolderLocation(first.Root.Id, folder.Trim('\\') is "." ? "" : folder.Trim('\\'))); // "." はルートの一番上
                shell.IsInboxPreview = options.Preview;
                if (options.SettingsTab is { } settingsTab)
                    shell.SettingsSection = settingsTab;
                if (shell.IsSettingsPage)
                {
                    shell.AllowPermanentDelete = options.Demo;
                    shell.LoadExcluded();
                    MaskRootPaths(shell);
                }
                if (shell.IsHomePage)
                    Wait(shell.WhenHomeLoaded()); // v0.57.0: 使った記録を読み終えるまで
                if (shell.IsPostView)
                    Wait(shell.WhenPostFilesLoaded()); // v1.15.0: ファンサイトの投稿のファイルの一覧
                if (options.Extension is { } extension)
                    shell.CheckExtension(extension); // v0.56.0: 拡張子の絞り込み
                if (options.InGroup && shell.Items.OfType<GroupCard>().FirstOrDefault() is { } group)
                    shell.OpenItemCommand.Execute(group); // v0.80.0: グループに入った状態（新着の整理の入れる先が消えないかの確認）
                if (options.InGroup && shell.IsPostView)
                    Wait(shell.WhenPostFilesLoaded()); // v1.15.0: ファンサイトの作家のグループに入った投稿の一覧
                if (shell.IsInboxPage && library.GetRoots().FirstOrDefault() is { } inboxRoot)
                {
                    // v0.81.0: 最近使った先の見本と、入れる先を探した状態
                    shell.SeedRecentDestination(inboxRoot.Root.Id, @"30_manga\架空作者 (架空サークル)");
                    shell.SeedRecentDestination(inboxRoot.Root.Id, @"20_anime\架空の監督");
                    if (options.DestinationSearch is { } query)
                    {
                        shell.DestinationQuery = query;
                        Wait(shell.SearchDestinationsAsync());
                    }
                }
                if (shell.IsInboxPage && shell.Works.Count > 0)
                    shell.SelectCommand.Execute(shell.Works[0]); // 新着の整理は 1 件ずつ仕分けるので、最初の作品を選んだ状態
                if (shell.IsDuplicatesPage)
                {
                    // v1.12.0: 探した結果と、スマホの写しのフォルダーを選んだ状態（探すフォルダーは見本のライブラリ）
                    shell.DuplicateFolderDisplay = path => @"E:\" + Path.GetFileName(path);
                    foreach (var root in library.GetRoots().Where(r => r.CurrentPath is not null))
                        shell.AddDuplicateFolderPath(root.CurrentPath!);
                    shell.FindDuplicates();
                    if (shell.DuplicateGroups.SelectMany(g => g.Files).FirstOrDefault(f => f.FolderText.EndsWith("スマホの写し", StringComparison.Ordinal)) is { } copy)
                        shell.SelectDuplicateFolderCommand.Execute(copy);
                    shell.LoadDuplicateThumbnails();
                    if (options.Preview)
                        shell.ShowFindingForSnapshot(); // v1.12.0: -Preview は探している途中（手順・割合・残り時間）
                }
                if (shell.IsBackupPage)
                {
                    shell.LoadInterrupted();
                    shell.LoadBackups();
                    MaskMirrorPaths(shell);
                }
            }
            if (options.History)
            {
                // 名前を変えた作品を選ぶ（v0.70.0 から前の名前は画面に出さない）
                shell.SelectedItem = shell.Works.First(w => w.Work.SourcePath.EndsWith("夜明けの記録.mp4", StringComparison.Ordinal));
            }
            if (options.Multi && options.Open is null)
            {
                // 架空ライブラリの 3 作品を Ctrl+クリックで選んだ状態（--open のときはビューアの左の一覧で選ぶ）
                foreach (var title in new[] { "夜明けの記録", "架空の音声作品", "架空のまんが 第2巻" })
                    shell.ToggleSelectCommand.Execute(shell.Works.First(w => w.Title.Contains(title, StringComparison.Ordinal)));
            }
            shell.LoadAllThumbnails();
            if (options.Demo)
                shell.StatusText = "デモ: 架空のライブラリを表示しています";
            if (options.Dialog == "backup-progress")
                shell.ShowBackupProgressSample(); // v1.3.0: 完全バックアップの途中の見本（ファイルは写さない）
            if (options.Dialog == "tile-colors")
            {
                // v1.12.0: アイコンの色を選んだ見本（動画を緑、すべてを紫。設定の色のメニューと同じ命令）
                shell.SetTileColorCommand.Execute(shell.MediaRows.First(r => r.Name == "動画").ColorChoices.First(c => c.Name == "緑"));
                shell.SetTileColorCommand.Execute(shell.AllColorChoices.First(c => c.Name == "紫"));
            }
            if (options.Dialog == "activities")
            {
                // v0.54.0: 走査と AI のタグが同時に進んでいる見本（作業ごとに別の欄）
                shell.BeginActivity("「架空のライブラリ」を走査中… 12,345 ファイル");
                shell.BeginActivity("AI でタグを付けています… 3 / 8", shell.CancelAiTaggingCommand).Percent = 37.5;
                // v1.12.0: 右下のパネルの見本（割合・詳しい内容・中止）
                var duplicates = shell.BeginActivity("重複を探しています（手順 2 / 3 先頭と末尾を読む）", shell.CancelDuplicatesCommand);
                duplicates.Percent = 50;
                duplicates.Detail = "2,400 / 4,800 件  ・  300.0 MB / 600.0 MB  ・  残り 約 6 分";
                shell.StatusText = "AI のタグを 16 件付けました・付け済みの 4 件は飛ばしました";
            }
            if (dialogs is not null)
            {
                RenderDialog(shell, dialogs, options);
                return;
            }
            if (options.Hover is { } hover)
            {
                RenderHover(shell, library, hover, options);
                return;
            }
            // ガイド（v0.42.0）: --open に章の番号（1 から）
            if (shell.IsGuidePage && int.TryParse(options.Open, out var chapter))
                shell.OpenGuide(chapter - 1);
            else if (options.Open is { } groupLabel && shell.Items.OfType<GroupCard>().FirstOrDefault(c => c.Label == groupLabel) is { } group)
            {
                shell.OpenItemCommand.Execute(group); // v0.58.0: 「フォルダーにまとめる」のグループに入る
                shell.LoadAllThumbnails();
            }
            else if (options.Open is { } open)
                OpenViewer(shell, open, options.OpenNext, options.Play);
            if (options.OpenFile is { } openFile)
            {
                Wait(shell.OpenFileAsync(Path.Combine(temp, openFile)));
                if (shell.Player is { } loosePlayer)
                    WaitUntil(() => !loosePlayer.IsLoading);
                else if (shell.Viewer is { } looseViewer)
                    Wait(looseViewer.LoadTask);
                WaitUntil(() => shell.ViewerItems.All(r => r.Thumbnail is not null)); // 左の一覧のサムネイル
            }
            if (options.Multi && shell.IsMediaListVisible)
                shell.SeedPicks(3); // ビューアの左の一覧で 3 件を選んだ状態（下の帯が選んだ作品を相手にする）
            if (options.Info)
            {
                shell.ShowWorkInfo = true; // v0.67.0: 情報の欄
                Wait(shell.WhenWorkInfoLoaded());
            }
            if (options.Contents is { } file)
                ShowContents(shell, file);
            else if (options.Play)
                shell.CloseContentsCommand.Execute(null);
            // サムネイルの並びは画面に出たときに読むが、ウィンドウなしでは出たことにならないので先に読む
            if (shell.Contents is { } menu)
                foreach (var gallery in menu.AllNodes.Where(n => n.IsGallery).ToList())
                    Wait(menu.LoadThumbnailsCommand.ExecuteAsync(gallery));
            if (options.Dialog == "tile-color-menu")
            {
                // アイコンの色のメニューの項目だけを描く（ContextMenu は画面画像に写らず、ほかの要素の中にも置けないため。
                // メニューと同じ項目の書式で、動画の行の色を縦に並べる）
                var view = new ShellView { DataContext = shell };
                var colorMenu = (System.Windows.Controls.ContextMenu)view.FindResource("TileColorMenu");
                var items = new System.Windows.Controls.StackPanel { Width = 260, HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
                foreach (var choice in shell.MediaRows.First(r => r.Name == "動画").ColorChoices)
                    items.Children.Add(new System.Windows.Controls.MenuItem { DataContext = choice, Style = colorMenu.ItemContainerStyle });
                var host = new System.Windows.Controls.Border
                {
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1C, 0x1C, 0x1E)),
                    Child = items,
                };
                host.Resources.MergedDictionaries.Add(view.Resources);
                SnapshotRenderer.RenderToPng(host, options.Width, options.Height, options.Scale, options.OutputPath);
                return;
            }
            if (options.Dialog == "loose-menu")
            {
                // ライブラリの外のファイルの右クリック（v1.14.0）の項目だけを描く（tile-color-menu と同じく、メニューから項目を外して縦に並べる）
                var view = new ShellView { DataContext = shell };
                var looseMenu = (System.Windows.Controls.ContextMenu)view.FindResource("LooseWorkMenu");
                looseMenu.DataContext = shell;
                var entries = looseMenu.Items.Cast<object>().ToList();
                looseMenu.Items.Clear();
                var panel = new System.Windows.Controls.StackPanel { Width = 300, HorizontalAlignment = System.Windows.HorizontalAlignment.Left, DataContext = shell };
                foreach (var entry in entries.OfType<System.Windows.Controls.Control>())
                    panel.Children.Add(entry);
                var frame = new System.Windows.Controls.Border
                {
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1C, 0x1C, 0x1E)),
                    Padding = new System.Windows.Thickness(4),
                    Child = panel,
                };
                frame.Resources.MergedDictionaries.Add(view.Resources);
                // 文字の色・書体はメニューの枠（DarkContextMenu）と同じにする
                frame.Background = (System.Windows.Media.Brush)view.FindResource("Surface2Brush");
                System.Windows.Documents.TextElement.SetForeground(frame, (System.Windows.Media.Brush)view.FindResource("TextBrush"));
                System.Windows.Documents.TextElement.SetFontFamily(frame, (System.Windows.Media.FontFamily)view.FindResource("UiFont"));
                System.Windows.Documents.TextElement.SetFontSize(frame, 13);
                SnapshotRenderer.RenderToPng(frame, options.Width, options.Height, options.Scale, options.OutputPath);
                return;
            }
            SnapshotRenderer.RenderToPng(new ShellView { DataContext = shell }, options.Width, options.Height, options.Scale, options.OutputPath);
            // 映像の部分は画面画像に写らない（mpv が別のウィンドウに描く）ので、mpv が書き出したコマを隣に保存する（§7.3）
            if (shell.Player is { IsVideo: true } video)
                video.SaveFrame(Path.ChangeExtension(options.OutputPath, ".frame.png"));
            shell.StopPlaybackForExit();
        }
        finally
        {
            if (Directory.Exists(temp))
                Directory.Delete(temp, recursive: true);
        }
    }

    /// <summary>小さいビューア（v0.29.0）だけを描く。動画は mpv が書き出したコマを *.frame.png に保存する。</summary>
    private static void RenderHover(ShellViewModel shell, LibraryService library, string hover, SnapshotOptions options)
    {
        var work = library.ListWorks().FirstOrDefault(w => w.Title.Contains(hover, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("--hover の作品がありません: " + hover);
        Wait(shell.ShowHoverPreviewAsync(work));
        var preview = shell.HoverPreview ?? throw new InvalidOperationException("小さいビューアを出せませんでした（--page は新着の整理・要確認・整理・一括命名）");
        if (preview.Viewer is { } viewer)
        {
            for (var i = 0; i < options.OpenNext; i++)
                viewer.Next();
            Wait(viewer.LoadTask);
        }
        SnapshotRenderer.RenderToPng(new Views.HoverPreviewView { DataContext = preview }, options.Width, options.Height, options.Scale, options.OutputPath);
        shell.HideHoverPreview();
    }

    /// <summary>
    /// タイトルに open を含む作品をアプリ内で開く。ビューアはページを読み終えるまで待つ（next ページ送る）。
    /// プレイヤーは読み込みを待ち、next 秒の位置で一時停止する。音声はメニューが出るだけなので、play なら「続きから再生」を押す。
    /// </summary>
    private static void OpenViewer(ShellViewModel shell, string open, int next, bool play)
    {
        var row = shell.Works.FirstOrDefault(w => w.Title.Contains(open, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("--open の作品が一覧にありません: " + open);
        Wait(shell.OpenCommand.ExecuteAsync(row));
        if (shell.Contents is { } menu && shell.Player is null)
        {
            if (!play)
                return; // メニューだけの画面
            menu.ResumeCommand.Execute(null);
            WaitUntil(() => shell.Player is not null);
        }
        if (shell.Player is { } player)
        {
            WaitUntil(() => !player.IsLoading);
            if (player.IsPaused)
                player.TogglePause(); // 並べて表示の動画は止めた状態で開く（v0.27.0）
            if (next > 0)
                player.Seek(next);
            // 少し再生してから止める（シークした直後に止めると、字幕の文字とコマが更新されない）
            WaitUntil(() => player.Position >= next + 0.2);
            player.TogglePause();
            WaitUntil(() => player.IsPaused);
            return;
        }
        var viewer = shell.Viewer ?? throw new InvalidOperationException("ビューアで開けませんでした: " + shell.StatusText);
        for (var i = 0; i < next; i++)
            viewer.Next();
        Wait(viewer.LoadTask);
        Wait(viewer.OutlineTask);
    }

    /// <summary>開いた（再生中の）作品の中身の画面を出し、名前に file を含むファイルを選んでプレビューする。</summary>
    private static void ShowContents(ShellViewModel shell, string file)
    {
        if (!shell.IsContentsOpen)
        {
            var row = shell.PlayingWork ?? throw new InvalidOperationException("--contents には --open で音声の作品を開く必要があります");
            Wait(shell.ShowContentsCommand.ExecuteAsync(row));
        }
        var contents = shell.Contents ?? throw new InvalidOperationException("中身を表示できませんでした: " + shell.StatusText);
        if (file.Length > 0 && contents.AllNodes.FirstOrDefault(n => !n.IsFolder && n.Name.Contains(file, StringComparison.Ordinal)) is { } node)
        {
            // 画面書き出しでは木をスクロールできないので、選ぶファイルのフォルダーだけを開いておく
            foreach (var folder in contents.AllNodes.Where(n => n.IsFolder))
                folder.IsExpanded = false;
            for (var parent = node.Parent; parent is not null; parent = parent.Parent)
                parent.IsExpanded = true;
            node.IsSelected = true;
            Wait(contents.SelectAsync(node));
        }
    }

    /// <summary>条件が満たされるまで（最大 20 秒）、このスレッドのメッセージを回して待つ。</summary>
    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("再生の準備が終わりませんでした");
            Wait(Task.Delay(30));
        }
    }

    /// <summary>画面書き出し用: ウィンドウも音も出さないプレイヤー。</summary>
    private sealed class HeadlessPlayers : IMediaPlayerFactory
    {
        public IMediaPlayer Create(PlayerOptions options) => MpvPlayer.Create(options with { VideoWindow = 0, AudioOutput = false });
    }

    /// <summary>ルートのパス（一時フォルダー。ユーザー名を含む）を架空のパスにする（v0.57.0）。</summary>
    private static void MaskRootPaths(ShellViewModel shell)
    {
        for (var i = 0; i < shell.Roots.Count; i++)
            shell.Roots[i] = shell.Roots[i] with { Path = @"E:\" + shell.Roots[i].Name };
    }

    /// <summary>バックアップ元・先は一時フォルダーなので、画面画像に利用者のフォルダー名を写さないよう、架空のドライブの表記に差し替える。</summary>
    private static void MaskMirrorPaths(ShellViewModel shell)
    {
        for (var i = 0; i < shell.Mirrors.Count; i++)
        {
            var row = shell.Mirrors[i];
            shell.Mirrors[i] = new MirrorRow(row.Pair, @"E:\" + Path.GetFileName(row.SourceText), @"D:\" + Path.GetFileName(row.TargetText), row.StateText, row.LastRun,
                row.Verification, row.Problems);
        }
    }

    /// <summary>裏の処理が終わるまで、このスレッドのメッセージを回して待つ。</summary>
    private static void Wait(Task task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    /// <summary>すぐ終わる（画面を開くだけの）コマンドを、ほかの確認画面と同じく Task として扱う。</summary>
    private static Task Run(System.Windows.Input.ICommand command, object? parameter = null)
    {
        command.Execute(parameter);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 受信箱の練習の 4 段を順に行う（v0.43.0。v0.45.0 から章ごとの練習）: 受信箱を開く → 新作を作者のフォルダーへ →
    /// 要らないファイルをごみ箱へ → 名前を規則どおりに。
    /// </summary>
    public static void PracticeAllSteps(GuidePracticeViewModel p)
    {
        PracticeRow Row(string name) => p.Items.First(i => i.Name == name);
        p.OpenCommand.Execute(Row(GuidePractice.InboxName));
        var author = p.AllFolders.First(f => f.Node.Path == GuidePractice.AuthorFolder);
        p.MoveTo(Row(GuidePractice.NewManga), author);
        p.SelectedItem = Row(GuidePractice.Junk);
        p.DeleteCommand.Execute(null);
        p.OpenCommand.Execute(author);
        p.SelectedItem = Row(GuidePractice.NewManga);
        p.StartRenameCommand.Execute(null);
        p.RenameText = GuidePractice.NewMangaRenamed;
        p.CommitRenameCommand.Execute(null);
    }

    /// <summary>入れる先の練習の 4 段を順に行う（v1.0.1）: ▾ で移す → 最近使った先で移す → 探して移す → 同じ名前で止まる → ごみ箱へ。</summary>
    public static void DestinationPracticeAllSteps(DestinationPracticeViewModel p)
    {
        p.MoveCommand.Execute(p.Presets[0]);
        p.MoveRecentCommand.Execute(p.Recents[0]);
        p.Query = "架空作者";
        p.MoveToFirstResultCommand.Execute(null);
        p.MoveCommand.Execute(p.Presets[0]);
        p.DeleteCommand.Execute(null);
    }

    /// <summary>開く練習の 5 段を順に行う（v0.49.0）: 動画を進める → 閉じて続きから → 音声の 2 曲目 → マンガの 5 ページ目にしおり → 起動の確認。</summary>
    public static void OpenPracticeAllSteps(OpenPracticeViewModel p)
    {
        p.OpenCommand.Execute(p.Works[0]);
        p.SeekForwardCommand.Execute(null);
        p.CloseCommand.Execute(null);
        p.OpenCommand.Execute(p.Works[0]);
        p.OpenCommand.Execute(p.Works[1]);
        p.PlayTrackCommand.Execute(p.Tracks[1]);
        p.OpenCommand.Execute(p.Works[2]);
        for (var i = 0; i < 4; i++)
            p.NextPageCommand.Execute(null);
        p.ToggleBookmarkCommand.Execute(null);
        p.OpenCommand.Execute(p.Works[3]);
        p.LaunchCommand.Execute(null);
    }

    private static Task ShowSampleAiPrompt(SnapshotDialogs dialogs)
    {
        dialogs.ShowAiPrompt("「架空の生成画像 001」の生成の情報", new MediaShelf.Reading.AiPromptInfo("Stable Diffusion WebUI",
            "架空の少女, 青い空, 草原, 風, 夕方の光, masterpiece, best quality",
            "lowres, 架空の悪い例, blurry",
            "Steps: 28, Sampler: DPM++ 2M Karras, CFG scale: 7, Seed: 1234567890, Size: 832x1216, Model: 架空のモデル"), _ => true);
        return Task.CompletedTask;
    }

    /// <summary>架空ライブラリの作品（付属の字幕があるもの）を右クリックから操作したときの確認画面を描く。</summary>
    private static void RenderDialog(ShellViewModel shell, SnapshotDialogs dialogs, SnapshotOptions options)
    {
        var row = shell.Works.FirstOrDefault(w => w.Work.SourcePath.EndsWith("夜明けの記録.mp4", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("--dialog には --demo が必要です");
        var tag = shell.TagItems.FirstOrDefault(t => t.Name == "お気に入りの声");
        var task = options.Dialog switch
        {
            "delete" => shell.DeleteCommand.ExecuteAsync(row),
            "tags" => shell.EditTagsCommand.ExecuteAsync(row),
            "tag-merge" => shell.MergeTagCommand.ExecuteAsync(tag),
            "tag-rename-error" => shell.RenameTagCommand.ExecuteAsync(tag),
            "game-exe" => shell.EditGameSettingsCommand.ExecuteAsync(shell.Works.First(w => w.Title.Contains("架空のRPG", StringComparison.Ordinal))),
            "zip-extract" => shell.ExtractZipGameCommand.ExecuteAsync(shell.Works.First(w => w.Title.Contains("架空の体験版", StringComparison.Ordinal))),
            "practice" or "practice-done" => Run(shell.OpenPracticeCommand, "新着の整理"),
            "practice-structure" => Run(shell.OpenPracticeCommand, "構成"),
            "practice-keep" => Run(shell.OpenPracticeCommand, "保管"),
            "media" or "media-folders" or "media-grouping" => Run(shell.EditMediaCommand, shell.MediaRows.FirstOrDefault(r => r.Name == "CG") ?? shell.MediaRows[1]), // v0.55.0: 自分のメディア（対象フォルダー・拡張子・まとめ方）
            "media-builtin" => Run(shell.EditMediaCommand, shell.MediaRows.First(r => r.Name == "画像")), // v0.55.1: 基本メディア（開き方は変えられない・まとめ方なし）
            "media-video" => Run(shell.EditMediaCommand, shell.MediaRows.First(r => r.Name == "動画")), // v0.61.0（v0.69.0 で名前の形はなくした）
            // v0.56.0: AI 生成画像の生成の情報（架空のプロンプト。本物の画像は読まない）
            "ai-prompt" => ShowSampleAiPrompt(dialogs),
            "plan-practice" or "plan-practice-stopped" or "plan-practice-done" => Run(shell.OpenPracticeCommand, "入れる先"),
            "open-practice" or "open-practice-video" or "open-practice-audio" or "open-practice-manga" or "open-practice-game" or "open-practice-done" => Run(shell.OpenPracticeCommand, "開く"),
            "grouping-practice" or "grouping-practice-top" or "grouping-practice-menu" or "grouping-practice-cards" => Run(shell.OpenPracticeCommand, "まとめ方"),
            "mirror" => shell.BackupEverythingCommand.ExecuteAsync(null), // v1.2.0: 完全バックアップの確認（--page バックアップ で組を作る）
            _ => shell.RenameCommand.ExecuteAsync(row),
        };
        // 削除は計画を裏で作ってから確認画面を出すので、終わるまでこのスレッドのメッセージを回す
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();

        var dialog = dialogs.Captured ?? throw new InvalidOperationException("確認画面が開かれませんでした: " + shell.StatusText);
        // v0.64.0: メディアの編集画面のタブ
        if (dialog is Views.MediaDialog media)
        {
            switch (options.Dialog)
            {
                case "media-folders": media.SelectTab("フォルダー"); break;
                case "media-grouping": media.SelectTab("作品のまとめ方"); break;
                case "media-video": media.SelectTab("フォルダー"); break;
            }
        }
        var element = SnapshotDialogs.Render(dialog, out var width, out var height);
        SnapshotRenderer.RenderToPng(element, width, height, options.Scale, options.OutputPath);
    }
}