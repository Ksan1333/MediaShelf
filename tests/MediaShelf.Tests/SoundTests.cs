using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using MediaShelf.Data;
using MediaShelf.Playback;

namespace MediaShelf.Tests;

/// <summary>音量を元より大きくする・片側だけの音を両方から出す（2026-12-23）。本物の libmpv で音を書き出し、波形で確かめる。</summary>
public sealed class SoundTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>16 ビットの wav の、左右のいちばん大きい音（0〜1）。初めの 0.2 秒は除く（抑え始めるまで）。</summary>
    private static (double Left, double Right) Peaks(string wav)
    {
        var bytes = File.ReadAllBytes(wav);
        var at = 12;
        while (System.Text.Encoding.ASCII.GetString(bytes, at, 4) != "data")
            at += 8 + BitConverter.ToInt32(bytes, at + 4);
        var samples = MemoryMarshal.Cast<byte, short>(bytes.AsSpan(at + 8)).ToArray();
        var channels = BitConverter.ToInt16(bytes, 22);
        var rate = BitConverter.ToInt32(bytes, 24);
        double left = 0, right = 0;
        for (var i = rate / 5 * channels; i + channels <= samples.Length; i += channels)
            (left, right) = (Math.Max(left, Math.Abs(samples[i] / 32768.0)), Math.Max(right, Math.Abs(samples[i + channels - 1] / 32768.0)));
        return (left, right);
    }

    private (double Left, double Right) Play(double left, double right, double volume, bool both)
    {
        var (source, result) = (_temp.Combine($"元 {Guid.NewGuid():N}.wav"), _temp.Combine($"先 {Guid.NewGuid():N}.wav"));
        TestMedia.WriteStereo(source, left, right);
        TestMedia.WriteFiltered(source, result, Sound.Filters(volume, both));
        return Peaks(result);
    }

    [Fact]
    public void Filters_AreEmpty_UpToTheOriginalLoudness()
    {
        Assert.Equal("", Sound.Filters(0, false));
        Assert.Equal("", Sound.Filters(100, false));
        Assert.Equal(200, Sound.ClampVolume(900));
        Assert.Equal(100, Sound.ClampVolume(double.NaN));
    }

    [Fact]
    public void Louder_MakesQuietSoundLarger_AndNeverClips()
    {
        var quiet = Play(0.05, 0.05, 200, both: false);
        Assert.InRange(quiet.Left, 0.18, 0.22); // 12 dB = 約 4 倍
        var half = Play(0.05, 0.05, 150, both: false);
        Assert.InRange(half.Left, 0.09, 0.11); // 6 dB = 約 2 倍
        var loud = Play(0.8, 0.8, 200, both: false);
        Assert.InRange(loud.Left, 0.7, 0.99); // 割れない
    }

    [Fact]
    public void BothSides_CopiesTheOnlySide_AtTheSameLoudness()
    {
        var fixedUp = Play(0.3, 0, 100, both: true);
        Assert.InRange(fixedUp.Left, 0.28, 0.32);
        Assert.InRange(fixedUp.Right, 0.28, 0.32);
        var (left, right) = Play(0, 0.05, 200, both: true); // 大きくするのと一緒にも使える
        Assert.InRange(left, 0.18, 0.22);
        Assert.InRange(right, 0.18, 0.22);
    }

    [Theory]
    [InlineData(".wav", 0.3, 0, SoundSide.Left)]
    [InlineData(".mp3", 0, 0.3, SoundSide.Right)]
    [InlineData(".wav", 0.3, 0.3, null)]
    [InlineData(".mp3", 0.3, 0.02, null)] // 小さくても、右にも音がある
    [InlineData(".wav", 0, 0, null)]
    public void FindOnlySide_ReadsTheWholeTrack(string extension, double left, double right, SoundSide? expected)
    {
        var path = _temp.Combine("架空の曲" + extension);
        TestMedia.WriteStereo(path, left, right, seconds: 30);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(expected, Sound.FindOnlySide(path, CancellationToken.None));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"30 秒の曲に {watch.Elapsed.TotalSeconds:0.0} 秒かかった"); // 流れる速さで待たない
    }

    [Fact]
    public void FindOnlySide_MonoAndBrokenFiles_AreNotOneSided()
    {
        var mono = _temp.Combine("モノラル.mp3");
        TestMedia.WriteAudio(mono);
        Assert.Null(Sound.FindOnlySide(mono, CancellationToken.None));
        var broken = _temp.Combine("壊れた.mp3");
        File.WriteAllText(broken, "MEDIASHELF-DEMO");
        Assert.Null(Sound.FindOnlySide(broken, CancellationToken.None));
    }

    /// <summary>曲の長さ（音声の画面の一覧）。フォルダーの曲も ZIP の中の曲も読め、2 回目は覚えているものを出す。音は出さない。</summary>
    [Fact]
    public void Lengths_AreReadSilently_AndRemembered()
    {
        var (first, second, broken, zip) = (_temp.Combine("01 朝.wav"), _temp.Combine("02 夜.mp3"), _temp.Combine("壊れた.mp3"), _temp.Combine("曲.zip"));
        TestMedia.WriteStereo(first, 0.1, 0.1, seconds: 30);
        TestMedia.WriteStereo(second, 0.1, 0.1, seconds: 12);
        File.WriteAllText(broken, "MEDIASHELF-DEMO");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            archive.CreateEntryFromFile(second, "本編/夜.mp3");
        using (var reader = new LengthReader())
        {
            Assert.InRange(reader.Read(first, CancellationToken.None)!.Value, 29.9, 30.1);
            Assert.Null(reader.Read(broken, CancellationToken.None));
            Assert.InRange(reader.Read(second, CancellationToken.None)!.Value, 11.9, 12.2); // 読めない曲の次も読める
            Assert.InRange(reader.Read(ZipMedia.Url(zip, "本編/夜.mp3"), CancellationToken.None)!.Value, 11.9, 12.2);
        }

        var index = new IndexStore(_temp.Combine("index.db"));
        index.SaveLengths([("a", 10, 30.5), ("b|本編/夜.mp3", 20, 0)]);
        index.SaveLengths([("a", 11, 31)]); // 変わったファイルは、新しい長さに置き換える
        Assert.Equal(["a=31", "b|本編/夜.mp3=0"], index.GetLengths([("a", 11), ("b|本編/夜.mp3", 20), ("c", 1)]).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
        Assert.Empty(index.GetLengths([("a", 10)]));
    }

    [Fact]
    public async Task Player_KeepsTheVolumeAboveTheOriginal_AndAppliesTheFilters()
    {
        var path = _temp.Combine("架空の曲.wav");
        TestMedia.WriteStereo(path, 0.3, 0);
        using var player = MpvPlayer.Create(new PlayerOptions(AudioOutput: false, Volume: 150));
        Assert.Equal(150, player.Volume);
        var loaded = new TaskCompletionSource();
        player.FileLoaded += () => loaded.TrySetResult();
        player.Load(path, paused: true);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        player.SetBothSides(true);
        player.SetVolume(170);
        for (var i = 0; i < 100 && player.Get("af")?.Contains("pan=", StringComparison.Ordinal) != true; i++)
            await Task.Delay(20);
        await Task.Delay(200); // mpv から音量が届いても、150・170 を 100 に戻さない
        Assert.Equal(170, player.Volume);
        Assert.Contains("alimiter", player.Get("af"));
        player.SetVolume(60);
        for (var i = 0; i < 100 && player.Get("af")?.Contains("alimiter", StringComparison.Ordinal) == true; i++)
            await Task.Delay(20);
        Assert.Equal("60.000000", player.Get("volume"));
        Assert.Contains("pan=", player.Get("af"));
    }
}
