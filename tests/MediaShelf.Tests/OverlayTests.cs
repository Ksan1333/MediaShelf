using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;

namespace MediaShelf.Tests;

/// <summary>アプリの画面の上に重ねて出すもの（プロパティ・ごみ箱。2026-12-17）。</summary>
[Collection(ViewCollection.Name)]
public sealed class OverlayTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string Value(FilePropertiesViewModel properties, string label) => properties.Rows.Single(r => r.Label == label).Value;

    [Fact]
    public async Task Properties_ReadFiles_AndCountFolders()
    {
        var folder = _temp.Combine("架空");
        Directory.CreateDirectory(Path.Combine(folder, "奥"));
        File.WriteAllBytes(Path.Combine(folder, "メモ.txt"), new byte[2048]);
        File.WriteAllBytes(Path.Combine(folder, "奥", "a.bin"), new byte[10]);
        File.SetAttributes(Path.Combine(folder, "メモ.txt"), FileAttributes.ReadOnly);

        var file = FilePropertiesViewModel.Read(Path.Combine(folder, "メモ.txt"), _ => "テキスト")!;
        Assert.Equal(("メモ.txt", "テキスト（.txt）", folder, "2.0 KB（2,048 バイト）", "読み取り専用"),
            (file.Name, Value(file, "種類"), Value(file, "場所"), Value(file, "大きさ"), Value(file, "属性")));
        File.SetAttributes(Path.Combine(folder, "メモ.txt"), FileAttributes.Normal);

        var properties = FilePropertiesViewModel.Read(folder + "\\", _ => null)!;
        Assert.Equal(("架空", "数えています…"), (properties.Name, Value(properties, "大きさ")));
        await properties.MeasureAsync(CancellationToken.None);
        Assert.Equal(("2.0 KB（2,058 バイト）", "ファイル 2 個・フォルダー 1 個"), (Value(properties, "大きさ"), Value(properties, "中身")));
        Assert.Null(FilePropertiesViewModel.Read(Path.Combine(folder, "ない"), _ => null));
    }

    /// <summary>消す前に、数と大きさを出して確かめる。やめれば何もしない。空にするのは、検索で絞っていても全部。</summary>
    [Fact]
    public async Task RecycleBin_AsksBeforePurging()
    {
        var items = Enumerable.Range(1, 3).Select(i => new RecycledItem("", "", $@"D:\架空\作品 {i}.mp4", new DateTime(2026, 12, i, 0, 0, 0, DateTimeKind.Utc), 1024)).ToList();
        var (purged, restored) = (new List<RecycledItem>(), new List<RecycledItem>());
        var bin = new RecycleBinViewModel(new RecycleBinActions(() => items,
            x => { restored.AddRange(x); return Task.FromResult((x, (string?)null)); },
            x => { purged.AddRange(x); return Task.FromResult(((IReadOnlyList<RecycledItem>)[.. x.Take(1)], (string?)"使用中です")); }));
        Assert.Equal("読み込み中…", bin.EmptyText);
        await bin.LoadAsync();
        Assert.Equal((3, true, false), (bin.Rows.Count, bin.CanEmpty, bin.CanAct));

        bin.Query = "作品 2";
        Assert.Equal("作品 2.mp4", Assert.Single(bin.Rows).Name);
        bin.AskPurgeCommand.Execute(bin.Rows.ToList());
        Assert.Contains("「作品 2.mp4」（1.0 KB）を完全に消しますか", bin.Question);
        bin.CancelPurgeCommand.Execute(null);
        await bin.PurgeCommand.ExecuteAsync(null);
        Assert.Empty(purged);

        await bin.RestoreCommand.ExecuteAsync(bin.Rows.ToList());
        Assert.Equal([items[1]], restored);
        Assert.Equal(("「作品 2.mp4」を元の場所へ戻しました", "見つかりません"), (bin.Message, bin.EmptyText));

        bin.AskEmptyCommand.Execute(null);
        Assert.Contains("2 件すべて", bin.Question);
        await bin.PurgeCommand.ExecuteAsync(null);
        Assert.Equal(2, purged.Count);
        Assert.Contains("使用中です", bin.Message);
        bin.Query = "";
        Assert.Single(bin.Rows); // 消せなかったものは残る
    }

    [Fact]
    public void TextDialog_ShowsTheText() => UiThread.Run(async () =>
    {
        var dialog = new MediaShelf.App.Views.TextDialog(new TextFile(@"D:\架空\説明.md", "# 架空の見出し\n\n" + string.Concat(Enumerable.Repeat("架空の本文です。長い行は、札の幅で折り返します。", 12)) + "\n\n- 箇条書き\n- もう 1 つ", false));
        var content = (System.Windows.FrameworkElement)dialog.Content;
        UiThread.Layout(content, 1000, 640);
        Assert.True(dialog.Body.IsReadOnly);
        Assert.InRange(dialog.Body.ActualHeight, 400, 600);
        var shot = new System.Windows.Media.Imaging.RenderTargetBitmap(1000, 640, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        shot.Render(content);
        var png = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", "text-dialog.png");
        Directory.CreateDirectory(Path.GetDirectoryName(png)!);
        using (var file = File.Create(png))
            new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(shot) } }.Save(file);
        dialog.Close();
        await Task.CompletedTask;
    });

    /// <summary>窓は枠がなく、後ろを暗くして札を真ん中に出す。下のボタンは、選ぶまで使えない。</summary>
    [Fact]
    public void Dialogs_AreOverlays() => UiThread.Run(async () =>
    {
        var bin = new RecycleBinViewModel(new RecycleBinActions(() => [new RecycledItem("", "", @"D:\架空\a.mp4", DateTime.UtcNow, 1)],
            x => Task.FromResult((x, (string?)null)), x => Task.FromResult((x, (string?)null))));
        await bin.LoadAsync();
        var dialog = new RecycleBinDialog(bin);
        var properties = new PropertiesDialog(new FilePropertiesViewModel(@"D:\架空\a.mp4", "a.mp4", "", [new("種類", "動画")]));
        Assert.All(new OverlayWindow[] { dialog, properties }, w => Assert.Equal((System.Windows.WindowStyle.None, false), (w.WindowStyle, w.ShowInTaskbar)));
        UiThread.Layout((System.Windows.FrameworkElement)dialog.Content, 1000, 640);
        Assert.Equal((false, true), (dialog.RestoreButton.IsEnabled, dialog.EmptyButton.IsEnabled));
        dialog.RowList.SelectAll();
        Assert.Equal((1, true, true), (bin.SelectedCount, dialog.RestoreButton.IsEnabled, dialog.PurgeButton.IsEnabled));
        dialog.Close();
        properties.Close();
    });
}
