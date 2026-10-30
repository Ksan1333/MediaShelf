using MediaShelf.App.Diagnostics;
using MediaShelf.App.ViewModels;

namespace MediaShelf.Tests;

/// <summary>
/// v0.49.0: ガイド 7 章「観る・聴く・読む・遊ぶ」の練習（2026-10-30 ユーザー希望: ダミーデータで再生する方法などを学べるように）。
/// 架空の 4 作品で、再生と続きから・トラックと版・ページ送りとしおり・起動の確認を試す。ファイルにもプレイヤーにも触れない。
/// </summary>
public sealed class OpenPracticeTests
{
    [Fact]
    public void Video_PlaysSeeksAndResumesFromWhereItWasClosed()
    {
        var p = new OpenPracticeViewModel();
        Assert.Equal("0 / 5", p.ProgressText);

        p.OpenCommand.Execute(p.Works[0]);
        Assert.True(p.IsVideoOpen);
        Assert.True(p.IsPlaying); // 本番と同じく開くと再生する
        p.Tick(5);
        p.SeekForwardCommand.Execute(null);
        Assert.Equal(15, p.Position);
        Assert.True(p.Steps[0].IsDone);
        p.TogglePlayCommand.Execute(null);
        p.Tick(5);
        Assert.Equal(15, p.Position); // 止めている間は進まない

        p.CloseCommand.Execute(null);
        Assert.True(p.IsNothingOpen);
        Assert.Equal("続きから 0:15", p.Works[0].Resume);
        Assert.False(p.Steps[1].IsDone);

        p.OpenCommand.Execute(p.Works[0]);
        Assert.Equal(15, p.Position);
        Assert.Contains("0:15 から再生します（続きから）", p.Message);
        Assert.True(p.Steps[1].IsDone);
    }

    [Fact]
    public void Audio_DoesNotPlayByItself_AndPlaysTheChosenTrackOfTheChosenVersion()
    {
        var p = new OpenPracticeViewModel();
        p.OpenCommand.Execute(p.Works[1]);
        Assert.True(p.IsAudioOpen);
        Assert.Null(p.PlayingTrack); // 開いただけでは流さない

        p.SelectedVersion = "wav";
        Assert.All(p.Tracks, t => Assert.EndsWith(".wav", t.Name, StringComparison.Ordinal));
        p.PlayTrackCommand.Execute(p.Tracks[0]);
        Assert.False(p.Steps[2].IsDone);
        p.PlayTrackCommand.Execute(p.Tracks[1]);
        Assert.Equal("▶ 02 架空の本編.wav", p.NowPlayingText);
        Assert.True(p.Steps[2].IsDone);
    }

    [Fact]
    public void Manga_TurnsPagesAndKeepsABookmark()
    {
        var p = new OpenPracticeViewModel();
        p.OpenCommand.Execute(p.Works[2]);
        p.PreviousPageCommand.Execute(null);
        Assert.Equal(1, p.Page); // 最初のページより前には行かない
        for (var i = 0; i < 3; i++)
            p.NextPageCommand.Execute(null);
        p.ToggleBookmarkCommand.Execute(null);
        Assert.Equal(4, p.Bookmark);
        Assert.False(p.Steps[3].IsDone); // 5 ページ目以降で
        p.NextPageCommand.Execute(null);
        p.ToggleBookmarkCommand.Execute(null);
        Assert.Equal((5, true), (p.Bookmark, p.IsBookmarked));
        Assert.True(p.Steps[3].IsDone);
        for (var i = 0; i < 10; i++)
            p.NextPageCommand.Execute(null);
        Assert.Equal(OpenPracticeViewModel.MangaPages, p.Page);
        Assert.Equal("最後のページです。", p.Message);
    }

    [Fact]
    public void Game_AsksFirst_AndCancelDoesNotCount()
    {
        var p = new OpenPracticeViewModel();
        p.OpenCommand.Execute(p.Works[3]);
        Assert.True(p.IsGameOpen);
        Assert.False(p.IsLaunchConfirmed);
        p.CloseCommand.Execute(null); // やめる
        Assert.False(p.Steps[4].IsDone);

        p.OpenCommand.Execute(p.Works[3]);
        p.LaunchCommand.Execute(null);
        Assert.True(p.IsLaunchConfirmed);
        Assert.Contains("練習なので起動しません", p.Message);
        Assert.True(p.IsNothingOpen);
    }

    [Fact]
    public void AllSteps_Complete_AndResetStartsOver()
    {
        var p = new OpenPracticeViewModel();
        SnapshotScenario.OpenPracticeAllSteps(p);
        Assert.True(p.IsComplete);
        Assert.Equal("5 / 5", p.ProgressText);
        Assert.Contains("すべてできました", p.Message);

        p.ResetCommand.Execute(null);
        Assert.False(p.IsComplete);
        Assert.Equal("", p.Works[0].Resume);
        Assert.Equal((1, (int?)null, "mp3"), (p.Page, p.Bookmark, p.SelectedVersion));
    }
}
