using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace MediaShelf.Playback;

/// <summary>片側だけの音の、鳴っている側。</summary>
public enum SoundSide { Left, Right }

/// <summary>
/// 音の直し方（2026-12-23 ユーザー希望「音量は規定よりもっと高くできるように」「左からしか出てない音声があれば右にも出す」）。
/// どちらも再生のときにだけかけ、ファイルは変えない。
/// </summary>
public static class Sound
{
    /// <summary>音量の上限。100 までは元の音の大きさまで、100 より上は元より大きくする。</summary>
    public const double MaxVolume = 200;

    /// <summary>200 のときに足す大きさ（dB）。10 dB で、耳にはおよそ 2 倍に聞こえる。</summary>
    private const double MaxBoostDb = 12;

    public static double ClampVolume(double volume) => double.IsFinite(volume) ? Math.Clamp(volume, 0, MaxVolume) : 100;

    /// <summary>100 より上の音量で足す大きさ（dB）。</summary>
    internal static double BoostDb(double volume) => (ClampVolume(volume) - 100) is > 0 and var over ? over / (MaxVolume - 100) * MaxBoostDb : 0;

    /// <summary>
    /// mpv の音の加工（af）。大きくするときは、割れないように頭を抑える（alimiter）。片側だけの音は、左右を足して両方から出す
    /// （鳴っていない側は無音なので、大きさは変わらない）。何もしなければ空。
    /// </summary>
    internal static string Filters(double volume, bool bothSides)
    {
        var steps = new List<string>();
        if (bothSides)
            steps.Add("aformat=channel_layouts=stereo,pan=stereo|c0=c0+c1|c1=c0+c1");
        if (BoostDb(volume) is > 0 and var db)
            steps.Add(string.Create(CultureInfo.InvariantCulture, $"volume={db:0.##}dB,alimiter=limit=0.97:level=false:attack=5:release=50"));
        return steps.Count == 0 ? "" : $"lavfi=[{string.Join(',', steps)}]";
    }

    /// <summary>これより小さければ、音が出ていないとみなす（mp3 のにじみは残る）。</summary>
    private const double SilentDb = -55;

    /// <summary>左右のいちばん大きい音（dB）から、片側だけの音かを決める。</summary>
    internal static SoundSide? OnlySide(double left, double right) =>
        right < SilentDb && left - right >= 40 ? SoundSide.Left
        : left < SilentDb && right - left >= 40 ? SoundSide.Right
        : null;

    private static readonly ConcurrentDictionary<string, SoundSide?> Found = new(StringComparer.OrdinalIgnoreCase);

    /// <summary><see cref="FindOnlySide"/> の結果を、アプリを閉じるまで覚えておく（ファイルが変わったら調べ直す）。</summary>
    public static SoundSide? RememberedOnlySide(string path, CancellationToken cancel)
    {
        var file = new FileInfo(ZipMedia.TryParse(path, out var zip, out _) ? zip : path);
        var key = file.Exists ? $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}" : path;
        if (Found.TryGetValue(key, out var known))
            return known;
        var side = FindOnlySide(path, cancel);
        if (!cancel.IsCancellationRequested)
            Found[key] = side;
        return side;
    }

    /// <summary>
    /// 曲を終わりまで読んで、ずっと片側からしか音が出ていなければその側を返す（両方から出ている・モノラル・読めないときは null）。
    /// 音は出さず、読める速さで読む（1 時間の曲で数秒）。画面のスレッドでは呼ばない。
    /// </summary>
    public static SoundSide? FindOnlySide(string path, CancellationToken cancel)
    {
        var handle = LibMpv.mpv_create();
        if (handle == 0)
            return null;
        try
        {
            foreach (var (name, value) in new[]
            {
                ("config", "no"), ("load-scripts", "no"), ("ytdl", "no"), ("terminal", "no"), ("resume-playback", "no"), ("save-position-on-quit", "no"), ("autoload-files", "no"),
                ("idle", "yes"), ("keep-open", "yes"), ("vid", "no"), ("sid", "no"), ("vo", "null"), ("ao", "null"), ("ao-null-untimed", "yes"),
                ("af", "@sides:lavfi=[astats=metadata=1:reset=0:measure_perchannel=Peak_level:measure_overall=none]"),
            })
            {
                if (LibMpv.mpv_set_option_string(handle, name, value) < 0)
                    return null;
            }
            if (LibMpv.mpv_initialize(handle) < 0 || ZipMedia.Register(handle) < 0)
                return null;
            LibMpv.mpv_observe_property(handle, 1, "eof-reached", LibMpv.Format.Flag);
            LibMpv.Command(handle, wait: true, ["loadfile", path]);
            var loaded = false;
            while (!cancel.IsCancellationRequested)
            {
                var e = Marshal.PtrToStructure<LibMpv.Event>(LibMpv.mpv_wait_event(handle, 0.5));
                if (e.EventId == LibMpv.EventId.FileLoaded)
                    loaded = true;
                else if (e.EventId is LibMpv.EventId.EndFile or LibMpv.EventId.Shutdown)
                    return null;
                else if (loaded && e.EventId == LibMpv.EventId.PropertyChange && LibMpv.Property(handle, "eof-reached") == "yes")
                    return OnlySideOf(LibMpv.Property(handle, "af-metadata/sides"));
            }
            return null;
        }
        finally
        {
            LibMpv.mpv_terminate_destroy(handle);
        }
    }

    /// <summary>astats が書いた左右の大きさ（JSON）。2 つの音でなければ null。</summary>
    internal static SoundSide? OnlySideOf(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            double? Peak(int channel) => document.RootElement.TryGetProperty($"lavfi.astats.{channel}.Peak_level", out var v) && v.GetString() is { } text
                ? text.Contains("inf", StringComparison.OrdinalIgnoreCase) || text.Contains("nan", StringComparison.OrdinalIgnoreCase) ? -200
                    : double.TryParse(text, CultureInfo.InvariantCulture, out var db) ? db : null
                : null;
            return Peak(1) is { } left && Peak(2) is { } right && Peak(3) is null ? OnlySide(left, right) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
