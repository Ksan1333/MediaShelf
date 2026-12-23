using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Playback;

namespace MediaShelf.Tests;

/// <summary>プレイヤーの音量（100 より上）と、片側だけの音の「両方から出す」（2026-12-23）。</summary>
public sealed class PlayerSoundTests
{
    static PlayerSoundTests() => PlayerViewModel.SideSearchDelay = TimeSpan.Zero;

    private static readonly PlaylistItem[] Tracks = [new(@"X:\曲\01.mp3", "01"), new(@"X:\曲\02.mp3", "02"), new(@"X:\曲\03.mp3", "03")];

    private static PlayerViewModel Audio(PlaybackTests.FakePlayer fake, SideFix? sides = null, bool isVideo = false) =>
        new(fake, "架空の作品", Tracks, isVideo, sides: sides);

    [Fact]
    public void VolumeKeys_StopOnceAt100_ThenGoOnToTheMaximum()
    {
        var fake = new PlaybackTests.FakePlayer { Volume = 97 };
        using var player = Audio(fake);
        player.VolumeUpCommand.Execute(null);
        Assert.Equal(100, player.Volume);
        Assert.False(player.IsBoosted);
        player.VolumeUpCommand.Execute(null);
        Assert.Equal((105, 105), (player.Volume, fake.Volume));
        Assert.True(player.IsBoosted);
        for (var i = 0; i < 40; i++)
            player.VolumeUpCommand.Execute(null);
        Assert.Equal(200, player.Volume);
        Assert.Contains("元の音より大きく", player.VolumeToolTip);
    }

    [Fact]
    public void VolumeSlider_SticksTo100()
    {
        using var player = Audio(new());
        player.VolumeSlider = 102.6;
        Assert.Equal(100, player.Volume);
        player.VolumeSlider = 104.4;
        Assert.Equal((104, "104%"), (player.Volume, player.VolumeText));
    }

    [Fact]
    public void SavedVolume_SharesUpTo100_AndKeepsTheRestApart()
    {
        var saved = new SavedVolume().With(isVideo: false, 160);
        Assert.Equal((160, 100), (saved.For(isVideo: false), saved.For(isVideo: true))); // 音声を大きくしても、動画はふつうの大きさ
        saved = saved.With(isVideo: true, 40);
        Assert.Equal((40, 40), (saved.For(isVideo: false), saved.For(isVideo: true)));
        Assert.Equal(new SavedVolume(100, 100, 0), SavedVolume.Of(500, 500, -3));
        Assert.Equal(new SavedVolume(0), SavedVolume.Of(-1, 0, 0));
    }

    [Fact]
    public async Task OneSidedTrack_IsTold_AndFixedOnlyWhenPressed()
    {
        var fake = new PlaybackTests.FakePlayer();
        var saved = new TaskCompletionSource<bool>();
        using var player = Audio(fake, new((path, _) => path.EndsWith("01.mp3") ? SoundSide.Left : null, () => false, on => saved.TrySetResult(on)));
        await player.SideSearch;
        Assert.Equal((SoundSide.Left, false), (player.OnlySide, fake.BothSides));
        Assert.Equal("左からしか音が出ていません", player.SideText);

        player.ToggleBothSidesCommand.Execute(null);
        Assert.True(fake.BothSides);
        Assert.True(await saved.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("片側に戻す", player.SideButtonText);

        player.NextItem(); // 左右のある曲は、混ぜない
        await player.SideSearch;
        Assert.Equal((null, false, true), (player.OnlySide, fake.BothSides, player.BothSides));
    }

    [Fact]
    public async Task RememberedWork_IsFixedFromTheStart_AndTheNextTrackIsLookedAtEarly()
    {
        var fake = new PlaybackTests.FakePlayer();
        var asked = new List<string>();
        using var player = Audio(fake, new((path, _) => { lock (asked) asked.Add(path[^6..]); return SoundSide.Right; }, () => true, _ => Assert.Fail("書き直さない")));
        await player.SideSearch;
        Assert.True(fake.BothSides);
        Assert.Equal("右だけの音を、両方から出しています", player.SideText);
        Assert.Equal(["01.mp3", "02.mp3"], asked);
    }

    [Fact]
    public async Task Video_IsNotLookedAt()
    {
        using var player = Audio(new(), new((_, _) => SoundSide.Left, () => true, _ => { }), isVideo: true);
        await player.SideSearch;
        Assert.False(player.HasOnlySide);
    }
}
