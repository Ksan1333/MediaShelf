using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// v0.60.0: 使い勝手の直し（2026-11-04 のまとめの 22 項目）のうち、画面を出さずに確かめられるもの。ファイル名はすべて架空。
/// </summary>
public sealed class UxPolishTests
{
    private static WorkSummary Summary(string path, WorkUnit unit, MediaKind kind, bool needsReview = false, string? reason = null) =>
        new("w", "r", path, unit, kind, Path.GetFileNameWithoutExtension(path), AgeRating.Unrated, needsReview, reason,
            Availability.Online, 2048, DateTime.UtcNow);

    private static WorkRow Row(WorkSummary work) => new(work, "架空のルート", RootState.Online);

    private static string Xaml(params string[] path) =>
        File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", .. path]));

    [Fact]
    public void Resume_IsShownAsPagesTracksOrTime()
    {
        Assert.Equal("13 ページ目 から", WorkRow.FormatResume(MediaKind.Manga, 12, null));
        Assert.Equal("12:34 から", WorkRow.FormatResume(MediaKind.Video, 0, 754_000));
        Assert.Equal("3 曲目 · 1:35 から", WorkRow.FormatResume(MediaKind.Audio, 2, 95_000));
        Assert.Equal("2 話目 · 1:02:03 から", WorkRow.FormatResume(MediaKind.Video, 1, 3_723_000));
        Assert.Equal("", WorkRow.FormatResume(MediaKind.Video, 0, 0));
    }

    [Fact]
    public void CardSubtitle_WithoutAuthor_ShowsExtensionOrFolder_NotJustFile()
    {
        Assert.Equal("MP4 · 2.0 KB", Row(Summary(@"10_video\架空の動画.mp4", WorkUnit.File, MediaKind.Video)).Subtitle);
        Assert.StartsWith("フォルダー · ", Row(Summary(@"40_voice\架空の音声", WorkUnit.Folder, MediaKind.Audio)).Subtitle);
    }

    [Fact]
    public void ReviewReason_TellsWhyTheWorkNeedsReview()
    {
        Assert.Equal("", Row(Summary(@"10_video\架空の動画.mp4", WorkUnit.File, MediaKind.Video)).ReviewReason);
        Assert.Equal("種類が決まりません（架空の理由）", Row(Summary(@"90_other\壊れた.zip", WorkUnit.File, MediaKind.Mixed, reason: "架空の理由")).ReviewReason);
        Assert.Equal("判定に迷いました", Row(Summary(@"90_other\架空.bin", WorkUnit.File, MediaKind.Video, needsReview: true)).ReviewReason);
    }

    [Theory]
    [InlineData("ごみ箱へ移動", true)]
    [InlineData("完全に削除", true)]
    [InlineData("外す", true)]
    [InlineData("移動する", false)]
    [InlineData("名前を変更", false)]
    public void ConfirmDialog_PaintsDestructiveActionsRed(string confirmText, bool destructive) =>
        Assert.Equal(destructive, ConfirmDialog.IsDestructive(confirmText));

    [Fact]
    public void Xaml_ShowsChosenSettings_KeyboardFocus_AndNoVersionNotes()
    {
        var shell = Xaml("Views", "ShellView.xaml");
        var theme = Xaml("Themes", "Theme.xaml");
        Assert.DoesNotContain("今の設定: ", shell); // 選んだボタンを強調色で示すので、文の説明は要らない
        Assert.Contains("ChoiceButton", shell);
        Assert.DoesNotContain("（v0.57.0 からサイドバーではなくここに出します）", shell); // 画面の文に版数の話を出さない
        Assert.DoesNotContain("\"FocusVisualStyle\" Value=\"{x:Null}\"", theme); // キーボードの枠を消さない
        Assert.DoesNotContain("<Trigger Property=\"Tag\" Value=\"True\">", theme); // Tag は bool。文字列の Trigger は効かない
        Assert.Contains("GridViewColumnHeader.Click=\"OnGridHeaderClick\"", shell);
    }
}
