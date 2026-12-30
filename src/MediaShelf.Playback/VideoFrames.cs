using System.Globalization;
using System.Runtime.InteropServices;

namespace MediaShelf.Playback;

/// <summary>
/// 動画の途中のコマを JPEG に書き出す（2026-11-22 ユーザー希望「閲覧の 3: 動画カードのスクラブ」）。
/// mpv の vo=image で、指定した位置（全体の割合）のコマを 1 枚ずつ書く。音もウィンドウも出さない。元の動画は読むだけ。
/// </summary>
public static class VideoFrames
{
    /// <summary>
    /// positions（0〜1 の割合）ごとに 1 枚、outputs の同じ番号のパスへ書く。書けた枚数を返す（途中で止めたら、そこまで）。
    /// width は書き出す横幅（縦は比を保つ）。
    /// </summary>
    public static int Extract(string video, IReadOnlyList<double> positions, IReadOnlyList<string> outputs, int width = 320,
        CancellationToken cancel = default)
    {
        if (positions.Count != outputs.Count)
            throw new ArgumentException("位置と書き出し先の数が合いません", nameof(outputs));
        var written = 0;
        for (var i = 0; i < positions.Count; i++)
        {
            if (cancel.IsCancellationRequested)
                break;
            if (File.Exists(outputs[i]) || ExtractOne(video, positions[i], outputs[i], width, cancel))
                written++;
        }
        return written;
    }

    private static bool ExtractOne(string video, double position, string output, int width, CancellationToken cancel)
    {
        var folder = output + ".parts";
        nint handle;
        try
        {
            handle = LibMpv.mpv_create();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new PlaybackException("再生部品（libmpv-2.dll）を読み込めません。アプリを入れ直してください", ex);
        }
        if (handle == 0)
            return false;
        try
        {
            Directory.CreateDirectory(folder);
            var percent = Math.Clamp(position, 0, 0.99) * 100;
            var settings = new (string, string)[]
            {
                ("config", "no"), ("load-scripts", "no"), ("ytdl", "no"), ("terminal", "no"), ("osc", "no"),
                ("resume-playback", "no"), ("save-position-on-quit", "no"), ("keep-open", "no"),
                ("idle", "once"), // no だと、起動してから動画を渡すまでの間に「再生するものがない」と終わってしまい、コマが取れないことがある（2026-12-15）
                ("ao", "null"), ("aid", "no"), ("sid", "no"), ("audio-display", "no"),
                ("autoload-files", "no"), // 隣のファイルを探して、フォルダーの全部の名前を読まない
                ("vo", "image"), ("vo-image-format", "jpg"), ("vo-image-jpeg-quality", "80"), ("vo-image-outdir", folder),
                ("frames", "1"), ("hr-seek", "no"), // キーフレームで十分（速さを取る）
                ("start", percent.ToString("0.###", CultureInfo.InvariantCulture) + "%"),
                ("vf", "scale=" + width.ToString(CultureInfo.InvariantCulture) + ":-2"),
            };
            foreach (var (name, value) in settings)
                if (LibMpv.mpv_set_option_string(handle, name, value) < 0)
                    return false;
            if (LibMpv.mpv_initialize(handle) < 0)
                return false;
            using (cancel.Register(() => LibMpv.mpv_wakeup(handle))) // やめたら、すぐ手を止める（これから開く動画と HDD を取り合わない）
            {
                LibMpv.Command(handle, wait: true, ["loadfile", video]);
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < deadline && !cancel.IsCancellationRequested)
                {
                    var e = Marshal.PtrToStructure<LibMpv.Event>(LibMpv.mpv_wait_event(handle, 1));
                    if (e.EventId is LibMpv.EventId.EndFile or LibMpv.EventId.Shutdown)
                        break;
                }
            }
        }
        finally
        {
            LibMpv.mpv_terminate_destroy(handle); // ここで書き終える
        }
        try
        {
            var frame = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.jpg").Order(StringComparer.Ordinal).FirstOrDefault() : null;
            if (frame is null || new FileInfo(frame).Length == 0)
                return false;
            File.Move(frame, output, overwrite: true);
            return true;
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
