using System.Globalization;
using System.Runtime.InteropServices;

namespace MediaShelf.Playback;

/// <summary>
/// テスト・画面書き出し用の、架空の短い動画・音声を mpv で作る（§10: 自作の素材だけ）。
/// 映像は FFmpeg の試験パターン（testsrc2）、音は正弦波。形式は拡張子で決める。ウィンドウも音も出さない。
/// </summary>
public static class TestMedia
{
    /// <summary>動画（.mkv / .mp4 / .webm）。hue で色合いを変える（0〜360）。</summary>
    public static void WriteVideo(string path, double seconds = 3, int width = 320, int height = 180, int hue = 0, double tone = 440)
    {
        var (video, audio) = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".webm" => ("libvpx", "libopus"),
            ".mkv" or ".mp4" => ("mpeg4", "aac"),
            var other => throw new ArgumentException($"動画の形式 {other} には対応していません", nameof(path)),
        };
        var source = Invariant($"av://lavfi:testsrc2=duration={seconds}:size={width}x{height}:rate=24,hue=h={hue}");
        Encode(path, source, Invariant($"av://lavfi:sine=frequency={tone}:duration={seconds}"),
            [("ovc", video), ("ovcopts", "b=300k"), ("oac", audio)]);
    }

    /// <summary>音声（.mp3 / .flac / .wav / .ogg / .opus / .m4a）。</summary>
    public static void WriteAudio(string path, double seconds = 3, double tone = 440)
    {
        var codec = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp3" => "libmp3lame",
            ".flac" => "flac",
            ".wav" => "pcm_s16le",
            ".ogg" => "libvorbis",
            ".opus" => "libopus",
            ".m4a" => "aac",
            var other => throw new ArgumentException($"音声の形式 {other} には対応していません", nameof(path)),
        };
        Encode(path, Invariant($"av://lavfi:sine=frequency={tone}:duration={seconds}"), null, [("vid", "no"), ("oac", codec)]);
    }

    /// <summary>左右で大きさの違う音声（.wav / .mp3。0 は無音、1 は最大）。</summary>
    public static void WriteStereo(string path, double left, double right, double seconds = 2) =>
        Encode(path, Invariant($"av://lavfi:aevalsrc={left}*sin(2764.6*t)|{right}*sin(2764.6*t):duration={seconds}"), null,
            [("vid", "no"), ("oac", Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? "libmp3lame" : "pcm_s16le")]);

    /// <summary>音の加工（af）をかけて .wav に書く（加工が効いたかを波形で確かめる）。</summary>
    internal static void WriteFiltered(string source, string path, string filters) =>
        Encode(path, source, null, [("vid", "no"), ("oac", "pcm_s16le"), ("af", filters)]);

    private static void Encode(string path, string source, string? audioSource, (string Name, string Value)[] options)
    {
        var handle = LibMpv.mpv_create();
        if (handle == 0)
            throw new PlaybackException("再生部品を起動できません");
        try
        {
            var settings = new List<(string, string)>
            {
                ("config", "no"), ("load-scripts", "no"), ("ytdl", "no"), ("terminal", "no"),
                ("vo", "null"), ("ao", "null"), ("o", path),
            };
            if (audioSource is not null)
                settings.Add(("audio-files", audioSource));
            settings.AddRange(options);
            foreach (var (name, value) in settings)
            {
                if (LibMpv.mpv_set_option_string(handle, name, value) < 0)
                    throw new PlaybackException($"書き出しの設定 {name} に失敗しました");
            }
            if (LibMpv.mpv_initialize(handle) < 0)
                throw new PlaybackException("再生部品を起動できません");
            LibMpv.Command(handle, wait: true, ["loadfile", source]);
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                var e = Marshal.PtrToStructure<LibMpv.Event>(LibMpv.mpv_wait_event(handle, 1));
                if (e.EventId != LibMpv.EventId.EndFile)
                    continue;
                var end = Marshal.PtrToStructure<LibMpv.EventEndFile>(e.Data);
                if (end.Reason == LibMpv.EndFileReason.Error)
                    throw new PlaybackException($"書き出しに失敗しました: {LibMpv.ErrorText(end.Error)}");
                break;
            }
        }
        finally
        {
            // ここで出力ファイルを閉じ終える
            LibMpv.mpv_terminate_destroy(handle);
        }
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new PlaybackException($"書き出しに失敗しました: {path}");
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
