using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.Core.Model;
using MediaShelf.Reading;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// ダウンロードの画面の絵を、見えている分だけ裏で読む（2026-12-16）。サイトで見えていた絵の控え（<see cref="ThumbnailCache"/>）を使い、
/// 控えがなければ保存したファイルから作る（保存先のドライブは遅いので 1 つずつ）。動画の長さ・ページ数も、ここで 1 回だけ測る。
/// 画面のスレッドで呼ぶ。遠くへ離れたものの絵は手放す。
/// </summary>
internal sealed class ArrivalPictures(Func<string, string, string> thumbPath, Dispatcher dispatcher)
{
    /// <summary>絵を持っておく数（1 枚 0.3 MB ほど。見えているものは、これより多くても持つ）。</summary>
    private const int Keep = 150;

    private const int Readers = 3;

    private readonly Lock _lock = new();
    private readonly LinkedList<ArrivalItem> _waiting = []; // 後ろほど新しい（今見ているものから先に読む）
    private readonly LinkedList<ArrivalItem> _files = [];
    private readonly HashSet<ArrivalItem> _wanted = [];
    private readonly LinkedList<ArrivalItem> _shown = [];
    private readonly ConcurrentQueue<Action> _done = new();
    private int _reading, _readingFiles, _posted;

    /// <summary>保存したファイルの絵（なければ null）。裏で呼ぶ。</summary>
    public Func<string, BitmapSource?>? OfFile { get; set; }

    /// <summary>動画の長さ・ページ数が分かった（覚えておくため）。画面のスレッドで呼ぶ。</summary>
    public Action<ArrivalItem>? Measured { get; set; }

    /// <summary>絵を読んで、初めて形が分かった。画面のスレッドで呼ぶ。</summary>
    public Action<ArrivalItem>? Shaped { get; set; }

    /// <summary>絵を読む高さ（画素）。大きくしたら、読んであるものを読み直す。</summary>
    public int Height
    {
        get;
        set
        {
            var grew = value > field;
            field = value;
            if (!grew)
                return;
            foreach (var item in _shown.ToList())
            {
                if (_wanted.Contains(item))
                    Ask(item, again: true);
                else
                {
                    item.DropPicture();
                    _shown.Remove(item);
                }
            }
        }
    } = 260;

    /// <summary>読んでいる途中のものがないか（テスト・見本の画面）。</summary>
    public bool IsIdle
    {
        get
        {
            lock (_lock)
                return _waiting.Count + _files.Count + _reading + _readingFiles == 0 && _done.IsEmpty;
        }
    }

    /// <summary>見えるようになった: 絵がなければ読む。</summary>
    public void Want(ArrivalItem item)
    {
        if (!_wanted.Add(item))
            return;
        _shown.Remove(item);
        _shown.AddLast(item);
        Ask(item);
    }

    /// <summary>もう一度読む（サイトの絵が、あとから届いた）。</summary>
    public void Again(ArrivalItem item)
    {
        if (_wanted.Contains(item))
            Ask(item, again: true);
    }

    private void Ask(ArrivalItem item, bool again = false)
    {
        var picture = again || item is { Picture: null, HasNoPicture: false };
        if (!picture && !NeedsLength(item))
            return;
        lock (_lock)
        {
            if (picture)
                Queue(_waiting, item);
            else
                Queue(_files, item);
        }
        Start();
    }

    private static void Queue(LinkedList<ArrivalItem> list, ArrivalItem item)
    {
        list.Remove(item);
        list.AddLast(item);
    }

    /// <summary>見えなくなった。多すぎれば、前に見たものの絵から手放す。</summary>
    public void Leave(ArrivalItem item)
    {
        _wanted.Remove(item);
        lock (_lock)
        {
            _waiting.Remove(item);
            _files.Remove(item);
        }
        for (var node = _shown.First; node is not null && _shown.Count > Keep;)
        {
            var next = node.Next;
            if (!_wanted.Contains(node.Value))
            {
                node.Value.DropPicture();
                _shown.Remove(node);
            }
            node = next;
        }
    }

    private static bool NeedsLength(ArrivalItem item) => item is { IsDone: true, IsMeasured: false, LengthText: "", Path: { } path }
        && FileClassifier.Classify(path) is FileCategory.Video or FileCategory.Audio or FileCategory.Archive;

    private void Start()
    {
        lock (_lock)
        {
            while (_reading < Math.Min(Readers, _waiting.Count))
            {
                _reading++;
                _ = Task.Run(ReadPictures);
            }
            if (_readingFiles == 0 && _files.Count > 0)
            {
                _readingFiles++;
                _ = Task.Run(ReadFiles);
            }
        }
    }

