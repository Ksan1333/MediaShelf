using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 完全バックアップ（v1.2.0。2026-11-06 ユーザー決定: どのフォルダーでも・押したときだけ・要らないものはすぐごみ箱へ・中身が違うものは置き換える）。
/// 一時フォルダーに「E」「D」の 2 つのボリュームを作り、E の架空のフォルダーを D の架空のフォルダーへ写す。
/// </summary>
public sealed class MirrorTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin;
    private readonly IRecycleBin _bin;
    private readonly CatalogDatabase _database;
    private readonly OperationJournal _journal;
    private readonly LibraryService _library;
    private readonly string _source;
    private readonly string _target;

    /// <summary>2026-11-23 から、消したものは終わったあと Windows のごみ箱へ入れる。ここのテストの多くはごみ箱フォルダーの動きを見るので、ごみ箱が使えないドライブにする。</summary>
    public MirrorTests() : this(new FakeRecycleBin { Unavailable = "このドライブにはごみ箱がありません" })
    {
    }

    private MirrorTests(IRecycleBin recycleBin)
    {
        _bin = recycleBin;
        _recycleBin = recycleBin as FakeRecycleBin ?? new FakeRecycleBin();
        _volumes.Set("vol-e", _temp.Combine("E"));
        _volumes.Set("vol-d", _temp.Combine("D"));
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = NewLibrary();
        _source = Directory.CreateDirectory(_temp.Combine("E", "架空のセーブ")).FullName;
        _target = Directory.CreateDirectory(_temp.Combine("D", "写し", "架空のセーブ")).FullName;
    }

    /// <summary>同じ DB・ジャーナルを使う別の LibraryService（1 ファイル写すたびに呼ぶ処理・空き容量・ファイル ID を差し替える）。</summary>
    private LibraryService NewLibrary(Action<string>? afterFileCopied = null, IMoveEnvironment? environment = null, IFileIdReader? fileIds = null) =>
        new(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()), _bin, _journal)
        {
            AfterFileCopied = afterFileCopied,
            MoveEnvironment = environment ?? FileSystemMoveEnvironment.Instance,
            FileIds = fileIds,
        };

    public void Dispose() => _temp.Dispose();

    private static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static string[] Tree(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(folder, p) + (Directory.Exists(p) ? "\\" : ":" + Convert.ToHexString(File.ReadAllBytes(p))))
            .Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>バックアップ先の中身（ごみ箱フォルダーを除く）。</summary>
    private string[] Backup() =>
        [.. Tree(_target).Where(p => !p.StartsWith(BackupSync.TrashFolderName + "\\", StringComparison.OrdinalIgnoreCase))];

    private string TrashRoot => Path.Combine(_target, BackupSync.TrashFolderName);

    /// <summary>この回のごみ箱フォルダー（1 つだけのはず）。</summary>
    private string TrashRun() => Assert.Single(Directory.GetDirectories(TrashRoot));

    /// <summary>バックアップ先の中に残った途中のコピー。</summary>
    private string[] Partials() =>
        [.. Directory.EnumerateFileSystemEntries(_target, "*" + MoveExecutor.PartialSuffix, SearchOption.AllDirectories)];

    private MirrorPreview Plan() => _library.PlanMirror(_library.GetMirrorPairs().Single());

    [Fact]
    public void Add_RejectsOverlapsDriveRootsAndLibraryFolders_AndKeepsNoDriveLetter()
    {
        Assert.Equal("バックアップ元とバックアップ先が同じか、片方がもう片方の中にあります", _library.AddMirrorPair(_source, _source));
        Assert.Equal("バックアップ元とバックアップ先が同じか、片方がもう片方の中にあります",
            _library.AddMirrorPair(_source, Directory.CreateDirectory(Path.Combine(_source, "中")).FullName));
        Assert.StartsWith("バックアップ先にドライブのいちばん上は選べません", _library.AddMirrorPair(_source, _temp.Combine("D")));
        Assert.Equal("バックアップ先のフォルダーが見つかりません", _library.AddMirrorPair(_source, _temp.Combine("D", "ない")));
        var library = DemoLibrary.Create(_temp.Combine("D"));
        _library.AddRoot(library);
        Assert.StartsWith("バックアップ先がライブラリのフォルダー", _library.AddMirrorPair(_source, Directory.CreateDirectory(Path.Combine(library, "架空の中")).FullName));
        Assert.Empty(_library.GetMirrorPairs());

        Assert.Null(_library.AddMirrorPair(_source, _target));
        var pair = Assert.Single(_library.GetMirrorPairs());
        Assert.Equal(("vol-e", "架空のセーブ", "vol-d", @"写し\架空のセーブ"), (pair.SourceVolumeId, pair.SourcePath, pair.TargetVolumeId, pair.TargetPath));
        Assert.StartsWith("バックアップ先が、ほかの完全バックアップのバックアップ先", _library.AddMirrorPair(_source, Path.GetDirectoryName(_target)!));
        Assert.StartsWith("バックアップ元が、ほかの完全バックアップのバックアップ先",
            _library.AddMirrorPair(_target, Directory.CreateDirectory(_temp.Combine("E", "別の写し")).FullName));

        _library.RemoveMirrorPair(pair.Id);
        Assert.Empty(_library.GetMirrorPairs());
        Assert.True(Directory.Exists(_target)); // 外してもファイルには触れない
    }

    /// <summary>
    /// 2026-11-20 段階①: バックアップ元にないもの・置き換えた古い方は、Windows のごみ箱ではなく、バックアップ先の中の
    /// .mediashelf-trash\&lt;日時&gt;\&lt;元の相対パス&gt; へ移す（確認の画面は出ない。そこから元の場所へ戻せる）。ごみ箱フォルダーは比べない。
    /// </summary>
    [Fact]
    public void Run_MakesTheTargetExactlyTheSource_MovingExtrasAndOldVersionsToTheTrashFolder()
    {
        Write(Path.Combine(_source, "a.sav"), [1, 2]);
        Write(Path.Combine(_source, @"中\b.sav"), [3]);
        Write(Path.Combine(_source, @"新しいフォルダー\c.sav"), [4, 4]);
        Write(Path.Combine(_source, "変わった.sav"), [5, 5, 5]);
        Write(Path.Combine(_target, "a.sav"), [1, 2]);
        File.SetLastWriteTimeUtc(Path.Combine(_target, "a.sav"), File.GetLastWriteTimeUtc(Path.Combine(_source, "a.sav")));
        Write(Path.Combine(_target, @"中\要らない.sav"), [9]);
        Write(Path.Combine(_target, "変わった.sav"), [0]);
        Write(Path.Combine(_target, @"要らないフォルダー\x.sav"), [9, 9]);
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var preview = Plan();
        Assert.Null(preview.Error);
        var plan = preview.Plan!;
        Assert.Equal(["変わった.sav"], plan.Different);
        Assert.Equal(2, plan.Extras.Count);
        Assert.Equal(1, plan.SameFiles);
        Assert.True(File.Exists(Path.Combine(_target, @"中\要らない.sav"))); // 比べるだけでは変えない

        var result = _library.RunMirror(preview);

        Assert.Equal((2, 1, 2, 0), (result.Copied, result.Replaced, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Backup());
        Assert.Empty(_recycleBin.Recycled); // Windows のごみ箱は使わない（上限を超えたときの確認の画面も出ない）
        var run = TrashRun();
        Assert.Equal(run, result.TrashFolder);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}_\d{6}$", Path.GetFileName(run));
        Assert.Equal([9], File.ReadAllBytes(Path.Combine(run, @"中\要らない.sav"))); // 元の相対パスのまま
        Assert.Equal([9, 9], File.ReadAllBytes(Path.Combine(run, @"要らないフォルダー\x.sav")));
        Assert.Equal([0], File.ReadAllBytes(Path.Combine(run, "変わった.sav"))); // 置き換える前の古い方もごみ箱フォルダーへ
        Assert.Equal([5, 5, 5], File.ReadAllBytes(Path.Combine(_target, "変わった.sav")));
        Assert.Equal([5, 5, 5], File.ReadAllBytes(Path.Combine(_source, "変わった.sav"))); // バックアップ元はそのまま
        Assert.Equal(3 + 2 + 1, result.CopiedBytes); // 写した大きさ（置き換えた分も）

        // 2 度目は何もしない（写したファイルの更新日時がバックアップ元と同じ。ごみ箱フォルダーは比べない）
        var again = Plan().Plan!;
        Assert.True(again.IsInSync);
        Assert.Empty(again.Different);
        Assert.Empty(again.Extras);

        // ごみ箱フォルダーから元の場所へ戻せる
        File.Move(Path.Combine(run, @"中\要らない.sav"), Path.Combine(_target, @"中\要らない.sav"));
        Assert.Equal([9], File.ReadAllBytes(Path.Combine(_target, @"中\要らない.sav")));
    }

    /// <summary>バックアップ元のファイルを、更新日時をそろえてバックアップ先の別の名前に置く（前に写した状態をまねる）。</summary>
    private void Backed(string sourceRelative, string targetRelative, byte[]? targetBytes = null)
    {
        var source = Path.Combine(_source, sourceRelative);
        var target = Path.Combine(_target, targetRelative);
        Write(target, targetBytes ?? File.ReadAllBytes(source));
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }

    /// <summary>先頭・中ほど・末尾を読み比べる大きさの 4 倍（読み比べない所がある大きさ）。</summary>
    private static byte[] Big(byte fill) => Enumerable.Repeat(fill, 4 * BackupSync.SampleBytes).ToArray();

    /// <summary>2026-11-20 段階③: 規則 3（中のファイルが全部同じフォルダー）。フォルダーごと移す（中は読まない）。</summary>
    [Fact]
    public void Run_RenamesAFolderInTheBackupInsteadOfCopyingItAgain()
    {
        // 2026-11-19 ユーザー希望「フォルダの名前が変わった可能性を考慮できないものだろうか」
        Write(Path.Combine(_source, @"新しい名前\1.sav"), [1]);
        Write(Path.Combine(_source, @"新しい名前\中\2.sav"), [2, 2]);
        Backed(@"新しい名前\1.sav", @"古い名前\1.sav");
        Backed(@"新しい名前\中\2.sav", @"古い名前\中\2.sav");
        Write(Path.Combine(_source, @"移した先\作品\3.sav"), [3]); // 別のフォルダーへ移したものも
        Directory.CreateDirectory(Path.Combine(_target, "移した先"));
        Backed(@"移した先\作品\3.sav", @"作品\3.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Empty(plan.Copies);
        Assert.Empty(plan.Extras);
        Assert.Empty(plan.Folders);
        Assert.Equal(2, plan.Renames.Count);
        Assert.Contains(("古い名前", "新しい名前", true, 2), plan.Renames.Select(r => (r.From, r.To, r.IsDirectory, r.Files)));
        Assert.Contains(("作品", @"移した先\作品", true, 1), plan.Renames.Select(r => (r.From, r.To, r.IsDirectory, r.Files)));
        Assert.All(plan.Renames, r => Assert.Equal(3, r.Rule));
        Assert.Equal((2, 3, 4L), (plan.MoveCount, plan.RenameFiles, plan.SavedBytes)); // コピーせずに済む大きさ

        var result = _library.RunMirror(Plan());

        Assert.Equal((0, 0, 0, 2, 0), (result.Copied, result.Replaced, result.Recycled, result.Renamed, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.Empty(_recycleBin.Recycled);
        Assert.False(Directory.Exists(TrashRoot)); // 何も移さなければ、ごみ箱フォルダーは作らない
        Assert.Null(result.TrashFolder);
        Assert.True(Plan().Plan!.IsInSync);
    }

    /// <summary>
    /// 2026-11-20 段階③: 規則 3（名前を変えて 1 ファイル足した・変えた・消した）。中のファイルの半分以上が同じなら、フォルダーごと移してから違うものだけを行う
    /// （前は全部が同じでないとフォルダーごとコピーし直していた）。
    /// </summary>
    [Fact]
    public void Run_MovesAFolderWhenHalfItsFilesMatch_AndThenDoesOnlyTheDifference()
    {
        Write(Path.Combine(_source, @"新しい\1.sav"), [1]);
        Write(Path.Combine(_source, @"新しい\中\2.sav"), [2, 2]);
        Write(Path.Combine(_source, @"新しい\増えた.sav"), [3, 3, 3]);
        Write(Path.Combine(_source, @"新しい\変えた.sav"), [4, 4, 4, 4]);
        Backed(@"新しい\1.sav", @"古い\1.sav");
        Backed(@"新しい\中\2.sav", @"古い\中\2.sav");
        Backed(@"新しい\変えた.sav", @"古い\変えた.sav", [0, 0, 0, 0, 0]);
        Write(Path.Combine(_target, @"古い\消した.sav"), [5, 5, 5, 5, 5, 5]);
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        var move = Assert.Single(plan.Renames);
        Assert.Equal(("古い", "新しい", true, 2, 3L, 3), (move.From, move.To, move.IsDirectory, move.Files, move.Bytes, move.Rule));
        Assert.Equal([@"新しい\増えた.sav"], plan.Copies.Select(c => c.Path));
        Assert.Equal([@"新しい\変えた.sav"], plan.Different); // 移したあとの場所で置き換える
        Assert.Equal([(@"新しい\消した.sav", false)], plan.Extras.Select(e => (e.Path, e.IsDirectory)));
        Assert.Empty(plan.Folders);

        var result = _library.RunMirror(Plan());

        Assert.Equal((1, 1, 1, 1, 0), (result.Renamed, result.Copied, result.Replaced, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Backup());
        Assert.Equal([5, 5, 5, 5, 5, 5], File.ReadAllBytes(Path.Combine(TrashRun(), @"新しい\消した.sav")));
        Assert.Equal([0, 0, 0, 0, 0], File.ReadAllBytes(Path.Combine(TrashRun(), @"新しい\変えた.sav")));
        Assert.True(Plan().Plan!.IsInSync);
    }

    /// <summary>
    /// 2026-11-20 段階③: 規則 3 に当たらないとき（同じものが半分未満・置き場のフォルダーの中の半分未満・同じ中身のフォルダーが 2 つ）は、フォルダーごとは移さない。
    /// 中のファイルは 1 つずつ規則 4〜6 で突き合わせる（名前・大きさ・日時が 1 対 1 なら移す。どれか分からなければ写す）。
    /// </summary>
    [Fact]
    public void Plan_DoesNotMoveAFolderUnlessHalfMatchesOnBothSidesAndOnlyOneFolderMatches()
    {
        // 半分未満: 1 件だけ同じ（そのファイルだけを移す）
        Write(Path.Combine(_source, @"別\a.sav"), [1]);
        Write(Path.Combine(_source, @"別\b.sav"), [2, 2]);
        Write(Path.Combine(_source, @"別\c.sav"), [3, 3, 3]);
        Backed(@"別\a.sav", @"前\a.sav");
        Write(Path.Combine(_target, @"前\要らない.sav"), [9, 9, 9, 9]);
        // 置き場のフォルダーの中の半分未満: 大きなフォルダーから 1 件だけ持ってきた（そのファイルだけを移す）
        Write(Path.Combine(_source, @"小さい\n.sav"), [4, 4, 4, 4, 4]);
        Backed(@"小さい\n.sav", @"大きい\n.sav");
        foreach (var i in Enumerable.Range(1, 3))
            Write(Path.Combine(_target, $@"大きい\残り{i}.sav"), new byte[10 + i]);
        // 同じ中身のフォルダーが 2 つ: どちらを移したか分からないので写す
        Write(Path.Combine(_source, @"写しA\x.sav"), [5, 5, 5, 5, 5, 5]);
        Backed(@"写しA\x.sav", @"元1\x.sav");
        Backed(@"写しA\x.sav", @"元2\x.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.DoesNotContain(plan.Renames, r => r.IsDirectory);
        Assert.Equal([(@"前\a.sav", @"別\a.sav", 4), (@"大きい\n.sav", @"小さい\n.sav", 4)],
            plan.Renames.Select(r => (r.From, r.To, r.Rule)).OrderBy(r => r.To, StringComparer.Ordinal));
        Assert.Equal([@"写しA\x.sav", @"別\b.sav", @"別\c.sav"], plan.Copies.Select(c => c.Path).Order(StringComparer.Ordinal));
        Assert.Equal(["写しA", "別", "小さい"], plan.Folders.Order(StringComparer.Ordinal));
        Assert.Equal([("元1", 1), ("元2", 1), ("前", 1), ("大きい", 3)], plan.Extras.Select(e => (e.Path, e.Files)).OrderBy(e => e.Path, StringComparer.Ordinal));

        var result = _library.RunMirror(Plan());

        Assert.Equal((2, 3, 6, 0), (result.Renamed, result.Copied, result.Recycled, result.Failed)); // ごみ箱フォルダーへ移したフォルダーの中のファイルの数
        Assert.Equal(Tree(_source), Backup());
    }

    /// <summary>
    /// 2026-11-20 段階③: 規則 5（大きさ・日時・拡張子だけが 1 対 1）。先頭・中ほど・末尾を 64KB ずつ読み比べて、同じなら移す。
    /// 違えば写し、置き場の方は最後にごみ箱フォルダーへ（前は 1 MiB 以上のファイルだけを、行うときに全部読み比べていた）。
    /// </summary>
    [Fact]
    public void Run_MovesARenamedFileOnlyWhenItsSamplesMatch()
    {
        Write(Path.Combine(_source, "新しい名前.mp4"), Big(1));
        Backed("新しい名前.mp4", "古い名前.mp4");
        Write(Path.Combine(_source, "別物.mp4"), Big(2));
        File.SetLastWriteTimeUtc(Path.Combine(_source, "別物.mp4"), DateTime.UtcNow.AddHours(-1));
        var middle = Big(2);
        middle[middle.Length / 2] = 9; // 中ほどだけ違う
        Backed("別物.mp4", "似ている.mp4", middle);
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        var move = Assert.Single(plan.Renames);
        Assert.Equal(("古い名前.mp4", "新しい名前.mp4", 5, (long)Big(1).Length), (move.From, move.To, move.Rule, move.Bytes));
        Assert.Equal(["別物.mp4"], plan.Copies.Select(c => c.Path));
        Assert.Equal(["似ている.mp4"], plan.Extras.Select(e => e.Path));

        var result = _library.RunMirror(Plan());

        Assert.Equal((1, 1, 1, 0), (result.Copied, result.Recycled, result.Renamed, result.Failed));
        Assert.Equal(Tree(_source), Backup());
        Assert.Empty(_recycleBin.Recycled);
        Assert.Equal(middle, File.ReadAllBytes(Path.Combine(TrashRun(), "似ている.mp4")));
    }

    /// <summary>
    /// 2026-11-20 段階③: 1 MiB 未満の画像も移す（前は 1 MiB 以上だけ）。新しい親フォルダーへ移したもの（規則 4: 名前も同じ）も、
    /// 名前を変えたもの（規則 5: 中身を全部読み比べる）も、先に作ったフォルダーへ移す。何も写さず、ごみ箱フォルダーも作らない。
    /// </summary>
    [Fact]
    public void Run_MovesSmallImagesIntoANewParentFolder()
    {
        Write(Path.Combine(_source, @"未整理\メモ.txt"), [1]);
        Backed(@"未整理\メモ.txt", @"未整理\メモ.txt");
        Write(Path.Combine(_source, @"2026\旅行\写真.jpg"), [0xFF, 0xD8, 1, 2, 3]);
        Backed(@"2026\旅行\写真.jpg", @"未整理\写真.jpg");
        Write(Path.Combine(_source, @"2026\旅行\海.png"), [0x89, 0x50, 4, 5, 6, 7]);
        Backed(@"2026\旅行\海.png", @"未整理\IMG_0001.png");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Equal([(@"未整理\IMG_0001.png", @"2026\旅行\海.png", 5), (@"未整理\写真.jpg", @"2026\旅行\写真.jpg", 4)],
            plan.Renames.Select(r => (r.From, r.To, r.Rule)).OrderBy(r => r.From, StringComparer.Ordinal));
        Assert.Empty(plan.Copies);
        Assert.Empty(plan.Extras);
        Assert.Equal(["2026", @"2026\旅行"], plan.Folders);

        var result = _library.RunMirror(Plan());

        Assert.Equal((2, 0, 0, 0), (result.Renamed, result.Copied, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.False(Directory.Exists(TrashRoot));
    }

    /// <summary>
    /// 2026-11-20 段階③: 規則 6（同じ中身が 2 つ）。バックアップ元に同じ中身のファイルが 2 つ増え、置き場には 1 つだけ: 場所と名前がいちばん近い方へ移し、もう 1 つは写す。
    /// 置き場に 2 つあり、どちらも同じくらい近ければ、どれがどれか分からないので写す。
    /// </summary>
    [Fact]
    public void Run_MovesTheClosestOfTwoSameFiles_AndCopiesTheOther()
    {
        Write(Path.Combine(_source, @"旧\メモ.txt"), [1]);
        Backed(@"旧\メモ.txt", @"旧\メモ.txt");
        Write(Path.Combine(_source, @"作品A\表紙.jpg"), [7, 7, 7]);
        Write(Path.Combine(_source, @"作品B\表紙.jpg"), [7, 7, 7]);
        File.SetLastWriteTimeUtc(Path.Combine(_source, @"作品B\表紙.jpg"), File.GetLastWriteTimeUtc(Path.Combine(_source, @"作品A\表紙.jpg")));
        Backed(@"作品A\表紙.jpg", @"旧\表紙.jpg");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        var move = Assert.Single(plan.Renames);
        Assert.Equal((@"旧\表紙.jpg", @"作品A\表紙.jpg", 6), (move.From, move.To, move.Rule));
        Assert.Equal([@"作品B\表紙.jpg"], plan.Copies.Select(c => c.Path));

        var result = _library.RunMirror(Plan());

        Assert.Equal((1, 1, 0, 0), (result.Renamed, result.Copied, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>
    /// 2026-11-20 段階③: A と B の入れ替え。移す先に置き場のものがあれば、先にごみ箱フォルダーへずらしてから移し、ずらしたものをもう一方へ移す。
    /// 何もコピーせず、ずらしたものを移し終えたらごみ箱フォルダーも残さない。
    /// </summary>
    [Fact]
    public void Run_SwapsTwoFilesWithoutCopying()
    {
        Write(Path.Combine(_source, "A.sav"), [1]);
        Write(Path.Combine(_source, "B.sav"), [2, 2]);
        File.SetLastWriteTimeUtc(Path.Combine(_source, "B.sav"), DateTime.UtcNow.AddMinutes(-5));
        Backed("A.sav", "B.sav");
        Backed("B.sav", "A.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Equal([("A.sav", "B.sav"), ("B.sav", "A.sav")], plan.Renames.Select(r => (r.From, r.To)).Order());
        Assert.Equal(["A.sav", "B.sav"], plan.Occupants);
        Assert.Empty(plan.Copies);
        Assert.Empty(plan.Different);
        Assert.Empty(plan.Extras);

        var result = _library.RunMirror(Plan());

        Assert.Equal((2, 0, 0, 0, 0), (result.Renamed, result.Copied, result.Replaced, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.False(Directory.Exists(TrashRoot));
        Assert.Null(result.TrashFolder);
    }

    /// <summary>
    /// 2026-11-20 段階③: 比べてから行うまでの間に置き場のファイルが変わっていたら（大きさ・更新日時を移す直前にもう一度確かめる）、移さずにバックアップ元から写す。
    /// 変わった置き場のファイルは、バックアップ元にないものなのでごみ箱フォルダーへ。
    /// </summary>
    [Fact]
    public void Run_CopiesInsteadOfMovingWhenTheBackupFileChangedAfterComparing()
    {
        Write(Path.Combine(_source, "新しい名前.sav"), [1, 2, 3]);
        Backed("新しい名前.sav", "古い名前.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var preview = Plan();
        Assert.Equal(("古い名前.sav", "新しい名前.sav"), (Assert.Single(preview.Plan!.Renames).From, preview.Plan.Renames[0].To));
        File.WriteAllBytes(Path.Combine(_target, "古い名前.sav"), [9, 9, 9, 9]);

        var result = _library.RunMirror(preview);

        Assert.Equal((0, 1, 1, 0), (result.Renamed, result.Copied, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Backup());
        Assert.Equal([9, 9, 9, 9], File.ReadAllBytes(Path.Combine(TrashRun(), "古い名前.sav")));
    }

    /// <summary>
    /// 2026-11-20 段階③: フォルダーごと移せなかった（中のファイルが使用中など）ときは、できなかったものとして 1 件だけ数え、この回はその中を行わない
    /// （古いフォルダーは消さずに残す。中へ写すものも写さない）。次に行うと、移して終わる。
    /// </summary>
    [Fact]
    public void Run_LeavesAFolderItCannotMove_AndMovesItNextTime()
    {
        Write(Path.Combine(_source, @"新\1.sav"), [1]);
        Write(Path.Combine(_source, @"新\2.sav"), [2, 2]);
        Write(Path.Combine(_source, @"新\増えた.sav"), [3, 3, 3]);
        Backed(@"新\1.sav", @"旧\1.sav");
        Backed(@"新\2.sav", @"旧\2.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));
        Assert.Equal(("旧", "新"), (Assert.Single(Plan().Plan!.Renames).From, Plan().Plan!.Renames[0].To));

        MirrorResult result;
        using (new FileStream(Path.Combine(_target, @"旧\1.sav"), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = _library.RunMirror(Plan());

        Assert.Equal((0, 0, 1), (result.Renamed, result.Copied, result.Failed));
        Assert.StartsWith(@"新\: フォルダーごと移せませんでした", Assert.Single(result.Errors));
        Assert.True(File.Exists(Path.Combine(_target, @"旧\1.sav")));
        Assert.False(Directory.Exists(Path.Combine(_target, "新")));

        var again = _library.RunMirror(Plan());
        Assert.Equal((1, 1, 0), (again.Renamed, again.Copied, again.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>2026-11-20 段階③: 規則 5 の読み比べ（先頭・中ほど・末尾）。小さいファイルは全部を読み比べる。</summary>
    [Fact]
    public void SamplesEqual_ComparesTheHeadMiddleAndTail()
    {
        var a = _temp.Combine("a.bin");
        var b = _temp.Combine("b.bin");
        void Check(bool expected, byte[] left, byte[] right)
        {
            File.WriteAllBytes(a, left);
            File.WriteAllBytes(b, right);
            Assert.Equal(expected, ContentVerifier.SamplesEqual(a, b, BackupSync.SampleBytes));
        }
        byte[] Changed(int index)
        {
            var bytes = Big(1);
            bytes[index] = 2;
            return bytes;
        }

        Check(true, Big(1), Big(1));
        Check(false, Big(1), Changed(0));
        Check(false, Big(1), Changed(Big(1).Length / 2));
        Check(false, Big(1), Changed(Big(1).Length - 1));
        Check(false, Big(1), [.. Big(1), 1]);
        Check(true, [1, 2, 3], [1, 2, 3]);
        Check(false, [1, 2, 3], [1, 9, 3]); // 小さいものは全部を読み比べる
        Assert.False(ContentVerifier.SamplesEqual(a, _temp.Combine("ない.bin"), BackupSync.SampleBytes)); // 読めなければ同じとしない
    }

    /// <summary>
    /// 差し替えるファイル ID（2026-11-20 段階④）。初めて読んだファイルに番号を振り、Move で移したファイルは同じ番号のまま（NTFS と同じ）。
    /// Serial を変えると別のボリュームになったことにする（null なら、ファイル ID を使えないドライブ）。
    /// </summary>
    private sealed class FakeFileIds : IFileIdReader
    {
        public const uint FirstSerial = 0x2026_1120;

        private readonly Dictionary<string, long> _ids = new(StringComparer.OrdinalIgnoreCase);
        private long _next = 100;

        public uint? Serial { get; set; } = FirstSerial;

        /// <summary>ファイルを移す（ファイル ID は付いていく）。</summary>
        public void Move(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
            if (_ids.Remove(Path.GetFullPath(from), out var id))
                _ids[Path.GetFullPath(to)] = id;
        }

        public uint? VolumeSerial(string folder) => Serial;

        public IReadOnlyDictionary<string, long>? ReadFolder(string folder)
        {
            var ids = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var full = Path.GetFullPath(file);
                if (!_ids.TryGetValue(full, out var id))
                    _ids[full] = id = ++_next;
                ids[Path.GetFileName(file)] = id;
            }
            return ids;
        }
    }

    /// <summary>
    /// 2026-11-20 段階④: 規則 2（前回のファイル ID）。前回の完全バックアップで記録したファイル ID が、今は別の場所にある → 名前を変えた・移したものとして、
    /// バックアップ先の中で移す（中身は読まない）。拡張子まで変えたもの（規則 4〜6 では見つからず、前は写し直していた）も移す。効くのは 2 回目から。
    /// </summary>
    [Fact]
    public void Run_MovesAFileRenamedToAnotherExtension_ByItsFileIdFromTheLastRun()
    {
        var ids = new FakeFileIds();
        var library = NewLibrary(fileIds: ids);
        Write(Path.Combine(_source, "録画.ts"), Big(1));
        Write(Path.Combine(_source, @"中\メモ.txt"), [1]);
        Assert.Null(library.AddMirrorPair(_source, _target));
        MirrorPreview Plan() => library.PlanMirror(library.GetMirrorPairs().Single());
        Assert.Equal(2, library.RunMirror(Plan()).Copied);

        ids.Move(Path.Combine(_source, "録画.ts"), Path.Combine(_source, @"まとめ\番組.mp4"));
        var preview = Plan();
        var move = Assert.Single(preview.Plan!.Renames);
        Assert.Equal(("録画.ts", @"まとめ\番組.mp4", 2, false, (long)Big(1).Length), (move.From, move.To, move.Rule, move.IsDirectory, move.Bytes));
        Assert.Empty(preview.Plan.Copies);
        Assert.Empty(preview.Plan.Extras);
        Assert.StartsWith("前回のバックアップと同じファイル", ShellViewModel.MoveReason(move));

        var result = library.RunMirror(preview);

        Assert.Equal((1, 0, 0, 0), (result.Renamed, result.Copied, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.True(Plan().Plan!.IsInSync);

        // ファイル ID を使わない LibraryService（前の方式）なら、拡張子が違うので写し直す
        ids.Move(Path.Combine(_source, @"まとめ\番組.mp4"), Path.Combine(_source, "番組.mkv"));
        var old = _library.PlanMirror(_library.GetMirrorPairs().Single()).Plan!;
        Assert.Empty(old.Renames);
        Assert.Equal(["番組.mkv"], old.Copies.Select(c => c.Path));
    }

    /// <summary>
    /// 2026-11-20 段階④: 大きさ・日時・拡張子が同じで、先頭・中ほど・末尾も同じ 2 つのファイル（読み比べない所だけ違う）を、どちらも名前を変えた。
    /// 規則 5・6 ではどちらがどちらか決まらず写すところを、ファイル ID で正しい組を移す（中身まで正しい組になる）。
    /// ボリュームのシリアル番号が変わったら（ドライブを取り替えた・フォーマットした）、前回の記録は使わない。
    /// </summary>
    [Fact]
    public void Run_TellsApartTwoLookalikeFilesByTheirFileIds_ButNotAfterTheVolumeChanged()
    {
        var ids = new FakeFileIds();
        var library = NewLibrary(fileIds: ids);
        static byte[] Lookalike(byte mark)
        {
            var bytes = Big(1);
            bytes[BackupSync.SampleBytes + BackupSync.SampleBytes / 4] = mark; // 先頭と中ほどの間（読み比べない所）
            return bytes;
        }
        Write(Path.Combine(_source, @"撮影\1日目.mp4"), Lookalike(2));
        Write(Path.Combine(_source, @"撮影\2日目.mp4"), Lookalike(3));
        File.SetLastWriteTimeUtc(Path.Combine(_source, @"撮影\2日目.mp4"), File.GetLastWriteTimeUtc(Path.Combine(_source, @"撮影\1日目.mp4")));
        Assert.Null(library.AddMirrorPair(_source, _target));
        MirrorPreview Plan() => library.PlanMirror(library.GetMirrorPairs().Single());
        Assert.Equal(2, library.RunMirror(Plan()).Copied);

        ids.Move(Path.Combine(_source, @"撮影\1日目.mp4"), Path.Combine(_source, @"完成\B.mp4"));
        ids.Move(Path.Combine(_source, @"撮影\2日目.mp4"), Path.Combine(_source, @"完成\A.mp4"));

        ids.Serial = FakeFileIds.FirstSerial + 1; // 前回の記録とボリュームが違う → 使わない（規則 6 でも決まらないので写す）
        var guessed = Plan().Plan!;
        Assert.Empty(guessed.Renames);
        Assert.Equal([@"完成\A.mp4", @"完成\B.mp4"], guessed.Copies.Select(c => c.Path).Order(StringComparer.Ordinal));

        ids.Serial = FakeFileIds.FirstSerial;
        var preview = Plan();
        Assert.Equal([(@"撮影\1日目.mp4", @"完成\B.mp4", 2), (@"撮影\2日目.mp4", @"完成\A.mp4", 2)],
            preview.Plan!.Renames.Select(r => (r.From, r.To, r.Rule)).OrderBy(r => r.From, StringComparer.Ordinal));
        Assert.Empty(preview.Plan.Copies);
        Assert.Empty(preview.Plan.Extras);

        var result = library.RunMirror(preview);

        Assert.Equal((2, 0, 0, 0), (result.Renamed, result.Copied, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target)); // 中身まで正しい組
    }

    /// <summary>
    /// 2026-11-20 段階④: 名前を変えたあとに、前の名前で別のファイルを作った（表紙を差し替えて古い方を別の名前で残したなど）。古い方はファイル ID で新しい名前へ移し、
    /// 前の名前には新しいものを写す（置き換えにならないので、ごみ箱フォルダーへ移すものもない）。
    /// </summary>
    [Fact]
    public void Run_MovesARenamedFileByItsId_AndCopiesTheNewFileThatTookItsName()
    {
        var ids = new FakeFileIds();
        var library = NewLibrary(fileIds: ids);
        Write(Path.Combine(_source, "表紙.jpg"), Big(1));
        Assert.Null(library.AddMirrorPair(_source, _target));
        var pair = library.GetMirrorPairs().Single();
        Assert.Equal(1, library.RunMirror(library.PlanMirror(pair)).Copied);

        ids.Move(Path.Combine(_source, "表紙.jpg"), Path.Combine(_source, "表紙_前の版.png"));
        Write(Path.Combine(_source, "表紙.jpg"), [7, 7, 7]);

        var plan = library.PlanMirror(pair).Plan!;
        Assert.Equal([("表紙.jpg", "表紙_前の版.png", 2)], plan.Renames.Select(r => (r.From, r.To, r.Rule)));
        Assert.Equal(["表紙.jpg"], plan.Copies.Select(c => c.Path));
        Assert.Empty(plan.Different);
        Assert.Empty(plan.Extras);

        var result = library.RunMirror(library.PlanMirror(pair));

        Assert.Equal((1, 1, 0, 0, 0), (result.Renamed, result.Copied, result.Replaced, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.False(Directory.Exists(TrashRoot));
    }

    /// <summary>
    /// 2026-11-20 段階④: ファイル ID が同じでも、前回から中身が変わったもの（大きさ・日時が記録と違う）は移さない。バックアップ元で変えたもの・
    /// バックアップ先で変わったもののどちらも。ファイル ID を使えないドライブ（NTFS でない）では記録を残さず、規則 3〜6 だけで突き合わせる。
    /// </summary>
    [Fact]
    public void Plan_MovesByFileIdOnlyWhenNeitherSideChangedSinceTheLastRun()
    {
        var ids = new FakeFileIds();
        var library = NewLibrary(fileIds: ids);
        Write(Path.Combine(_source, "a.bin"), Big(1));
        Write(Path.Combine(_source, "b.bin"), Big(2));
        File.SetLastWriteTimeUtc(Path.Combine(_source, "b.bin"), DateTime.UtcNow.AddHours(-1));
        Write(Path.Combine(_source, "c.bin"), Big(3));
        File.SetLastWriteTimeUtc(Path.Combine(_source, "c.bin"), DateTime.UtcNow.AddHours(-2));
        Assert.Null(library.AddMirrorPair(_source, _target));
        var pair = library.GetMirrorPairs().Single();
        Assert.Equal(3, library.RunMirror(library.PlanMirror(pair)).Copied);
        var store = new CatalogStore(_database);
        var history = store.GetMirrorFiles(pair.Id)!;
        Assert.Equal(FakeFileIds.FirstSerial, history.VolumeSerial);
        Assert.Equal(["a.bin", "b.bin", "c.bin"], history.Files.Select(f => f.Path).Order(StringComparer.Ordinal));

        ids.Move(Path.Combine(_source, "a.bin"), Path.Combine(_source, "a.dat"));
        File.WriteAllBytes(Path.Combine(_source, "a.dat"), Big(4)); // バックアップ元で中身を変えた（大きさは同じ）
        File.SetLastWriteTimeUtc(Path.Combine(_source, "a.dat"), DateTime.UtcNow.AddMinutes(-30));
        ids.Move(Path.Combine(_source, "b.bin"), Path.Combine(_source, "b.dat"));
        File.WriteAllBytes(Path.Combine(_target, "b.bin"), Big(5)); // バックアップ先のものが変わった
        ids.Move(Path.Combine(_source, "c.bin"), Path.Combine(_source, "c.dat"));

        var plan = library.PlanMirror(pair).Plan!;
        Assert.Equal([("c.bin", "c.dat", 2)], plan.Renames.Select(r => (r.From, r.To, r.Rule)));
        Assert.Equal(["a.dat", "b.dat"], plan.Copies.Select(c => c.Path).Order(StringComparer.Ordinal));

        ids.Serial = null; // NTFS でない: ファイル ID を読まず、記録も消す
        var withoutIds = library.PlanMirror(pair);
        Assert.Empty(withoutIds.Plan!.Renames);
        library.RunMirror(withoutIds);
        Assert.Null(store.GetMirrorFiles(pair.Id));
        Assert.Equal(Tree(_source), Backup());
    }

    /// <summary>
    /// 2026-11-20 段階④: 記録するのは、行ったあとでバックアップ先と同じになったものだけ（できなかったものは入れない）。中止したときは前の記録のまま。
    /// 組を外すと記録も消える。
    /// </summary>
    [Fact]
    public void Run_RemembersOnlyTheFilesItCompleted_AndKeepsTheLastRecordWhenCancelled()
    {
        var ids = new FakeFileIds();
        var library = NewLibrary(fileIds: ids);
        Write(Path.Combine(_source, "a.sav"), [1]);
        Write(Path.Combine(_source, "b.sav"), [2, 2]);
        Write(Path.Combine(_target, "b.sav"), [9]); // 中身が違う（置き換える）
        Assert.Null(library.AddMirrorPair(_source, _target));
        var pair = library.GetMirrorPairs().Single();
        var store = new CatalogStore(_database);

        MirrorResult result;
        using (new FileStream(Path.Combine(_target, "b.sav"), FileMode.Open, FileAccess.Read, FileShare.Read)) // 古い方を動かせない
            result = library.RunMirror(library.PlanMirror(pair));

        Assert.Equal((1, 0, 1), (result.Copied, result.Replaced, result.Failed));
        Assert.Equal(["a.sav"], store.GetMirrorFiles(pair.Id)!.Files.Select(f => f.Path));

        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            Assert.True(library.RunMirror(library.PlanMirror(pair), null, cancel.Token).Cancelled);
        }
        Assert.Equal(["a.sav"], store.GetMirrorFiles(pair.Id)!.Files.Select(f => f.Path));

        var again = library.RunMirror(library.PlanMirror(pair));
        Assert.Equal((0, 1, 0), (again.Copied, again.Replaced, again.Failed));
        Assert.Equal(["a.sav", "b.sav"], store.GetMirrorFiles(pair.Id)!.Files.Select(f => f.Path).Order(StringComparer.Ordinal));

        library.RemoveMirrorPair(pair.Id);
        Assert.Null(store.GetMirrorFiles(pair.Id));
    }

    /// <summary>
    /// 2026-11-20 段階④: 本物のファイル ID（NTFS。この PC の一時フォルダー）。名前を変えても・同じドライブの別のフォルダーへ移しても同じ ID のまま。
    /// フォルダーは入れない。1 回で読みきれない数のファイルも全部読む。
    /// </summary>
    [Fact]
    public void WindowsFileIdReader_KeepsTheIdOfAFileRenamedOrMovedOnTheSameDrive()
    {
        var reader = new WindowsFileIdReader();
        var folder = Directory.CreateDirectory(_temp.Combine("ファイル ID")).FullName;
        Write(Path.Combine(folder, "a.txt"), [1]);
        Write(Path.Combine(folder, "b.txt"), [2]);
        Directory.CreateDirectory(Path.Combine(folder, "下"));
        Assert.NotNull(reader.VolumeSerial(folder)); // 一時フォルダーのドライブが NTFS であること

        var before = reader.ReadFolder(folder)!;
        Assert.Equal(["a.txt", "b.txt"], before.Keys.Order(StringComparer.Ordinal));
        Assert.NotEqual(before["a.txt"], before["B.TXT"]); // 名前の大文字小文字は区別しない
        Assert.DoesNotContain(0L, before.Values);

        File.Move(Path.Combine(folder, "a.txt"), Path.Combine(folder, @"下\名前を変えた.dat"));
        Assert.Equal(before["a.txt"], reader.ReadFolder(Path.Combine(folder, "下"))!["名前を変えた.dat"]);
        Assert.Equal(["b.txt"], reader.ReadFolder(folder)!.Keys);
        Assert.Null(reader.ReadFolder(Path.Combine(folder, "ない")));

        var many = Directory.CreateDirectory(Path.Combine(folder, "多い")).FullName;
        for (var i = 0; i < 1200; i++)
            File.WriteAllBytes(Path.Combine(many, $"ファイル_{i:D4}_読みきれない数を作るための長めの名前.txt"), []);
        var all = reader.ReadFolder(many)!;
        Assert.Equal(1200, all.Count);
        Assert.Equal(1200, all.Values.Distinct().Count());
    }

    [Fact]
    public void Run_MatchesTheCaseOfRenamedNames()
    {
        Write(Path.Combine(_source, @"Folder\File.sav"), [1]);
        Backed(@"Folder\File.sav", @"folder\file.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Equal(1, plan.SameFiles); // 中身は同じと見る
        Assert.Equal([("folder", "Folder"), (@"Folder\file.sav", @"Folder\File.sav")], plan.Renames.Select(r => (r.From, r.To)));
        Assert.All(plan.Renames, r => Assert.True(r.CaseOnly));

        var result = _library.RunMirror(Plan());

        Assert.Equal((2, 0), (result.Renamed, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.True(Plan().Plan!.IsInSync);
    }

    [Fact]
    public void Plan_RefusesWhenTheSourceIsEmptyOrDisconnected()
    {
        Write(Path.Combine(_target, "残す.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));

        Assert.StartsWith("バックアップ元のフォルダーが空です", Plan().Error);
        Assert.Null(Plan().Plan);

        _volumes.Volumes.RemoveAll(v => v.VolumeId == "vol-e");
        Assert.Equal("バックアップ元のドライブが接続されていません", Plan().Error);
        Assert.True(File.Exists(Path.Combine(_target, "残す.sav")));
    }

    /// <summary>
    /// 2026-11-20 段階①: ごみ箱フォルダーはバックアップ先の中なので、Windows のごみ箱がないドライブでも余りを移せる。
    /// 使用中で移せないものは消さずに残し、できなかったものとして数える（完全削除はしない）。
    /// </summary>
    [Fact]
    public void Run_MovesExtrasToTheTrashFolderWithoutTheRecycleBin_AndKeepsWhatIsInUse()
    {
        using var temp = new MirrorTests(new FakeRecycleBin { Unavailable = "このドライブにはごみ箱がありません" });
        Write(Path.Combine(temp._source, "a.sav"), [1]);
        Write(Path.Combine(temp._target, "要らない.sav"), [2]);
        Write(Path.Combine(temp._target, "使用中.sav"), [3]);
        Assert.Null(temp._library.AddMirrorPair(temp._source, temp._target));

        MirrorResult result;
        using (new FileStream(Path.Combine(temp._target, "使用中.sav"), FileMode.Open, FileAccess.Read, FileShare.Read)) // 名前を変えられない
            result = temp._library.RunMirror(temp.Plan());

        Assert.Equal((1, 1, 1), (result.Copied, result.Recycled, result.Failed));
        Assert.Contains("ごみ箱フォルダーへ移せませんでした", result.Errors.Single());
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(temp.TrashRun(), "要らない.sav")));
        Assert.True(File.Exists(Path.Combine(temp._target, "使用中.sav"))); // 移せなければ元の場所に残す
        Assert.Empty(temp._recycleBin.Recycled);
    }

    /// <summary>
    /// 2026-11-23 ユーザー希望「バックアップで削除したとき、.mediatrash に入れずゴミ箱に入れて」: ごみ箱が使えるドライブでは、
    /// バックアップ元にないもの・置き換えた古い方を、終わったあと Windows のごみ箱へ入れ、ごみ箱フォルダーは残さない。上限より大きいものはごみ箱フォルダーに残す。
    /// </summary>
    [Fact]
    public void Run_SendsRemovedFilesToTheWindowsRecycleBin()
    {
        var bin = new SizedRecycleBin { MaxBytes = 2 };
        using var temp = new MirrorTests(bin);
        Write(Path.Combine(temp._source, "a.sav"), [1]);
        Write(Path.Combine(temp._source, "変わった.sav"), [5, 5]);
        Write(Path.Combine(temp._target, "変わった.sav"), [0]);
        Write(Path.Combine(temp._target, @"中\要らない.sav"), [9, 9]);
        Write(Path.Combine(temp._target, "大きい.sav"), [7, 7, 7]); // ごみ箱の上限（2 バイト）より大きい
        Assert.Null(temp._library.AddMirrorPair(temp._source, temp._target));

        var result = temp._library.RunMirror(temp.Plan());

        Assert.Equal(0, result.Failed);
        Assert.Equal(2, result.RecycledToBin);
        Assert.Equal(["変わった.sav", "要らない.sav"], bin.Recycled.Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("ごみ箱の上限より大きいため", result.TrashNote);
        Assert.Equal([7, 7, 7], File.ReadAllBytes(Path.Combine(temp.TrashRun(), "大きい.sav"))); // 入らないものだけ残す
        Assert.False(File.Exists(Path.Combine(temp.TrashRun(), "変わった.sav")));
        Assert.Equal(Tree(temp._source), temp.Backup());
    }

    /// <summary>上限より大きいものは入らないごみ箱（ほかは FakeRecycleBin と同じく消す）。</summary>
    private sealed class SizedRecycleBin : IRecycleBin
    {
        public long MaxBytes { get; init; }

        public List<string> Recycled { get; } = [];

        public string? CheckAvailable(string fullPath) => null;

        public string? CheckFits(string fullPath, long bytes) => bytes > MaxBytes ? "ごみ箱の上限より大きいため" : null;

        public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths)
        {
            foreach (var path in fullPaths)
            {
                Recycled.Add(path);
                File.Delete(path);
            }
            return null;
        }
    }

    [Fact]
    public async Task Shell_AddsAMirror_ShowsTheListBeforeRunning_AndHomeBacksUpEverything()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Write(Path.Combine(_target, "要らない.sav"), [2]);
        var dialogs = new Dialogs(_source, _target) { ConfirmResults = new Queue<bool>([true, false, true]) };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();

        await shell.AddMirrorCommand.ExecuteAsync(null);
        Assert.Single(_library.GetMirrorPairs());
        shell.LoadBackups();
        var row = Assert.Single(shell.Mirrors);
        Assert.Equal(_source, row.SourceText);
        Assert.Equal("接続中", row.StateText);

        // やめると何も変えない
        await shell.RunMirrorCommand.ExecuteAsync(row);
        Assert.Equal("完全バックアップをやめました", shell.StatusText);
        Assert.Contains(dialogs.LastDetails, d => d.Contains("ごみ箱フォルダーへ　要らない.sav", StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails, d => d.Contains("コピー　a.sav", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(_target, "要らない.sav")));

        // ホームの「すべてバックアップ」（バックアップ先がなく完全バックアップだけ）
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal("完全バックアップ: コピー 1 件・置き換え 0 件・ごみ箱へ 0 件・ごみ箱フォルダーに残した 1 件", shell.StatusText);
        Assert.Contains(shell.StatusDetails, l => l.Contains("このドライブにはごみ箱がありません")); // 2026-11-23: 理由は「くわしく」で見る
        Assert.Equal(Tree(_source), Backup());
        Assert.Contains(dialogs.LastDetails, d => d.Contains("ごみ箱フォルダーへ移動する 1 件（1 B）", StringComparison.Ordinal)); // 件数と大きさ

        var confirmed = dialogs.Confirmed;
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal(confirmed, dialogs.Confirmed); // 同じなら確認を出さない
        Assert.Equal("完全バックアップ: バックアップ先はバックアップ元と同じです", shell.StatusText);
    }

    /// <summary>
    /// 2026-11-20 段階③: 確認の画面に、移す件数と、移すのでコピーせずに済む大きさを出す（新しい方式で初めて本物を回す前に確かめる）。
    /// 移すものは 1 件ずつ、どの規則で決めたかを添える。作るフォルダーの中の写すものはフォルダーごとにまとめる。
    /// </summary>
    [Fact]
    public async Task Shell_ShowsWhatItMovesAndHowMuchItAvoidsCopying()
    {
        Write(Path.Combine(_source, @"新しい名前\1.sav"), [1]);
        Write(Path.Combine(_source, @"新しい名前\2.sav"), [2, 2]);
        Backed(@"新しい名前\1.sav", @"古い名前\1.sav");
        Backed(@"新しい名前\2.sav", @"古い名前\2.sav");
        Write(Path.Combine(_source, "改名.sav"), [3, 3, 3]);
        Backed("改名.sav", "前の名前.sav");
        Write(Path.Combine(_source, @"増えた\a.sav"), new byte[2_048]);
        Write(Path.Combine(_source, @"増えた\中\b.sav"), new byte[1_024]);
        var dialogs = new Dialogs { ConfirmResults = new Queue<bool>([false]) };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        Assert.Null(_library.AddMirrorPair(_source, _target));
        shell.Reload();

        await shell.BackupEverythingCommand.ExecuteAsync(null);

        Assert.Equal("完全バックアップをやめました", shell.StatusText);
        // 2026-11-20 ユーザー指摘「移すとか写す（違い何？）」: 「コピーする」と「バックアップ先の中で移動する」を別の行にし、件数・大きさ・説明を添える
        var pair = Assert.Single(dialogs.LastMirror!.Pairs);
        Assert.Equal([MirrorAction.Copy, MirrorAction.Move, MirrorAction.Folder], pair.Rows.Select(r => r.Action));
        var copy = pair.Rows[0];
        Assert.Equal(("コピーする", "2 件", (string?)"3.0 KB"), (copy.Label, copy.Count, copy.Amount));
        var move = pair.Rows[1];
        Assert.Equal(("バックアップ先の中で移動する", "2 件", (string?)"6 B"), (move.Label, move.Count, move.Amount));
        Assert.Contains("（中のファイル 3 件）", move.Explanation, StringComparison.Ordinal);
        Assert.Contains("コピーはしません", move.Explanation, StringComparison.Ordinal);
        Assert.Contains(dialogs.LastDetails, d => d.StartsWith("　コピーする 2 件（3.0 KB）・バックアップ先の中で移動する 2 件（6 B）・フォルダーを作る 2 件", StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails, d => d.StartsWith(@"　移動　古い名前\ → 新しい名前\　… フォルダーの名前が変わった・移した（中のファイル 2 件・3 B が同じ）", StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails, d => d.StartsWith("　移動　前の名前.sav → 改名.sav　… 大きさ・更新日時・拡張子が同じで、先頭・中ほど・末尾も同じ", StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails, d => d.StartsWith(@"　コピー　増えた\（フォルダーごと 2 件・3.0 KB）", StringComparison.Ordinal));
        Assert.DoesNotContain(dialogs.LastDetails, d => d.Contains(@"コピー　増えた\a.sav", StringComparison.Ordinal));
        Assert.True(Directory.Exists(Path.Combine(_target, "古い名前"))); // やめると何も変えない
    }

    /// <summary>v1.2.1: 足せなかった理由は、状態欄だけでなく画面に出す。</summary>
    [Fact]
    public async Task Shell_ShowsWhyAMirrorCannotBeAdded()
    {
        var dialogs = new Dialogs(_source, _temp.Combine("D")) { ConfirmResults = new Queue<bool>([true, true]) };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();

        await shell.AddMirrorCommand.ExecuteAsync(null);

        Assert.Empty(_library.GetMirrorPairs());
        Assert.Equal(2, dialogs.Confirmed); // 足す前の確認と、足せなかった理由
        Assert.Contains(dialogs.LastDetails, d => d.StartsWith("バックアップ先: ", StringComparison.Ordinal));
        Assert.StartsWith("完全バックアップを足せませんでした: バックアップ先にドライブのいちばん上", shell.StatusText);
    }

    /// <summary>2026-11-20 段階⑤: 除外の型（組のフォルダーからの相対パス。名前だけの型はどの階層にも、末尾の \** はフォルダー自身にも当たる）。</summary>
    [Fact]
    public void Exclusions_MatchRelativePathsByThePatternRules()
    {
        var exclusions = new BackupExclusions([@"**\Cache\**", " *.tmp ", "Thumbs.db", ".ksanhub/**/webview/**", @"\メモ.txt", @"記録\", "", "*.TMP"]);

        Assert.Equal([@"**\Cache\**", "*.tmp", "Thumbs.db", @".ksanhub\**\webview\**", @"\メモ.txt", @"記録\"], exclusions.Patterns);
        string[] excluded = ["Cache", @"a\b\cache\x.bin", "書きかけ.TMP", @"a\書きかけ.tmp", @"a\Thumbs.db", @".ksanhub\Kiln\webview",
            @".ksanhub\Kiln\webview\EBWebView\x.dat", "メモ.txt", "記録", @"a\記録\b.sav"];
        string[] kept = [@"a\Cached\x.bin", "x.tmp2", @".ksanhub\Kiln\settings.json", @"a\.ksanhub\Kiln\webview\x", @"a\メモ.txt", "記録.sav"];
        Assert.All(excluded, p => Assert.True(exclusions.Excludes(p), p));
        Assert.All(kept, p => Assert.False(exclusions.Excludes(p), p));
        Assert.True(BackupExclusions.None.IsEmpty);
        Assert.Equal(["*.tmp", "Thumbs.db"], BackupExclusions.Parse("*.tmp\r\n\r\n Thumbs.db \r\n*.tmp"));
        Assert.Null(BackupExclusions.Validate("*.tmp\r\n\r\n" + @"**\Cache\**"));
        Assert.Equal("2 行目: ドライブ名（:）は書けません。組のフォルダーからの相対パスで書きます", BackupExclusions.Validate("*.tmp\n" + @"D:\写し\*.tmp"));
        Assert.StartsWith("1 行目: 「.」「..」", BackupExclusions.Validate(@"..\外"));
        Assert.StartsWith(@"1 行目: \\ で始まる場所", BackupExclusions.Validate(@"\\サーバー\共有"));
    }

    /// <summary>
    /// 2026-11-20 段階⑤: 除外の型に当たるものは、両側とも比べない・写さない・ごみ箱フォルダーへ移さない（バックアップ先にあるものは残す）。
    /// 中に除外したものがあるバックアップ先だけのフォルダーは、フォルダーごとは移さず、除外していないものだけを移す。照合もしない。
    /// </summary>
    [Fact]
    public void Run_LeavesExcludedItemsAloneOnBothSides()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Write(Path.Combine(_source, "書きかけ.tmp"), [2]);
        Write(Path.Combine(_source, @"作品\Cache\縮小.bin"), [3]);
        Write(Path.Combine(_source, @"作品\本体.sav"), [4]);
        Backed(@"作品\本体.sav", @"作品\本体.sav");
        Write(Path.Combine(_target, @"作品\Cache\古い縮小.bin"), [5]);
        Write(Path.Combine(_target, "前の書きかけ.tmp"), [6]);
        Write(Path.Combine(_target, @"消した作品\Cache\縮小.bin"), [7]);
        Write(Path.Combine(_target, @"消した作品\本体.sav"), [8]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        _library.SetMirrorExcludes(_library.GetMirrorPairs().Single().Id, [@"**\Cache\**", "*.tmp", "*.TMP", " "]);
        var pair = _library.GetMirrorPairs().Single();
        Assert.Equal([@"**\Cache\**", "*.tmp"], pair.Excludes);

        var preview = Plan();
        var plan = preview.Plan!;
        Assert.Equal(["a.sav"], plan.Copies.Select(c => c.Path));
        Assert.Equal([@"消した作品\本体.sav"], plan.Extras.Select(e => e.Path)); // フォルダーごとではなく、除外していないものだけ
        Assert.Equal(1, plan.SameFiles);
        Assert.Empty(plan.Folders); // 作品\Cache は作らない

        var result = _library.RunMirror(preview);

        Assert.Equal((1, 0, 1, 0), (result.Copied, result.Replaced, result.Recycled, result.Failed));
        Assert.False(File.Exists(Path.Combine(_target, "書きかけ.tmp"))); // 写さない
        Assert.False(File.Exists(Path.Combine(_target, @"作品\Cache\縮小.bin")));
        Assert.True(File.Exists(Path.Combine(_target, @"作品\Cache\古い縮小.bin"))); // バックアップ先にあるものは残す
        Assert.True(File.Exists(Path.Combine(_target, "前の書きかけ.tmp")));
        Assert.True(File.Exists(Path.Combine(_target, @"消した作品\Cache\縮小.bin")));
        Assert.False(File.Exists(Path.Combine(_target, @"消した作品\本体.sav")));
        Assert.Equal([8], File.ReadAllBytes(Path.Combine(TrashRun(), @"消した作品\本体.sav")));
        Assert.True(Plan().Plan!.IsInSync); // 次も、除外したものは比べない

        // 照合も、除外したものは読まない
        Assert.Equal(["a.sav", @"作品\本体.sav"], _library.PlanMirrorVerify(pair).Files.Select(f => f.Path));
    }

    /// <summary>
    /// 2026-11-20 段階⑤: 「すべてバックアップ」では、バックアップ先のドライブが同じ組をまとめて比べる。ある組のバックアップ元から別の組のバックアップ元へ移した
    /// フォルダー・ファイルは、コピーせずにバックアップ先の中で移す（置き場を共有する）。確認の画面には、移す元を別の組のバックアップ先の場所で出す。
    /// 実行の記録は組ごと、ごみ箱フォルダーも組ごと（それぞれのバックアップ先の中）。
    /// </summary>
    [Fact]
    public async Task BackupEverything_MovesWhatWasMovedBetweenPairsInsteadOfCopyingIt()
    {
        var otherSource = Directory.CreateDirectory(_temp.Combine("E", "架空の別のセーブ")).FullName;
        var otherTarget = Directory.CreateDirectory(_temp.Combine("D", "写し", "架空の別のセーブ")).FullName;
        // 1 つ目の組から 2 つ目の組へ移したフォルダー（中のファイルが全部同じ: 規則 3）とファイル（名前・大きさ・更新日時が同じ: 規則 4）
        Write(Path.Combine(otherSource, @"移した作品\1.sav"), Big(1));
        Write(Path.Combine(otherSource, @"移した作品\2.sav"), Big(2));
        Write(Path.Combine(otherSource, "移したセーブ.sav"), Big(3));
        foreach (var name in new[] { @"移した作品\1.sav", @"移した作品\2.sav", "移したセーブ.sav" })
        {
            Write(Path.Combine(_target, name), File.ReadAllBytes(Path.Combine(otherSource, name)));
            File.SetLastWriteTimeUtc(Path.Combine(_target, name), File.GetLastWriteTimeUtc(Path.Combine(otherSource, name)));
        }
        Write(Path.Combine(_source, "残る.sav"), [9]);
        Backed("残る.sav", "残る.sav");
        Write(Path.Combine(_target, "要らない.sav"), [8]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        Assert.Null(_library.AddMirrorPair(otherSource, otherTarget));
        var copied = new List<string>();
        var library = NewLibrary(afterFileCopied: copied.Add);
        var dialogs = new Dialogs { ConfirmResults = new Queue<bool>([true]) };
        var shell = TestShell.Flat(new ShellViewModel(library, new Opener(), dialogs));
        shell.Reload();

        await shell.BackupEverythingCommand.ExecuteAsync(null);

        Assert.Contains(dialogs.LastDetails, d => d.StartsWith($@"　移動　{Path.Combine(_target, "移した作品")}\ → 移した作品\　… フォルダーの名前が変わった・移した", StringComparison.Ordinal)
            && d.EndsWith("（別の組のバックアップ先から移動する）", StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails, d => d == $"　移動　{Path.Combine(_target, "移したセーブ.sav")} → 移したセーブ.sav　… 名前・大きさ・更新日時が同じ（別の組のバックアップ先から移動する）");
        Assert.DoesNotContain(dialogs.LastDetails, d => d.Contains("ごみ箱フォルダーへ　移した", StringComparison.Ordinal) || d.Contains("コピー　移した", StringComparison.Ordinal));
        Assert.Equal("完全バックアップ: コピー 0 件・置き換え 0 件・ごみ箱へ 0 件・ごみ箱フォルダーに残した 1 件", shell.StatusText);
        Assert.Contains("バックアップ先の中で移動した 2 件", shell.StatusDetails);
        Assert.Empty(copied); // コピーしない
        Assert.Equal(Tree(_source), Backup());
        Assert.Equal(Tree(otherSource), Tree(otherTarget));
        Assert.Equal([8], File.ReadAllBytes(Path.Combine(TrashRun(), "要らない.sav")));
        Assert.False(Directory.Exists(Path.Combine(otherTarget, BackupSync.TrashFolderName))); // 移すものがなかった組には作らない
        var runs = _library.GetMirrorRuns();
        Assert.All(_library.GetMirrorPairs(), p => Assert.Equal(BackupRun.Done, runs[p.Id].State));
    }

    /// <summary>
    /// 2026-11-20 段階⑤: 組をまたいで名前も変えたもの（同じドライブのバックアップ元の間で移した）は、前回のファイル ID で見つけて移す
    /// （規則 2。ID はボリュームのシリアル番号と組にして引く）。まとめて比べた計画は、組ごとの RunMirror では行わない。
    /// </summary>
    [Fact]
    public void PlanMirrors_FindsAFileMovedToAnotherPairAndRenamed_ByItsFileId()
    {
        var ids = new FakeFileIds();
        var library = NewLibrary(fileIds: ids);
        var otherSource = Directory.CreateDirectory(_temp.Combine("E", "架空の別のセーブ")).FullName;
        var otherTarget = Directory.CreateDirectory(_temp.Combine("D", "写し", "架空の別のセーブ")).FullName;
        Write(Path.Combine(_source, "録画.ts"), Big(1));
        Write(Path.Combine(_source, "残る.sav"), [1]);
        Write(Path.Combine(otherSource, "前からある.sav"), [2]);
        Assert.Null(library.AddMirrorPair(_source, _target));
        Assert.Null(library.AddMirrorPair(otherSource, otherTarget));
        Assert.Equal(3, library.RunMirrorGroup(Assert.Single(library.PlanMirrors(library.GetMirrorPairs()).Groups)).Copied);

        ids.Move(Path.Combine(_source, "録画.ts"), Path.Combine(otherSource, @"まとめ\番組.mp4"));
        var batch = library.PlanMirrors(library.GetMirrorPairs());

        var other = batch.Previews.Single(p => p.SourceFolder == otherSource);
        var move = Assert.Single(other.Plan!.Renames);
        Assert.Equal(("録画.ts", @"まとめ\番組.mp4", 2, (string?)_target), (move.From, move.To, move.Rule, move.FromFolder));
        Assert.Empty(other.Plan.Copies);
        Assert.Empty(batch.Previews.Single(p => p.SourceFolder == _source).Plan!.Extras);
        Assert.Equal("ほかの組とまとめて比べた計画です（まとめて行ってください）", Assert.Single(library.RunMirror(other).Errors));

        var progress = new Collect();
        var result = library.RunMirrorGroup(Assert.Single(batch.Groups), progress);

        Assert.Equal((1, 0, 0, 0), (result.Renamed, result.Copied, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Backup());
        Assert.Equal(Tree(otherSource), Tree(otherTarget));
        Assert.All(library.PlanMirrors(library.GetMirrorPairs()).Previews, p => Assert.True(p.Plan!.IsInSync));
        // 進み具合には、組の番号ではなくバックアップ先のフォルダーの名前から出す
        Assert.Contains(progress.Reports, r => r.Current == @"架空の別のセーブ\まとめ\番組.mp4");
        Assert.DoesNotContain(progress.Reports, r => r.Current?.StartsWith(@"1\", StringComparison.Ordinal) == true);
    }

    /// <summary>
    /// 2026-11-20 段階⑤: まとめて比べても、バックアップ元が空なのにバックアップ先のものをごみ箱フォルダーへ移すことになる組は行わない（ほかの組は行う）。
    /// 行わない組のバックアップ先のものは、ほかの組へ移さない（そのまま残し、ほかの組には写す）。
    /// </summary>
    [Fact]
    public void PlanMirrors_RefusesOnlyThePairWhoseSourceIsEmpty_AndDoesNotTakeItsBackup()
    {
        var otherSource = Directory.CreateDirectory(_temp.Combine("E", "架空の別のセーブ")).FullName;
        var otherTarget = Directory.CreateDirectory(_temp.Combine("D", "写し", "架空の別のセーブ")).FullName;
        Write(Path.Combine(otherSource, "移したセーブ.sav"), [1, 2, 3]);
        Write(Path.Combine(_target, "移したセーブ.sav"), [1, 2, 3]);
        File.SetLastWriteTimeUtc(Path.Combine(_target, "移したセーブ.sav"), File.GetLastWriteTimeUtc(Path.Combine(otherSource, "移したセーブ.sav")));
        Write(Path.Combine(_target, "残す.sav"), [4]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        Assert.Null(_library.AddMirrorPair(otherSource, otherTarget));

        var batch = _library.PlanMirrors(_library.GetMirrorPairs());

        var first = batch.Previews.Single(p => p.SourceFolder == _source);
        Assert.StartsWith("バックアップ元のフォルダーが空です", first.Error);
        Assert.Null(first.Plan);
        var other = batch.Previews.Single(p => p.SourceFolder == otherSource);
        Assert.Equal(["移したセーブ.sav"], other.Plan!.Copies.Select(c => c.Path)); // 行わない組のバックアップ先からは移さない
        Assert.Empty(other.Plan.Renames);
        var group = Assert.Single(batch.Groups);
        Assert.Equal([other], group.Members);

        var result = _library.RunMirrorGroup(group);

        Assert.Equal((1, 0, 0, 0), (result.Copied, result.Renamed, result.Recycled, result.Failed));
        Assert.Equal(Tree(otherSource), Tree(otherTarget));
        Assert.True(File.Exists(Path.Combine(_target, "移したセーブ.sav")));
        Assert.True(File.Exists(Path.Combine(_target, "残す.sav")));
        Assert.False(_library.GetMirrorRuns().ContainsKey(first.Pair.Id)); // 行わなかった組の記録は残さない
    }

    /// <summary>2026-11-20 段階⑤: 行の「除外…」で、組の除外の型を 1 行に 1 つ書く（例をクリックで足せる。書けない型は保存できない）。行に今の型を出す。</summary>
    [Fact]
    public async Task Shell_EditsTheExclusionsOfAPair()
    {
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var dialogs = new Dialogs { LinesResults = new Queue<string?>([" *.tmp \r\n\r\n" + @"**\Cache\**" + "\r\n*.tmp", null, ""]) };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();
        shell.LoadBackups();
        Assert.False(Assert.Single(shell.Mirrors).HasExcludes);

        await shell.EditMirrorExcludesCommand.ExecuteAsync(shell.Mirrors[0]);

        Assert.Equal("除外の設定", dialogs.LinesHeading);
        Assert.Equal("", dialogs.LinesInitial);
        Assert.Equal(BackupExclusions.Examples, dialogs.LinesExamples);
        Assert.NotNull(dialogs.LinesValidate!(@"D:\写し\*.tmp"));
        Assert.Equal(["*.tmp", @"**\Cache\**"], _library.GetMirrorPairs().Single().Excludes);
        Assert.Equal("完全バックアップの除外を 2 件にしました（次に行う・照合するときから使います）", shell.StatusText);
        var row = Assert.Single(shell.Mirrors);
        Assert.True(row.HasExcludes);
        Assert.Equal(@"除外 2 件: *.tmp　**\Cache\**", row.ExcludesText);

        // キャンセルすると変えない。開くと今の型が入っている
        await shell.EditMirrorExcludesCommand.ExecuteAsync(row);
        Assert.Equal("*.tmp" + Environment.NewLine + @"**\Cache\**", dialogs.LinesInitial);
        Assert.Equal(2, _library.GetMirrorPairs().Single().Excludes.Count);

        // 空にすると除外をなくす
        await shell.EditMirrorExcludesCommand.ExecuteAsync(shell.Mirrors[0]);
        Assert.Empty(_library.GetMirrorPairs().Single().Excludes);
        Assert.False(Assert.Single(shell.Mirrors).HasExcludes);
        Assert.StartsWith("完全バックアップの除外をなくしました", shell.StatusText);
    }

    /// <summary>同じスレッドで受け取る進み具合（Progress は別のスレッドに送るので、テストでは順番が崩れる）。</summary>
    private sealed class Collect : IProgress<BackupCopyProgress>
    {
        public List<BackupCopyProgress> Reports { get; } = [];

        public Action<BackupCopyProgress>? OnReport { get; init; }

        public void Report(BackupCopyProgress value)
        {
            Reports.Add(value);
            OnReport?.Invoke(value);
        }
    }

    /// <summary>
    /// v1.3.0（2026-11-06 ユーザー希望「バックアップの進捗が分かるようにしたい」）: 完全バックアップは、ファイルの数と大きさで進み具合を報告する
    /// （ごみ箱へ移すものは大きさ 0）。最後は全部済んだ数と大きさ。大きさは減らない。
    /// </summary>
    [Fact]
    public void Run_ReportsFilesAndBytesUntilEverythingIsDone()
    {
        Write(Path.Combine(_source, "a.sav"), new byte[300_000]);
        Write(Path.Combine(_source, @"中\b.sav"), new byte[5]);
        Write(Path.Combine(_source, "変わった.sav"), [1, 2, 3]);
        Write(Path.Combine(_target, "変わった.sav"), [9]);
        Write(Path.Combine(_target, "要らない.sav"), [9]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var collect = new Collect();

        var result = _library.RunMirror(Plan(), collect);

        Assert.False(result.Cancelled);
        var last = collect.Reports[^1];
        Assert.Equal((4, 4, 300_008L, 300_008L, (string?)null), (last.DoneFiles, last.TotalFiles, last.DoneBytes, last.TotalBytes, last.Current));
        Assert.Equal((300_008L, true, 600_016L, 600_016L), (last.CheckedBytes, last.ChecksCopies, last.DoneWork, last.TotalWork)); // 照合の読み直しも数える
        Assert.Contains(collect.Reports, r => r.Current == "要らない.sav");
        Assert.Contains(collect.Reports, r => r.Current == "a.sav" && r.DoneBytes > 0 && r.DoneBytes < 300_008); // 1 つのファイルの途中も
        Assert.Contains(collect.Reports, r => r.Current == "a.sav" && r.Phase == "照合しています" && r.CheckedBytes > 0);
        Assert.Contains(collect.Reports, r => r.Current == "a.sav" && r.Phase?.StartsWith("書き込みを確定しています", StringComparison.Ordinal) == true);
        Assert.True(collect.Reports.Zip(collect.Reports.Skip(1)).All(p => p.First.DoneBytes <= p.Second.DoneBytes));
        Assert.True(collect.Reports.Zip(collect.Reports.Skip(1)).All(p => p.First.DoneWork <= p.Second.DoneWork));
        // 余りは最後に動く（写すものを先に済ませる）
        var order = collect.Reports.Select(r => r.Current).OfType<string>().Distinct().ToList();
        Assert.Equal("要らない.sav", order[^1]);
    }

    /// <summary>
    /// 2026-11-20 段階①: 写し終えたあとの書き込みの確定と照合の読み直しの間も、進み具合が届く（前は写し終えると止まって見えた。
    /// 500 GB のフォルダーなら照合だけで 1 時間以上）。大きなファイルは 1 MB ごとに照合した大きさが増える。
    /// </summary>
    [Fact]
    public void Run_ReportsProgressWhileFlushingAndVerifyingTheCopy()
    {
        const int size = 2_500_000; // 1 MB ごとに読むので、照合の途中の報告が 2 回以上ある
        Write(Path.Combine(_source, "大きい.sav"), Enumerable.Range(0, size).Select(i => (byte)i).ToArray());
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var collect = new Collect();

        var result = _library.RunMirror(Plan(), collect);

        Assert.Equal((1, 0), (result.Copied, result.Failed));
        var verifying = collect.Reports.Where(r => r.Phase == "照合しています").ToList();
        Assert.True(verifying.Select(r => r.CheckedBytes).Distinct().Count(b => b > 0 && b < size) >= 2, "照合の途中の報告");
        Assert.All(verifying, r => Assert.Equal(size, r.DoneBytes)); // 写し終えてから照合する
        Assert.All(verifying, r => Assert.Equal("大きい.sav", r.Current));
        Assert.Contains(collect.Reports, r => r.Phase == $"書き込みを確定しています（{MoveExecutor.FormatBytes(size)} / {MoveExecutor.FormatBytes(size)}）");
        var last = collect.Reports[^1];
        Assert.Equal((size * 2L, size * 2L), (last.DoneWork, last.TotalWork));
    }

    /// <summary>v1.3.0: 中止すると、いま写しているものを片付けて止める。写し終えたものは残し、途中のコピーは残さない。</summary>
    [Fact]
    public void Run_StopsWhenCancelled_LeavingNoPartialCopies()
    {
        Write(Path.Combine(_source, "1.sav"), [1]);
        Write(Path.Combine(_source, "2.sav"), new byte[2_000_000]);
        Write(Path.Combine(_source, "3.sav"), [3]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        using var cancel = new CancellationTokenSource();
        var collect = new Collect { OnReport = p => { if (p.Current == "2.sav" && p.DoneBytes > 1) cancel.Cancel(); } };

        var result = _library.RunMirror(Plan(), collect, cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal((1, 0), (result.Copied, result.Failed)); // 中止は失敗に数えない
        Assert.True(File.Exists(Path.Combine(_target, "1.sav")));
        Assert.False(File.Exists(Path.Combine(_target, "2.sav")));
        Assert.False(File.Exists(Path.Combine(_target, "3.sav")));
        Assert.Empty(Partials());
        Assert.True(File.Exists(Path.Combine(_source, "2.sav")));

        // もう一度行うと、残りだけを写して終わる
        var again = Plan().Plan!;
        Assert.Equal(["2.sav", "3.sav"], again.Copies.Select(c => c.Path));
        Assert.Equal((2, 0), (_library.RunMirror(Plan()).Copied, Plan().Plan!.Copies.Count));
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>
    /// 2026-11-20 段階①: 照合の途中で中止しても止まる（前は 1 つのファイルを読み終えるまで止まらなかった）。途中のコピーは残さない。
    /// 置き換えの途中で中止したときは、バックアップ先の古い方をそのまま残す（新しい方の照合が済むまで動かさない）。
    /// </summary>
    [Fact]
    public void Run_StopsWhileVerifying_KeepingTheOldVersionOfAReplacement()
    {
        Write(Path.Combine(_source, "変わった.sav"), new byte[3_000_000]);
        Write(Path.Combine(_target, "変わった.sav"), [7]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        using var cancel = new CancellationTokenSource();
        var collect = new Collect { OnReport = p => { if (p.Phase == "照合しています" && p.CheckedBytes > 0) cancel.Cancel(); } };

        var result = _library.RunMirror(Plan(), collect, cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal((0, 0), (result.Replaced, result.Failed));
        Assert.Equal([7], File.ReadAllBytes(Path.Combine(_target, "変わった.sav"))); // 古い方はそのまま
        Assert.Empty(Partials());
        Assert.False(Directory.Exists(TrashRoot));
        Assert.True(collect.Reports.Last(r => r.Phase == "照合しています").CheckedBytes < 3_000_000); // 読み終える前に止まった

        var again = _library.RunMirror(Plan());
        Assert.Equal((1, 0), (again.Replaced, again.Failed));
        Assert.Equal(Tree(_source), Backup());
        Assert.Equal([7], File.ReadAllBytes(Path.Combine(TrashRun(), "変わった.sav")));
    }

    /// <summary>
    /// 2026-11-20 段階①: 中身が違うものは「新しい方を一時の名前で写して照合 → 古い方をごみ箱フォルダーへ → 付け替える」。
    /// 写している間・照合している間は、バックアップ先に古い方が残っている（どちらの版もない時間を作らない）。
    /// </summary>
    [Fact]
    public void Run_ReplacesADifferentFileOnlyAfterTheNewCopyIsWritten()
    {
        Write(Path.Combine(_source, @"中\変わった.sav"), [5, 5, 5]);
        Write(Path.Combine(_target, @"中\変わった.sav"), [0]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var seen = new List<byte[]>();
        var library = NewLibrary(afterFileCopied: _ => seen.Add(File.ReadAllBytes(Path.Combine(_target, @"中\変わった.sav"))));

        var result = library.RunMirror(Plan());

        Assert.Equal((1, 0), (result.Replaced, result.Failed));
        Assert.Equal([0], Assert.Single(seen)); // 写し終えたときも、古い方がまだある
        Assert.Equal([5, 5, 5], File.ReadAllBytes(Path.Combine(_target, @"中\変わった.sav")));
        Assert.Equal([0], File.ReadAllBytes(Path.Combine(TrashRun(), @"中\変わった.sav")));
        Assert.Empty(Partials());
    }

    /// <summary>
    /// 2026-11-20 段階①: 余り（バックアップ元にないもの）は最後に動く。写している間は、まだバックアップ先の元の場所にある
    /// （途中で止めても、バックアップ先から先に消えるものがない。あとの段階で、余りの中の同じファイルを移して使い回すため）。
    /// </summary>
    [Fact]
    public void Run_MovesExtrasLast()
    {
        Write(Path.Combine(_source, "新しい.sav"), [1]);
        Write(Path.Combine(_target, "要らない.sav"), [2]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var stillThere = new List<bool>();
        var library = NewLibrary(afterFileCopied: _ => stillThere.Add(File.Exists(Path.Combine(_target, "要らない.sav"))));

        var result = library.RunMirror(Plan());

        Assert.Equal((1, 1, 0), (result.Copied, result.Recycled, result.Failed));
        Assert.True(Assert.Single(stillThere));
        Assert.False(File.Exists(Path.Combine(_target, "要らない.sav")));
        Assert.True(File.Exists(Path.Combine(TrashRun(), "要らない.sav")));
    }

    /// <summary>
    /// 2026-11-20 段階①: コピーの途中でアプリが落ちた（強制終了）ときに残る途中のコピーは、次に比べる前にジャーナルと照らして消す
    /// （前は残ったままで、次の実行で同じもののコピーが「前回の途中のコピーがあります」で毎回失敗した）。次の実行は最後まで通る。
    /// </summary>
    [Fact]
    public void Plan_CleansUpACopyLeftByACrash_AndTheNextRunFinishes()
    {
        Write(Path.Combine(_source, @"フォルダー\1.sav"), [1]);
        Write(Path.Combine(_source, @"フォルダー\2.sav"), [2]);
        Write(Path.Combine(_source, "a.sav"), [3]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var crashing = NewLibrary(afterFileCopied: _ => throw new InvalidOperationException("強制終了のまね"));

        Assert.Throws<InvalidOperationException>(() => crashing.RunMirror(Plan()));
        Assert.NotEmpty(Partials()); // 落ちると途中のコピーが残る
        Assert.Contains(JournalRecovery.Find(_journal), o => o.CanCleanUp);

        var preview = Plan();
        Assert.Empty(Partials()); // 比べる前に片付けた
        Assert.Empty(preview.Plan!.Partials);
        Assert.DoesNotContain(_library.FindInterrupted(), o => o.CanCleanUp); // 「途中で止まった操作」からも外れる

        var result = _library.RunMirror(preview);
        Assert.Equal((3, 0), (result.Copied, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>
    /// 2026-11-20 段階①: ジャーナルに残っていない途中のコピー（「途中で止まった操作」で「確認した」を押した・ジャーナルを消したなど）も、
    /// 比べたときに見つけ、確認の画面に出し、行う最初に消す（ファイルもフォルダーも）。
    /// </summary>
    [Fact]
    public void Run_RemovesLeftoverPartialCopiesTheJournalDoesNotKnow()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Write(Path.Combine(_source, @"フォルダー\b.sav"), [2]);
        Directory.CreateDirectory(Path.Combine(_target, "フォルダー"));
        Write(Path.Combine(_target, "a.sav" + MoveExecutor.PartialSuffix), [9]);
        Write(Path.Combine(_target, @"フォルダー\b.sav" + MoveExecutor.PartialSuffix), [9]);
        Write(Path.Combine(_target, @"消えた" + MoveExecutor.PartialSuffix + @"\x.sav"), [9]);
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Equal(["a.sav" + MoveExecutor.PartialSuffix, @"フォルダー\b.sav" + MoveExecutor.PartialSuffix, "消えた" + MoveExecutor.PartialSuffix],
            plan.Partials.Order(StringComparer.Ordinal));
        Assert.Empty(plan.Extras); // 途中のコピーは余りとして扱わない

        var result = _library.RunMirror(Plan());

        Assert.Equal((2, 0), (result.Copied, result.Failed));
        Assert.Empty(Partials());
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>2026-11-20 段階①: 比べている間は、読んだフォルダーの数とファイルの数（両側の合計）を渡す。</summary>
    [Fact]
    public void Plan_ReportsFoldersAndFilesWhileComparing()
    {
        Write(Path.Combine(_source, @"同じ\1.sav"), [1]);
        Backed(@"同じ\1.sav", @"同じ\1.sav");
        Write(Path.Combine(_source, @"新しい\中\2.sav"), [2]);
        Write(Path.Combine(_source, @"新しい\3.sav"), [3]);
        Write(Path.Combine(_target, @"要らない\4.sav"), [4]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var reports = new List<BackupScanProgress>();

        _library.PlanMirror(_library.GetMirrorPairs().Single(), default, new ScanCollect(reports));

        // 元: いちばん上・同じ・新しい・新しい\中、先: いちばん上・同じ・要らない
        Assert.Equal(new BackupScanProgress(7, 5), reports[^1]);
        Assert.True(reports.Zip(reports.Skip(1)).All(p => p.First.Folders < p.Second.Folders && p.First.Files <= p.Second.Files));
    }

    private sealed class ScanCollect(List<BackupScanProgress> reports) : IProgress<BackupScanProgress>
    {
        public void Report(BackupScanProgress value) => reports.Add(value);
    }

    /// <summary>
    /// 2026-11-20 段階②: 足りないフォルダーは、先にフォルダーを作ってから中のファイルを 1 件ずつ写して確定する。途中で中止しても、写し終えたものは照合して確定してから止まり、
    /// 次に比べると確定したものは「同じ」で、残りだけを写す（前はフォルダーを 1 つの一時の名前へ丸ごと写していたので、止めると全部写し直しだった）。
    /// </summary>
    [Fact]
    public void Run_CopiesAMissingFolderFileByFile_AndContinuesWhereItStopped()
    {
        Write(Path.Combine(_source, @"作品\1.sav"), [1]);
        Write(Path.Combine(_source, @"作品\2.sav"), [2, 2]);
        Write(Path.Combine(_source, @"作品\中\3.sav"), [3, 3, 3]);
        Directory.CreateDirectory(Path.Combine(_source, @"作品\空"));
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var plan = Plan().Plan!;
        Assert.Equal([("作品", true, 3)], plan.CopyGroups().Select(c => (c.Path, c.IsDirectory, c.Files))); // 確認の画面ではフォルダーごとにまとめる
        Assert.Equal([@"作品\1.sav", @"作品\2.sav", @"作品\中\3.sav"], plan.Copies.Select(c => c.Path)); // 2026-11-20 段階③から 1 件ずつ
        Assert.Equal(["作品", @"作品\中", @"作品\空"], plan.Folders);
        using var cancel = new CancellationTokenSource();
        var copiedFirst = new List<string>();
        var stopping = NewLibrary(afterFileCopied: partial =>
        {
            copiedFirst.Add(Path.GetRelativePath(_target, partial));
            if (copiedFirst.Count == 2)
                cancel.Cancel();
        });

        var result = stopping.RunMirror(Plan(), null, cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal((2, 0, 3L), (result.Copied, result.Failed, result.CopiedBytes)); // 写し終えた 2 件は照合して確定してから止まる
        Assert.Equal([@"作品\1.sav" + MoveExecutor.PartialSuffix, @"作品\2.sav" + MoveExecutor.PartialSuffix], copiedFirst); // 1 件ずつ一時の名前で写す
        Assert.Empty(Partials());
        Assert.Equal([@"作品\", @"作品\1.sav:01", @"作品\2.sav:0202", @"作品\中\", @"作品\空\"], Backup()); // フォルダーは先に作る

        var again = Plan().Plan!;
        Assert.Equal([(@"作品\中\3.sav", false)], again.Copies.Select(c => (c.Path, c.IsDirectory)));
        Assert.Equal(2, again.SameFiles); // 確定したものは「同じ」
        var copiedAgain = new List<string>();
        var rest = NewLibrary(afterFileCopied: partial => copiedAgain.Add(Path.GetRelativePath(_target, partial))).RunMirror(Plan());

        Assert.Equal((1, 0, false), (rest.Copied, rest.Failed, rest.Cancelled));
        Assert.Equal([@"作品\中\3.sav" + MoveExecutor.PartialSuffix], copiedAgain); // 写し終えたものは写し直さない
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>
    /// 2026-11-20 段階②: 足りないフォルダーの中も、比べるときと同じものだけを写す（システムのファイル・フォルダーと、途中のコピーの名前のものは写さない）。
    /// 前はフォルダーを丸ごと写していたので、属性の付かない写しが、次に比べたとき「バックアップ元にないもの」になっていた。
    /// </summary>
    [Fact]
    public void Run_CopiesOnlyWhatThePlanCounts_InsideAMissingFolder()
    {
        Write(Path.Combine(_source, @"作品\1.sav"), [1]);
        var ini = Path.Combine(_source, @"作品\desktop.ini");
        Write(ini, [9]);
        File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
        Write(Path.Combine(_source, @"作品\古い.sav" + MoveExecutor.PartialSuffix), [8]);
        var system = Directory.CreateDirectory(Path.Combine(_source, @"作品\システム"));
        Write(Path.Combine(system.FullName, "x.sav"), [7]);
        system.Attributes |= FileAttributes.System;
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var copy = Assert.Single(Plan().Plan!.CopyGroups());
        Assert.Equal(("作品", 1, 1L), (copy.Path, copy.Files, copy.Bytes));
        Assert.Equal([@"作品\1.sav"], Plan().Plan!.Copies.Select(c => c.Path));

        var result = _library.RunMirror(Plan());

        Assert.Equal((1, 0, 1L), (result.Copied, result.Failed, result.CopiedBytes));
        Assert.Equal([@"作品\", @"作品\1.sav:01"], Backup());
        Assert.True(Plan().Plan!.IsInSync);
    }

    /// <summary>
    /// 2026-11-20 段階②: 1 ファイルずつのコピーは、まとめた分ごとに書き込みを確定して照合する。強制終了しても、前にまとめた分は確定したまま残り、
    /// いまの分の途中のコピーはジャーナルと照らして片付けられる。
    /// </summary>
    [Fact]
    public void CopyFiles_KeepsTheBatchesDoneBeforeACrash()
    {
        var from = Directory.CreateDirectory(_temp.Combine("元")).FullName;
        var to = _temp.Combine("先");
        var names = new[] { "1.sav", "2.sav", "3.sav", "4.sav", "5.sav" };
        foreach (var (name, i) in names.Select((n, i) => (n, i)))
            Write(Path.Combine(from, name), [(byte)i, (byte)i]);
        var moves = names.Select(n => new PlannedMove(Path.Combine(from, n), Path.Combine(to, "中", n))).ToList();
        var copied = 0;
        var executor = new MoveExecutor(_journal)
        {
            BatchFiles = 2,
            AfterFileCopied = _ =>
            {
                if (++copied == 5)
                    throw new InvalidOperationException("強制終了のまね");
            },
        };

        Assert.Throws<InvalidOperationException>(() => executor.CopyFiles(moves));

        Assert.Equal(["1.sav", "2.sav", "3.sav", "4.sav", "5.sav" + MoveExecutor.PartialSuffix],
            Directory.GetFiles(Path.Combine(to, "中")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var interrupted = Assert.Single(JournalRecovery.Find(_journal), o => o.CanCleanUp);
        Assert.Equal([Path.Combine(to, "中", "5.sav" + MoveExecutor.PartialSuffix)], interrupted.Partials);
        Assert.Null(JournalRecovery.CleanUp(interrupted, _journal));
        Assert.Equal(4, Directory.GetFiles(Path.Combine(to, "中")).Length);
    }

    /// <summary>
    /// 2026-11-23 ユーザー指摘「バックアップで途中で止まった操作がありますが高頻度で出る」: バックアップへのコピーの途中で落ちた分は、
    /// 「途中で止まった操作」に出さずに自動で片付ける（途中のコピーを消して記録に resolved を書く。元には触れない）。ほかの操作は今までどおり出す。
    /// </summary>
    [Fact]
    public void FindInterrupted_CleansUpBackupCopiesByItself()
    {
        var from = Directory.CreateDirectory(_temp.Combine("元")).FullName;
        var to = _temp.Combine("先");
        foreach (var name in new[] { "1.sav", "2.sav", "3.sav" })
            Write(Path.Combine(from, name), [1, 2]);
        var moves = new[] { "1.sav", "2.sav", "3.sav" }.Select(n => new PlannedMove(Path.Combine(from, n), Path.Combine(to, n))).ToList();
        var copied = 0;
        var executor = new MoveExecutor(_journal)
        {
            AfterFileCopied = _ =>
            {
                if (++copied == 2)
                    throw new InvalidOperationException("強制終了のまね");
            },
        };
        Assert.Throws<InvalidOperationException>(() => executor.CopyFiles(moves));
        _journal.Append(new JournalEntry("other", DateTime.UtcNow, "move", "planned", [new PlannedMove(Path.Combine(from, "1.sav"), Path.Combine(to, "x.sav"))]));
        Assert.Equal(2, JournalRecovery.Find(_journal).Count);

        var shown = _library.FindInterrupted();

        Assert.Equal("other", Assert.Single(shown).Id);
        Assert.Empty(Directory.GetFiles(to, "*" + MoveExecutor.PartialSuffix));
        Assert.Equal(3, Directory.GetFiles(from).Length); // 元はそのまま
        Assert.Single(JournalRecovery.Find(_journal)); // 記録でも片付いた
    }

    /// <summary>2026-11-20 段階②: 写せないファイル（使用中・先にもうある）は、その 1 件だけを失敗にして、ほかは写す。上書きはしない。</summary>
    [Fact]
    public void CopyFiles_FailsOnlyTheFilesItCannotCopy()
    {
        var from = Directory.CreateDirectory(_temp.Combine("元")).FullName;
        var to = Directory.CreateDirectory(_temp.Combine("先")).FullName;
        foreach (var name in new[] { "1.sav", "使用中.sav", "ある.sav", "4.sav" })
            Write(Path.Combine(from, name), [1, 2, 3]);
        Write(Path.Combine(to, "ある.sav"), [9]);
        var moves = new[] { "1.sav", "使用中.sav", "ある.sav", "4.sav" }.Select(n => new PlannedMove(Path.Combine(from, n), Path.Combine(to, n))).ToList();
        var reports = new List<FilesCopyProgress>();

        FilesCopyResult result;
        using (new FileStream(Path.Combine(from, "使用中.sav"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = new MoveExecutor(_journal).CopyFiles(moves, new InlineProgress<FilesCopyProgress>(reports.Add));

        Assert.False(result.Cancelled);
        Assert.Equal([true, false, false, true], result.Outcomes.Select(o => o.Copied));
        Assert.StartsWith("コピーできませんでした", result.Outcomes[1].Error);
        Assert.Contains("上書きしません", result.Outcomes[2].Error);
        Assert.Equal([9], File.ReadAllBytes(Path.Combine(to, "ある.sav")));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(new byte[] { 1, 2, 3 }), result.Outcomes[3].Sha256);
        Assert.Equal((4, 6L, 6L), (reports[^1].Done, reports[^1].Copied, reports[^1].Verified));
        Assert.Empty(Directory.GetFiles(to, "*" + MoveExecutor.PartialSuffix));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>裏の作業の列（2026-12-19）: 休ませている間は始めず、再開すると写す。比べるのと写すのは別の作業。</summary>
    [Fact]
    public async Task Shell_BacksUpThroughTheQueue_AndWaitsWhileResting()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Write(Path.Combine(_source, "b.sav"), [2]);
        Write(Path.Combine(_target, "b.sav"), [3, 4]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs { ConfirmResults = new Queue<bool>([true]) }));
        shell.Reload();
        shell.Jobs.Queue.RestAll(TimeSpan.MaxValue);
        var running = shell.BackupEverythingCommand.ExecuteAsync(null);
        shell.Jobs.Update();
        Assert.False(running.IsCompleted);
        Assert.Equal("すべて休んでいます", Assert.Single(shell.Activities).Detail);
        shell.Jobs.Queue.ResumeAll();
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(_target, "a.sav")));
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(_target, "b.sav")));
        Assert.Equal(["完全バックアップ", "完全バックアップの前に比べる"], shell.Jobs.Queue.Jobs.Select(j => j.Name).Order(StringComparer.Ordinal));
        Assert.All(shell.Jobs.Queue.Jobs, j => Assert.Equal(MediaShelf.Core.Jobs.JobState.Done, j.State));
        Assert.Empty(_library.Jobs.Load()); // 閉じたあとに自分で続けない
    }

    /// <summary>手で進める時計。間を空ける（Delay）ところで OnWait を呼び、自分では終わらない。</summary>
    private sealed class StoppingClock : TimeProvider
    {
        private long _now;
        public Action? OnWait { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _now);
        public void Pass(TimeSpan time) => Interlocked.Add(ref _now, time.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ThreadPool.QueueUserWorkItem(_ => OnWait?.Invoke());
            return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>1 件を置き換えたあとの間（半分の速さ）に止めても、置き換えた分を数え、中止した実行として残す。</summary>
    [Fact]
    public async Task Queue_StoppedRightAfterReplacing_StillRecordsTheRun()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Write(Path.Combine(_target, "a.sav"), [2, 3]);
        Write(Path.Combine(_source, "b.sav"), [4]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var clock = new StoppingClock();
        var library = NewLibrary(afterFileCopied: _ => clock.Pass(TimeSpan.FromSeconds(1)));
        var group = Assert.Single(library.PlanMirrors(library.GetMirrorPairs()).Groups);
        await using var queue = new JobQueue(time: clock);
        queue.SetConditions(new() { Viewing = true });
        MirrorResult? result = null;
        var ready = new TaskCompletionSource<BackgroundJob>();
        clock.OnWait = () => queue.Stop(ready.Task.Result);
        ready.SetResult(queue.AddOnce("完全バックアップ", JobPriority.Started, turns =>
        {
            result = library.RunMirrorGroup(group, null, turns.Cancel, new JobReads(turns));
            return Task.CompletedTask;
        }));
        await (await ready.Task).Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(result);
        Assert.Equal((true, 1, 0), (result.Cancelled, result.Replaced, result.Copied));
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(_target, "a.sav")));
        Assert.Empty(Partials());
        Assert.Equal(BackupRun.Cancelled, Assert.Single(library.GetMirrorRuns().Values).State);
    }

    /// <summary>列の「止める」も「中止」と同じ。待っている間でも止まり、何も変えない。</summary>
    [Fact]
    public async Task Shell_StoppedFromTheQueue_WhileWaiting_ChangesNothing()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs { ConfirmResults = new Queue<bool>([true]) }));
        shell.Reload();
        shell.Jobs.Queue.RestAll(TimeSpan.MaxValue);
        var running = shell.BackupEverythingCommand.ExecuteAsync(null);
        shell.Jobs.Queue.Stop(Assert.Single(shell.Jobs.Queue.Jobs));
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.StartsWith("完全バックアップを中止しました（比べている途中", shell.StatusText);
        Assert.False(shell.IsBackupInProgress);
        Assert.False(File.Exists(Path.Combine(_target, "a.sav")));
    }

    /// <summary>v1.3.0: 画面: 行っている間は進み具合の欄を出し、終わったら消す。確認のあとで中止すると「中止しました」。</summary>
    [Fact]
    public async Task Shell_ShowsProgressWhileRunning_AndCanBeCancelled()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        ShellViewModel? shell = null;
        BackupProgressView? seen = null;
        var dialogs = new Dialogs
        {
            ConfirmResults = new Queue<bool>([true]),
            OnConfirm = () =>
            {
                seen = shell!.BackupProgress;
                shell.CancelBackupCommand.Execute(null);
            },
        };
        shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();

        await shell.BackupEverythingCommand.ExecuteAsync(null);

        Assert.NotNull(seen); // 確認の画面の間も欄は出ている
        Assert.Equal("完全バックアップ", seen!.Title);
        Assert.True(seen.IsCancelling);
        Assert.Null(shell.BackupProgress); // 終わったら消す
        Assert.False(shell.IsBackupInProgress);
        Assert.DoesNotContain(shell.Activities, a => a.Text.Contains("完全バックアップ", StringComparison.Ordinal));
        Assert.StartsWith("完全バックアップを中止しました: コピー 0 件", shell.StatusText);
        Assert.False(File.Exists(Path.Combine(_target, "a.sav")));
    }

    [Theory]
    [InlineData(0.4, "まもなく")]
    [InlineData(42.2, "約 43 秒")]
    [InlineData(125, "約 3 分")]
    [InlineData(3_900, "約 1 時間 5 分")]
    [InlineData(7_170, "約 2 時間 0 分")]
    public void RemainingText_RoundsUp(double seconds, string expected) => Assert.Equal(expected, ShellViewModel.RemainingText(seconds));

    private sealed class Opener : IFileOpener
    {
        public List<string> Revealed { get; } = [];

        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath)
        {
            Revealed.Add(fullPath);
            return OpenResult.Opened;
        }
    }

    /// <summary>両方に置く（更新日時を揃えるので、実行では「同じ」に見える）。</summary>
    private void WriteBoth(string relative, byte[] source, byte[] target)
    {
        var (a, b) = (Path.Combine(_source, relative), Path.Combine(_target, relative));
        Write(a, source);
        Write(b, target);
        File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(a));
    }

    private MirrorVerifyPreview PlanVerify(bool restart = false) => _library.PlanMirrorVerify(_library.GetMirrorPairs().Single(), restart);

    private MirrorVerification? Verification() => _library.GetMirrorVerifications().GetValueOrDefault(_library.GetMirrorPairs().Single().Id);

    /// <summary>
    /// 2026-11-10 ユーザー希望「壊れたファイルに気づかないは直してください」: 大きさも更新日時も同じなのに中身が違うファイルは、実行では「同じ」に見える。
    /// 照合なら見つかる。ファイルは変えない（どちらが正しいか分からないので直さない）。
    /// </summary>
    [Fact]
    public void Verify_FindsDamageTheNormalRunCannotSee_AndChangesNothing()
    {
        WriteBoth("正常.sav", [1, 2, 3], [1, 2, 3]);
        var big = new byte[9 * 1024 * 1024]; // 読む単位より後ろだけ違う
        var damagedBig = (byte[])big.Clone();
        damagedBig[^1] = 1;
        WriteBoth(@"中\壊れた.sav", big, damagedBig);
        WriteBoth("空.sav", [], []);
        Write(Path.Combine(_source, "足りない.sav"), [9]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var before = Tree(_target);

        Assert.Empty(Plan().Plan!.Different); // 実行では違いが見えない
        var preview = PlanVerify();
        Assert.Equal(3, preview.Files.Count);
        Assert.Equal(1, preview.NotCompared);
        var result = _library.RunMirrorVerify(preview);

        Assert.Equal((3, 1, 1), (result.Checked, result.Problems, result.TotalProblems));
        var problem = Assert.Single(_library.GetMirrorVerifyProblems());
        Assert.Equal((@"中\壊れた.sav", MirrorVerifyProblem.Different), (problem.Path, problem.Kind));
        Assert.Equal(before, Tree(_target));
        Assert.False(Verification()!.IsPaused);

        // 揃っていないものを残したので「問題なし」とは言わない
        Assert.Equal(BackupRun.Partial, Verification()!.State);
        Assert.Contains("揃っていない 1 件", ShellViewModel.DescribeVerify(Verification(), 1, DateTime.UtcNow));
        Assert.Contains("合わない 1 件", ShellViewModel.DescribeVerify(Verification(), 1, DateTime.UtcNow));

        _library.RemoveMirrorPair(_library.GetMirrorPairs().Single().Id); // 組を外すと問題も消える
        Assert.Empty(_library.GetMirrorVerifyProblems());
    }

    [Fact]
    public void Verify_SaysNoProblemsOnlyWhenEverythingWasCompared()
    {
        WriteBoth("a.sav", [1], [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        Assert.Equal("中身の照合: まだしていません", ShellViewModel.DescribeVerify(null, 0, DateTime.UtcNow));

        _library.RunMirrorVerify(PlanVerify());

        Assert.Equal(BackupRun.Done, Verification()!.State);
        Assert.EndsWith("（たった今・問題なし）", ShellViewModel.DescribeVerify(Verification(), 0, DateTime.UtcNow));
    }

    /// <summary>何時間もかかるので、中止したら次は続きから。見つけた問題は残る。最初からやり直すと消える。</summary>
    [Fact]
    public void Verify_ContinuesWhereItStopped_AndCanRestart()
    {
        WriteBoth("a.sav", [1], [2]);
        WriteBoth("b.sav", [3], [3]);
        WriteBoth("c.sav", [4], [4]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        using var cancel = new CancellationTokenSource();
        var collect = new Collect { OnReport = p => { if (p.Current == "b.sav") cancel.Cancel(); } };

        var stopped = _library.RunMirrorVerify(PlanVerify(), collect, cancel.Token);

        Assert.True(stopped.Cancelled);
        Assert.Equal(1, stopped.Checked);
        Assert.True(Verification()!.IsPaused);
        Assert.Contains("途中です", ShellViewModel.DescribeVerify(Verification(), 1, DateTime.UtcNow));
        Assert.Contains("合わない 1 件", ShellViewModel.DescribeVerify(Verification(), 1, DateTime.UtcNow));

        var rest = PlanVerify();
        Assert.True(rest.Resuming);
        Assert.Equal(["b.sav", "c.sav"], rest.Files.Select(f => f.Path));
        var finished = _library.RunMirrorVerify(rest);
        Assert.Equal((2, 0, 1), (finished.Checked, finished.Problems, finished.TotalProblems));
        Assert.False(Verification()!.IsPaused);

        // 終わったら次は最初から。やり直すと前の結果を消して見つけ直す
        Assert.False(PlanVerify().Resuming);
        File.WriteAllBytes(Path.Combine(_target, "a.sav"), [1]);
        File.SetLastWriteTimeUtc(Path.Combine(_target, "a.sav"), File.GetLastWriteTimeUtc(Path.Combine(_source, "a.sav")));
        _library.RunMirrorVerify(PlanVerify());
        Assert.Empty(_library.GetMirrorVerifyProblems());

        using var again = new CancellationTokenSource();
        collect = new Collect { OnReport = p => { if (p.Current == "b.sav") again.Cancel(); } };
        _library.RunMirrorVerify(PlanVerify(), collect, again.Token);
        Assert.True(Verification()!.IsPaused);
        var restart = PlanVerify(restart: true);
        Assert.False(restart.Resuming);
        Assert.Equal(3, restart.Files.Count);
    }

    /// <summary>読めないファイルは、どちら側かを問題として残す（別のアプリが開いている場合も同じ）。</summary>
    [Fact]
    public void Verify_ReportsWhichSideCouldNotBeRead()
    {
        WriteBoth("開いている.sav", [1], [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var preview = PlanVerify();
        using (new FileStream(Path.Combine(_target, "開いている.sav"), FileMode.Open, FileAccess.Read, FileShare.None))
            _library.RunMirrorVerify(preview);

        var problem = Assert.Single(_library.GetMirrorVerifyProblems());
        Assert.Equal(MirrorVerifyProblem.TargetUnreadable, problem.Kind);
        Assert.False(string.IsNullOrEmpty(problem.Detail));
    }

    /// <summary>比べる前に変わった・消えたファイルは、壊れたのではないので問題にしない（照合していないことは記録に残す）。</summary>
    [Fact]
    public void Verify_DoesNotCallAChangedFileDamaged()
    {
        WriteBoth("変わる.sav", [1], [1]);
        WriteBoth("消える.sav", [2], [2]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var preview = PlanVerify();
        File.WriteAllBytes(Path.Combine(_source, "変わる.sav"), [1, 2, 3]);
        File.Delete(Path.Combine(_target, "消える.sav"));

        var result = _library.RunMirrorVerify(preview);

        Assert.Equal((0, 2), (result.Problems, result.Changed));
        Assert.Empty(_library.GetMirrorVerifyProblems());
        Assert.Equal(BackupRun.Partial, Verification()!.State);
        Assert.Contains("照合中に変わった 2 件", Verification()!.Detail);
    }

    /// <summary>途中でドライブが外れたら、残りを全部「問題」にせずに止める。つなぎ直せば続きから。</summary>
    [Fact]
    public void Verify_StopsWhenTheDriveGoesAway()
    {
        WriteBoth("a.sav", [1], [1]);
        WriteBoth("b.sav", [2], [2]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var preview = PlanVerify();
        Directory.Move(_target, _target + "-外した");

        var result = _library.RunMirrorVerify(preview);

        Assert.Equal("バックアップ先のドライブが見つからなくなりました", result.Stopped);
        Assert.Empty(_library.GetMirrorVerifyProblems());
        Assert.True(Verification()!.IsPaused);

        Directory.Move(_target + "-外した", _target);
        var finished = _library.RunMirrorVerify(PlanVerify());
        Assert.Equal((2, 0), (finished.Checked, finished.Problems));
    }

    /// <summary>画面: 確認してから照合し、合わないものを一覧に出す。場所を開ける。「確認した」で外れる。状態の札も変わる。</summary>
    [Fact]
    public async Task Shell_VerifiesAfterConfirming_AndListsProblems()
    {
        WriteBoth(@"中\壊れた.sav", [1], [2]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var dialogs = new Dialogs { ConfirmResults = new Queue<bool>([false, true]) };
        var opener = new Opener();
        var shell = TestShell.Flat(new ShellViewModel(_library, opener, dialogs));
        shell.Reload();
        shell.LoadBackups();
        var row = Assert.Single(shell.Mirrors);
        Assert.Equal("中身を照合…", row.VerifyMenuText);

        await shell.VerifyMirrorCommand.ExecuteAsync(row);
        Assert.Equal("中身の照合をやめました", shell.StatusText);
        Assert.Null(Verification()); // やめたら記録しない
        Assert.Contains(dialogs.LastDetails, d => d.Contains("照合する 1 件", StringComparison.Ordinal));

        await shell.VerifyMirrorCommand.ExecuteAsync(row);
        shell.LoadBackups();
        Assert.Contains("合わないファイルが 1 件", shell.StatusText);
        Assert.Null(shell.BackupProgress);
        var problem = Assert.Single(shell.MirrorProblems);
        Assert.Equal("中身が違う", problem.KindText);
        Assert.Equal(1, shell.Mirrors.Single().Problems);
        Assert.True(shell.BackupNeedsAttention);
        Assert.Equal("中身が合わないファイルが 1 件あります", shell.BackupStateTitle);

        shell.RevealMirrorProblemTargetCommand.Execute(problem);
        await shell.ShellOpening;
        Assert.Equal(Path.Combine(_target, "中"), shell.ActiveTab.Location.Path); // 2026-12-17: アプリのフォルダー画面のタブで開く
        shell.RevealMirrorProblemSourceCommand.Execute(problem);
        await shell.ShellOpening;
        Assert.Equal((3, "「壊れた.sav」の場所を開きました"), (shell.ScreenTabs.Count, shell.StatusText));
        Assert.Empty(opener.Revealed);

        await shell.DismissMirrorProblemCommand.ExecuteAsync(problem);
        shell.LoadBackups();
        Assert.Empty(shell.MirrorProblems);
        Assert.False(shell.HasMirrorProblems);
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(_source, @"中\壊れた.sav"))); // どちらも変えない
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(_target, @"中\壊れた.sav")));
    }

    /// <summary>2026-11-10 ユーザー決定: 読めないものがあった実行を「できた」と記録しない。内訳も残す。</summary>
    [Fact]
    public void Run_RecordsPartial_WhenSomethingCouldNotBeRead()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        BackupRun? Run() => _library.GetMirrorRuns().GetValueOrDefault(_library.GetMirrorPairs().Single().Id);
        var preview = Plan();
        var unreadable = preview with { Plan = preview.Plan! with { Unreadable = ["読めないフォルダー"] } };

        _library.RunMirror(unreadable);
        Assert.Equal((BackupRun.Partial, "読めない 1 件"), (Run()?.State, Run()?.Detail));
        Assert.Contains("一部できませんでした: 読めない 1 件", ShellViewModel.DescribeRun(Run(), DateTime.UtcNow));

        _library.RecordMirrorChecked([unreadable]);
        Assert.Equal(BackupRun.Partial, Run()?.State);
        _library.RecordMirrorChecked([Plan()]);
        Assert.Equal(BackupRun.Done, Run()?.State);
        Assert.Null(Run()?.Detail);

        // 消せなかった（使用中でごみ箱フォルダーへ移せなかった）ものがあるときも内訳を残す
        using var temp = new MirrorTests();
        Write(Path.Combine(temp._target, "要らない.sav"), [1]);
        Write(Path.Combine(temp._source, "a.sav"), [1]);
        Assert.Null(temp._library.AddMirrorPair(temp._source, temp._target));
        using (new FileStream(Path.Combine(temp._target, "要らない.sav"), FileMode.Open, FileAccess.Read, FileShare.Read))
            temp._library.RunMirror(temp.Plan());
        var run = temp._library.GetMirrorRuns().Values.Single();
        Assert.Equal((BackupRun.Partial, "できなかった 1 件"), (run.State, run.Detail));
    }

    /// <summary>2026-11-09: やめたら残さない。行うと残る。比べて変えるものがなくても残る。一部できなかった・中止は結果も残す。</summary>
    [Fact]
    public async Task Run_RecordsWhenItRan_ButNotWhenDeclined()
    {
        Write(Path.Combine(_source, "セーブ.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var dialogs = new Dialogs { ConfirmResults = new Queue<bool>([false, true]) };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();
        BackupRun? Run() => _library.GetMirrorRuns().GetValueOrDefault(_library.GetMirrorPairs().Single().Id);

        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.Confirmed);
        Assert.Null(Run());

        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal(2, dialogs.Confirmed);
        Assert.Equal(BackupRun.Done, Run()?.State);

        _library.RemoveMirrorPair(_library.GetMirrorPairs().Single().Id);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        Assert.Null(Run());
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal(2, dialogs.Confirmed); // 同じなので確認は出ない
        Assert.Equal("完全バックアップ: バックアップ先はバックアップ元と同じです", shell.StatusText);
        Assert.Equal(BackupRun.Done, Run()?.State);

        File.WriteAllBytes(Path.Combine(_source, "セーブ2.sav"), [2]);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        _library.RunMirror(Plan(), cancellationToken: cancel.Token);
        Assert.Equal(BackupRun.Cancelled, Run()?.State);

        shell.LoadBackups();
        Assert.Contains("中止しました", shell.Mirrors.Single().LastRunText);
    }

    /// <summary>
    /// 2026-11-20 段階①: バックアップ先の空きが写すものに足りなければ、行う前に、ごみ箱フォルダーの前の回の分を古い順に消すかを聞く。
    /// 消すのは足りない分に届くまで。やめれば何も消さず写さない。消さずに行うと、入りきらないものはできなかったものになる。
    /// </summary>
    [Fact]
    public async Task Shell_AsksToEmptyOldTrashWhenTheBackupDriveIsShortOfSpace()
    {
        Write(Path.Combine(_source, "新しい.sav"), new byte[1_000]);
        var oldest = Path.Combine(TrashRoot, "2026-01-01_000000");
        var newer = Path.Combine(TrashRoot, "2026-02-01_000000");
        Write(Path.Combine(oldest, @"古い\a.sav"), new byte[300]);
        Write(Path.Combine(newer, "b.sav"), new byte[300]);
        var margin = 16L << 20;
        var free = margin + 1_000 - 200; // 200 バイト足りない（いちばん古い回を消せば足りる）
        var library = NewLibrary(environment: new FakeSpace(() => free + (Directory.Exists(oldest) ? 0 : 300)));
        Assert.Null(library.AddMirrorPair(_source, _target));
        var dialogs = new Dialogs { ConfirmResults = new Queue<bool>([true, true, true]), ChooseResults = new Queue<int>([-1, 0, 1]) };
        var shell = TestShell.Flat(new ShellViewModel(library, new Opener(), dialogs));
        shell.Reload();

        // やめると何も消さず、写さない
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal("完全バックアップをやめました", shell.StatusText);
        Assert.Equal("バックアップ先の空きが足りません", dialogs.ChoiceHeading);
        Assert.Equal(["古い 1 回分（300 B）を消してから行う", "消さずに行う"], dialogs.ChoiceOptions);
        Assert.Contains("古い 1 回分（2026-01-01_000000・1 件・300 B）を完全に削除", dialogs.ChoiceMessage);
        Assert.Contains(dialogs.LastDetails, d => d.StartsWith("　× バックアップ先の空きが足りないかもしれません", StringComparison.Ordinal));
        Assert.True(Directory.Exists(oldest));
        Assert.False(File.Exists(Path.Combine(_target, "新しい.sav")));

        // 古いものを消してから行う: 足りない分に届くまで（いちばん古い回だけ）
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.False(Directory.Exists(oldest));
        Assert.True(File.Exists(Path.Combine(newer, "b.sav")));
        Assert.True(File.Exists(Path.Combine(_target, "新しい.sav")));
        Assert.StartsWith("完全バックアップ: コピー 1 件", shell.StatusText);

        // 消さずに行う: 何も消さず、入りきらないものはできなかったものになる
        Write(Path.Combine(_source, "次.sav"), new byte[1_000]);
        free = margin + 900 - 300;
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(newer, "b.sav")));
        Assert.False(File.Exists(Path.Combine(_target, "次.sav")));
        Assert.Contains("できなかった 1 件", shell.StatusText);
        Assert.Equal(3, dialogs.Chosen);
    }

    private sealed class FakeSpace(Func<long> free) : IMoveEnvironment
    {
        public bool SameVolume(string a, string b) => false;

        public long? FreeSpace(string path) => free();
    }

    private sealed class Dialogs(params string[] folders) : IDialogService
    {
        private readonly Queue<string> _folders = new(folders);

        /// <summary>Choose で選ぶ項目の番号（-1 はキャンセル）。</summary>
        public Queue<int> ChooseResults { get; init; } = new();

        public int Chosen { get; private set; }

        public string? ChoiceHeading { get; private set; }

        public IReadOnlyList<string> ChoiceOptions { get; private set; } = [];

        public string ChoiceMessage { get; private set; } = "";

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
        {
            Chosen++;
            ChoiceHeading = heading;
            ChoiceOptions = options;
            ChoiceMessage = message;
            return ChooseResults.TryDequeue(out var index) && index >= 0 ? options[index] : null;
        }

        public Queue<bool> ConfirmResults { get; init; } = new();

        public Action? OnConfirm { get; init; }

        public int Confirmed { get; private set; }

        public IReadOnlyList<string> LastDetails { get; private set; } = [];

        public string? PickFolder(string title) => _folders.TryDequeue(out var folder) ? folder : null;

        /// <summary>PromptLines の答え（null はキャンセル）。</summary>
        public Queue<string?> LinesResults { get; init; } = new();

        public string? LinesHeading { get; private set; }

        public string? LinesInitial { get; private set; }

        public IReadOnlyList<string> LinesExamples { get; private set; } = [];

        public Func<string, string?>? LinesValidate { get; private set; }

        public string? PromptLines(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> examples, Func<string, string?> validate)
        {
            LinesHeading = heading;
            LinesInitial = initial;
            LinesExamples = examples;
            LinesValidate = validate;
            return LinesResults.TryDequeue(out var text) ? text : null;
        }

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        /// <summary>最後に出した完全バックアップの確認（2026-11-20。することごとの行）。</summary>
        public MirrorConfirmation? LastMirror { get; private set; }

        public bool ConfirmMirror(MirrorConfirmation confirmation)
        {
            LastMirror = confirmation;
            return Confirm(confirmation.Heading, confirmation.Message, confirmation.Lines, confirmation.ConfirmText);
        }

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed++;
            OnConfirm?.Invoke();
            LastDetails = details;
            return ConfirmResults.TryDequeue(out var result) && result;
        }
    }
}
