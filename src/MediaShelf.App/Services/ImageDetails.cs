using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Services;

/// <summary>
/// 画像の情報（2026-11-22 ユーザー希望「閲覧の 1: 画像の情報（EXIF：カメラ・撮影日・大きさ）の表示」）。
/// 画像の大きさ（px）と、EXIF のカメラ・レンズ・撮影日時・露出・F 値・ISO・焦点距離を読む。
/// WPF の BitmapDecoder で、画素は読まずに頭のメタデータだけを読む（読むだけで、ファイルは変えない）。裏のスレッドで呼ぶ。
/// </summary>
public static class ImageDetails
{
    private static readonly HashSet<string> Readable = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".tif", ".tiff", ".bmp", ".gif", ".webp", ".heic", ".heif", ".jxr", ".wdp" };

    /// <summary>EXIF を読める画像の拡張子か（WPF の WIC で開けるもの）。</summary>
    public static bool CanRead(string path) => Readable.Contains(Path.GetExtension(path));

    /// <summary>画像の情報の行（読めなければ空）。</summary>
    public static IReadOnlyList<InfoRow> Read(string? path)
    {
        if (string.IsNullOrEmpty(path) || !CanRead(path) || !File.Exists(path))
            return [];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
                return [];
            var frame = decoder.Frames[0];
            var rows = new List<InfoRow> { new("画像の大きさ", $"{frame.PixelWidth:N0} × {frame.PixelHeight:N0} px") };
            if (frame.Metadata is BitmapMetadata meta)
                AddExif(rows, meta);
            return rows;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException
                                   or InvalidOperationException or ArgumentException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            return [];
        }
    }

    private static void AddExif(List<InfoRow> rows, BitmapMetadata meta)
    {
        var camera = Join(Safe(() => meta.CameraManufacturer), Safe(() => meta.CameraModel));
        Add(rows, "カメラ", camera);
        Add(rows, "レンズ", Query(meta, "/app1/ifd/exif/{ushort=42036}") as string);
        Add(rows, "撮影日時", TakenText(Safe(() => meta.DateTaken)));
        var exposure = Rational(Query(meta, "/app1/ifd/exif/{ushort=33434}"));
        if (exposure is > 0)
            rows.Add(new("露出時間", ExposureText(exposure.Value)));
        if (Rational(Query(meta, "/app1/ifd/exif/{ushort=33437}")) is > 0 and var f)
            rows.Add(new("F 値", $"f/{f:0.0#}"));
        if (Query(meta, "/app1/ifd/exif/{ushort=34855}") is { } iso && Number(iso) is > 0 and var isoValue)
            rows.Add(new("ISO", isoValue.ToString("0", CultureInfo.InvariantCulture)));
        if (Rational(Query(meta, "/app1/ifd/exif/{ushort=37386}")) is > 0 and var focal)
            rows.Add(new("焦点距離", $"{focal:0.#} mm"));
        Add(rows, "ソフト", Safe(() => meta.ApplicationName));
    }

    /// <summary>「1/250 秒」「0.7 秒」。1/4 秒より長いと、分数では値が変わる（0.7 秒が「1/1 秒」になる）ので小数で書く。</summary>
    internal static string ExposureText(double seconds) => seconds <= 0.25 ? $"1/{Math.Round(1 / seconds):0} 秒" : $"{seconds:0.#} 秒";

    private static string? Safe(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static object? Query(BitmapMetadata meta, string query)
    {
        try
        {
            return meta.ContainsQuery(query) ? meta.GetQuery(query) : null;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>EXIF の有理数（WIC は分子を下位 32 ビット・分母を上位 32 ビットにした 64 ビットで返す）。</summary>
    public static double? Rational(object? value)
    {
        ulong raw;
        switch (value)
        {
            case ulong u:
                raw = u;
                break;
            case long l:
                raw = unchecked((ulong)l);
                break;
            default:
                return Number(value);
        }
        var numerator = (uint)(raw & 0xFFFFFFFF);
        var denominator = (uint)(raw >> 32);
        return denominator == 0 ? null : (double)numerator / denominator;
    }

    private static double? Number(object? value) => value switch
    {
        ushort u => u,
        uint u => u,
        short s => s,
        int i => i,
        ushort[] { Length: > 0 } a => a[0],
        double d => d,
        _ => null,
    };

    /// <summary>撮影日時は WIC が地域の書式の文字で返すので、読めれば「2024/03/05 14:22」にそろえる。</summary>
    private static string? TakenText(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null
        : DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var at) ? WorkInfo.FormatTime(at) : text;

    private static string Join(string? maker, string? model)
    {
        maker = maker?.Trim();
        model = model?.Trim();
        if (string.IsNullOrEmpty(maker))
            return model ?? "";
        if (string.IsNullOrEmpty(model))
            return maker;
        // 「Canon Canon EOS R5」のように型番にメーカー名が入っていれば重ねない
        return model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) ? model : $"{maker} {model}";
    }

    private static void Add(List<InfoRow> rows, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            rows.Add(new(label, value.Trim()));
    }
}
