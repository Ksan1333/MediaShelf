using System.IO;
using System.Globalization;

namespace MediaShelf.App.Diagnostics;

/// <summary>コマンドライン: --render-snapshot &lt;out.png&gt; [--size 1280x800] [--scale 1.0] [--demo]</summary>
public sealed record SnapshotOptions(string OutputPath, int Width, int Height, double Scale, bool Demo = false)
{
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 800;

    /// <summary>引数を解釈する。スナップショット指定がなければ options を null にして true を返す。</summary>
    public static bool TryParse(IReadOnlyList<string> args, out SnapshotOptions? options, out string? error)
    {
        options = null;
        error = null;
        string? output = null;
        int width = DefaultWidth, height = DefaultHeight;
        double scale = 1.0;
        var demo = false;

        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name == "--demo")
            {
                demo = true;
                continue;
            }
            if (name is not ("--render-snapshot" or "--size" or "--scale"))
                continue;

            var value = i + 1 < args.Count ? args[++i] : null;
            var ok = value is not null && name switch
            {
                "--render-snapshot" => (output = value) is not null,
                "--size" => TryParseSize(value, out width, out height),
                _ => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out scale) && scale is > 0 and <= 4,
            };
            if (!ok)
            {
                error = $"引数が不正です: {name} {value}";
                return false;
            }
        }

        if (output is not null)
            options = new SnapshotOptions(Path.GetFullPath(output), width, height, scale, demo);
        return true;
    }

    private static bool TryParseSize(string text, out int width, out int height)
    {
        width = height = 0;
        var parts = text.Split('x', 'X');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out width)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out height)
            && width is > 0 and <= 8192 && height is > 0 and <= 8192;
    }
}
