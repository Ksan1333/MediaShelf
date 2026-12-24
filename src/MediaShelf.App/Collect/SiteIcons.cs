using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイドバーに出すサイトのアイコン。サイトのタブでページを開いたときにブラウザが読んだアイコン（favicon）を、
/// データフォルダの icons に「提供元.png」で保存しておき、次の起動からはそれを使う。
/// </summary>
public sealed class SiteIcons(string folder)
{
    const int MaxBytes = 512 * 1024;

    string PathFor(string key) => Path.Combine(folder, key + ".png");

    public ImageSource? Load(string key) => Decode(PathFor(key));

    /// <summary>PNG を保存して画像を返す。読めない画像なら保存せず null。</summary>
    public ImageSource? Save(string key, byte[] png)
    {
        if (png.Length == 0 || png.Length > MaxBytes) return null;
        try
        {
            Directory.CreateDirectory(folder);
            var path = PathFor(key);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, png);
            if (Decode(tmp) is not { } image) { File.Delete(tmp); return null; }
            File.Move(tmp, path, overwrite: true);
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>アイコン（.ico / .png）を1回だけ取得して PNG で保存する。取れなければ null。</summary>
    public async Task<ImageSource?> DownloadAsync(string key, string url)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
            var bytes = await http.GetByteArrayAsync(url);
            if (bytes.Length == 0 || bytes.Length > MaxBytes) return null;
            // .ico は大きさ違いの画像を複数持つので、一番大きいものを PNG にする
            var decoder = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return Save(key, ms.ToArray());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or NotSupportedException
                                   or FileFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    static ImageSource? Decode(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache; // 同じ場所に取り直したら、新しいほうを出す
            image.DecodePixelWidth = 36; // 18px の表示で、高DPIでもぼやけない大きさ
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
