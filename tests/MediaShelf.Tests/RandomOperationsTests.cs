using System.IO;
using System.Reflection;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

public sealed class RandomOperationsTests
{
    [Fact]
    public void TheScreen_StaysTheSameAsAFreshOne_WhateverIsDone()
    {
        var (first, count, steps) = Environment.GetEnvironmentVariable("FUZZ") is { Length: > 0 } text && text.Split(',') is [var a, var b, var c]
            ? (int.Parse(a), int.Parse(b), int.Parse(c)) : (1, 2, 25);
        var problems = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.For(first, first + count, new ParallelOptions { MaxDegreeOfParallelism = 6 }, seed =>
        {
            using var run = new Run(seed);
            try { UiThread.Run(() => run.GoAsync(steps)); }
            catch (Exception ex) { problems.Add($"seed {seed}\n  {string.Join("\n  ", run.Log.TakeLast(12))}\n{ex.Message}\n{(ex is Xunit.Sdk.XunitException ? "" : ex.ToString())}"); }
        });
        Assert.True(problems.IsEmpty, string.Join("\n\n", problems.Order()));
    }

    private sealed class Run : IDisposable
    {
        private readonly TempDirectory _temp = new();
        private readonly FakeVolumeCatalog _volumes = new();
        private readonly LibraryService _library;
        private readonly string _root;
        private readonly Random _random;
        private readonly Dialogs _dialogs = new();
        private readonly Clipboard _files = new();
        private int _made;
        public List<string> Log { get; } = [];

        public Run(int seed)
        {
            _random = new Random(seed);
            _volumes.Set("vol-e", _temp.Combine("E"));
            var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
            database.Migrate();
            _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()),
                new FakeRecycleBin { Holding = _temp.Combine("E", "bin") }, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
            _root = DemoLibrary.Create(_temp.Combine("E"));
            DemoLibrary.AddAuthorFolders(_root);
            _library.RegisterFolder(_root, addToBuiltinMedia: true);
            _library.ScanRoot(_library.GetRoots().Single());
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { _temp.Dispose(); } catch (IOException) { }
        }

        private ShellViewModel NewShell()
        {
            var shell = TestShell.ShowAllMedia(TestShell.Flat(new ShellViewModel(_library, new NullOpener(), _dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")),
                dataDirectory: _temp.Combine("data"))));
            shell.FileClipboard = _files;
            return shell;
        }

        private T Pick<T>(IReadOnlyList<T> from) => from[_random.Next(from.Count)];

        private string Name() => $"架空{++_made}" + Pick<string>(["", " v1.2 [DL版]", "😀", " 第3巻", " (1)", " - コピー", "・続編 100%", "_p0", " #タグ", "'引用"]);

        private static readonly string[] TagNamesUsed = ["赤", "青", "ＡＢＣ", "abc", "声優:架空の声", "作品:架空", "C109", "長い名前のタグ😀", "50%"];

