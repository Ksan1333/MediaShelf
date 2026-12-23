using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>操作の結果の知らせ（2026-12-23 ユーザー「左下のメッセージなくしてトースト通知にして一定時間で消えるようにするのはどう？」）。</summary>
[Collection(ViewCollection.Name)]
public sealed class ToastTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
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

    private ShellViewModel Shell()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        return TestShell.Flat(new ShellViewModel(new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())), new NullOpener(), new NullDialogs()));
    }

    private static void Pass(Toast toast, double seconds, bool watched = true)
    {
        for (var at = TimeSpan.Zero; at < TimeSpan.FromSeconds(seconds); at += Toast.Step)
            toast.Count(watched);
    }

    [Fact]
    public void ToldThings_AppearAndGoAway_OnlyWhileWatched() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var shell = Shell();
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var toast = view.Toast;
        Assert.Equal("", toast.Text); // 起動しただけでは、何も出さない

        shell.StatusText = "設定をコピーしました";
        UiThread.Layout(view, 1280, 800);
        Assert.Equal("設定をコピーしました", toast.Text);
        Assert.True(toast.Card.ActualHeight is > 30 and < 48, $"{toast.Card.ActualHeight}");
        Pass(toast, 60, watched: false); // 窓を見ていない間は、消さない
        Assert.Equal("設定をコピーしました", toast.Text);
        Pass(toast, 5);
        Assert.Equal("", toast.Text);
        shell.StatusText = "設定をコピーしました"; // 同じことをもう一度しても、出し直す
        Assert.Equal("設定をコピーしました", toast.Text);

        shell.Note("「架空の絵」を開きました"); // 画面を見れば分かることは、出さない
        Assert.Equal(("設定をコピーしました", "「架空の絵」を開きました"), (toast.Text, shell.StatusText));

        shell.SetStatus("3 件を保存できませんでした", ["架空の動画.mp4: 使用中です"]); // うまくいかなかったことは、長く出す
        Pass(toast, 9);
        Assert.Equal("3 件を保存できませんでした", toast.Text);
        Assert.True(shell.HasStatusDetails);
        Pass(toast, 1.5);
        Assert.Equal("", toast.Text);
    });

    /// <summary>2026-12-23 ユーザー指摘「パスをコピーしましたのトーストが消えない」: 押したあと、貼り付ける相手のアプリへ移ると残り続けた。</summary>
    [Fact]
    public void WhatYouJustDid_GoesAway_EvenIfYouSwitchApps_ButWorkDoneWhileAway_Waits() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var shell = Shell();
        var toast = new ShellView { DataContext = shell }.Toast;
        var here = true;
        toast.Here = () => here;
        void Wait(double seconds, bool held = false)
        {
            for (var at = TimeSpan.Zero; at < TimeSpan.FromSeconds(seconds); at += Toast.Step)
                toast.Tick(here, held);
        }

        shell.StatusText = "パスをコピーしました";
        here = false;
        Wait(6);
        Assert.Equal("", toast.Text);

        shell.StatusText = "完全バックアップが終わりました"; // ほかのアプリを使っている間に終わった
        Wait(60);
        Assert.Equal("完全バックアップが終わりました", toast.Text);
        here = true;
        Wait(2);
        here = false; // 戻って見たあとは、また移っても消える
        Wait(6);
        Assert.Equal("", toast.Text);

        here = true;
        shell.StatusText = "保存しました";
        Wait(60, held: true); // 触っている間は、消さない
        Assert.Equal("保存しました", toast.Text);
    });

    [Fact]
    public void ToldBeforeTheWindow_IsShownOnceTheWindowIsMade() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var shell = Shell();
        shell.StatusText = "設定を読めませんでした";
        Assert.Equal("設定を読めませんでした", new ShellView { DataContext = shell }.Toast.Text);
        Assert.Equal("", new ShellView { DataContext = shell }.Toast.Text);
    });

    [Theory]
    [InlineData("保存しました", false, 4.0, 5.0)]
    [InlineData("保存できませんでした", false, 10.0, 10.0)]
    [InlineData("完全バックアップ: コピー 3 件", true, 10.0, 10.0)]
    public void LongerAndFailedMessages_StayLonger(string text, bool details, double least, double most) =>
        Assert.InRange(Toast.TimeFor(text, details).TotalSeconds, least, most);
}
