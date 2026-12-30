using System.IO;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using MediaShelf.App;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Playback;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>動画の編集の画面（docs/design/features/edit.md）。この PC に ffmpeg があるときだけ、本物の再生部品で確かめる。</summary>
[Collection(ViewCollection.Name)]
public sealed class VideoEditTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static string Ffmpeg => VideoEditorTests.Ffmpeg;

    private static async Task WaitUntil(Func<bool> condition, Func<string> what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(what());
            await Task.Delay(10);
        }
    }

    /// <summary>コマの番号が明るさで分かる動画（30 コマ/秒・4 秒）を開く。</summary>
    private async Task<(EditViewModel Editor, MpvPlayer Player)> OpenAsync(double start = 0, string more = "")
    {
        var path = _temp.Combine("架空の波.mp4");
        if (!File.Exists(path))
            VideoEditorTests.Write(path, before: more);
        var editor = new EditViewModel(new EditSource(new VideoEditor(Ffmpeg).Open(path).Video!), path);
        var player = MpvPlayer.Create(new PlayerOptions(AudioOutput: false, Screen: editor.Screen));
        editor.Attach(player, start);
        await WaitUntil(() => player.Duration is > 0, () => "開く");
        return (editor, player);
    }

    /// <summary>画面に出ているコマの番号。</summary>
    private static int Shown(EditViewModel editor, double x = 0.3, double y = 0.2)
    {
        var picture = (BitmapSource)editor.Picture;
        var pixel = new byte[4];
        picture.CopyPixels(new((int)(picture.PixelWidth * x), (int)(picture.PixelHeight * y), 1, 1), pixel, 4, 0);
        return (int)Math.Round(pixel[1] * 219 / 255d);
    }

    private static Task Shows(EditViewModel editor, int frame) =>
        WaitUntil(() => Math.Abs(Shown(editor) - frame) <= 1 && editor.At - (frame * 1000 / 30d) is >= -0.5 and var late && late <= (frame == 119 ? 5 : 0.5), () => // 終わりでは、音の場所になる
             $"{frame} 番目のはずが、{Shown(editor)} 番目・{editor.At}");

    /// <summary>書き出した動画のコマの番号。</summary>
    private List<int> Made(EditViewModel editor)
    {
        var folder = Directory.CreateDirectory(_temp.Combine(Guid.NewGuid().ToString("N"))).FullName;
        var (output, raw) = (Path.Combine(folder, "made.mp4"), Path.Combine(folder, "made.raw"));
        Assert.Null(new VideoEditor(Ffmpeg).Make(editor.FullPath, editor.Source.Video!, editor.Edit, new(VideoForm.Video), output, folder, null, default));
        VideoEditorTests.Run($"-i \"{output}\" -map 0:V:0 -fps_mode passthrough -vf crop=2:2:100:40 -f rawvideo -pix_fmt yuv420p \"{raw}\"");
        return [.. File.ReadAllBytes(raw).Chunk(6).Select(f => f[0] - 16)];
    }

    [Fact]
    public void ShownFrame_IsTheFirstOrLastFrameOfTheCutVideo() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (editor, player) = await OpenAsync(start: 0.5);
        await Shows(editor, 15); // 見ていた場面から
        Assert.False(editor.IsPlaying);

        // 33.3 → 1033、34 → 1067（1/1000 秒の目盛りに丸める）
        foreach (var (at, frame) in new[] { (0, 0), (1000, 30), (1001, 31), (1033, 31), (1034, 32), (1067, 32), (1068, 33), (3967, 119) })
        {
            editor.Seek(at);
            await Shows(editor, frame);
        }
        editor.Seek(1040);
        await Shows(editor, 32);
        editor.CutHereCommand.Execute("first");
        editor.Seek(2520);
        await Shows(editor, 76);
        editor.CutHereCommand.Execute("last");
        Assert.Equal((1067, 2565, false), (editor.First, editor.Last, editor.IsPlaying)); // 77 番目が出る手前まで
        var made = Made(editor);
        Assert.Equal(45, made.Count);
        Assert.InRange(made[0], 31, 33);
        Assert.InRange(made[^1], 75, 77);

        // つまみで切ると、切る所のコマを出す
        editor.First = 1101;
        await Shows(editor, 34);
        editor.Last = 2401;
        await Shows(editor, 72);
        editor.EndStep();
        Assert.False(editor.IsPlaying); // 動画は、切った所で止めておく
        made = Made(editor);
        Assert.Equal(39, made.Count);
        Assert.InRange(made[0], 33, 35);
        Assert.InRange(made[^1], 71, 73);

        // 始まりと終わりが逆になるときは、もう片方を端まで戻す
        editor.Seek(3967);
        await Shows(editor, 119);
        editor.CutHereCommand.Execute("first");
        Assert.Equal((3800, 3999), (editor.First, editor.Last)); // 短くなりすぎない
        editor.Seek(500);
        await Shows(editor, 15);
        editor.CutHereCommand.Execute("last");
        Assert.Equal((0, 532), (editor.First, editor.Last));
        editor.Seek(3999);
        editor.CutHereCommand.Execute("last");
        Assert.False(editor.CanSave); // 何も切っていない

        editor.Dispose();
        await player.Closed.WaitAsync(TimeSpan.FromSeconds(20));
        File.Move(editor.FullPath, _temp.Combine("動かせる.mp4")); // 元のファイルを放している
    });

    [Fact]
    public void SeekBeforeTheFileIsOpen_IsKept() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var path = _temp.Combine("架空の波.mp4");
        VideoEditorTests.Write(path);
        using var editor = new EditViewModel(new EditSource(new VideoEditor(Ffmpeg).Open(path).Video!), path);
        using var player = MpvPlayer.Create(new PlayerOptions(AudioOutput: false, Screen: editor.Screen));
        editor.Attach(player);
        editor.Seek(2000);
        await Shows(editor, 60);
    });

    [Fact]
    public void Playing_RepeatsOnlyTheChosenPart_AndFollowsSpeedAndSound() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (editor, player) = await OpenAsync();
        using var _ = editor;
        (editor.First, editor.Last) = (1000, 1499);
        editor.EndStep();
        editor.Seek(3000); // 選んだ所の外も見られる
        await Shows(editor, 90);

        List<int> seen = [];
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EditViewModel.At) && editor.IsPlaying)
                seen.Add(editor.At);
        };
        editor.PlayCommand.Execute(null);
        await WaitUntil(() => seen.Zip(seen.Skip(1)).Count(p => p.Second < p.First) >= 2, () => "くり返し: " + string.Join(' ', seen));
        Assert.All(seen, at => Assert.InRange(at, 999, 1500));

        editor.SetSpeedCommand.Execute("2");
        editor.SetMuteCommand.Execute("mute");
        await WaitUntil(() => player is { Speed: 2, IsMuted: true }, () => "速さと音");
        Assert.True(editor.IsPlaying); // 直しても流し続ける
        editor.UndoCommand.Execute(null);
        await WaitUntil(() => !player.IsMuted, () => "音を戻す");
        editor.PlayCommand.Execute(null);
        await WaitUntil(() => player.IsPaused, () => "止める");
        Assert.Equal("長さ 0:00.5（できあがり 0:00.2）", editor.LengthText);
    });

    [Fact]
    public void Step_MovesOneFrame() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (editor, _) = await OpenAsync();
        using var closing = editor;
        editor.Seek(1000);
        await Shows(editor, 30);
        editor.Step(back: false);
        await Shows(editor, 31);
        editor.Step(back: false);
        await Shows(editor, 32);
        editor.Step(back: true);
        await Shows(editor, 31);
        editor.Skip(1);
        await Shows(editor, 61);
    });

    [Fact]
    public void PhoneVideoAndTurns_AreShownUpright() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var plain = _temp.Combine("元.mp4");
        VideoEditorTests.Write(plain, 1);
        var path = _temp.Combine("縦.mp4");
        VideoEditorTests.Run($"-display_rotation 90 -i \"{plain}\" -c copy \"{path}\"");
        using var editor = new EditViewModel(new EditSource(new VideoEditor(Ffmpeg).Open(path).Video!), path);
        using var player = MpvPlayer.Create(new PlayerOptions(AudioOutput: false, Screen: editor.Screen));
        editor.Attach(player);
        // 左下（明るさ 60 = 番号でいうと 44）は、左へ回すと右下に来る
        await WaitUntil(() => Shown(editor, 0.9, 0.9) is >= 42 and <= 46, () => "向きの印");
        Assert.Equal((240, 320), (((BitmapSource)editor.Picture).PixelWidth, ((BitmapSource)editor.Picture).PixelHeight));
        editor.TurnCommand.Execute("right"); // 元の向きに戻る
        Assert.Equal((320, 240), (((BitmapSource)editor.Picture).PixelWidth, ((BitmapSource)editor.Picture).PixelHeight));
        Assert.InRange(Shown(editor, 0.1, 0.9), 42, 46);
        editor.MirrorCommand.Execute(null);
        Assert.InRange(Shown(editor, 0.9, 0.9), 42, 46);
        Assert.StartsWith("320 × 240", editor.ResultText);
    });

    // ---- ライブラリの動画を直す ----

    private readonly FakeRecycleBin _bin = new();
    private readonly Players _players = new();
    private LibraryService _library = null!;
    private CatalogStore _store = null!;

    private string Folder => _temp.Combine("E", "旅行");

    /// <summary>動画が 1 本だけのライブラリ。</summary>
    private ShellViewModel Shell(string name = "架空の波.mp4")
    {
        var drive = Directory.CreateDirectory(_temp.Combine("E")).FullName;
        Directory.CreateDirectory(Folder);
        VideoEditorTests.Write(Path.Combine(Folder, name));
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", drive);
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()), _bin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")))
        {
            EditFfmpeg = () => Ffmpeg,
        };
        Assert.Null(_library.AddRoot(drive).Error);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), players: _players));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "動画");
        return shell;
    }

    [Fact]
    public void Editor_StartsWhereItWasPlaying_AndTheVideoComesBack() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var shell = Shell();
        var row = shell.Works.Single();
        Assert.True(row.CanEditContent);
        await shell.OpenCommand.ExecuteAsync(row);
        var watching = Assert.IsType<PlaybackTests.FakePlayer>(_players.Made.Single());
        watching.Loaded();
        watching.SetPosition(2);
        Assert.StartsWith("前後・切り抜き", shell.EditToolTip);

        Assert.True(ShellView.OnViewedOrganizeKey(shell, Key.E, ModifierKeys.None, isRepeat: false));
        await WaitUntil(() => shell.Editor is not null, () => shell.StatusText);
        var editor = shell.Editor!;
        Assert.Equal((true, false, true), (shell.IsEditorShown, shell.ShowVideoPlayer, watching.IsPaused));
        await Shows(editor, 60);
        Assert.Contains("架空の波_編集.mp4", editor.SaveText);

        // ほかのタブへ移ったら、編集の動画も止める
        var tab = shell.ActiveTab;
        editor.PlayCommand.Execute(null);
        shell.NewTabCommand.Execute(null);
        Assert.Equal((false, false), (shell.IsEditorShown, editor.IsPlaying));
        shell.ActiveTab = tab;
        Assert.Equal((true, false), (shell.IsEditorShown, shell.ShowVideoPlayer));

        shell.CloseEditorCommand.Execute(null);
        Assert.Null(shell.Editor);
        Assert.Equal((true, true, 2), (shell.ShowVideoPlayer, watching.IsPaused, watching.Position)); // 見ていた所に戻る
        await ((MpvPlayer)_players.Made[^1]).Closed.WaitAsync(TimeSpan.FromSeconds(20));
    });

    [Fact]
    public void Save_MakesANewVideoInTheBackground_AndUndoRecyclesOnlyIt() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var shell = Shell();
        var source = Path.Combine(Folder, "架空の波.mp4");
        var bytes = File.ReadAllBytes(source);
        Assert.Null(_library.SetTagsForWorks([_store.ListWorks(null).Single()], ["旅行"], []));
        shell.Reload();
        await shell.EditContentCommand.ExecuteAsync(shell.Works.Single());
        var editor = shell.Editor!;
        (editor.First, editor.Last) = (1000, 1999);
        editor.EndStep();
        editor.SetRatioCommand.Execute("1:1");

        // 画像と GIF は、編集の画面を開いたまま作る
        editor.Seek(1500);
        await Shows(editor, 45);
        await shell.SaveEditorFrameCommand.ExecuteAsync(null);
        Assert.Contains("架空の波_編集.png", editor.VideoNote);
        using (var still = SkiaSharp.SKBitmap.Decode(Path.Combine(Folder, "架空の波_編集.png")))
            Assert.Equal((240, 240), (still.Width, still.Height));
        var gif = shell.MakeEditorGifCommand.ExecuteAsync("480");
        Assert.False(editor.CanMakeGif);
        await gif;
        Assert.Contains("GIF ができました", editor.VideoNote);
        Assert.True(editor.CanMakeGif); // 別の大きさでも作れる
        Assert.Equal((240, 240), GifAnimation.Decode(File.ReadAllBytes(Path.Combine(Folder, "架空の波_編集.gif")), 1000) is { } made ? (made.Width, made.Height) : default);

        var saving = shell.SaveEditorCommand.ExecuteAsync(null);
        Assert.Null(shell.Editor); // 待つ間に、ほかのことができる
        await saving;
        var output = Path.Combine(Folder, "架空の波_編集.mp4");
        Assert.StartsWith("「架空の波_編集.mp4」を保存しました（", shell.StatusText);
        Assert.EndsWith("元の動画はそのままです", shell.StatusText);
        var video = new VideoEditor(Ffmpeg).Open(output).Video!;
        Assert.Equal((240, 240, true), (video.Width, video.Height, video.HasSound));
        Assert.Equal(1, video.Seconds, 0.1);
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(output)); // 日付で並べると、隣に出る
        Assert.Equal(4, Directory.GetFiles(Folder).Length); // 途中のファイルは残らない
        Assert.All(_store.ListWorks(null), w => Assert.Contains("旅行", w.Tags));
        Assert.Equal(2, _store.ListWorks(null).Count(w => w.Kind == MediaKind.Video));

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal([output], _bin.Recycled);
        Assert.True(File.Exists(source));
    });

    [Fact]
    public void StoppingOrFailing_LeavesNothing_AndOldLeftoversAreRemoved() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var shell = Shell();
        var source = Path.Combine(Folder, "架空の波.mp4");
        var video = new VideoEditor(Ffmpeg).Open(source).Video!;
        var (old, now) = (Path.Combine(Folder, "MediaShelf-編集-1.mediashelf-partial"), Path.Combine(Folder, "MediaShelf-編集-2.mediashelf-partial"));
        File.WriteAllText(old, "前に止まったときの残り");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));
        File.WriteAllText(now, "ほかの窓で書き出している途中");

        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => _library.SaveVideoEdit(source, video, PictureEdit.None.Turn(1), new(VideoForm.Video), null, _ => stop.Cancel(), stop.Token));
        Assert.Equal([now, source], Directory.GetFiles(Folder).Order(StringComparer.Ordinal));

        _library.EditFfmpeg = () => Path.Combine(Environment.SystemDirectory, "where.exe"); // 断る道具
        Assert.Contains("書き出せませんでした", _library.SaveVideoEdit(source, video, PictureEdit.None.Turn(1), new(VideoForm.Video), null).Problem);
        Assert.Equal([now, source], Directory.GetFiles(Folder).Order(StringComparer.Ordinal));
        await shell.EditContentCommand.ExecuteAsync(shell.Works.Single());
        Assert.Contains("動画として読めません", shell.StatusText);

        _library.EditFfmpeg = () => null;
        await shell.EditContentCommand.ExecuteAsync(shell.Works.Single());
        Assert.Null(shell.Editor);
        Assert.Contains("ffmpeg が必要です", shell.StatusText);
    });

    [Fact]
    public void Keys_CutAndMove() => UiThread.Run(async () =>
    {
        if (!File.Exists(Ffmpeg))
            return;
        var shell = Shell();
        var view = new ShellView { DataContext = shell };
        await shell.EditContentCommand.ExecuteAsync(shell.Works.Single());
        UiThread.Layout(view, 1200, 800);
        var editor = shell.Editor!;
        using var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 300, Height = 200, WindowStyle = 0 });
        void Down(Key key)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, window, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            view.OnPreviewKeyDown(view, e);
            Assert.True(e.Handled);
        }
        editor.Seek(1000);
        await Shows(editor, 30);
        Down(Key.Right);
        await Shows(editor, 31);
        Down(Key.I);
        editor.Seek(3000);
        await Shows(editor, 90);
        Down(Key.Left);
        await Shows(editor, 89);
        Down(Key.O);
        Assert.Equal((1033, 2999), (editor.First, editor.Last));
        Down(Key.Space);
        Assert.True(editor.IsPlaying);
        Down(Key.Space);
        Assert.False(editor.IsPlaying);
        Assert.Equal("始まり 0:01.0", editor.FirstText);
        Assert.Equal("終わり 0:03.0", editor.LastText);
        shell.CloseEditorCommand.Execute(null);
    });

    /// <summary>見ている動画は偽物、編集の画面の動画は本物（音は出さない）。</summary>
    private sealed class Players : IMediaPlayerFactory
    {
        public List<IMediaPlayer> Made { get; } = [];

        public IMediaPlayer Create(PlayerOptions options)
        {
            Made.Add(options.Screen is null ? new PlaybackTests.FakePlayer { Volume = options.Volume } : MpvPlayer.Create(options with { AudioOutput = false }));
            return Made[^1];
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
