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
        using var clock = DemoArrivals.RestoreClock();
        // 裏の処理の続きが、画面のスレッドに戻るように（アプリとして動くときは、もう入っている）
        if (SynchronizationContext.Current is null)
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        // 2026-11-22: DB の版を上げている間の窓（ライブラリは要らない）
        if (options.Dialog is "db-upgrade" or "db-upgrade-stop" or "db-upgrade-error")
        {
            var sample = Views.DatabaseUpgradeWindow.Sample(confirming: options.Dialog == "db-upgrade-stop", failed: options.Dialog == "db-upgrade-error");
            var upgrade = SnapshotDialogs.Render(sample, out var upgradeWidth, out var upgradeHeight);
            SnapshotRenderer.RenderToPng(upgrade, upgradeWidth, upgradeHeight, options.Scale, options.OutputPath);
            return;
        }
        // 2026-12-30: 整理でよく消す作者の一覧（ライブラリは要らない）
        if (options.Dialog == "stopped-authors")
        {
            var authors = SnapshotDialogs.Render(Collect.StoppedAuthorsDialog.Sample(), out var authorsWidth, out var authorsHeight);
            SnapshotRenderer.RenderToPng(authors, authorsWidth, authorsHeight, options.Scale, options.OutputPath);
            return;
        }
        // 2026-12-15: データの掃除の途中の窓（ライブラリは要らない）
        if (options.Dialog == "data-cleanup-progress")
        {
            var progress = SnapshotDialogs.Render(ShellViewModel.CleanupWindowSample(), out var progressWidth, out var progressHeight);
            SnapshotRenderer.RenderToPng(progress, progressWidth, progressHeight, options.Scale, options.OutputPath);
            return;
        }
        var temp = Path.Combine(Path.GetTempPath(), "MediaShelf.Snapshot", Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(temp, "data");
            var library = AppComposition.CreateLibrary(data);
            if (options.Demo)
            {
                var root = DemoLibrary.Create(temp);
                if (options.Dialog is "edit-gif" or "edit-gif-changed")
                    DemoLibrary.AddGif(root);
                if (options.Dialog?.StartsWith("edit-video", StringComparison.Ordinal) == true)
                    DemoLibrary.AddVideo(root, tall: options.Dialog == "edit-video-tall");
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
                if (options.Page is "新着の整理" or "バックアップ" or "お手入れ")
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
                        if (options.Dialog is "inbox-page-info" or "new-folder") // 保存したページの作者とタグ・タグと同じ名前のフォルダー（架空）
                        {
                            Directory.CreateDirectory(Path.Combine(root, "20_anime", "作者^架空の動画作者"));
                            Directory.CreateDirectory(Path.Combine(root, "20_anime", "シリーズ", "架空の作品"));
                        }
                        if (options.Dialog == "inbox-pixiv") // 2026-12-20: pixiv の何枚かの作品と、「登録して入れる」
                        {
                            DemoLibrary.AddPixivPost(root);
                            var image = library.GetMediaDefinitions().Single(m => m.Id == BuiltinMedia.Image);
                            library.SaveMediaDefinition(image.Id, image.Name, image.Icon, image.OpenAs, image.Extensions, [new MediaFolder(added.Root.Id, "60_picture")], null);
                            library.UpdateMediaDefinition(image.Id, image.Name, image.Icon, hidden: false);
                            library.ScanRoot(library.GetRoots().Single());
                        }
                        Directory.CreateDirectory(Path.Combine(root, @"20_anime\架空の監督\秋の架空作品"));
                        Directory.CreateDirectory(Path.Combine(root, @"30_manga\架空作者 (架空サークル)\秋の短編集"));
                    }
                    if (options.Page is "バックアップ")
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
                if (options.Page == "新着の整理" && options.Dialog is "inbox-page-info" or "new-folder")
                {
                    library.ApplyPageInfo(library.ListWorks().Where(w => w.SourcePath.StartsWith("10_video", StringComparison.Ordinal)).Select(w => (added.Root.Id, w.SourcePath,
                        new MediaShelf.Collecting.PageInfo(["架空の動画作者", "架空の作者B"], ["架空の作品", "sample character", "long hair", "smile"]))), ShellViewModel.PageTagName);
                }
                // 表記の違う「SF」を「ジャンル:SF」に統合した見本（別名が残る）
                library.MergeTag(library.GetTagInfos().Single(t => t.Name == "SF"), "ジャンル:SF");

                // 2026-11-30: スマホから見るのページは、本物のサーバーに問い合わせず見本を描く
                Remote.RemotePage.UseSampleForSnapshot = options.Page == ShellViewModel.RemoteLabel;
                // 「ライブラリから解除」の見本（§5.13。P3-3）: 壊れた ZIP を一覧から外す（ファイルは残す）
                if (options.Page == "設定")
                    library.ExcludeWorks(library.ListWorks().Where(w => w.SourcePath.EndsWith("壊れた.zip", StringComparison.Ordinal)).ToList());
                // 完全バックアップの見本（ライブラリの外の架空のフォルダー → 架空のバックアップ先）。v1.3.0: 進み具合の見本では作らない（場所に利用者名が入る）
                if (options.Page is "バックアップ" or "お手入れ" && options.Dialog != "backup-progress")
                {
                    var mirrorSource = Directory.CreateDirectory(Path.Combine(temp, "mirror", "架空のゲームのセーブ")).FullName;
                    var mirrorTarget = Directory.CreateDirectory(Path.Combine(temp, "mirror-backup", "セーブの写し")).FullName;
                    File.WriteAllText(Path.Combine(mirrorSource, "slot1.sav"), "架空のセーブ 1");
                    File.WriteAllText(Path.Combine(mirrorSource, "slot2.sav"), "架空のセーブ 2（新しい）");
                    File.WriteAllText(Path.Combine(mirrorTarget, "slot2.sav"), "古い");
                    File.WriteAllText(Path.Combine(mirrorTarget, "消したセーブ.sav"), "バックアップ元にはもうない");
                    // 名前を変えたフォルダーの見本（2026-11-19）: バックアップ先でも名前を変える
                    var renamedSource = Path.Combine(Directory.CreateDirectory(Path.Combine(mirrorSource, "二周目のセーブ")).FullName, "slot.sav");
                    var renamedTarget = Path.Combine(Directory.CreateDirectory(Path.Combine(mirrorTarget, "周回のセーブ")).FullName, "slot.sav");
                    File.WriteAllText(renamedSource, "架空の二周目");
                    File.WriteAllText(renamedTarget, "架空の二周目");
                    File.SetLastWriteTimeUtc(renamedTarget, File.GetLastWriteTimeUtc(renamedSource));
                    // 中身の照合の見本: 大きさも更新日時も同じなのに中身が違う（壊れた）ファイル
                    var intact = Path.Combine(mirrorSource, "slot3.sav");
                    var damaged = Path.Combine(mirrorTarget, "slot3.sav");
                    File.WriteAllText(intact, "架空のセーブ 3");
                    File.WriteAllText(damaged, "架空のセーブ X");
                    File.SetLastWriteTimeUtc(damaged, File.GetLastWriteTimeUtc(intact));
                    if (library.AddMirrorPair(mirrorSource, mirrorTarget) is { } mirrorError)
                        throw new InvalidOperationException(mirrorError);
                    library.RunMirrorVerify(library.PlanMirrorVerify(library.GetMirrorPairs().Single()));
                    // 2026-11-20 段階⑤: 除外の型（書きかけの一時ファイルは写さず、バックアップ先のキャッシュは残す）
                    File.WriteAllText(Path.Combine(mirrorSource, "書きかけ.tmp"), "架空の書きかけ");
                    File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(mirrorTarget, "Cache")).FullName, "縮小画像.bin"), "架空のキャッシュ");
                    library.SetMirrorExcludes(library.GetMirrorPairs().Single().Id, [@"**\Cache\**", "*.tmp"]);
                    // 組をまたいで移す見本: バックアップ先が同じドライブの 2 つ目の組。1 つ目のバックアップ元から 2 つ目のバックアップ元へ移したセーブは、
                    // 1 つ目のバックアップ先から 2 つ目のバックアップ先へ移す（コピーしない）
                    var otherSource = Directory.CreateDirectory(Path.Combine(temp, "mirror", "架空の別のゲームのセーブ")).FullName;
                    var otherTarget = Directory.CreateDirectory(Path.Combine(temp, "mirror-backup", "別のセーブの写し")).FullName;
                    var movedSource = Path.Combine(otherSource, "引き継ぎ.sav");
                    var movedTarget = Path.Combine(mirrorTarget, "引き継ぎ.sav");
                    File.WriteAllText(movedSource, "架空の引き継ぎのセーブ");
                    File.WriteAllText(movedTarget, "架空の引き継ぎのセーブ");
                    File.SetLastWriteTimeUtc(movedTarget, File.GetLastWriteTimeUtc(movedSource));
                    if (library.AddMirrorPair(otherSource, otherTarget) is { } otherError)
                        throw new InvalidOperationException(otherError);
                    // 置き場所の見本: 1 つ目の元に、持ち出すコピーを足す（42 日前のまま）
                    var away = Directory.CreateDirectory(Path.Combine(temp, "mirror-away", "持ち出す写し")).FullName;
                    if (library.AddMirrorPair(mirrorSource, away) is { } awayError)
                        throw new InvalidOperationException(awayError);
                    var placed = library.GetMirrorPairs();
                    library.SetMirrorPlace(placed[^1].Id, MirrorPair.Away);
                    library.RecordMirrorRun(placed[0].Id, BackupRun.Done, DateTime.UtcNow.AddDays(-3));
                    library.RecordMirrorRun(placed[^1].Id, BackupRun.Done, DateTime.UtcNow.AddDays(-42));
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
                    // 2026-11-20 重複画面の段階②: 写真は撮った日に作られたことにする（写しは今日作られるので、自動で選ぶと「日時（作成）」で元を残す）
                    var shot = new DateTime(2024, 1, 1, 3, 0, 0, DateTimeKind.Utc);
                    File.SetCreationTimeUtc(Path.Combine(root, @"60_picture\@camera\20240101_120000_1.jpg"), shot);
                    File.SetCreationTimeUtc(Path.Combine(root, @"60_picture\@camera\20240101_120005_2.jpg"), shot);
                    CopyDemo(@"60_picture\@camera\20240101_120000_1.jpg", @"60_picture\スマホの写し\20240101_120000_1.jpg");
                    CopyDemo(@"60_picture\@camera\20240101_120005_2.jpg", @"60_picture\スマホの写し\20240101_120005_2.jpg");
                    CopyDemo(@"60_picture\架空のCG集\001.png", @"60_picture\スマホの写し\CG_001.png");
                    CopyDemo(@"60_picture\架空のCG集\001.png", @"50_game\おまけ\001.png");
                    // 作成日時まで元と同じ写し（自動で選んでも「同じ日時」で決まらない組の見本）
                    CopyDemo(@"60_picture\@camera\20240101_120005_2.jpg", @"60_picture\旅行\20240101_120005_2.jpg");
                    File.SetCreationTimeUtc(Path.Combine(root, @"60_picture\旅行\20240101_120005_2.jpg"), shot);
                    library.ScanRoot(library.GetRoots().Single());
                }
                // 2026-11-24: タグ別のランダムのタグと多すぎるタグの見本。全部の作品に「架空のよくあるタグ」、20 件に「架空の人気タグ」を付ける
                if (options.Dialog == "tags-random")
                {
                    var all = library.ListWorks();
                    foreach (var (work, i) in all.Select((w, i) => (w, i)))
                        library.SetWorkTags(work, [.. work.Tags, "架空のよくあるタグ", .. i < ShellViewModel.RandomTagMinimum ? new[] { "架空の人気タグ" } : []]);
                }
                // 音楽フォルダーの見本（v0.25.0）: 音楽のフォルダーを開いて描くときだけ、架空のアルバムを足して音楽フォルダーにする
                if (options.Dialog?.StartsWith("audio-albums", StringComparison.Ordinal) == true)
                {
                    DemoLibrary.AddAudioAlbums(root);
                    library.ScanRoot(library.GetRoots().First(r => r.Root.Id == added.Root.Id));
                }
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
                if (options.GroupBy == GroupBy.Product)
                {
                    DemoLibrary.AddProducts(root);
                    library.ScanRoot(library.GetRoots().Single());
                    library.SetTagsForWorks([.. library.ListWorks().Where(w => w.Title.Contains("KAKU", StringComparison.Ordinal) || w.SourcePath.Contains("KAKU", StringComparison.Ordinal)).Take(1)], [ProductGroups.MakerTag + "架空メーカー"], []);
                }
                // 作者の見本（v1.15.0）: マンガ・アニメ・ファンサイトのフォルダーに同じ「作者^名前」のフォルダーを足す
                if (options.Page is { } authorPage && (authorPage == ShellViewModel.AuthorsLabel || authorPage.StartsWith("作者^", StringComparison.Ordinal)))
                {
                    DemoLibrary.AddAuthorFolders(root);
                    if (SnapshotOptions.ArtistTabs.Contains(options.SettingsTab))
                    {
                        DemoCreators.AddFolders(root);
                        DemoCreators.NameMedia(library, added.Root.Id);
                    }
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
                if (options.Page is "設定" or "CG" || options.Dialog is "media" or "media-builtin" or "media-folders" or "media-grouping" or "media-list" or "media-files")
                {
                    var grouping = new FolderGrouping(GroupingRules.Folder, 1);
                    // 2026-11-14: 除外するフォルダーの見本（@camera は走査しない）
                    library.AddMediaDefinition("CG", "🎨", MediaKind.Image, ["jpg", "png", "zip"], [new MediaFolder(added.Root.Id, "60_picture")], grouping,
                        excludedFolders: [new MediaFolder(added.Root.Id, @"60_picture\@camera")]);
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
                // 2026-12-01（ADR 0015）: ドキュメントの「巻を 1 つの zip にまとめる」を選んだ見本
                if (options.Dialog == "media-document")
                    library.SetMediaMergeVolumes(library.GetMediaDefinitions().First(m => m.OpenAs == MediaKind.Manga).Id, true);
                // 名前の履歴の見本（v0.25.0）: 「夜明けの記録」の名前を一度変える
                if (options.History)
                {
                    var dawn = library.ListWorks().First(w => w.SourcePath.EndsWith("夜明けの記録.mp4", StringComparison.Ordinal));
                    if (library.ApplyName(dawn, library.GetRoots(), "星見サークル - 夜明けの記録") is { } historyError)
                        throw new InvalidOperationException(historyError);
                }
                library.SetFavorite(library.ListWorks().Where(w => w.Title.Contains("夜明けの記録") || w.Title.Contains("架空の音声作品") || w.Title.Contains("旅行記")).ToList(), true);
                // ★評価・色ラベルの見本（2026-11-22）
                library.SetRating(library.ListWorks().Where(w => w.Title.Contains("夜明けの記録")).ToList(), 5);
                library.SetRating(library.ListWorks().Where(w => w.Title.Contains("旅行記")).ToList(), 3);
                library.SetRating(library.ListWorks().Where(w => w.Title.Contains("架空のまんが") || w.Title.Contains("架空の音声作品")).ToList(), 4); // 2026-12-16: ビューアの★
                library.SetColorLabel(library.ListWorks().Where(w => w.Title.Contains("夜明けの記録")).ToList(), ColorLabel.Red);
                library.SetColorLabel(library.ListWorks().Where(w => w.Title.Contains("架空の音声作品")).ToList(), ColorLabel.Blue);
                var tagPage = options.Page is { } p && (p == ShellViewModel.TagsLabel || p.StartsWith(ShellViewModel.TagViewPrefix, StringComparison.Ordinal));
                // AI のタグの見本（v0.51.0）: 画像・写真に、AI が読み取った形のタグ（本物のモデルは動かさない。表にない 1 つは英語のまま）
                // v0.68.0: 「AI:」は付けない。信頼率つき。--info でも付ける（情報の欄のメーター）
                if (tagPage || options.Page == "画像" || options.Tag is not null || options.Info)
                {
                    var names = AiTagging.AiTagNames.Create(null);
                    (string Name, double Score)[] sample = [("no_humans", 0.97), ("outdoors", 0.88), ("sky", 0.74), ("scenery", 0.66), ("red_theme", 0.92)];
                    library.ApplyAiTags(library.ListWorks().Where(ShellViewModel.IsAiTagTarget)
                        .Select((w, i) => (w.Id, Tags: (IReadOnlyList<(string, double)>)[.. sample.Skip(i % 2).Take(4).Select(s => (names.TagFor(s.Name), s.Score))]))
                        .ToDictionary(p => p.Id, p => p.Tags));
                }
                // AI の年齢区分の見本（2026-11-21）: 60_picture の既定を R18 にし、画像に AI が決めた区分を付ける（1 件は手で R15 に決めてある）
                if (options.Dialog == "ai-age")
                {
                    library.SetFolderSetting(new FolderSetting(added.Root.Id, "60_picture", null, AgeRating.R18));
                    var rated = library.ListWorks().Where(w => ShellViewModel.IsAiTagTarget(w) && w.Kind != MediaKind.Manga).ToList();
                    AgeRating[] decided = [AgeRating.General, AgeRating.R18, AgeRating.R15, AgeRating.General];
                    library.ApplyAiTags(rated.ToDictionary(w => w.Id, _ => (IReadOnlyList<(string, double)>)[]),
                        rated.Select((w, i) => (w.Id, Rating: decided[i % decided.Length])).ToDictionary(p => p.Id, p => p.Rating));
                    if (rated.Skip(3).FirstOrDefault() is { } manual)
                        library.SetWorkAgeRating(manual, AgeRating.R15);
                }
                // ライブラリの外のファイルの AI の見本（2026-11-22）: 架空のCG集（既定は R18）に、まだ走査していない画像を 2 枚足して AI で読んだ結果（R18・一般）を残し、
                // 作品の画像にも AI の区分を付ける（フォルダー画面のファイルの行に、作品の区分と、ライブラリの外のファイルの区分が並ぶ）
                if (options.Dialog == "loose-ai")
                {
                    var folder = Path.Combine(root, @"60_picture\架空のCG集");
                    var results = new List<(string, long, DateTime, AgeRating, IReadOnlyList<(string, double)>)>();
                    foreach (var (name, rating) in new[] { ("004 まだ走査していない.png", AgeRating.R18), ("005 まだ走査していない.png", AgeRating.General) })
                    {
                        var copy = Path.Combine(folder, name);
                        File.Copy(Path.Combine(folder, "001.png"), copy);
                        var info = new FileInfo(copy);
                        results.Add((copy, info.Length, info.LastWriteTimeUtc, rating, [("長い髪", 0.9)]));
                    }
                    library.SaveFileAiResults(results);
                    var pictures = library.ListWorks().Where(w => w.SourcePath.StartsWith(@"60_picture\架空のCG集\", StringComparison.Ordinal)).ToList();
                    AgeRating[] decided = [AgeRating.General, AgeRating.R15, AgeRating.R18];
                    library.ApplyAiTags(pictures.ToDictionary(w => w.Id, _ => (IReadOnlyList<(string, double)>)[]),
                        pictures.Select((w, i) => (w.Id, Rating: decided[i % decided.Length])).ToDictionary(p => p.Id, p => p.Rating));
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
                if (options.Page == ShellViewModel.CollectionsLabel)
                    DemoCollections.Prepare(library, data);
                // おすすめの見本（2026-12-20）: 途中の作品・お気に入り・同じタグ
                if (options.Page == ShellViewModel.RecommendLabel)
                {
                    var all = library.ListWorks();
                    foreach (var (title, resumePage, position) in new[] { ("夜明けの記録", (int?)0, (long?)754_000), ("架空のまんが 第1巻", 1, null), ("架空の音声作品", 1, 95_000), ("架空の画集", 2, null) })
                    {
                        if (all.FirstOrDefault(w => w.Title.Contains(title, StringComparison.Ordinal)) is { } work)
                            library.SaveProgress(work, resumePage, position);
                    }
                    library.SetFavorite([.. all.Where(w => w.Kind is MediaKind.Image or MediaKind.Manga or MediaKind.Video)], true);
                    library.SetTagsForWorks([.. all.Where(w => w.Kind != MediaKind.Image)], ["星空"], []);
                    using var connection = AppComposition.CreateDatabase(data).Open();
                    using var older = connection.CreateCommand();
                    older.CommandText = "UPDATE works SET created_at = '2026-01-01T00:00:00.0000000Z';"; // 「久しぶりに」は 90 日以上前のもの
                    older.ExecuteNonQuery();
                }
                // 記録の見本（2026-12-20）: この 1 年の、見た・読んだ・遊んだ記録
                if (options.Page == ShellViewModel.StatsLabel)
                {
                    var random = new Random(7);
                    var all = library.ListWorks();
                    for (var day = 0; day < 365; day++)
                        for (var i = random.Next(0, day % 7 is 0 or 6 ? 6 : 3); i > 0; i--)
                        {
                            var work = all[(int)(all.Count * Math.Pow(random.NextDouble(), 2.2))];
                            var at = DateTime.Now.Date.AddDays(-day).AddHours(day == 0 ? 0 : (18 + (int)(random.NextDouble() * random.NextDouble() * 16)) % 24).ToUniversalTime();
                            var kind = work.Kind switch { MediaKind.Manga => ViewKind.Read, MediaKind.Audio => ViewKind.Listen, MediaKind.Game => ViewKind.Play, _ => ViewKind.Watch };
                            library.AddViewEvent(new(work.Id, at, random.Next(300, 5400), kind, Finished: kind == ViewKind.Read && i % 2 == 0));
                        }
                }
                // 遊んだ時間の見本（v0.37.0）
                if (library.ListWorks().FirstOrDefault(w => w.Title.Contains("架空のゲーム", StringComparison.Ordinal)) is { } game)
                    library.AddPlayTime(game, TimeSpan.FromMinutes(192));
                // 2026-11-22: フォルダー画面の左のツリーの「登録したフォルダー」の見本（--dialog registered-folders）。ルートは R18 にしただけの上のフォルダーで、
                // 基本メディアの対象はその中のフォルダー。新着の整理にしたフォルダーも並び、R18 にしただけの別のフォルダー（裏の登録）は出ない
                if (options.Dialog == "registered-folders")
                {
                    foreach (var (id, folder) in new[] { (BuiltinMedia.Video, "10_video"), (BuiltinMedia.Document, "30_manga"), (BuiltinMedia.Audio, "40_voice"),
                                 (BuiltinMedia.Game, "50_game"), (BuiltinMedia.Image, "60_picture") })
                    {
                        var media = library.GetMediaDefinitions().Single(m => m.Id == id);
                        library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, [new MediaFolder(added.Root.Id, folder)], null);
                        library.UpdateMediaDefinition(media.Id, media.Name, media.Icon, hidden: false); // 新しい DB ではゲーム・画像は隠してある
                    }
                    library.SetFolderSetting(new FolderSetting(added.Root.Id, "", null, AgeRating.R18));
                    library.SetFolderSetting(new FolderSetting(added.Root.Id, "70_youtube", FolderHandling.Inbox, null));
                    var r18Only = Path.Combine(temp, "架空のR18フォルダー");
                    Directory.CreateDirectory(r18Only);
                    if (library.RegisterFolder(r18Only, addToBuiltinMedia: false).Root is { } extra)
                        library.SetFolderSetting(new FolderSetting(extra.Id, "", null, AgeRating.R18));
                    foreach (var status in library.GetRoots())
                        library.ScanRoot(status);
                }
            }

            using var shellThumbnails = new WindowsShellThumbnailProvider();
            var dialogs = options.Dialog switch
            {
                "rename" => new SnapshotDialogs("星見サークル; 夜明けの記録 完全版"),
                "rename-error" => new SnapshotDialogs("ABC-123 架空の品番作品 (1)"), // 同じフォルダーにある名前（上書きしない）
                "new-folder" => new SnapshotDialogs("架空の新作"), // 2026-12-30: 入れる先の「新しいフォルダーを作って入れる…」
                "bulk-rename" => new SnapshotDialogs("架空の動画 ###"), // 2026-11-22: 名前をまとめて変更（連番）
                "delete" or "albums" or "tags" or "game-exe" or "zip-extract" or "media" or "media-add" or "gather" or "missing-folders" or "properties" or "recycle-bin" or "recycle-bin-purge" or "shop-news" or "shop-find" or "media-builtin" or "media-folders" or "media-grouping" or "media-list" or "media-files" or "media-video" or "media-document" or "ai-prompt" or "booth-pick" or "site-genres" or "site-tags" or "comike-map" or "comike-venue" or "owned" or "owned-list" or "creator" or "creator-taken" or "event" or "shoot" => new SnapshotDialogs(null),
                "backup-sync" or "mirror" or "mirror-end" or "mirror-excludes" or "data-cleanup-confirm" => new SnapshotDialogs(null),
                "duplicates-compare" => new SnapshotDialogs(null),
                "collection-pick" or "collection-rule" or "collection-lock" or "collection-pin" => new SnapshotDialogs(null),
                "duplicates-recycle" => new SnapshotDialogs(null), // 2026-11-20 重複画面の段階①: ごみ箱へ移す確認（フォルダーごとの件数と作品への影響）
                "mirror-excludes-error" => new SnapshotDialogs(@"D:\写し\*.tmp"), // ドライブ名から書いた型（相対パスで書くよう案内する）
                "tag-merge" => new SnapshotDialogs("ジャンル:"),
                "tag-rename-error" => new SnapshotDialogs("原作:東方"), // ほかのタグと同じ名前（統合を案内する）
                _ => null,
            };
            // 集めるの見本（MediaPick の統合の段階3）: 「集める」は引き継ぎの案内、「サイト」「ダウンロード」は引き継いだあとの画面
            // （サイトの中身はブラウザ（WebView2）が別の窓に描くので写らない）
            var collectSettings = options.Page == "設定" && options.SettingsTab == "集める"; // 設定の「集める」の節（引き継いだあと）
            var artists = options.Page == ShellViewModel.AuthorsLabel && SnapshotOptions.ArtistTabs.Contains(options.SettingsTab); // アーティストの画面（段階4）
            // 2026-11-29（ADR 0013）: 集めるで保存した音声作品を新着の整理に出す見本。架空の音声作品を DLsite で保存した記録を作る
            var savedAudio = options.Page == "新着の整理" && options.Dialog is "inbox-saved-audio" or "inbox-saved-audio-menu";
            var comike = options.Page == ShellViewModel.ComikeLabel; // コミケモード（2026-12-15。架空のサークルと配置図）
            var shoots = options.Page == ShellViewModel.ShootLabel; // 撮影会（2026-12-23。架空の主催者と日程）
            if (options.Page == ShellViewModel.EventGuideLabel) // お役立ち情報（2026-12-23。架空のガイド）
                DemoEventGuide.Write(ShellViewModel.EventGuideFolder(data));
            var collect = options.Page is "集める" or "サイト" or "ダウンロード" or ShellViewModel.CreateSitesLabel || collectSettings || artists || savedAudio || comike || shoots;
            if (savedAudio && library.GetRoots().FirstOrDefault()?.CurrentPath is { } savedRoot)
            {
                var savedStore = new MediaShelf.Collecting.Store(Path.Combine(data, MediaShelf.Collecting.CollectImport.FileName));
                MediaShelf.Collecting.CollectImport.MarkOwned(savedStore);
                savedStore.RecordSaved(MediaShelf.Collecting.Sources.Dlsite, "RJ00000001", null, "架空の音声作品",
                    Path.Combine(savedRoot, @"40_voice\[RJ00000001] 架空の音声作品"));
            }
            if (options.Page is "サイト" or "ダウンロード" or ShellViewModel.CreateSitesLabel || collectSettings || artists || comike || shoots)
            {
                var collectStore = new MediaShelf.Collecting.Store(Path.Combine(data, MediaShelf.Collecting.CollectImport.FileName));
                MediaShelf.Collecting.CollectImport.MarkOwned(collectStore);
                if (collectSettings)
                    collectStore.SetAuthorRule(MediaShelf.Collecting.Sources.Pawchive, "patreon.1", stop: true, "架空の作者"); // 2026-12-30: 整理でよく消す作者
                if (artists)
                    DemoCreators.Write(collectStore, library.GetRoots().Single().CurrentPath!, MediaShelf.App.Collect.CollectView.CollectFolder(data));
                if (shoots)
                    MediaShelf.App.Collect.ShootPage.PicturesForSnapshot = DemoShoots.Picture;
                if (shoots)
                    DemoShoots.Write(collectStore, DateOnly.FromDateTime(DateTime.Today), studios: options.SettingsTab != "主催者なし");
                if (comike)
                {
                    if (options.SettingsTab != "お気に入りなし")
                        DemoComike.Write(collectStore, MediaShelf.App.Collect.CollectView.CollectFolder(data));
                    if (options.SettingsTab?.StartsWith("催し", StringComparison.Ordinal) == true)
                        DemoComike.WriteOther(collectStore, MediaShelf.App.Collect.CollectView.CollectFolder(data));
                    if (options.SettingsTab == "次のコミケの地図")
                        DemoComike.WriteNext(collectStore, MediaShelf.App.Collect.CollectView.CollectFolder(data));
                    MediaShelf.App.Collect.CollectView.ComikeThumbnailsForSnapshot = DemoComike.Thumbnails;
                }
                if (options.Page == "サイト" && options.SettingsTab == "YouTube")
                {
                    // 2026-11-15: 架空の再生リストと動画（長さつき。1本は確認済み）。保存の記録はないので「archive.txt にない動画」に並ぶ
                    const string list = "PLdemo0000000000000000000000000001";
                    collectStore.SetPlaylists([(list, list)]);
                    collectStore.ApplyPlaylistSnapshot(list,
                    [
                        new("demoVideo01", "架空の動画 海辺の散歩", 0, "public", 213),
                        new("demoVideo02", "架空の動画 山の朝", 1, "public", 3723),
                        new("demoVideo03", "架空の動画 街の夜景", 2, "unlisted", 45),
                        new("demoVideo04", "架空の動画 雨の日の記録", 3, "public", 600),
                    ], new HashSet<string>());
                    collectStore.SavePlaylistMeta([new(list, "架空の再生リスト", "架空のチャンネル", null, 4)]);
                    collectStore.SetYouTubeSkipped(["demoVideo04"], true);
                    // 保存済み（再ダウンロードのボタンが出る）
                    collectStore.AddDownloadLog("youtube", "demoVideo02", "架空の動画 山の朝", "https://example.invalid/demoVideo02", Path.Combine(data, "架空の動画 山の朝.mp4"));
                }
                if (options.Page is "サイト" or "ダウンロード")
                    DemoArrivals.Write(Path.Combine(data, MediaShelf.Collecting.CollectImport.FileName), MediaShelf.App.Collect.CollectView.CollectFolder(data)); // 架空の届いたもの（2026-12-16）
            }
            var welcome = options.Page == "ホーム" && options.SettingsTab == "ようこそ"; // 2026-12-19: 新しく入れた人のホーム（作品なし・使い方を選ぶ前）
            if (welcome)
                foreach (var r in library.GetRoots().ToList())
                    library.RemoveRoot(r.Root.Id);
            if (options.Contents is not null)
                library.Covers = new WorkCovers(data); // 「サムネイルを変える」を出す
            var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), dialogs ?? (IDialogService)new WpfDialogService(),
                new ThumbnailService(Path.Combine(data, "thumbs"), shellThumbnails), players: new HeadlessPlayers(), dataDirectory: collect || options.Page == ShellViewModel.EventGuideLabel ? data : null)
            {
                PinnedSource = new DemoPinnedFolders(data), // 2026-12-16: この PC のお気に入りは写さない
                // 2026-11-22 動画カードのスクラブ: 見本の動画は中身のないファイルなので、架空の試験パターンの動画からコマを取り出す
                ScrubVideoCards = options.Dialog == "scrub",
                FrameExtractor = (_, positions, outputs, cancel) =>
                {
                    var sample = Path.Combine(temp, "scrub-sample.mkv");
                    if (!File.Exists(sample))
                        MediaShelf.Playback.TestMedia.WriteVideo(sample, seconds: 6, width: 480, height: 270, hue: 160);
                    return MediaShelf.Playback.VideoFrames.Extract(sample, positions, outputs, 320, cancel);
                },
            };
            if (options.Page == ShellViewModel.LibrarySetupLabel)
                shell.LibrarySetup = DemoLibrarySetup.Create(new WpfDialogService(), options.Dialog?.StartsWith("setup-grown", StringComparison.Ordinal) == true); // 2026-12-25。架空のフォルダー
            // 2026-12-23: フォルダーのほかのピン留め（メディア・作者・タグ）
            if (!welcome)
                shell.ChangePlaces([.. shell.NavItems.Where(n => n.Media is { Hidden: false }).Take(1).Select(n => new PinnedPlace(ShellViewModel.MediaHubLabel, n.Media!.Id)),
                    ShellViewModel.AuthorPlace("架空の作者"), shell.PlaceOf(new TagItem(new("", "星空", 0, [])))!]);
            if (SnapshotOptions.CreatePages.Contains(options.Page) || options.SettingsTab == ShellViewModel.CreateSection
                || options.Page == ShellViewModel.SitesLabel)
                shell.Create = DemoKiln.Create(Path.Combine(temp, "ksan"), data, empty: options.SettingsTab == "準備"); // 2026-12-16: 作る
            // 複数選択の見本は、メディアの違う 3 作品を 1 画面に並べたいので、「メディア別」もカードにせず平らに並べる
            shell.MediaHubShowsCards = !options.Multi;
            shell.CardSize = options.CardSize;
            shell.GroupBy = options.GroupBy;
            shell.GroupDisplay = options.GroupDisplay;
            shell.IsGridView = !options.List;
            shell.IsMasonry = options.Masonry;
            shell.SortBy = options.SortBy;
            shell.SortDescending = options.SortDescending;
            Wait(shell.RefreshPinnedAsync());
            shell.Reload();
            shell.FavoritesOnly = options.FavoritesOnly;
            if (options.ItemMarks)
                shell.ShowDemoMarks();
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
            shell.IsChoosingFeatures = welcome;
            shell.SetFeature(Core.Features.Feature.Watch, true);
            shell.SetFeature(Core.Features.Feature.Shrink, true);
            shell.SetFeature(Core.Features.Feature.Recommend, true);
            shell.SetFeature(Core.Features.Feature.Collections, true);
            shell.SetFeature(Core.Features.Feature.Records, true);
            if (options.Page is { } page)
            {
                shell.LoadTagOriginsNow(); // タグ別は AI のタグと自分で付けたタグだけ（裏で読むのを待たずに描く）
                if (options.Dialog == "tags-random")
                    shell.SetTagCommonLimit(library.ListWorks().Count); // 全部の作品に付いたタグを「多すぎるタグ」に
                if (MediaShelf.Core.Catalog.AuthorFolders.NameOf(page) is { } author)
                    shell.OpenAuthorByName(author); // v1.15.0: 「作者^名前」は作者の画面
                else if (page.StartsWith(ShellViewModel.TagViewPrefix, StringComparison.Ordinal))
                    shell.OpenTagView(page[ShellViewModel.TagViewPrefix.Length..]); // 2026-11-12: 「タグ^名前」はタグの画面
                else
                    shell.SelectedNav = shell.NavItems.FirstOrDefault(n => n.Label == (page is "集める" or ShellViewModel.DownloadsLabel ? "サイト" : page))
                        ?? throw new InvalidOperationException("サイドバーにない項目: " + page);
                // 2026-11-22: メディアの画面は、表示を変えていなければフォルダーの階層で開く。--group-by（none 以外）を付けたら、メディアの画面にも当てる
                if (options.GroupBy != GroupBy.None && shell.UsesMediaView)
                {
                    shell.GroupBy = options.GroupBy;
                    shell.GroupDisplay = options.GroupDisplay;
                }
                // 2026-11-13: フォルダー画面は PC のフォルダー。--folder は登録したフォルダーからの相対パス（"." はその一番上）
                if (shell.IsFolderMode && options.Folder is { } folder && library.GetRoots().FirstOrDefault() is { CurrentPath: { } rootPath })
                {
                    shell.NavigateTo(FolderLocation.OnDisk(folder.Trim('\\') is "." ? rootPath : Path.Combine(rootPath, folder.Trim('\\'))));
                    Wait(shell.FolderLoading);
                }
                if (shell.IsFolderMode)
                {
                    // 2026-12-16: フォルダーの絵にのぞかせる作品
                    foreach (var item in shell.Items.OfType<FolderItem>())
                        _ = item.Covers;
                    Wait(shell.FolderCoversLoading);
                    shell.LoadThumbnailsNow(shell.Items.OfType<FolderItem>().SelectMany(i => i.Covers ?? []));
                }
                // 2026-11-24: 新着の整理のまとめ方（--page 新着の整理 --settings-tab author / folder）
                if (shell.IsInboxPage && options.SettingsTab is "author" or "folder")
                    shell.SetInboxGroupingCommand.Execute(options.SettingsTab);
                shell.IsSidebarCollapsed = options.NoSidebar;
                if (options.SettingsTab is { } settingsTab)
                    shell.SelectSettingsSectionCommand.Execute(settingsTab);
                if (options.Dialog == "settings-search")
                    shell.SettingsSearch = "タグ"; // 2026-12-16: 設定の検索
                if (shell.IsSettingsPage)
                {
                    shell.LoadExcluded();
                    MaskRootPaths(shell);
                    shell.PoseBookInfo([("同人誌", 1240, true), ("CG 集", 380, true), ("架空の資料", 52, false)], 120);
                    if (options.Open is { } media && shell.MediaRows.FirstOrDefault(r => r.Name == media) is { } mediaRow)
                        shell.ToggleMediaEditorCommand.Execute(mediaRow); // 2026-11-12: 「--open メディアの名前」でその行の設定を開いて描く
                }
                if (shell.IsHomePage)
                {
                    // 2026-12-18: 新刊のカードの見本（架空のシリーズ）
                    shell.ShowNewVolumes([new("A", "架空のまんが", 3, "2027-01-09", "https://ndlsearch.ndl.go.jp/", 2, 1), new("B", "星空の測量士", 7, "2026-11", "https://ndlsearch.ndl.go.jp/", 5, 2)]);
                    shell.ShowDlsiteCards(5, 12, 8); // 2026-12-23: 作品の候補・まとめられる音声作品のカードの見本
                    shell.ShowUndecidedSeries(12); // 2026-12-19: 題名の候補のカードの見本
                    shell.PutShopNews(DemoShops.News()); // 2026-12-23: 作者の新作のカードの見本
                    Wait(shell.Home.Loading);
                }
                if (shell.IsPostView)
                    Wait(shell.WhenPostFilesLoaded()); // v1.15.0: ファンサイトの投稿のファイルの一覧
                if (options.Extension is { } extension)
                    shell.CheckMedia(extension); // 2026-11-13: メディアの絞り込み（-Ext にメディアの名前。v0.56.0〜 は拡張子）
                if (options.InGroup && shell.Items.OfType<GroupCard>().FirstOrDefault() is { } group)
                    shell.OpenItemCommand.Execute(group); // v0.80.0: グループに入った状態（新着の整理の入れる先が消えないかの確認）
                if (options.Dialog == "audio-albums-open" && shell.Items.OfType<GroupCard>().FirstOrDefault(c => c.IsAlbum) is { } tracks)
                    Wait(shell.OpenItemCommand.ExecuteAsync(tracks));
                Wait(shell.AlbumCoversLoading);
                shell.LoadThumbnailsNow(shell.Items.OfType<GroupCard>().Where(c => c.IsAlbum).Select(c => c.Cover!));
                if (options.InGroup && shell.IsPostView)
                    Wait(shell.WhenPostFilesLoaded()); // v1.15.0: ファンサイトの作家のグループに入った投稿の一覧
                if (shell.IsInboxPage && library.GetRoots().FirstOrDefault() is { } inboxRoot)
                {
                    // v0.81.0: 最近使った先の見本
                    shell.SeedRecentDestination(inboxRoot.Root.Id, @"30_manga\架空作者 (架空サークル)");
                    shell.SeedRecentDestination(inboxRoot.Root.Id, @"20_anime\架空の監督");
                }
                if (shell.IsInboxPage && shell.Works.Count > 0)
                {
                    shell.SelectCommand.Execute(shell.Works.FirstOrDefault(w => options.Dialog == "inbox-page-info" && w.Work.Facts.Any(f => f.Pattern == MediaShelf.Data.CatalogStore.PagePattern))
                        ?? shell.Works[0]); // 新着の整理は 1 件ずつ仕分けるので、最初の作品を選んだ状態
                    Wait(shell.FolderNamesRead);
                    if (options.Dialog == "inbox-pane-closed")
                        shell.IsInboxPreview = false;
                }
                if (options.Dialog == "inbox-pixiv" && shell.Items.OfType<GroupCard>().FirstOrDefault(c => c.Label == "画像") is { } pictureCard)
                {
                    shell.OpenItemCommand.Execute(pictureCard);
                    while (shell.Works.Count == 0 && shell.Items.OfType<GroupCard>().FirstOrDefault() is { } inner)
                        shell.OpenItemCommand.Execute(inner);
                    shell.SelectCommand.Execute(shell.Works.First(w => w.Work.Unit == WorkUnit.Group));
                }
                if (savedAudio)
                {
                    // 音声のカードに入り、集めるで保存した音声作品を選ぶ（帯に「確認済みにする」が出る）
                    if (shell.Items.OfType<GroupCard>().FirstOrDefault(c => c.Label == "音声") is { } audioCard)
                        shell.OpenItemCommand.Execute(audioCard);
                    shell.SelectCommand.Execute(shell.Works.FirstOrDefault(w => w.CanMarkReviewed)
                        ?? throw new InvalidOperationException("新着の整理に、集めるで保存した音声作品がありません"));
                }
                if (shell.IsDuplicatesPage)
                {
                    // v1.12.0: 探した結果と、スマホの写しのフォルダーを選んだ状態（探すフォルダーは見本のライブラリ）
                    // 2026-11-21: 場所はフルパスで出すので、見本のライブラリの上のフォルダーから見た表記を「E:\」の下に見せる（利用者のフォルダー名を写さない）
                    var demoTop = library.GetRoots().Where(r => r.CurrentPath is not null)
                        .Select(r => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(r.CurrentPath!))).FirstOrDefault();
                    shell.DuplicateFolderDisplay = path => demoTop is not null && LibraryService.IsInsideAny(path, [demoTop])
                        ? Path.Combine(@"E:\", Path.GetRelativePath(demoTop, path))
                        : @"E:\" + Path.GetFileName(path);
                    if (options.Dialog == "duplicates-backup-target" && library.GetRoots().FirstOrDefault(r => r.CurrentPath is not null) is { } mirrored)
                    {
                        // 2026-11-20 重複画面の段階①: 前に足した探すフォルダーが、あとで完全バックアップの先になった見本（チップに印を付けて探さない）
                        var target = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(mirrored.CurrentPath!)!, "控え")).FullName;
                        shell.AddDuplicateFolderPath(target);
                        library.AddMirrorPair(mirrored.CurrentPath!, target);
                        Wait(shell.LoadDuplicateBackupTargetsAsync());
                    }
                    foreach (var root in library.GetRoots().Where(r => r.CurrentPath is not null))
                        shell.AddDuplicateFolderPath(root.CurrentPath!);
                    if (options.Dialog is "duplicates-pair" or "duplicates-keep-side" or "duplicates-folder"
                        && library.GetRoots().FirstOrDefault(r => r.CurrentPath is not null) is { } pictures)
                    {
                        // 2026-11-20 重複画面の段階③: 撮ったままのフォルダーを探すフォルダーに足して残す側にした状態（自動で選ぶとき先に残す）
                        var camera = Path.GetFullPath(Path.Combine(pictures.CurrentPath!, "60_picture", "@camera"));
                        shell.AddDuplicateFolderPath(camera);
                        shell.ToggleDuplicateKeepFolderCommand.Execute(camera);
                    }
                    if (options.Dialog is "duplicates-ignore" or "duplicates-ignored" && library.GetRoots().FirstOrDefault(r => r.CurrentPath is not null) is { } excludedRoot
                        && Directory.EnumerateDirectories(excludedRoot.CurrentPath!).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } excludedFolder)
                        shell.AddDuplicateExcludedFolderPaths([excludedFolder]); // 2026-11-21: 除外するフォルダーのチップ
                    if (options.Dialog is "duplicates-videos" or "duplicates-compare" && demoTop is not null)
                    {
                        var recordings = Path.Combine(demoTop, "架空の録画");
                        var demo = DemoVideos.Create(recordings);
                        (library.VideoReaderFactory, library.ImageEmbedderFactory) = (() => demo, () => demo);
                        shell.SetFeature(Core.Features.Feature.SimilarVideos, true);
                        shell.AddDuplicateFolderPath(recordings);
                    }
                    shell.FindDuplicates();
                    if (options.Dialog is "duplicates-videos" or "duplicates-compare" && shell.DuplicateTree.FirstOrDefault(n => n.Key == ShellViewModel.SimilarVideoKind) is { } videos)
                    {
                        videos.IsExpanded = true;
                        shell.OpenSideNode(videos);
                        Wait(Task.WhenAll(shell.DuplicateGroups.SelectMany(g => g.Files).Select(shell.LoadStripAsync)));
                        if (options.Dialog == "duplicates-compare")
                            shell.CompareVideosCommand.Execute(shell.DuplicateGroups[0]);
                    }
                    // 2026-11-20 重複画面の段階②: 「自動で選ぶ」を押した状態（「残す」の札・決め方の理由・決まっていない組の数）。前はスマホの写しのフォルダーを選んだ状態
                    Wait(shell.AutoSelectDuplicatesAsync());
                    if (options.Dialog is "duplicates-ignore" or "duplicates-ignored" && shell.DuplicateGroups.FirstOrDefault() is { } ignored)
                    {
                        // 2026-11-21: 1 つ目の組を無視した状態（薄く出す）と、2 つ目の組をごみ箱へ移している状態。-Dialog duplicates-ignored は「無視した」で絞った状態
                        shell.IgnoreDuplicateGroupCommand.Execute(ignored.Files[0]);
                        if (options.Dialog == "duplicates-ignore" && shell.DuplicateGroups.Skip(1).FirstOrDefault() is { } busy)
                            busy.IsBusy = true;
                        else
                            shell.SetDuplicateDecisionFilterCommand.Execute(ShellViewModel.DuplicateIgnoredFilter);
                    }
                    // 同じ日の段階③: 左のツリーで一番大きいフォルダーの組を選んだ状態（帯の「『A』を残す」「『B』を残す」）
                    if (options.Dialog == "duplicates-pair"
                        && shell.DuplicateTree.FirstOrDefault(n => n.Key == DuplicateFolderPairs.AllKey) is { } pairs
                        && pairs.Children.FirstOrDefault(n => n.Key is { } key && key != DuplicateFolderPairs.SameFolderKey) is { } first)
                        shell.OpenSideNode(first);
                    // 2026-11-21: 左のツリーの「フォルダー」の一番大きいフォルダーを選んだ状態（帯の「『A』を残す」「『A』の重複を選ぶ」）
                    // 2026-11-24: 「すべてのフォルダー」の一番下まで 1 つめのフォルダーを選んだ状態
                    if (options.Dialog == "duplicates-dir"
                        && shell.DuplicateTree.FirstOrDefault(n => n.Key == ShellViewModel.DuplicateDirsKey) is { Children: [var dirTop, ..] })
                    {
                        var leaf = dirTop;
                        while (leaf.Children.Count > 0)
                        {
                            leaf.IsExpanded = true;
                            leaf = leaf.Children[0];
                        }
                        shell.OpenSideNode(leaf);
                    }
                    if (options.Dialog == "duplicates-folder"
                        && shell.DuplicateTree.FirstOrDefault(n => n.Key == DuplicateFolderPairs.FoldersKey) is { } folders
                        && folders.Children.FirstOrDefault() is { } firstFolder)
                        shell.OpenSideNode(firstFolder);
                    shell.LoadDuplicateThumbnails();
                    if (options.Preview)
                        shell.ShowFindingForSnapshot(); // v1.12.0: -Preview は探している途中（手順・割合・残り時間）
                }
                if (options.Dialog is "search" or "search-texts")
                {
                    DemoSearch.Prepare(library);
                    shell.ReloadMedia();
                    shell.SetFeature(Core.Features.Feature.ContentSearch, true);
                    shell.SetFeature(Core.Features.Feature.SemanticSearch, true);
                    shell.SearchText = DemoSearch.Words;
                    Wait(shell.ContentSearching);
                    if (options.Dialog == "search-texts")
                        shell.ShowSearchTier("Texts");
                    shell.LoadSearchThumbnails();
                }
                if (shell.IsLibrarySetupPage)
                    Wait(DemoLibrarySetup.ShowAsync(shell.LibrarySetup, options.Dialog ?? ""));
                if (shell.IsStatsPage)
                {
                    Wait(shell.StatsLoading);
                    Wait(shell.ChooseStatsSpan(shell.StatsSpans[2]));
                    if (options.Preview)
                        Wait(shell.OpenStatsDayAsync(shell.Stats!.Days.Keys.Max()));
                }
                if (shell.IsCollectionsPage)
                {
                    Wait(shell.CollectionsLoading);
                    if (options.Dialog == "collection-opened")
                        library.OpenLock(library.ListCollections().Single(c => c.IsLocked).Id, DemoCollections.Pin);
                    if (options.Dialog is "collection" or "collection-opened")
                    {
                        shell.OpenCollectionCardCommand.Execute(shell.Collections.First(c => !c.IsLocked && !c.IsRule));
                        Wait(shell.CollectionsLoading);
                        shell.SortBy = SortBy.Manual;
                    }
                    shell.LoadCollectionThumbnails();
                }
                if (shell.IsRecommendPage)
                {
                    shell.PutShopNews(DemoShops.News());
                    Wait(shell.RecommendLoading);
                    shell.LoadRecommendThumbnails();
                }
                if (shell.IsWatchPage)
                {
                    Wait(shell.WatchLoading);
                    shell.SeedWatch();
                }
                if (shell.IsShrinkPage)
                {
                    Wait(shell.ShrinkLoading);
                    ShellViewModel.ScreenSize = () => new(2560, 1440); // 見本は、描く PC の画面に左右されない
                    shell.SeedShrink();
                }
                if (shell.IsCarePage)
                {
                    shell.LoadInterrupted();
                    shell.LoadBackups();
                    shell.SeedCare();
                }
                if (shell.IsRecoveryPage)
                    Wait(RecoverySample.ShowAsync(shell.NewRecovery(new RecoverySample { StopsCarving = options.SettingsTab == "carving" }), options.SettingsTab));
                if (shell.IsBackupPage)
                {
                    shell.LoadInterrupted();
                    shell.LoadBackups();
                    MaskMirrorPaths(shell);
                }
            }
            if (options.Dialog == "jobs-ended")
                DemoJobs.PoseEnded(shell);
            if (options.Dialog is "jobs" or "jobs-closed" or "rest-menu")
                DemoJobs.Pose(shell);
            if (options.Dialog == "ai-age"
                && shell.Works.FirstOrDefault(w => w.Work.AiAgeRating == AgeRating.General && !w.Work.AgeRatingIsManual) is { } aiRated)
                shell.SelectedItem = aiRated; // 右の欄の年齢区分に「一般（AI）」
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
                shell.Note("デモ: 架空のライブラリを表示しています");
            if (options.Dialog == "toast") // 2026-12-23: 操作の結果の知らせ（どの画面にも重ねられる）
                shell.StatusText = "「架空の短編 第3巻」ほか 12 件をごみ箱へ移しました（Ctrl+Z で元に戻せます）";
            if (options.Dialog == "toast-details")
                shell.SetStatus("完全バックアップ: コピー 1,204 件・置き換え 18 件・できなかったもの 3 件。「E:\\架空の控え」に残しました。できなかったファイルは、次のバックアップでもう一度試します", ["架空の動画.mp4: 使用中です"]);
            if (options.Dialog?.StartsWith("data-cleanup", StringComparison.Ordinal) == true)
                shell.SeedCleanup(done: options.Dialog == "data-cleanup-done", records: options.Dialog != "data-cleanup"); // 2026-12-15: データの掃除（--page 設定 --settings-tab データ）
            if (options.Dialog == "backup-progress")
                shell.ShowBackupProgressSample(); // v1.3.0: 完全バックアップの途中の見本（ファイルは写さない）
            if (options.Dialog is "undo" or "undo-menu")
            {
                // 2026-11-20: ごみ箱へ移したあと Ctrl+Z で戻せる状態の見本（状態欄の「元に戻す」、一覧の余白の右クリック・帯の「その他」の「元に戻す」。ファイルは変えない）。
                // 長い題名は先頭だけを出す（ユーザー指摘「これが長すぎる」）ので、長い架空の題名で描く
                var sample = ShellViewModel.UndoName("架空の作品のとても長い題名と長い副題がつづく特別な完全版の記録");
                shell.SeedUndo($"「{sample}」をごみ箱へ移した");
                shell.StatusText = $"「{sample}」をごみ箱へ移しました（Ctrl+Z で元に戻せます）";
            }
            if (options.Dialog == "group-collapsed" && shell.Works.FirstOrDefault() is { } firstRow)
                shell.ToggleGroupLabelCommand.Execute(firstRow.GroupLabel); // 2026-11-22: 最初の見出しを畳む（カードもリストも同じ状態）
            if (options.Dialog == "details-pane")
            {
                // 2026-11-22: 詳細ペイン（評価・色ラベルの付いた見本を選ぶ）
                shell.DetailsPaneOn = true;
                shell.SelectedItem = shell.Works.FirstOrDefault(w => w.Work.Rating > 0) ?? shell.Works.FirstOrDefault();
                Wait(shell.WhenDetailsLoaded());
            }
            if (options.Dialog == "scrub" && shell.Works.FirstOrDefault(w => w.Title.StartsWith("ABC-123", StringComparison.Ordinal)) is { } scrubRow)
            {
                shell.ScrubCard(scrubRow, 0.62); // 2026-11-22: 動画のカードの 6 割あたりにマウスがある
                Wait(shell.WhenScrubLoaded());
            }
            if (options.Dialog == "drop-target")
                ShowDropTargetSample(shell); // 2026-11-20: フォルダー画面でファイルをドラッグして、フォルダーの上にあるとき
            if (options.Dialog is "external-drop" or "external-drop-move")
                ShowExternalDropSample(shell, temp, options.Dialog == "external-drop-move"); // 2026-11-22: エクスプローラーからファイルをドラッグしている
            if (options.Dialog == "tile-colors")
            {
                // v1.12.0: アイコンの色を選んだ見本（動画を緑、すべてを紫。設定の色のメニューと同じ命令）
                shell.SetTileColorCommand.Execute(shell.MediaRows.First(r => r.Name == "動画").ColorChoices.First(c => c.Name == "緑"));
                shell.SetTileColorCommand.Execute(shell.AllColorChoices.First(c => c.Name == "紫"));
            }
            if (options.Dialog == "merge-activity")
            {
                // 2026-12-01（ADR 0015）: 巻をまとめている間の作業の欄（何シリーズ目・まんがの名前・段階・巻・大きさ・今のシリーズのバー）
                var mb = 1024L * 1024;
                var progress = new MediaShelf.App.Services.VolumeMergeProgress(2, 240, "架空の本", "書き込み", "架空の本_v02-03.rar", 1229 * mb, 5324 * mb, 5427 * mb, 63488 * mb);
                var merge = shell.BeginActivity(ShellViewModel.VolumeMergeText(progress, TimeSpan.FromMinutes(20)), shell.ScanAllCancelCommand);
                merge.Detail = ShellViewModel.VolumeMergeDetail(progress);
                merge.Show(100.0 * progress.OverallDone / progress.OverallTotal, ShellViewModel.VolumeMergePercent(progress), many: true);
                shell.StatusText = "「架空の短編」をフォルダー「架空の短編」にまとめました（2 / 240 シリーズ）";
            }
            if (options.Dialog == "activities")
            {
                // v0.54.0: 走査と AI のタグが同時に進んでいる見本（作業ごとに別の欄）
                shell.BeginActivity("「架空のライブラリ」を走査中… 12,345 ファイル");
                shell.BeginActivity("AI でタグを付けています… 3 / 8", shell.CancelAiTaggingCommand).Percent = 37.5;
                // v1.12.0: 「裏の作業」の見本（割合・詳しい内容・中止）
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
            else if (options.Open is { } groupLabel && shell.Items.OfType<GroupCard>().FirstOrDefault(c => c.Label == groupLabel) is { } group)
            {
                shell.OpenItemCommand.Execute(group); // v0.58.0: 「フォルダーにまとめる」のグループに入る
                shell.LoadAllThumbnails();
            }
            else if (options.Open is { } open && !artists && !comike) // アーティストの画面では --open は選ぶ作者の名前
            {
                if (options.Split)
                    shell.SplitWithGallery = true; // 2026-11-22: ギャラリーと並べる（覚えた設定で開いたのと同じ）
                OpenViewer(shell, open, options.OpenNext, options.Play);
                if (options.Split)
                    shell.LoadAllThumbnails(); // 左のギャラリーのサムネイル
                if (options.Dialog == "viewer-favorite")
                    Wait(shell.WorkActionCommand.ExecuteAsync("favorite")); // 2026-11-13: 帯のお気に入り（星を塗る）
            }
            if (options.OpenFile is { } openFile)
            {
                Wait(shell.OpenFileAsync(Path.Combine(temp, openFile)));
                if (shell.Player is { } loosePlayer)
                    WaitUntil(() => !loosePlayer.IsLoading);
                else if (shell.Viewer is { } looseViewer)
                    Wait(looseViewer.LoadTask);
                WaitUntil(() => shell.ViewerItems.All(r => r.Thumbnail is not null)); // 左の一覧のサムネイル
            }
            if (options.Dialog is "edit-gif" or "edit-gif-changed")
            {
                library.EditFfmpeg = () => "ffmpeg.exe"; // 書き出さないので、なくてもよい
                Wait(shell.EditContentCommand.ExecuteAsync(shell.Works.First(w => w.CanEditContent && w.Title == "架空の夕日")));
                if (options.Dialog == "edit-gif-changed" && shell.Editor is { } motion)
                {
                    motion.SetRatioCommand.Execute("4:3");
                    motion.Crop = MediaShelf.App.Views.CropFrame.Drag(motion.Crop, MediaShelf.App.Views.CropGrip.Right | MediaShelf.App.Views.CropGrip.Bottom, -0.15, -0.15,
                        motion.Aspect * motion.Source.Bitmap.Height / motion.Source.Bitmap.Width);
                    (motion.First, motion.Last) = (5, 58);
                    motion.SetOrderCommand.Execute("Bounce");
                    motion.Seek(36);
                }
            }
            if (options.Dialog?.StartsWith("edit-video", StringComparison.Ordinal) == true)
            {
                library.EditFfmpeg = () => DemoLibrary.Ffmpeg;
                Wait(shell.EditContentCommand.ExecuteAsync(shell.Works.First(w => w.CanEditContent && w.Title == "架空の夕暮れ")));
                var clip = shell.Editor!;
                if (options.Dialog != "edit-video")
                {
                    clip.SetRatioCommand.Execute("1:1");
                    (clip.First, clip.Last) = (18_300, 71_249);
                    clip.EndStep();
                    clip.SetSpeedCommand.Execute("1.5");
                    clip.SetMuteCommand.Execute("mute");
                }
                clip.Seek(43_200);
                WaitUntil(() => clip.IsShown(43_200));
            }
            if (options.Dialog is "edit-image" or "edit-image-changed")
            {
                Wait(shell.EditContentCommand.ExecuteAsync(shell.Works.First(w => w.CanEditContent)));
                if (options.Dialog == "edit-image-changed" && shell.Editor is { } editor)
                {
                    editor.SetRatioCommand.Execute("4:3");
                    editor.Crop = MediaShelf.App.Views.CropFrame.Drag(editor.Crop, MediaShelf.App.Views.CropGrip.Left | MediaShelf.App.Views.CropGrip.Top, 0.2, 0.2,
                        editor.Aspect * editor.Source.Bitmap.Height / editor.Source.Bitmap.Width);
                    (editor.Brightness, editor.Warmth) = (12, 30);
                    editor.SetLongSideCommand.Execute("1080");
                    Wait(editor.WhenDrawn());
                }
            }
            if (options.Multi && shell.IsMediaListVisible)
                shell.SeedPicks(3); // ビューアの左の一覧で 3 件を選んだ状態（下の帯が選んだ作品を相手にする）
            shell.ShowRatings = shell.ShowBookmarks = options.Marks;
            if (options.Info)
            {
                shell.ShowWorkInfo = true; // v0.67.0: 情報の欄
                Wait(shell.WhenWorkInfoLoaded());
            }
            if (options.Dialog == "video-away" && shell.Player is not null)
                shell.NewTabCommand.Execute(null); // 動画を流したまま、新しいタブを作った
            if (options.Dialog == "transcript" && shell.Player is { } spoken)
            {
                DemoTranscript.Prepare(library, spoken.Items[spoken.Index].Path);
                shell.SetFeature(Core.Features.Feature.Transcripts, true);
                shell.ShowWorkInfo = shell.IsTranscriptChosen = true;
                Wait(shell.Transcript.Loading);
                shell.Transcript.Follow(873);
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
                var colorMenu = (System.Windows.Controls.ContextMenu)new SettingsPage().FindResource("TileColorMenu");
                var items = new System.Windows.Controls.StackPanel { Width = 260, HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
                foreach (var choice in shell.MediaRows.First(r => r.Name == "動画").ColorChoices)
                    items.Children.Add(new System.Windows.Controls.MenuItem { DataContext = choice, Style = colorMenu.ItemContainerStyle });
                var host = new System.Windows.Controls.Border
                {
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x2D)),
                    Child = items,
                };
                host.Resources.MergedDictionaries.Add(view.Resources);
                SnapshotRenderer.RenderToPng(host, options.Width, options.Height, options.Scale, options.OutputPath);
                return;
            }
            if (options.Dialog == "tabs-top")
                shell.SetTabPlaceCommand.Execute("top"); // 2026-12-16: タブを窓の上に並べた状態
            if (options.Dialog?.StartsWith("palette", StringComparison.Ordinal) == true)
            {
                // 2026-12-16: 新しいタブの窓の中身だけを描く（本物は Popup で、この絵には写らない）
                shell.ShowPalette(options.Dialog switch { "palette-search" => "架空", "palette-command" => ">タブ", "palette-owned" => "RJ00000001", _ => "" }, inPlace: false);
                Wait(shell.PaletteLoading);
                SnapshotRenderer.RenderToPng(new PaletteView { DataContext = shell }, options.Width, options.Height, options.Scale, options.OutputPath);
                return;
            }
            if (options.Dialog is "volume-menu" or "folder-settings-menu" or "book-menu")
            {
                // 2026-12-01。ADR 0015: サイドバーの枝の巻の右クリック（VolumeMenu）と、フォルダーの設定の中身（「巻を 1 つの zip にまとめる」）の項目だけを描く
                var view = new ShellView { DataContext = shell };
                object context;
                List<object> entries;
                if (options.Dialog == "book-menu")
                {
                    var workMenu = (System.Windows.Controls.ContextMenu)view.FindResource("WorkMenu");
                    context = shell.Works.Cast<WorkRow>().First(w => w.IsManga);
                    entries = workMenu.Items.OfType<System.Windows.Controls.MenuItem>().Where(m => m.Header is "名前の変更" or "編集…" or "情報を調べる…" or "店で探す" or "ライブラリから解除（ファイルは残す）" or "プロパティ").Cast<object>().ToList();
                    workMenu.Items.Clear();
                }
                else if (options.Dialog == "volume-menu")
                {
                    var volumeMenu = (System.Windows.Controls.ContextMenu)view.FindResource("VolumeMenu");
                    context = new BookVolumeItem(0, "架空の本_v01.rar", "v01", 180, false);
                    entries = volumeMenu.Items.Cast<object>().ToList();
                    volumeMenu.Items.Clear();
                }
                else
                {
                    var folder = shell.Items.OfType<FolderItem>().FirstOrDefault(f => f.HasSettings)
                        ?? throw new InvalidOperationException("設定を付けられるフォルダーのカードがありません（--page フォルダー で開く）");
                    var cardMenu = (System.Windows.Controls.ContextMenu)view.FindResource("CardMenu");
                    var settings = cardMenu.Items.OfType<System.Windows.Controls.MenuItem>().First(m => Equals(m.Header, "フォルダーの設定"));
                    context = folder;
                    entries = settings.Items.Cast<object>().ToList();
                    settings.Items.Clear();
                }
                var panel = new System.Windows.Controls.StackPanel { Width = 460, HorizontalAlignment = System.Windows.HorizontalAlignment.Left, DataContext = context };
                foreach (var entry in entries.OfType<System.Windows.Controls.Control>())
                    panel.Children.Add(entry);
                var frame = new System.Windows.Controls.Border { Padding = new System.Windows.Thickness(4), Child = panel };
                frame.Resources.MergedDictionaries.Add(view.Resources);
                frame.Background = (System.Windows.Media.Brush)view.FindResource("Surface2Brush");
                System.Windows.Documents.TextElement.SetForeground(frame, (System.Windows.Media.Brush)view.FindResource("TextBrush"));
                System.Windows.Documents.TextElement.SetFontFamily(frame, (System.Windows.Media.FontFamily)view.FindResource("UiFont"));
                System.Windows.Documents.TextElement.SetFontSize(frame, 13);
                SnapshotRenderer.RenderToPng(frame, options.Width, options.Height, options.Scale, options.OutputPath);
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
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x2D)),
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
            if (options.Detached)
            {
                // 2026-11-18: 今のタブを別の窓に分けた状態（分けた窓の ShellViewModel を描く。サイドバーは出ない）
                var group = new ShellWindowGroup(shell);
                var pageTab = shell.ActiveTab;
                if (shell.ScreenTabs.Count == 1)
                {
                    shell.NewTabCommand.Execute(null);
                    shell.ActiveTab = pageTab;
                    Wait(shell.FolderLoading);
                }
                // 2026-11-25: 「collect-elsewhere」は、メインの窓のもう 1 つのタブも同じ集めるの画面にしておき、分けた窓へ集めるの画面が移ったあとの
                // メインの窓（「別のウィンドウに出しています」）を描く
                ShellView? elsewhere = null;
                if (options.Dialog == "collect-elsewhere" && shell.IsCollectPage)
                {
                    var collectPage = shell.SelectedNav!.Label;
                    shell.ActiveTab = shell.ScreenTabs.First(t => !ReferenceEquals(t, pageTab));
                    shell.SelectedNav = shell.NavItems.First(n => n.Label == collectPage && n.Host is null);
                    shell.ActiveTab = pageTab;
                    elsewhere = new ShellView { DataContext = shell };
                }
                var detached = group.CreateDetached();
                detached.AttachTab(shell.TakeTab(pageTab) ?? throw new InvalidOperationException("タブを分けられません"), replaceStart: true);
                Wait(detached.FolderLoading);
                if (elsewhere is not null)
                {
                    _ = new ShellView { DataContext = detached }; // 分けた窓が集めるの画面を受け取る
                    SnapshotRenderer.RenderToPng(elsewhere, options.Width, options.Height, options.Scale, options.OutputPath);
                    return;
                }
                shell = detached;
            }
            var shellView = new ShellView { DataContext = shell };
            if (options.Dialog == "address")
                ((NavBar)shellView.FindName("Nav")).StartAddress(); // 2026-12-19: アドレスバーに場所を打っているところ
            if (artists)
            {
                Wait(DemoCreators.PoseAsync(shell, options.SettingsTab, options.Open)); // 2026-12-16: 架空の作者の棚と、作者のページ
                if (options.Dialog is "artist-merge" or "artist-merge-flip")
                {
                    // 2026-11-13: アーティストの統合の確認画面（矢印のボタンで向きを入れ替えたところも）
                    var mergeWindow = shell.Creators!.DemoMergeDialog(options.Open ?? "架空作家H", options.Dialog == "artist-merge-flip");
                    var content = (System.Windows.FrameworkElement)mergeWindow.Content;
                    mergeWindow.Content = null;
                    var frame = new System.Windows.Controls.Border { Child = content, Width = mergeWindow.Width, Background = mergeWindow.Background };
                    System.Windows.Documents.TextElement.SetForeground(frame, mergeWindow.Foreground);
                    System.Windows.Documents.TextElement.SetFontFamily(frame, mergeWindow.FontFamily);
                    frame.Resources.MergedDictionaries.Add(mergeWindow.Resources);
                    frame.Measure(new System.Windows.Size(mergeWindow.Width, double.PositiveInfinity));
                    SnapshotRenderer.RenderToPng(frame, (int)mergeWindow.Width, (int)Math.Ceiling(frame.DesiredSize.Height), options.Scale, options.OutputPath);
                    mergeWindow.Close();
                    return;
                }
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                Wait(Task.Delay(400)); // 作者のアイコンと、絵の形（段の区切り）は、並べたあとに裏で読む
            }
            if (shell.Create is { } create && shellView.CreatePage is { } createPage)
            {
                // 2026-12-16: 作る。絵は、並べたあとに裏で読む
                Wait(DemoKiln.PoseAsync(createPage, create, options.SettingsTab));
                Wait(shell.WhenWorkInfoLoaded());
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                Wait(Task.Delay(1200));
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                Wait(Task.Delay(400));
            }
            if (shoots && shellView.ShootHost.Content is MediaShelf.App.Collect.ShootPage shootPage)
            {
                Wait(shell.LoadShootsAsync());
                Wait(Task.Delay(300));
                if (options.SettingsTab == "コスプレイベント")
                    shootPage.ShowKind(MediaShelf.Collecting.ShootKind.Cosplay);
                if (options.SettingsTab == "日程にない人")
                    shootPage.SearchBox.Text = "見本 ゆう";
            }
            if (shellView.EventGuideHost.Content is MediaShelf.App.Collect.EventGuidePage guidePage)
            {
                Wait(Task.Delay(300)); // 開いたときの読み込みが済んでから
                Wait(guidePage.ReloadAsync());
                if (options.SettingsTab == "探す")
                    guidePage.SearchBox.Text = "カイロ";
                else if (options.SettingsTab is { } guideSlug)
                    guidePage.Show(guideSlug, options.Open);
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                Wait(Task.Delay(700)); // 絵（画面に出てから裏で読む）と、検索の待ち
            }
            if (comike && shellView.ComikeHost.Content is MediaShelf.App.Collect.ComikePage comikePage)
            {
                Wait(options.SettingsTab?.StartsWith("催し", StringComparison.Ordinal) == true ? comikePage.ShowEventAsync(DemoComike.OtherEvent)
                    : options.SettingsTab?.StartsWith("次のコミケ", StringComparison.Ordinal) == true ? comikePage.ShowEventAsync(DemoComike.NextEvent) : comikePage.ReloadAsync());
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale); // 幅から列の数を決める
                comikePage.ShowSample(options.SettingsTab switch { "企業ブース" => "company", "企業ブースの地図" => "company-map", "買えた" => "bought", "買えなかった" => "missed", "振り返り" => "review", "追加で買った" => "extra", "混ざった絵" => "mixed", "配置図" or "催しの地図" or "次のコミケの地図" => "map", "次のコミケに入れる" => "notices", "次のコミケの投稿" => "written", "催しのお品書き" => "large", "配置図を拡大" => "map-zoom", "サークルのサイト" => "site", "サークルの X" => "site-x", "回る順" => "route", "1 日分" => "day", "まとめて入れる" => "bulk", "ジャンル" => "genres", "原作" => "originals", "すべての日" => "all-days", "詳しい欄" => "detail", "大きく見る" => "large", "すべてのサークル" => "everything", "見つからない" => "none", "地図で見つからない" => "none-map", "ツイート" => "tweets", "ツイートを入れたあと" => "tweets-saved", "pixiv" => "pixiv", _ => "cuts" }, options.Open);
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                Wait(comikePage.JumpsTask);
                Wait(Task.Delay(1500)); // カットと作品の絵（画面に出てから裏で読む）
            }
            // 集めるのタブ（--settings-tab に YouTube・保存先の設定 などを渡す）
            if (collect && !comike && !shoots && options.Page != "ダウンロード" && options.SettingsTab is { } collectTab && shellView.CollectHost.Content is MediaShelf.App.Collect.CollectView collectView)
                collectView.SelectTab(collectTab);
            if (options.Page == "ダウンロード" && shellView.CollectHost.Content is MediaShelf.App.Collect.CollectView arrivalsView)
            {
                // 2026-12-16: 架空の届いたものと、これから届くもの。絵は、並べたあとに裏で読む
                Wait(arrivalsView.ShowDemoArrivalsAsync(options.SettingsTab));
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                for (var i = 0; i < 100 && arrivalsView.Downloads is { HasPictures: false }; i++)
                    Wait(Task.Delay(50));
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
            }
            if (options.Page == ShellViewModel.CreateSitesLabel && shellView.CollectHost.Content is MediaShelf.App.Collect.CollectView aiView)
            {
                if (options.Dialog == "site-hf")
                    aiView.SelectTab("Hugging Face");
                if (options.Dialog == "site-downloads")
                    aiView.ShowDemoModelDownloads();
                aiView.ShowDemoPageBar(options.Dialog); // 作る › AIのサイト（2026-12-22）。ページそのものはブラウザが別の窓に描くので写らない
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
            }
            if (options.Page == "サイト" && shellView.CollectHost.Content is MediaShelf.App.Collect.CollectView siteView)
            {
                if (options.SettingsTab is null)
                    siteView.SelectTab("hitomi.la");
                if (options.SettingsTab == "YouTube")
                    Wait(Task.Delay(500)); // 動画の一覧は裏で読む
                siteView.ShowDemoPageBar(options.Dialog); // 上の帯と、並べた作品（サイトのページそのものは、ブラウザが別の窓に描くので写らない）
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                for (var i = 0; i < 100 && siteView.SiteItems is { HasPictures: false } siteItems; i++)
                {
                    siteItems.WantPictures();
                    Wait(Task.Delay(50));
                }
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                if (options.Dialog == "site-video-info")
                    siteView.ShowDemoVideoInfo();
                if (options.Dialog == "site-list")
                {
                    SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                    Wait(Task.Delay(300)); // 表の列の幅は、並べたあとに決まる
                }
            }
            if (options.Dialog is "contents-menu" or "contents-work-menu" or "card-menu" or "card-menu-tree" or "background-menu" or "undo-menu" or "artist-work-menu" or "artist-menu" or "artist-page-menu" or "disk-file-menu" or "rest-menu" or "text-menu" or "sort-menu" or "group-menu" or "view-menu" or "filter-menu"
                or "inbox-saved-audio-menu")
            {
                // 2026-11-13: 画面の最初のカード（フォルダー・メディア・作者・タグ）の右クリックのメニューを描く（開いたときと同じ枠で）
                shell.SetFeature(Core.Features.Feature.Transcripts, true); // 動画のカードでは「文字に起こす」「英語で文字に起こす」も出す
                SnapshotRenderer.Render(shellView, options.Width, options.Height, options.Scale);
                RenderCardMenu(shellView, options);
                return;
            }
            if (options.Dialog is "jobs" or "jobs-ended")
            {
                // 裏の作業の一覧は Popup なので、画面の絵の上に重ねて描く
                RenderJobs(shellView, options);
                return;
            }
            SnapshotRenderer.RenderToPng(shellView, options.Width, options.Height, options.Scale, options.OutputPath);
            // 映像の部分は画面画像に写らない（mpv が別のウィンドウに描く）ので、mpv が書き出したコマを隣に保存する（§7.3）
            if (shell.Player is { IsVideo: true } video)
                video.SaveFrame(Path.ChangeExtension(options.OutputPath, ".frame.png"));
            shell.StopPlaybackForExit();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // 集めるの DB（collect.db）を閉じてから消す
            if (Directory.Exists(temp))
                Directory.Delete(temp, recursive: true);
        }
    }

    /// <summary>
    /// エクスプローラーからファイルをドラッグして、一覧のフォルダー・メディアのカードの上にある見本（2026-11-22。ファイルは変えない）。
    /// move なら同じドライブから（移す）、そうでなければ別のドライブ（架空の Z:）から（写す）。
    /// </summary>
    private static void ShowExternalDropSample(ShellViewModel shell, string temp, bool move)
    {
        Wait(shell.PrepareExternalDragAsync());
        var pointed = (object?)shell.Items.OfType<FolderItem>().FirstOrDefault() ?? shell.Items.OfType<GroupCard>().FirstOrDefault(c => c.IsMediaCard);
        var file = move ? Path.Combine(temp, "架空のダウンロード", "架空の画像.png") : @"Z:\架空のダウンロード\架空の画像.png";
        var plan = shell.UpdateExternalDrag([file], pointed, new DropKeys());
        if (plan.Target is GalleryItem target)
            target.IsDropTarget = true; // 画面では View が目立たせる
    }

    /// <summary>
    /// フォルダー画面でファイルをドラッグして、フォルダーの上にあるとき（落とすとそこへ移す）の見本（2026-11-20）:
    /// 一覧の最初のフォルダー（カード・リストの行）と、左のツリーの登録したフォルダーの行を目立たせる。
    /// </summary>
    private static void ShowDropTargetSample(ShellViewModel shell)
    {
        if (shell.Items.OfType<FolderItem>().FirstOrDefault() is { } folder)
            folder.IsDropTarget = true;
        if (shell.DiskTree.SelectMany(group => group.Children).FirstOrDefault(n => n.FolderPath is not null) is { } node)
            node.IsDropTarget = true;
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
        var view = new Views.HoverPreviewView { DataContext = preview };
        if (options.Dialog == "quick-look")
            view.ShowLarge(options.Width, options.Height); // 2026-12-16: クイックルック（Space）の大きさ
        SnapshotRenderer.RenderToPng(view, options.Width, options.Height, options.Scale, options.OutputPath);
        shell.HideHoverPreview();
    }

    /// <summary>
    /// タイトルに open を含む作品をアプリ内で開く。ビューアはページを読み終えるまで待つ（next ページ送る）。
    /// プレイヤーは読み込みを待ち、next 秒の位置で一時停止する。音声はメニューが出るだけなので、play なら「続きから再生」を押す。
    /// </summary>
    /// <summary>
    /// 画面の最初のカード（フォルダー・メディア・作者・タグ）の右クリックのメニューを描く（2026-11-13）。
    /// ContextMenu は画面画像に写らないので、メニューをカードに付けたまま（PlacementTarget をカードにして）枠に入れて描く。
    /// </summary>
    private static void RenderCardMenu(ShellView view, SnapshotOptions options)
    {
        var shell = (ShellViewModel)view.DataContext;
        System.Windows.FrameworkElement target;
        System.Windows.Controls.ContextMenu menu;
        object? card;
        if (options.Dialog == "undo-menu" && Descendants(view).OfType<WorkActions>().FirstOrDefault() is { } bar
            && bar.FindName("MoreButton") is System.Windows.Controls.Button { ContextMenu: { } moreMenu } more)
        {
            // 2026-11-20: ビューア・プレイヤーの下の帯の「その他」（--open と組み合わせる。先頭が「元に戻す」）
            target = more;
            menu = moreMenu;
            more.ContextMenu = null; // 枠に入れるので、ボタンからは外す
            card = shell;
        }
        else if (options.Dialog is "sort-menu" or "group-menu" or "view-menu" or "filter-menu")
        {
            // 2026-11-27: 一覧の右上の 3 つのボタン（並べ替え・グループ・表示）のメニュー
            var key = options.Dialog switch { "sort-menu" => "SortMenu", "group-menu" => "GroupingMenu", "filter-menu" => "FilterMenu", _ => "ViewMenu" };
            target = Descendants(view).OfType<System.Windows.Controls.Button>().FirstOrDefault(b => Equals(b.Tag, key) || (key == "FilterMenu" && b.Name == "FilterToggle"))
                ?? throw new InvalidOperationException("右上のボタンがありません: " + key);
            menu = GalleryMenus.Below(key, target, shell) ?? (System.Windows.Controls.ContextMenu)view.FindResource(key);
            card = shell;
        }
        else if (options.Dialog == "rest-menu")
        {
            // 2026-12-23: 「裏の作業」の「すべて休む」
            var rest = view.Side.Activity.RestAllButton;
            (target, menu, card) = (rest, rest.ContextMenu!, shell);
            rest.ContextMenu = null; // 枠に入れるので、ボタンからは外す
        }
        else if (options.Dialog == "text-menu")
        {
            // 2026-12-23: 文字を入れる欄の右クリック
            target = Descendants(view).OfType<System.Windows.Controls.TextBox>().First();
            (menu, card) = (PlainMenus.TextMenu((System.Windows.Controls.TextBox)target), shell);
        }
        else if (options.Dialog is "background-menu" or "undo-menu")
        {
            // 2026-11-13: 画面の背景の右クリック（どの画面でも GalleryMenu）
            target = view;
            menu = (System.Windows.Controls.ContextMenu)view.FindResource("GalleryMenu");
            GalleryMenus.ShowPageItems(menu, shell); // 開いたときと同じ
            card = shell;
        }
        else if (options.Dialog == "disk-file-menu")
        {
            // 2026-11-22: フォルダー画面のファイル（PC のファイルの行）の右クリック。画像をすべて選んだ状態（「AI でタグを付ける（N 件）」）
            var images = shell.Items.OfType<WorkRow>().Where(r => r.IsDiskFile && r.Work.Kind == MediaKind.Image).ToList();
            if (images.Count == 0)
                throw new InvalidOperationException("一覧に画像がありません（--page フォルダー --folder で画像のあるフォルダーを開く）");
            shell.SelectedItem = images[0];
            foreach (var image in images)
                image.IsSelected = true;
            shell.NotifyListSelectionChanged();
            target = Descendants(view).OfType<System.Windows.FrameworkElement>().FirstOrDefault(e => ReferenceEquals(e.DataContext, images[0])
                && (e.ContextMenu is not null || LazyMenu.GetKey(e) is not null))
                ?? throw new InvalidOperationException("右クリックのメニューのある画像の行がありません。");
            LazyMenu.Ensure(target);
            menu = target.ContextMenu!;
            target.ContextMenu = null; // 枠に入れるので、行からは外す（PlacementTarget は行のまま）
            card = target.DataContext;
        }
        else if (options.Dialog == "inbox-saved-audio-menu")
        {
            // 2026-11-29（ADR 0013）: 新着の整理の、集めるで保存した音声作品の右クリック（一覧の作品と同じ WorkMenu。「確認済みにする」が出る）
            target = Descendants(view).OfType<System.Windows.Controls.Border>().FirstOrDefault(e => e.DataContext is WorkRow { CanMarkReviewed: true }
                && LazyMenu.GetKey(e) == "WorkMenu")
                ?? throw new InvalidOperationException("新着の整理に、集めるで保存した音声作品のカードがありません");
            target.Tag = shell;
            menu = (System.Windows.Controls.ContextMenu)view.FindResource("WorkMenu");
            card = target.DataContext;
        }
        else if (options.Dialog is "contents-menu" or "contents-work-menu" && shell.Contents is { } contents)
        {
            // 2026-12-23: 音声の画面の一覧の右クリックと、⋯（--open 作品 --contents 選ぶファイル と一緒に）
            var screen = Descendants(view).OfType<WorkContentsView>().First();
            var files = (System.Windows.FrameworkElement)screen.FindName("List");
            (target, card) = options.Dialog == "contents-menu" ? (files, (object)contents) : ((System.Windows.FrameworkElement)screen.Actions.MoreButton, contents.Work);
            menu = options.Dialog == "contents-menu" ? files.ContextMenu! : (System.Windows.Controls.ContextMenu)view.FindResource("WorkMenu");
            files.ContextMenu = null;
            if (options.Dialog == "contents-work-menu")
                target.Tag = shell;
        }
        else if (options.Dialog == "artist-work-menu")
        {
            // 2026-11-13: 作者のページの作品（一覧の作品と同じ WorkMenu）
            target = Descendants(view).OfType<System.Windows.Controls.Border>().FirstOrDefault(e => e.DataContext is WorkRow && LazyMenu.GetKey(e) == "WorkMenu")
                ?? throw new InvalidOperationException("作者のページに作品がありません（--settings-tab 作者のページ）");
            target.Tag = shell;
            menu = (System.Windows.Controls.ContextMenu)view.FindResource("WorkMenu");
            card = target.DataContext;
        }
        else if (options.Dialog is "artist-menu" or "artist-page-menu")
        {
            // 2026-12-16: 作者の棚のカード・作者のページの見出し（artist-menu）と、見出しの「…」（artist-page-menu）のメニュー
            target = view;
            var person = shell.Creators?.Book.FindByName(options.Open ?? DemoCreators.Main) ?? throw new InvalidOperationException("作者がいません（--page 作者別 --settings-tab 作者の棚）");
            menu = options.Dialog == "artist-menu" ? shell.Creators.MenuFor(person, view) : shell.Creators.PageMenuFor(person, view);
            card = menu.DataContext;
            if (card is not null)
                shell.PrepareCardMenu(card);
        }
        else if (options.Dialog == "card-menu" && shell.IsAuthorView && shell.AuthorPage?.Media.FirstOrDefault() is { } media)
        {
            // 作者のページの、メディアの札
            target = view;
            target.Tag = shell;
            card = new AuthorMediaCard(shell.AuthorViewName, media.Label);
            menu = (System.Windows.Controls.ContextMenu)view.FindResource("CardMenu");
            shell.PrepareCardMenu(card);
        }
        else if (options.Dialog == "card-menu-tree"
            && Descendants(view).OfType<System.Windows.Controls.TreeViewItem>().FirstOrDefault(e => e.DataContext is SideTreeNode node && shell.CardForTreeNode(node) is not null) is { } row)
        {
            // 2026-11-13: 左のツリーの行も、右クリックと同じく CardMenu を描く
            target = row;
            card = shell.CardForTreeNode((SideTreeNode)row.DataContext);
            menu = (System.Windows.Controls.ContextMenu)view.FindResource("CardMenu");
            target.Tag = shell;
            shell.PrepareCardMenu(card);
        }
        else
        {
            target = Descendants(view).OfType<System.Windows.FrameworkElement>().FirstOrDefault(e =>
                e.DataContext is FolderItem or GroupCard or GroupHeaderRow or AuthorItem or TagItem // 2026-11-24: 見出しも CardMenu
                && (e.ContextMenu is not null || LazyMenu.GetKey(e) is not null))
                ?? throw new InvalidOperationException("右クリックのメニューのあるカードがありません。");
            LazyMenu.Ensure(target);
            if (LazyMenu.GetKey(target) == "CardMenu")
                shell.PrepareCardMenu(target.DataContext); // 開いたときと同じく、カードの中の作品を相手にする
            menu = target.ContextMenu!;
            target.ContextMenu = null; // 枠に入れるので、カードからは外す（PlacementTarget はカードのまま）
            card = target.DataContext;
        }
        menu.PlacementTarget = target;
        menu.DataContext = card;
        // ContextMenu はほかの要素の中に置けないので、メニューそのものを描く（大きさは中身に合わせる）
        menu.Resources.MergedDictionaries.Add(view.Resources);
        menu.Measure(new System.Windows.Size(options.Width, double.PositiveInfinity));
        // 隠す項目（Visibility のバインディング）は測ったあとに決まるので、もう一度測る
        menu.Arrange(new System.Windows.Rect(menu.DesiredSize));
        menu.UpdateLayout();
        Views.MenuSeparators.Tidy(menu); // 2026-11-27: 開いたときと同じく、余った区切りを隠す
        menu.InvalidateMeasure();
        menu.Measure(new System.Windows.Size(options.Width, double.PositiveInfinity));
        var size = menu.DesiredSize;
        SnapshotRenderer.RenderToPng(menu, (int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), options.Scale, options.OutputPath);
    }

    private static void RenderJobs(ShellView view, SnapshotOptions options)
    {
        var screen = SnapshotRenderer.Render(view, options.Width, options.Height, options.Scale);
        var row = Descendants(view).OfType<System.Windows.Controls.Primitives.ToggleButton>().First(b => b.Name == "JobsRow");
        var corner = row.TranslatePoint(new(row.ActualWidth, row.ActualHeight), view);
        var popup = view.Side.JobsPopup;
        var list = popup.Child;
        popup.Child = null;
        ((System.Windows.FrameworkElement)list).DataContext = view.DataContext;
        var frame = new System.Windows.Controls.Grid
        {
            Children =
            {
                new System.Windows.Controls.Image { Source = screen, Stretch = System.Windows.Media.Stretch.Fill },
                new System.Windows.Controls.Border
                {
                    Child = list, HorizontalAlignment = System.Windows.HorizontalAlignment.Left, VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
                    Margin = new(corner.X - 4, 0, 0, options.Height - corner.Y - 12),
                },
            },
        };
        SnapshotRenderer.RenderToPng(frame, options.Width, options.Height, options.Scale, options.OutputPath);
    }

    /// <summary>出ている要素だけをたどる（隠れている画面の中は見ない。ウィンドウなしでは IsVisible が使えないため Visibility で見る）。</summary>
    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject root)
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.UIElement { Visibility: not System.Windows.Visibility.Visible })
                continue;
            yield return child;
            foreach (var d in Descendants(child))
                yield return d;
        }
    }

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
            if (player.Error is not null)
                return; // --demo の動画は中身のない架空のファイルで再生できない（エラーの画面のまま描く）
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
        Wait(contents.LoadLengthsAsync());
        if (file.Length > 0 && contents.AllNodes.FirstOrDefault(n => !n.IsFolder && n.Name.Contains(file, StringComparison.Ordinal)) is { } node)
        {
            // 画面書き出しでは一覧をスクロールできないので、選ぶファイルのフォルダーだけを開いておく
            foreach (var folder in contents.AllNodes.Where(n => n.IsFolder))
                folder.IsExpanded = false;
            for (var parent = node.Parent; parent is not null; parent = parent.Parent)
                parent.IsExpanded = true;
            contents.Pick(node);
            Wait(contents.ShowAsync(node));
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


    /// <summary>メディアの設定（設定の行で開くのと同じ中身）を、描くために窓に入れる。</summary>
    private static Task ShowMediaEditor(ShellViewModel shell, SnapshotDialogs dialogs, MediaRow row)
    {
        var session = shell.BeginMediaEdit(row) ?? throw new InvalidOperationException("メディアがありません: " + row.Name);
        dialogs.EditMedia(session.Heading, session.Initial, session.Defaults, session.Validate, session.Options);
        return Task.CompletedTask;
    }

    private static Task ShowSampleGather(SnapshotDialogs dialogs)
    {
        const string home = @"D:\架空のライブラリ";
        dialogs.ConfirmGather(home,
        [
            new GatherItem("画像", "", "", @"D:\架空の写真", home + @"\画像\架空の写真", 1234, GatherState.Ready, "移すと完全バックアップの組から外れます（入れ先をバックアップに入れてください）"),
            new GatherItem("漫画", "", "", @"D:\架空の本\漫画", home + @"\漫画", 56, GatherState.Ready),
            new GatherItem("同人誌", "", "", @"D:\架空の本\同人誌", "", 789, GatherState.Missing, "フォルダーが見つかりません"),
            new GatherItem("動画", "", "", @"F:\架空の動画", "", 12, GatherState.Blocked, "別のドライブにあるので移しません（このまま使えます）"),
        ]);
        return Task.CompletedTask;
    }

    private static Task ShowSampleShopNews(SnapshotDialogs dialogs)
    {
        dialogs.ShowShopNews(DemoShops.News(), _ => { });
        return Task.CompletedTask;
    }

    private static async Task ShowSampleRecycleBin(SnapshotDialogs dialogs, bool asks)
    {
        var now = new DateTime(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);
        var bin = new RecycleBinViewModel(new RecycleBinActions(() => [.. Enumerable.Range(1, 24).Select(i => new MediaShelf.Core.Platform.RecycledItem("", "",
            i % 5 == 0 ? $@"D:\架空のライブラリ\本\架空のまんが 第{i}巻" : $@"D:\架空のライブラリ\{(i % 2 == 0 ? "動画" : "絵")}\架空の作品 {i:00}.{(i % 2 == 0 ? "mp4" : "png")}", now.AddHours(-i * 7), 3_456_789L * i * i))],
            items => Task.FromResult((items, (string?)null)), items => Task.FromResult((items, (string?)null))));
        await bin.LoadAsync();
        if (asks)
            bin.AskPurgeCommand.Execute(bin.Rows.Take(3).ToList());
        dialogs.ShowRecycleBin(bin);
    }

    private static Task ShowSampleProperties(SnapshotDialogs dialogs)
    {
        dialogs.ShowProperties(new FilePropertiesViewModel(@"D:\架空のライブラリ\絵\架空の夕景 01.png", "架空の夕景 01.png", "\uE8A5",
        [
            new("種類", "PNG ファイル（.png）"), new("場所", @"D:\架空のライブラリ\絵", CanCopy: true), new("大きさ", FilePropertiesViewModel.SizeText(4_812_345)),
            new("画像の大きさ", "2,480 × 3,508 px"), new("作成日時", "2026/12/01 21:30"), new("更新日時", "2026/12/03 08:15"), new("アクセス日時", "2026/12/17 12:00"), new("属性", "読み取り専用"),
        ]));
        return Task.CompletedTask;
    }

    private static Task ShowSampleMissingFolders(SnapshotDialogs dialogs)
    {
        dialogs.ConfirmMissingFolders(
        [
            new MissingFolder("", "架空の写真", @"D:\架空のライブラリ\架空の写真", 1234, 12, 340, @"D:\架空のライブラリ\架空の写真（整理済み）"),
            new MissingFolder("", "同人誌", @"D:\架空の本\同人誌", 56, 3, 0, null),
            new MissingFolder("", "古い動画", @"D:\架空の動画\古い動画", 8, 0, 0, null),
        ]);
        return Task.CompletedTask;
    }

    private static Task AddSampleMedia(ShellViewModel shell)
    {
        shell.UseLibraryHomeForSnapshot(@"D:\架空のライブラリ");
        return shell.AddMediaCommand.ExecuteAsync(null);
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
        // 2026-11-13: 集めるの「作者を追加」（一時フォルダーの空のデータで作る）
        if (options.Dialog is "creator" or "creator-taken" or "event" or "shoot" or "booth-pick" or "site-genres" or "site-tags" or "comike-map" or "comike-venue" or "owned" or "owned-list")
        {
            var folder = Path.Combine(Path.GetTempPath(), "MediaShelf-snapshot-creator-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var store = new MediaShelf.Collecting.Store(Path.Combine(folder, "collect.db"));
            var creator = options.Dialog is "owned" or "owned-list" ? MediaShelf.App.Collect.OwnedPanel.CreateSample(picks: options.Dialog == "owned-list") : options.Dialog == "booth-pick" ? MediaShelf.App.Collect.BoothPickDialog.CreateSample() : options.Dialog == "comike-map" ? MediaShelf.App.Collect.ComikeMapDialog.CreateSample(DemoComike.OfficialDraft()) : options.Dialog == "comike-venue" ? MediaShelf.App.Collect.ComikeVenueWindow.CreateSample(DemoComike.WriteVenue(folder)) : options.Dialog is "site-genres" or "site-tags" ? MediaShelf.App.Collect.SiteGenreDialog.CreateSample(options.Dialog == "site-genres" ? MediaShelf.Collecting.Sources.Dlsite : MediaShelf.Collecting.Sources.Pixiv) : options.Dialog == "event" ? MediaShelf.App.Collect.EventDialog.CreateSample(folder) : options.Dialog == "shoot" ? MediaShelf.App.Collect.ShootDialog.CreateSample(folder) : MediaShelf.App.Collect.CreatorDialog.CreateSample(store, options.Dialog == "creator-taken");
            // 窓の中身を、窓と同じ地の色・文字の色で描く（窓の枠は描かない）
            var content = (System.Windows.UIElement)creator.Content;
            creator.Content = null;
            var resources = creator.Resources;
            creator.Resources = new System.Windows.ResourceDictionary();
            // 窓に出していないので、窓の地・文字の色（資源の参照）は自分で引く
            var view = new System.Windows.Controls.Border { Background = (System.Windows.Media.Brush)resources["SurfaceBrush"], Child = content, Resources = resources };
            System.Windows.Documents.TextElement.SetFontFamily(view, (System.Windows.Media.FontFamily)resources["UiFont"]);
            System.Windows.Documents.TextElement.SetForeground(view, (System.Windows.Media.Brush)resources["TextBrush"]);
            view.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            creator.Close();
            SnapshotRenderer.RenderToPng(view, (int)Math.Ceiling(view.DesiredSize.Width), (int)Math.Ceiling(view.DesiredSize.Height), options.Scale, options.OutputPath);
            return;
        }
        var row = shell.Works.FirstOrDefault(w => w.Work.SourcePath.EndsWith("夜明けの記録.mp4", StringComparison.Ordinal)) ?? shell.Collections.Select(c => c.Row).OfType<WorkRow>().FirstOrDefault()
            ?? throw new InvalidOperationException("--dialog には --demo が必要です");

        static Task SelectAndMove(ShellViewModel shell, WorkRow row)
        {
            shell.SelectedItem = row;
            return shell.MoveToCommand.ExecuteAsync(shell.NewFolderDestination);
        }

        static Task SelectAllAndBulkRename(ShellViewModel shell)
        {
            foreach (var work in shell.Items.OfType<WorkRow>().Take(6))
                shell.ToggleSelectCommand.Execute(work);
            return shell.BulkRenameCommand.ExecuteAsync(null);
        }
        var tag = shell.TagItems.FirstOrDefault(t => t.Name == "お気に入りの声");
        var task = options.Dialog switch
        {
            "delete" => shell.DeleteCommand.ExecuteAsync(row),
            "tags" => shell.EditTagsCommand.ExecuteAsync(row),
            "new-folder" => SelectAndMove(shell, row),
            "tag-merge" => shell.MergeTagCommand.ExecuteAsync(tag),
            "tag-rename-error" => shell.RenameTagCommand.ExecuteAsync(tag),
            "game-exe" => shell.EditGameSettingsCommand.ExecuteAsync(shell.Works.First(w => w.Title.Contains("架空のRPG", StringComparison.Ordinal))),
            "zip-extract" => shell.ExtractZipGameCommand.ExecuteAsync(shell.Works.First(w => w.Title.Contains("架空の体験版", StringComparison.Ordinal))),
            "recycle-bin" or "recycle-bin-purge" => ShowSampleRecycleBin(dialogs, options.Dialog == "recycle-bin-purge"), // 2026-12-17: ごみ箱（架空のもの）
            "shop-news" => ShowSampleShopNews(dialogs), // 2026-12-23: 作者の新作の一覧（架空の品）
            "albums" => DemoShops.Albums(dialogs), // 2026-12-23: まとめられる音声作品
            "shop-find" => DemoShops.FindAsync(dialogs), // 2026-12-23: 作者の「店を探す」（架空のサークル）
            "properties" => ShowSampleProperties(dialogs), // 2026-12-17: 画面に重ねて出すプロパティ（架空のファイル）
            "missing-folders" => ShowSampleMissingFolders(dialogs), // 2026-12-17: 見つからないフォルダーの直し方（架空の場所）
            "gather" => ShowSampleGather(dialogs), // 2026-12-17: フォルダーを 1 か所に集める前の一覧（架空の場所）
            "media-add" => AddSampleMedia(shell), // 2026-12-17: 名前だけで足す（フォルダーは作らない。偽のダイアログはキャンセルになる）
            "media" or "media-grouping" => ShowMediaEditor(shell, dialogs, shell.MediaRows.FirstOrDefault(r => r.Name == "CG") ?? shell.MediaRows[1]), // v0.55.0: 自分のメディア（対象フォルダー・拡張子・まとめ方）
            "media-builtin" => ShowMediaEditor(shell, dialogs, shell.MediaRows.First(r => r.Name == "画像")),
            "media-document" => ShowMediaEditor(shell, dialogs, shell.MediaRows.First(r => r.Name == "ドキュメント")), // 2026-12-01: 「巻を 1 つの zip にまとめる」（ADR 0015） // v0.55.1: 基本メディア（開き方は変えられない・まとめ方なし）
            "media-video" => ShowMediaEditor(shell, dialogs, shell.MediaRows.First(r => r.Name == "動画")), // v0.61.0（v0.69.0 で名前の形はなくした）
            // v0.56.0: AI 生成画像の生成の情報（架空のプロンプト。本物の画像は読まない）
            "ai-prompt" => ShowSampleAiPrompt(dialogs),
            "mirror" or "mirror-end" => shell.BackupEverythingCommand.ExecuteAsync(null), // v1.2.0: 完全バックアップの確認（--page バックアップ で組を作る）
            // 2026-11-20 段階⑤: 1 つ目の組の除外の設定（--page バックアップ で組を作る）
            "mirror-excludes" or "mirror-excludes-error" => shell.EditMirrorExcludesCommand.ExecuteAsync(shell.Mirrors.FirstOrDefault()),
            "duplicates-recycle" => shell.RecycleDuplicatesCommand.ExecuteAsync(null), // --page 重複 で自動で選んだファイル（2026-11-20 段階②から）
            "duplicates-compare" => Task.CompletedTask, // 組のボタンで、もう開いている
            "collection-pick" => shell.AddToCollectionCommand.ExecuteAsync(row),
            "collection-rule" => shell.EditCollectionRuleCommand.ExecuteAsync(shell.Collections.First(c => c.IsRule).Id),
            "collection-lock" => shell.LockCollectionCommand.ExecuteAsync(shell.Collections.First(c => !c.HasLock).Id),
            "collection-pin" => shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.First(c => c.IsLocked)),
            "bulk-rename" => SelectAllAndBulkRename(shell),
            "data-cleanup-confirm" => shell.RunCleanupCommand.ExecuteAsync(null),
            _ => shell.RenameCommand.ExecuteAsync(row),
        };
        // 削除は計画を裏で作ってから確認画面を出すので、終わるまでこのスレッドのメッセージを回す
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();

        var dialog = dialogs.Captured ?? throw new InvalidOperationException("確認画面が開かれませんでした: " + shell.StatusText);
        // 2026-11-12: メディアの設定は 1 画面（「media-grouping」は詳しい設定を開いて描く）
        if (dialog is Views.MediaDialog media && options.Dialog == "media-grouping")
            media.Editor.ShowAdvanced(true);
        var element = SnapshotDialogs.Render(dialog, out var width, out var height);
        // 2026-11-20 段階⑤: 確認の画面の一覧を下まで送った見本（2 つ目の組の「別の組のバックアップ先から移す」行）
        if (options.Dialog == "mirror-end")
        {
            element.Measure(new System.Windows.Size(width, height));
            element.Arrange(new System.Windows.Rect(0, 0, width, height));
            element.UpdateLayout();
            FindScroll(element)?.ScrollToEnd();
        }
        SnapshotRenderer.RenderToPng(element, width, height, options.Scale, options.OutputPath);
    }

    private static System.Windows.Controls.ScrollViewer? FindScroll(System.Windows.DependencyObject node)
    {
        if (node is System.Windows.Controls.ScrollViewer scroll)
            return scroll;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
        {
            if (FindScroll(System.Windows.Media.VisualTreeHelper.GetChild(node, i)) is { } found)
                return found;
        }
        return null;
    }
}