    private ArrivalItem? Take(LinkedList<ArrivalItem> list, ref int running)
    {
        lock (_lock)
        {
            if (list.Last is not { } last)
            {
                running--;
                return null;
            }
            list.RemoveLast();
            return last.Value;
        }
    }

    private void ReadPictures()
    {
        while (Take(_waiting, ref _reading) is { } item)
        {
            var picture = item.Id.Length == 0 ? null : Decode(thumbPath(item.Source, item.Id), Height);
            if (picture is null && item.IsDone && item.Path is { Length: > 0 })
            {
                lock (_lock)
                    Queue(_files, item); // 保存したファイルから作る
                Start();
                continue;
            }
            var gray = item.IsDone ? null : GrayOf(picture);
            var length = NeedsLength(item);
            Post(() =>
            {
                Give(item, picture, gray);
                if (length)
                    Ask(item);
            });
        }
    }

    /// <summary>保存したファイルを 1 つずつ: 控えのない絵と、長さ。</summary>
    private void ReadFiles()
    {
        while (Take(_files, ref _readingFiles) is { } item)
        {
            var path = item.Path!;
            BitmapSource? picture = null;
            var needsPicture = item.Picture is null;
            int? seconds = null, pages = null;
            var exists = File.Exists(path) || Directory.Exists(path);
            try
            {
                if (exists && needsPicture)
                    picture = OfFile?.Invoke(path);
                if (exists && NeedsLength(item))
                {
                    if (FileClassifier.Classify(path) is FileCategory.Archive or FileCategory.Pdf)
                        pages = MediaLength.PagesOf(path);
                    else if (MediaLength.OfVideo(path) is { } length)
                        seconds = Math.Max(1, (int)Math.Round(length.TotalSeconds));
                }
            }
            catch (Exception ex)
            {
                CrashLog.Write($"届いたものの絵・長さを読めなかった: {ex.GetType().Name}: {ex.Message}"); // 1 つ読めなくても、次のものは読む
            }
            Post(() =>
            {
                if (needsPicture)
                    Give(item, picture, null);
                if (item.IsMeasured)
                    return;
                item.SetLength(seconds, pages);
                if (seconds is not null || pages is not null)
                    Measured?.Invoke(item);
            });
        }
    }

    private void Give(ArrivalItem item, BitmapSource? picture, ImageSource? gray)
    {
        var learned = picture is not null && !item.HasShape;
        if (learned)
            item.SetShape((double)picture!.PixelWidth / picture.PixelHeight);
        item.SetPicture(picture, gray);
        if (learned)
            Shaped?.Invoke(item);
    }

    /// <summary>画面のスレッドへまとめて渡す（1 枚ごとに画面を起こさない）。</summary>
    private void Post(Action action)
    {
        _done.Enqueue(action);
        if (Interlocked.Exchange(ref _posted, 1) == 1)
            return;
        dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            Interlocked.Exchange(ref _posted, 0);
            while (_done.TryDequeue(out var next))
                next();
        });
    }

    /// <summary>
    /// 絵を並べる前に、形（横 ÷ 縦）だけを先に調べる（裏で呼ぶ。控えのあるものだけ。絵は開かず見出しだけを読む）。
    /// 返すのは分かったものだけ。画面のスレッドで <see cref="ArrivalItem.SetShape"/> に渡す。
    /// </summary>
    public List<(ArrivalItem Item, double Ratio)> ShapesOf(IEnumerable<ArrivalItem> items)
    {
        var found = new List<(ArrivalItem, double)>();
        foreach (var item in items)
        {
            if (!item.HasShape && item.Id.Length > 0 && SizeOf(thumbPath(item.Source, item.Id)) is { } size)
                found.Add((item, (double)size.Width / size.Height));
        }
        return found;
    }

    private static (int Width, int Height)? SizeOf(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var frame = BitmapDecoder.Create(file, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            return frame.PixelWidth > 0 && frame.PixelHeight > 0 ? (frame.PixelWidth, frame.PixelHeight) : null;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    /// <summary>控えの絵を、出す大きさで読む（小さい絵は、そのままの大きさ）。</summary>
    internal static BitmapSource? Decode(string path, int height)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            return Decode(File.ReadAllBytes(path), height);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    internal static BitmapSource? Decode(byte[] bytes, int height)
    {
        try
        {
            var natural = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0].PixelHeight;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (natural > height)
                image.DecodePixelHeight = height;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    internal static BitmapSource? GrayOf(BitmapSource? picture)
    {
        if (picture is null)
            return null;
        var gray = new FormatConvertedBitmap(picture, PixelFormats.Gray8, null, 0);
        var made = new CachedBitmap(gray, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        made.Freeze();
        return made;
    }

    private static bool IsUnreadable(Exception ex) =>
        ex is NotSupportedException or IOException or UnauthorizedAccessException or FileFormatException or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or OverflowException;
}