        private static readonly FieldInfo All = typeof(ShellViewModel).GetField("_allWorks", BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static IReadOnlyList<WorkSummary> AllOf(ShellViewModel shell) => (IReadOnlyList<WorkSummary>)All.GetValue(shell)!;

        private static string One(WorkSummary w) => $"{w.Id[..6]}|{w.SourcePath}|{w.Title}|{w.Unit}|{w.Kind}|{string.Join(",", w.Tags)}|{w.AgeRating}|{w.AgeRatingIsManual}|{w.Policy.AgeRating}|{w.Policy.Handling}|fav{w.IsFavorite}|★{w.Rating}|{w.ColorLabel}|{w.Availability}|{w.SizeBytes}|{w.PreviousName}|{w.NeedsReview}|{w.MainExtension}|{string.Join(",", w.Facts.Select(f => f.Field + "=" + f.Value))}";

        private static Dictionary<string, List<string>> Describe(ShellViewModel shell)
        {
            var lists = new Dictionary<string, List<string>>
            {
                ["作品"] = [.. AllOf(shell).Select(One)],
                ["一覧"] = [.. shell.Works.Select(r => r.Work.Id[..6] + "|" + r.Title)],
                ["タグ"] = [.. shell.TagItems.Select(t => $"{t.Name}={t.Info.Count}|{string.Join(",", t.Info.Aliases)}").Order(StringComparer.Ordinal)],
                ["タグの絞り込み"] = [.. shell.TagFilters.Select(t => $"{t.Name}={t.Count}").Order(StringComparer.Ordinal)],
                ["登録"] = [.. shell.Roots.Select(r => $"{r.WorkCount}")],
                ["コレクション"] = [.. shell.Collections.Select(c => $"{c.Name}|{c.Detail}|{c.Kinds}")],
                ["メディアの木"] = [.. Flat(shell.MediaTree, 0)],
                ["作者の木"] = [.. Flat(shell.AuthorTree, 0)],
                ["タグの木"] = [.. Flat(shell.TagTree, 0)],
                ["作者"] = [.. shell.AuthorItems.Select(a => $"{a.Name}={a.Count}|{string.Join(",", a.MediaLabels)}")],
            };
            if (shell.IsFolderMode)
                lists["フォルダーの中"] = [.. shell.Items.Select(i => i is WorkRow w ? $"{w.Title}|{w.Work.SizeBytes}|{string.Join(",", w.Work.Tags)}|fav{w.Work.IsFavorite}|★{w.Work.Rating}|{w.Work.ColorLabel}|{Path.GetFileName(w.Work.SourcePath)}" : i is FolderItem f ? $"[{f.Title}]|{f.Location.Path}" : i.GetType().Name)];
            return lists;
        }

        private static IEnumerable<string> Flat(IEnumerable<SideTreeNode> nodes, int depth) =>
            nodes.SelectMany(n => new[] { $"{new string(' ', depth)}{n.Header}={n.CountText}" }.Concat(depth < 1 ? Flat(n.Children, depth + 1) : []));

        private void Same(string what, IReadOnlyList<string> expected, IReadOnlyList<string> actual)
        {
            if (expected.SequenceEqual(actual))
                return;
            var lost = expected.Except(actual).Take(6).Select(l => "  あるはず: " + l);
            var extra = actual.Except(expected).Take(6).Select(l => "  実際は:   " + l);
            Assert.Fail($"{what} が違います（{expected.Count} と {actual.Count}）\n{string.Join("\n", lost.Concat(extra))}");
        }

        private List<string> Library() => [.. _library.ListWorks().Select(One).Order(StringComparer.Ordinal)];

        /// <summary>undo を比べるときの中身（前の名前は、戻しても残ってよい）。</summary>
        private List<string> Core() => [.. _library.ListWorks().Where(w => w.Availability != Availability.Missing).Select(w => $"{w.Id[..6]}|{w.SourcePath}|{w.Title}|{string.Join(",", w.Tags)}|fav{w.IsFavorite}|★{w.Rating}|{w.ColorLabel}|{w.AgeRating}|{w.SizeBytes}|{w.Availability}").Order(StringComparer.Ordinal)];

        private List<string> Disk() => [.. Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_root, f)).Order(StringComparer.Ordinal)];

        public async Task GoAsync(int steps)
        {
            var shell = NewShell();
            shell.Reload();
            var all = shell.SelectedNav;
            await Settle(shell);
            for (var step = 0; step < steps; step++)
            {
                var (before, disk) = (Core(), Disk());
                var undoable = shell.UndoCount;
                var name = await StepAsync(shell);
                await Settle(shell);
                Log.Add($"{step} [{shell.SelectedNav?.Label}{(shell.IsFolderMode ? "・フォルダー画面" : "")}]: {name} → {shell.StatusText}");
                // 1. 走査し直しても変わらない（記録とディスクが合っている）
                var kept = Library();
                foreach (var root in _library.GetRoots())
                    _library.ScanRoot(root);
                if (shell.IsFolderMode)
                {
                    shell.Reload();
                    await Settle(shell);
                }
                else
                {
                    Same("走査し直した記録", Library(), kept);
                }
                // 2. 開き直した画面と同じ
                ViewSettingsStore.Flush();
                var fresh = NewShell();
                fresh.Reload();
                fresh.SelectedNav = fresh.NavItems.First(n => n.Label == shell.SelectedNav!.Label);
                if (shell.IsFolderMode && _folder is not null)
                    fresh.NavigateTo(FolderLocation.OnDisk(_folder));
                await Settle(fresh);
                var (now, then) = (Describe(shell), Describe(fresh));
                if (then["タグの木"].Exists(l => l.EndsWith('=')) || now["タグの木"].Exists(l => l.EndsWith('='))) // 付け方はタグの画面を開いてから読む
                    then["タグの木"] = now["タグの木"];
                then["登録"] = now["登録"];
                if (shell.SelectedNav!.Label is "作者別" or "タグ別" or "コレクション")
                    then["一覧"] = now["一覧"]; // 一覧は出ていない（開いたときに作り直す）
                if (shell.SelectedNav.Label != "コレクション")
                    then["コレクション"] = now["コレクション"];
                if (shell.SelectedNav.Label != "作者別")
                    (then["作者の木"], then["作者"]) = (now["作者の木"], now["作者"]);
                if (shell.IsFolderMode)
                    then["一覧"] = now["一覧"];
                foreach (var key in now.Keys)
                    Same(key + "（" + shell.SelectedNav!.Label + "）", then[key], now[key]);
                // 3. 元に戻すと前と同じ
                if (name.StartsWith('*') && shell.UndoCount == undoable + 1 && _random.Next(2) == 0)
                {
                    var after = Library();
                    await shell.UndoCommand.ExecuteAsync(null);
                    await Settle(shell);
                    Log.Add($"   元に戻す → {shell.StatusText}");
                    Same("元に戻したあとのファイル", disk, Disk());
                    if (shell.IsFolderMode)
                    {
                        foreach (var root in _library.GetRoots())
                            _library.ScanRoot(root);
                        shell.Reload();
                        await Settle(shell);
                    }
                    static List<string> WithoutId(List<string> list) => [.. list.Select(l => string.Join('|', l.Split('|')[1..3])).Order(StringComparer.Ordinal)];
                    Same("元に戻したあとの作品", shell.IsFolderMode ? WithoutId(before) : before, shell.IsFolderMode ? WithoutId(Core()) : Core());
                }
                if (_random.Next(6) == 0)
                    shell.SelectedNav = _random.Next(2) == 0 ? shell.NavItems.First(n => n.Label == all!.Label) : Pick(shell.NavItems.Where(n => n.Label is "作者別" or "タグ別" or "コレクション" || n.IsMedia).ToList());
                else if (_random.Next(6) == 0)
                {
                    shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
                    await OpenAsync(shell, Pick(Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).Append(_root).ToList()));
                }
                await Settle(shell);
            }
        }

        private static async Task Settle(ShellViewModel shell)
        {
            await shell.FolderLoading;
            await shell.CollectionsLoading;
            for (var i = 0; i < 200 && shell is { SelectedNav.Label: "作者別", AuthorItems.Count: 0 }; i++)
                await Task.Delay(10);
            for (var i = 0; i < 6; i++)
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        private string? _folder;

        private async Task OpenAsync(ShellViewModel shell, string folder)
        {
            _folder = folder;
            shell.NavigateTo(FolderLocation.OnDisk(folder));
            await shell.FolderLoading;
        }

        /// <summary>フォルダーの右クリックのメニューから押す（メニューは閉じる）。</summary>
        private static async Task MenuAsync(ShellViewModel shell, FolderItem card, Func<Task> press)
        {
            shell.PrepareCardMenu(card);
            try { await press(); }
            finally { shell.EndCardMenu(card); }
        }

        /// <summary>フォルダー画面での操作。</summary>
        private async Task<string> FolderStepAsync(ShellViewModel shell)
        {
            var files = shell.Items.OfType<WorkRow>().ToList();
            var row = files.Count == 0 ? null : Pick(files);
            var cards = shell.Items.OfType<FolderItem>().ToList();
            var folderCard = cards.Count == 0 ? null : Pick(cards);
            switch (_random.Next(13))
            {
                case 7 when folderCard is not null:
                    shell.SelectedItem = folderCard;
                    await MenuAsync(shell, folderCard, () => shell.CardCanDeleteFolder ? shell.DeleteCardCommand.ExecuteAsync(null) : Task.CompletedTask);
                    return $"*フォルダーを削除 {folderCard.Location.Path}";
                case 8 when folderCard is not null:
                    var move = _random.Next(3) != 0;
                    await MenuAsync(shell, folderCard, () => shell.CardActionCommand.ExecuteAsync(move ? "cut" : "copy"));
                    var into = Pick(Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).ToList());
                    await OpenAsync(shell, into);
                    await shell.PasteFromClipboardCommand.ExecuteAsync(null);
                    return $"*フォルダーを{(move ? "切り取り" : "コピー")} {folderCard.Location.Path} → {into}";
                case 9 when folderCard is not null:
                    shell.SelectedItem = folderCard;
                    var age = Pick<string>(["inherit", "general", "r15", "r18"]);
                    await shell.SetFolderAgeRatingCommand.ExecuteAsync(age);
                    return $"フォルダーの年齢区分 {age} {folderCard.Location.Path}";
                case 10 when folderCard is not null:
                    shell.SelectedItem = folderCard;
                    var handling = Pick<string>(["inherit", "keep", "organize", "inbox"]);
                    await shell.SetFolderHandlingCommand.ExecuteAsync(handling);
                    return $"フォルダーの扱い {handling} {folderCard.Location.Path}";
                case 11 when folderCard is not null:
                    shell.SelectedItem = folderCard;
                    var music = _random.Next(2) == 0 ? "on" : "off";
                    await shell.SetFolderMusicCommand.ExecuteAsync(music);
                    return $"音楽フォルダー {music} {folderCard.Location.Path}";
                case 12 when files.Count > 1:
                    foreach (var one in files)
                        one.IsSelected = false;
                    shell.SelectedItem = row;
                    shell.ToggleSelectCommand.Execute(Pick(files.Where(f => f != row).ToList()));
                    _dialogs.Bulk = new BulkRenameRule(true, "", "", Name() + " ##");
                    await shell.BulkRenameCommand.ExecuteAsync(null);
                    return $"まとめて名前 → {_dialogs.Bulk.Template}";
                case 0 or 1 when row is not null:
                    _dialogs.NewName = Name();
                    shell.SelectedItem = row;
                    await shell.DiskFileActionCommand.ExecuteAsync("rename");
                    return $"名前 {row.Work.SourcePath} → {_dialogs.NewName}";
                case 2 when row is not null:
                    shell.SelectedItem = row;
                    await shell.DiskFileActionCommand.ExecuteAsync("delete");
                    return $"*削除 {row.Work.SourcePath}";
                case 3 or 4 when row is not null:
                    var cut = _random.Next(3) != 0;
                    var from = _folder!;
                    shell.SelectedItem = row;
                    shell.CopyToClipboardCommand.Execute(cut ? "cut" : "copy");
                    await OpenAsync(shell, _random.Next(4) == 0 ? from : Pick(Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).ToList()));
                    await shell.PasteFromClipboardCommand.ExecuteAsync(null);
                    return $"*{(cut ? "切り取り" : "コピー")} {row.Work.SourcePath} → {_folder}";
                case 5 when cards.Count > 0:
                    var card = Pick(cards);
                    shell.SelectedItem = card;
                    _dialogs.NewName = (card.Title.StartsWith("作者^", StringComparison.Ordinal) ? "作者^" : "") + Name();
                    await MenuAsync(shell, card, () => shell.CardActionCommand.ExecuteAsync("rename-folder"));
                    return $"フォルダーの名前 {card.Location.Path} → {_dialogs.NewName}";
                default:
                    _dialogs.Text = Name();
                    await shell.NewFolderCommand.ExecuteAsync(null);
                    return $"新しいフォルダー {_dialogs.Text}";
            }
        }

        private static async Task ScanAsync(ShellViewModel shell)
        {
            if (shell.ScanAllCommand.ExecutionTask is { IsCompleted: false } running)
                await running;
            await shell.ScanAllCommand.ExecuteAsync(null);
        }

        private async Task<string> StepAsync(ShellViewModel shell)
        {
            if (shell.IsFolderMode)
                return await FolderStepAsync(shell);
            if (shell.Works.Count == 0 || shell.SelectedNav!.Label is "作者別" or "タグ別" or "コレクション" && _random.Next(2) == 0)
                shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
            var row = shell.Works.Count == 0 || shell.SelectedNav!.Label is "作者別" or "タグ別" or "コレクション" ? null : Pick(shell.Works);
            var folders = Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).Select(d => Path.GetRelativePath(_root, d)).ToList();
            var works = AllOf(shell);
            // 作品のフォルダーの中は除く
            var plain = folders.Where(f => !works.Any(w => w.Unit == WorkUnit.Folder && (f + "\\").StartsWith(w.SourcePath + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
            var rootId = _library.GetRoots().Single().Root.Id;
            switch (_random.Next(27))
            {
                case 20 when row is not null:
                    await shell.ExcludeFromLibraryCommand.ExecuteAsync(row);
                    return $"解除 {row.Work.SourcePath}";
                case 21 when shell.ExcludedWorks.Count > 0:
                    var back = Pick(shell.ExcludedWorks);
                    await shell.RestoreExcludedCommand.ExecuteAsync(back);
                    await ScanAsync(shell);
                    return $"解除をやめた {back.Title}";
                case 22 or 23 when row is not null && shell.Works.Count > 2:
                    shell.SelectedItem = row;
                    for (var i = 0; i < 2; i++)
                        shell.ToggleSelectCommand.Execute(Pick(shell.Works.Where(w => !w.IsSelected).ToList()));
                    if (_random.Next(2) == 0)
                    {
                        var several = string.Join("、", shell.Works.Where(w => w.IsSelected).Select(w => w.Work.SourcePath));
                        await shell.DeleteCommand.ExecuteAsync(null);
                        return $"*まとめて削除 {several}";
                    }
                    _dialogs.Bulk = _random.Next(2) == 0 ? new BulkRenameRule(true, "", "", Name() + " ##") : new BulkRenameRule(false, "架空", "仮", "");
                    await shell.BulkRenameCommand.ExecuteAsync(null);
                    return $"まとめて名前 → {_dialogs.Bulk}";
                case 24 when row is not null:
                    var reviewed = row.CanMarkReviewed;
                    if (reviewed)
                        await shell.MarkReviewedCommand.ExecuteAsync(row);
                    else
                        await shell.ReturnToInboxCommand.ExecuteAsync(row);
                    return $"{(reviewed ? "確認済み" : "新着の整理へ戻す")} {row.Work.SourcePath}";
                case 25:
                    foreach (var tab in Enumerable.Range(0, 3))
                    {
                        if (_random.Next(2) == 0 && shell.GoBackCommand.CanExecute(null))
                            shell.GoBackCommand.Execute(null);
                        else if (shell.GoForwardCommand.CanExecute(null))
                            shell.GoForwardCommand.Execute(null);
                        await Settle(shell);
                    }
                    _folder = shell is { IsFolderMode: true, CurrentLocation: { IsDisk: true, Path: { Length: > 0 } at } } ? at : _folder;
                    return "戻る・進む";
                case 0 or 1 when row is not null:
                    _dialogs.NewName = Name();
                    await shell.RenameCommand.ExecuteAsync(row);
                    return $"名前 {row.Work.SourcePath} → {_dialogs.NewName}";
                case 2 when row is not null:
                    await shell.DeleteCommand.ExecuteAsync(row);
                    return $"*削除 {row.Work.SourcePath}";
                case 3 when row is not null:
                    await shell.ToggleFavoriteCommand.ExecuteAsync(row);
                    return $"お気に入り {row.Work.SourcePath}";
                case 4 when row is not null:
                    shell.SelectedItem = row;
                    var star = _random.Next(6).ToString();
                    await shell.SetRatingCommand.ExecuteAsync(star);
                    return $"★{star} {row.Work.SourcePath}";
                case 5 when row is not null:
                    shell.SelectedItem = row;
                    await shell.SetColorLabelCommand.ExecuteAsync(Pick<string>(["none", "red", "blue"]));
                    return $"色 {row.Work.SourcePath}";
                case 6 or 7 or 8 when row is not null:
                    _dialogs.Tags = [.. TagNamesUsed.Where(_ => _random.Next(3) == 0)];
                    await shell.EditTagsCommand.ExecuteAsync(row);
                    return $"タグ {string.Join(",", _dialogs.Tags)} {row.Work.SourcePath}";
                case 9 when shell.TagItems.Count > 0:
                    var tag = Pick(shell.TagItems);
                    _dialogs.Text = _random.Next(3) == 0 ? tag.Name.ToUpperInvariant() + "改" : "新タグ" + ++_made;
                    await shell.RenameTagCommand.ExecuteAsync(tag);
                    return $"タグの名前 {tag.Name} → {_dialogs.Text}";
                case 10 when shell.TagItems.Count > 1:
                    var from = Pick(shell.TagItems);
                    _dialogs.Text = Pick(shell.TagItems.Where(t => t != from).ToList()).Name;
                    await shell.MergeTagCommand.ExecuteAsync(from);
                    return $"タグの統合 {from.Name} → {_dialogs.Text}";
                case 11 when shell.TagItems.Count > 0 && _random.Next(2) == 0:
                    var gone = Pick(shell.TagItems);
                    await shell.DeleteTagCommand.ExecuteAsync(gone);
                    return $"タグの削除 {gone.Name}";
                case 12 or 13 when row is not null:
                    var key = rootId + "|" + Pick(plain);
                    if (!shell.CanDropOnTreeFolder([row], key))
                        return $"移せない（{shell.CanDragLibraryWorks}） {row.Work.SourcePath} → {key[(key.IndexOf('|') + 1)..]}";
                    await shell.DropOnTreeFolderAsync([row], key);
                    return $"*移動 {row.Work.SourcePath} → {key[(key.IndexOf('|') + 1)..]}";
                case 14:
                {
                    var folder = Pick(plain);
                    var nav = shell.SelectedNav;
                    shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
                    shell.NavigateTo(FolderLocation.OnDisk(Path.GetDirectoryName(Path.Combine(_root, folder))!));
                    await shell.FolderLoading;
                    var card = shell.Items.OfType<FolderItem>().FirstOrDefault(f => f.Location.Path.EndsWith("\\" + folder, StringComparison.OrdinalIgnoreCase));
                    if (card is not null)
                    {
                        shell.SelectedItem = card;
                        _dialogs.NewName = (Path.GetFileName(folder) is var old && old.StartsWith("作者^", StringComparison.Ordinal) ? "作者^" : "") + Name();
                        await MenuAsync(shell, card, () => shell.CardActionCommand.ExecuteAsync("rename-folder"));
                        await shell.FolderLoading;
                    }
                    var status = shell.StatusText;
                    shell.SelectedNav = nav;
                    return $"フォルダーの名前 {folder} → {_dialogs.NewName}（{status}）";
                }
                case 15:
                {
                    // エクスプローラーで変えて「最新の状態にする」
                    var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToList();
                    var file = Pick(files);
                    string what;
                    if (_random.Next(2) == 0)
                    {
                        var to = Path.Combine(_root, Pick(plain), "外から" + ++_made + Path.GetExtension(file));
                        File.Copy(file, to);
                        what = $"外で足した {Path.GetRelativePath(_root, to)}";
                    }
                    else
                    {
                        File.Delete(file);
                        what = $"外で消した {Path.GetRelativePath(_root, file)}";
                    }
                    await ScanAsync(shell);
                    return what;
                }
                case 16 when row is not null:
                    shell.SelectedItem = row;
                    var age = Pick<string>(["inherit", "general", "r15", "r18"]);
                    await shell.SetWorkAgeRatingCommand.ExecuteAsync(age);
                    return $"年齢区分 {age} {row.Work.SourcePath}";
                case 17 when row is not null:
                    var have = shell.Collections.Where(c => !c.IsRule).ToList();
                    _dialogs.Collection = have.Count == 0 || _random.Next(4) == 0 ? (null, "集まり" + ++_made) : (Pick(have).Id, "");
                    await shell.AddToCollectionCommand.ExecuteAsync(row);
                    return $"コレクション {row.Work.SourcePath}";
                case 18:
                    if (_library.ListCollections().Count(c => c.Rule is not null) < 2)
                    {
                        _library.CreateCollection("条件" + ++_made, new CollectionRule([Pick<string>(TagNamesUsed)], [], []));
                        await ScanAsync(shell);
                        shell.Reload();
                    }
                    return "条件のコレクション";
                default:
                    if (row is null)
                        return "なし";
                    await shell.ToggleFavoriteCommand.ExecuteAsync(row);
                    return $"お気に入り {row.Work.SourcePath}";
            }
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Clipboard : IFileClipboard
    {
        public FileClipboardContent? Content { get; set; }

        public bool SetFiles(IReadOnlyList<string> paths, bool cut)
        {
            Content = new FileClipboardContent([.. paths], cut);
            return true;
        }

        public FileClipboardContent? GetFiles() => Content;

        public void Clear() => Content = null;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? NewName { get; set; }
        public string? Text { get; set; }
        public IReadOnlyList<string> Tags { get; set; } = [];
        public (string? Id, string Name)? Collection { get; set; }
        public BulkRenameRule? Bulk { get; set; }

        public BulkRenameRule? PromptBulkRename(string heading, string sampleName, Func<BulkRenameRule, RenamePreview> preview) =>
            Bulk is not null && preview(Bulk).Error is null ? Bulk : null;

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) =>
            NewName is not null && preview(NewName).Error is null ? NewName : null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) =>
            Text is not null && validate(Text) is null ? Text : null;

        public TagEditResult? EditTags(TagEditRequest request) => new(Tags, []);

        public (string? Id, string Name)? PickCollection(string heading, IReadOnlyList<(string Id, string Name, string Detail)> choices, Func<string, string?> validate) => Collection;
    }
}
