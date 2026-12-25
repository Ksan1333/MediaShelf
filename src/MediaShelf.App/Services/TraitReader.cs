using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using MediaShelf.App.AiTagging;
using MediaShelf.App.SemanticSearch;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Playback;
using MediaShelf.Reading;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>作品を読むときに使う AI など。使うまで開かない（入っていなければ null を返す）。</summary>
public sealed record TraitTools(Func<IImageTagger?> Tagger, Func<ISemanticModel?> Semantic, Func<IPictureTextReader?> Text, Func<string, string> TagName, ThumbnailService? Covers);

/// <summary>作品を 1 つずつ読んで、種類をさらに分けるための値を出す。元のファイルは変えない。1 つのスレッドから使う。</summary>
public sealed class TraitReader(LibraryService library, IReadOnlyList<RootStatus> roots, WorkTraits known, TraitTools tools) : IDisposable
{
    /// <summary>かながこの割合より多ければ日本語（同人誌は少ないものでも 57%、ハングルを読み違えたものは 34% だった）。</summary>
    private const double KanaShare = 0.45;

    /// <summary>これより字が少なければ、言葉は分からない。</summary>
    private const int LeastLetters = 20;

    private readonly Lazy<IImageTagger?> _tagger = new(tools.Tagger);
    private readonly Lazy<ISemanticModel?> _semantic = new(tools.Semantic);
    private readonly Lazy<IPictureTextReader?> _text = new(tools.Text);
    private readonly Lazy<LengthReader> _media = new(() => new());
    private readonly Lazy<IReadOnlySet<string>> _transcribed = new(library.Transcribed);
    private readonly List<ClipVector> _vectors = [];
    private IReadOnlyDictionary<string, IndexFile>? _unread;
    private PictureSense? _sense;

    /// <summary>1 つ読むのにかかる時間の見込み（秒。手元の作品で測った平均。HDD に置いてあり、AI は CPU で動かすとき）。</summary>
    public static double SecondsOf(Trait trait, MediaKind kind) => (trait, kind) switch
    {
        (Trait.Pages, _) => .03,
        (Trait.Size, _) => .07,
        (Trait.Color, MediaKind.Image) => .09,
        (Trait.Color, _) => .3,
        (Trait.Motion, _) => .06,
        (Trait.Script, _) => .003,
        (Trait.Age, MediaKind.Image) => .35,
        (Trait.Age, MediaKind.Audio) => .34,
        (Trait.Age, MediaKind.Game) => .05,
        (Trait.Age, _) => 2,
        (Trait.Photo, MediaKind.Image) or (Trait.Subject, _) => .15,
        (Trait.Photo, MediaKind.Video) => 1,
        (Trait.Photo, _) => .56,
        (Trait.Origin, _) => .45,
        (Trait.Language, MediaKind.Audio) => .003,
        _ => .42,
    };

    /// <summary>読んで分かったもの（分からなければ「?」）。</summary>
    /// <exception cref="IOException">ない・使用中（次の機会に読む）。</exception>
    public IReadOnlyDictionary<Trait, string> Read(WorkSummary work, IReadOnlyCollection<Trait> wanted, CancellationToken cancel)
    {
        var found = new Dictionary<Trait, string>();
        try
        {
            using var pictures = new Pictures(library, work, roots, tools.Covers, cancel);
            foreach (var trait in wanted.Order())
            {
                cancel.ThrowIfCancellationRequested();
                if (!found.ContainsKey(trait))
                    found[trait] = Read(work, trait, pictures, found, cancel) ?? SplitParts.Unknown;
            }
        }
        catch (Exception ex) when (!IsPassing(ex) && ex is ReadingException or InvalidDataException or NotSupportedException or ArgumentException or PlaybackException or OutOfMemoryException
            or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
        {
            // 壊れている・鍵がかかっている: 変わるまで読み直さない
            foreach (var trait in wanted)
                found.TryAdd(trait, SplitParts.Unknown);
        }
        catch (ReadingException ex)
        {
            throw new IOException(ex.Message, ex);
        }
        return found;
    }

    /// <summary>あとで読めば読めるかもしれない（使用中・外れたなど）。壊れた書庫も、中に IOException を持つことがある。</summary>
    private static bool IsPassing(Exception? ex) => ex is IOException or UnauthorizedAccessException || ex is ReadingException && IsPassing(ex.InnerException);

    private string? Read(WorkSummary work, Trait trait, Pictures pictures, Dictionary<Trait, string> found, CancellationToken cancel) => trait switch
    {
        Trait.Pages => pictures.CountPages() is > 0 and var pages ? pages.ToString(CultureInfo.InvariantCulture) : null,
        Trait.Size => SizeOf(work, pictures, cancel) is { } size ? $"{size.Width}x{size.Height}" : null,
        Trait.Color => ColorOf(pictures),
        Trait.Motion => pictures.Count == 0 ? null : pictures.Moves() ? SplitParts.Yes : SplitParts.No,
        Trait.Script => library.HasScript(work, roots, _transcribed.Value) ? SplitParts.Yes : SplitParts.No,
        Trait.Age => AgeOf(work, pictures, found, cancel),
        Trait.Photo => PhotoOf(work, pictures, found, cancel),
        Trait.Subject => pictures.FileAt(0) is { } file ? Look(work, file, found) is { } vector ? _sense!.SubjectOf(vector) : null : null,
        Trait.Origin => OriginOf(work, pictures),
        Trait.Language => work.Kind == MediaKind.Audio ? LanguageOfSound(work) : LanguageOfPages(pictures, cancel),
        _ => null,
    };

    private (int Width, int Height)? SizeOf(WorkSummary work, Pictures pictures, CancellationToken cancel)
    {
        if (work.Kind == MediaKind.Video)
            return pictures.Video is { } video ? _media.Value.ReadSize(video, cancel) : null;
        if (pictures.FileAt(0) is not { } file)
            return null;
        using (var codec = SKCodec.Create(file)) // 先頭だけを読む
            if (codec is not null)
                return codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom
                    ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
        using var other = WdTagger.Decode(file); // HEIC など
        return (other.Width, other.Height);
    }

    // ---- カラーか白黒か ----

    private static string? ColorOf(Pictures pictures)
    {
        // 表紙と奥付はカラーのことが多いので、本は中の 3 ページで決める
        var files = pictures.Count <= 3 ? [pictures.FileAt(0)] : new[] { .3, .5, .7 }.Select(pictures.FileAt).ToList();
        var colored = files.OfType<string>().Select(IsColored).ToList();
        return colored.Count == 0 ? null : colored.Count(c => c) * 2 > colored.Count ? SplitParts.Color : SplitParts.Mono;
    }

    private static bool IsColored(string file)
    {
        using var small = Shrink(file, 160);
        return ColoredShare(small.Bytes, small.Width, small.Height, small.RowBytes) > 0.03;
    }

    /// <summary>
    /// 色の付いた点の割合。黄ばんだ紙や青い印刷の白黒は、色がどこも同じ向きで明るさに比例するので、その分を引いてから数える。
    /// </summary>
    internal static double ColoredShare(byte[] bgra, int width, int height, int rowBytes)
    {
        var points = new List<(float Light, float Blue, float Red)>(width * height);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var at = (y * rowBytes) + (x * 4);
                var (b, g, r) = (bgra[at], bgra[at + 1], bgra[at + 2]);
                var light = (.299f * r) + (.587f * g) + (.114f * b);
                points.Add((light, b - light, r - light));
            }
        if (points.Count == 0)
            return 0;
        // 紙の色: 明るいほうの 4 分の 1 の点の、色のずれの中央の値
        var paper = points.OrderByDescending(p => p.Light).Take(Math.Max(1, points.Count / 4)).ToList();
        var (light0, blue, red) = (Middle(paper.Select(p => p.Light)), Middle(paper.Select(p => p.Blue)), Middle(paper.Select(p => p.Red)));
        // 紙そのものが濃い色なら、紙ではなく絵
        if (Math.Abs(blue) + Math.Abs(red) > 90)
            return 1;
        return points.Count(p =>
        {
            var share = light0 > 0 ? p.Light / light0 : 0;
            return Math.Abs(p.Blue - (blue * share)) + Math.Abs(p.Red - (red * share)) > 28;
        }) / (double)points.Count;

        static float Middle(IEnumerable<float> values) => values.Order().ToList() is var sorted ? sorted[sorted.Count / 2] : 0;
    }

    /// <summary>長いほうが side ほどの、小さな絵。</summary>
    private static SKBitmap Shrink(string file, int side)
    {
        SKBitmap? read = null;
        using (var codec = SKCodec.Create(file))
            if (codec is not null)
            {
                // JPEG は小さく読める
                var scaled = codec.GetScaledDimensions(Math.Min(1f, side * 2f / Math.Max(codec.Info.Width, codec.Info.Height)));
                var info = new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                read = new SKBitmap(info);
                if (codec.GetPixels(info, read.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                {
                    read.Dispose();
                    read = null;
                }
            }
        read ??= WdTagger.Decode(file);
        using (read)
        {
            var scale = Math.Min(1.0, (double)side / Math.Max(read.Width, read.Height));
            var small = new SKBitmap(new SKImageInfo(Math.Max(1, (int)(read.Width * scale)), Math.Max(1, (int)(read.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Opaque));
            using var canvas = new SKCanvas(small);
            canvas.Clear(SKColors.White); // 透明な所は白い紙とみなす
            using var image = SKImage.FromBitmap(read);
            canvas.DrawImage(image, new SKRect(0, 0, small.Width, small.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            return small;
        }
    }

    // ---- 写真か絵か・写っているもの ----

    /// <summary>画像 1 枚のベクトル（モデルが入っていなければ null）。写っているものと、写真か絵かも一緒に分かる。</summary>
    private float[]? Look(WorkSummary work, string file, Dictionary<Trait, string> found)
    {
        if (_semantic.Value is not { } model)
            return null;
        _sense ??= new(model);
        var vector = model.EmbedImage(file);
        if (work.Kind == MediaKind.Image && work.Unit == WorkUnit.File)
        {
            (found[Trait.Subject], found[Trait.Photo]) = (_sense.SubjectOf(vector), _sense.PhotoOf(vector));
            _unread ??= library.UnreadPictures(model.ModelName);
            if (_unread.TryGetValue(CatalogStore.PathKey(file), out var index))
                _vectors.Add(new(index.Key, index.Size, index.ModifiedAt, vector));
        }
        return vector;
    }

    /// <summary>「意味で探す」にも使えるように、読んだ画像のベクトルを残す。</summary>
    public void SaveVectors()
    {
        if (_vectors.Count > 0)
            library.SavePictureVectors(_sense!.ModelName, [.. _vectors]);
        _vectors.Clear();
    }

    private string? PhotoOf(WorkSummary work, Pictures pictures, Dictionary<Trait, string> found, CancellationToken cancel)
    {
        double[] places = work.Kind == MediaKind.Video ? [.3, .6] : pictures.Count > 1 ? [0, .5] : [0];
        var seen = new List<float[]>();
        foreach (var file in places.Select(pictures.FileAt).OfType<string>().Distinct())
        {
            cancel.ThrowIfCancellationRequested();
            if (Look(work, file, found) is { } vector)
                seen.Add(vector);
        }
        return seen.Count == 0 ? null : _sense!.PhotoOf(seen, work.Kind == MediaKind.Video ? PictureSense.VideoCut : PictureSense.PhotoCut);
    }

    // ---- エロかどうか・原作 ----

    /// <summary>写っているものがこれなら、AI で年齢区分を見なくてよい（写真のほとんどを飛ばせる）。</summary>
    private static readonly string[] Harmless = ["food", "scenery", "building", "vehicle"];

    /// <summary>表紙で R18 と分かれば、そこで終わる。違えば中を 3 枚見る。</summary>
    private string? AgeOf(WorkSummary work, Pictures pictures, Dictionary<Trait, string> found, CancellationToken cancel)
    {
        var isPicture = work.Kind == MediaKind.Image && work.Unit == WorkUnit.File;
        if (isPicture && pictures.FileAt(0) is { } one)
        {
            var subject = found.GetValueOrDefault(Trait.Subject) ?? known.Trait(work, Trait.Subject);
            if (subject is null && Look(work, one, found) is not null)
                subject = found[Trait.Subject];
            if (subject is not null && Harmless.Contains(subject) && (found.GetValueOrDefault(Trait.Photo) ?? known.Trait(work, Trait.Photo)) == SplitParts.Photo)
                return nameof(AgeRating.General);
        }
        if (_tagger.Value is not { } tagger)
            return null;
        // 表紙は、前に AI のタグを付けたときに見ていれば飛ばす
        var highest = isPicture || work.AiAgeRating is not { } ai || ai == AgeRating.Unrated ? AgeRating.Unrated : ai;
        IEnumerable<double> places = work.Kind == MediaKind.Video ? [.2, .5, .8] : [.. highest == AgeRating.Unrated ? [0.0] : Array.Empty<double>(), .. pictures.Count > 1 ? [.25, .5, .75] : Array.Empty<double>()];
        foreach (var file in places.Select(pictures.FileAt).OfType<string>().Distinct())
        {
            cancel.ThrowIfCancellationRequested();
            var seen = tagger.Analyze(file);
            var rating = AgeRatingClassifier.Classify(seen.Tags, seen.Ratings);
            if (rating > highest)
                highest = rating;
            if (highest == AgeRating.R18)
                break;
        }
        return highest == AgeRating.Unrated ? null : highest.ToString();
    }

    /// <summary>表紙のキャラクターから、作品名（分からなければ空）。</summary>
    private string? OriginOf(WorkSummary work, Pictures pictures)
    {
        if (work.HasAiTags)
            return ""; // もう AI で見て、キャラクターは見つかっていない
        if (_tagger.Value is not { } tagger || pictures.FileAt(0) is not { } file)
            return null;
        return tagger.Analyze(file).Tags.Where(t => t.Score > AiTagNames.MinScore).Select(t => SplitNames.OriginOfTag(tools.TagName(t.Name))).OfType<string>()
            .CountBy(o => o).OrderByDescending(o => o.Value).ThenBy(o => o.Key, StringComparer.Ordinal).FirstOrDefault().Key ?? "";
    }

    // ---- 言葉 ----

    private string? LanguageOfPages(Pictures pictures, CancellationToken cancel)
    {
        if (_text.Value is not { } reader)
            return null;
        var text = "";
        foreach (var file in new[] { .35, .6 }.Select(pictures.FileAt).OfType<string>().Distinct())
        {
            cancel.ThrowIfCancellationRequested();
            using var page = Shrink(file, 1800);
            text += reader.Read(new PageBitmap(page.Width, page.Height, page.Bytes));
        }
        return LanguageOf(text);
    }

    /// <summary>聞き取った文があればそれで、なければ題名のかなで決める。</summary>
    private string? LanguageOfSound(WorkSummary work)
    {
        var files = work.Unit == WorkUnit.File ? [library.PlaceOf(work, roots) ?? throw new IOException("ドライブが接続されていません")] : library.FilesIn(work, roots);
        var spoken = files.Where(f => _transcribed.Value.Contains(CatalogStore.PathKey(f))).Take(3).SelectMany(f => library.GetTranscript(f)?.Lines ?? []).Take(200).Select(l => l.Text);
        return LanguageOf(string.Concat(spoken)) ?? (work.SourcePath.Any(IsKana) ? SplitParts.Japanese : null);
    }

    private static bool IsKana(char c) => c is >= '\u3041' and <= '\u30FF' and not ('ー' or '・');

    internal static string? LanguageOf(string text)
    {
        var letters = text.Count(char.IsLetter);
        return letters < LeastLetters ? null : text.Count(IsKana) > letters * KanaShare ? SplitParts.Japanese : SplitParts.Foreign;
    }

    public void Dispose()
    {
        if (_tagger.IsValueCreated)
            _tagger.Value?.Dispose();
        if (_semantic.IsValueCreated)
            _semantic.Value?.Dispose();
        if (_media.IsValueCreated)
            _media.Value.Dispose();
    }

    /// <summary>作品の中の絵を、1 枚ずつファイルにする（本はページ、動画はコマ、音声とゲームはジャケット）。要るものだけを取り出し、閉じると消す。</summary>
    private sealed class Pictures(LibraryService library, WorkSummary work, IReadOnlyList<RootStatus> roots, ThumbnailService? covers, CancellationToken cancel) : IDisposable
    {
        private readonly Dictionary<double, string?> _files = [];
        private IPageSource? _book;
        private List<int>? _pages;
        private string? _folder;

        private bool IsPicture => work.Kind == MediaKind.Image && work.Unit == WorkUnit.File;

        /// <summary>本のページか画像の数（動画のページは数えない）。</summary>
        public int Count => IsPicture ? 1 : work.Kind is MediaKind.Video or MediaKind.Audio or MediaKind.Game ? FileAt(0) is null ? 0 : 1 : Pages.Count;

        /// <summary>本の厚さ。書庫は、目録だけを読む（巻ごとの書庫をまとめた大きなものも、取り出さずに数えられる）。</summary>
        public int CountPages() => _pages is null && work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Archive ? library.CountPages(Place) : Count;

        /// <summary>動画のファイル。</summary>
        public string? Video => field ??= work.Unit == WorkUnit.File ? Place : library.FilesIn(work, roots).Where(f => FileClassifier.Classify(f) == FileCategory.Video)
            .OrderBy(f => f.Count(c => c == '\\')).ThenBy(f => f, NaturalStringComparer.Instance).FirstOrDefault();

        private string Place => library.PlaceOf(work, roots) is { } path ? path : throw new IOException("ドライブが接続されていません");

        private List<int> Pages
        {
            get
            {
                if (_pages is null)
                {
                    _book = library.OpenAnyBook(work, roots);
                    var videos = _book as IVideoPageSource;
                    _pages = _book is null ? [] : [.. Enumerable.Range(0, _book.Pages.Count).Where(i => videos?.IsVideo(i) != true)];
                }
                return _pages;
            }
        }

        /// <param name="place">0 = 表紙、0.5 = 真ん中。</param>
        public string? FileAt(double place)
        {
            if (IsPicture)
                return Place;
            if (work.Kind is not (MediaKind.Video or MediaKind.Audio or MediaKind.Game))
                place = Pages.Count == 0 ? 0 : (int)(Pages.Count * place);
            if (!_files.TryGetValue(place, out var file))
                _files[place] = file = work.Kind switch
                {
                    MediaKind.Video => Frame(place),
                    MediaKind.Audio or MediaKind.Game => Jacket(),
                    _ => Pages.Count == 0 ? null : Page(Pages[(int)place]),
                };
            return file;
        }

        private string NewFile(string extension)
        {
            _folder ??= Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MediaShelf", "traits", Guid.NewGuid().ToString("N"))).FullName;
            return Path.Combine(_folder, _files.Count.ToString(CultureInfo.InvariantCulture) + extension);
        }

        private string? Page(int index)
        {
            if (_book is IRenderedPageSource drawn)
            {
                var page = drawn.RenderPage(index, 1800);
                var file = NewFile(".jpg");
                using var bitmap = new SKBitmap(new SKImageInfo(page.Width, page.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
                System.Runtime.InteropServices.Marshal.Copy(page.Bgra, 0, bitmap.GetPixels(), page.Bgra.Length);
                using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 92);
                using var stream = File.Create(file);
                data.SaveTo(stream);
                return file;
            }
            var saved = NewFile(Path.GetExtension(_book!.Pages[index]).ToLowerInvariant());
            File.WriteAllBytes(saved, _book.ReadPage(index));
            return saved;
        }

        private string? Frame(double place)
        {
            var file = NewFile(".jpg");
            return Video is { } video && VideoFrames.Extract(video, [place > 0 ? place : .2], [file], 448, cancel) == 1 ? file : null;
        }

        /// <summary>音声とゲームのジャケット（種類のアイコンは使わない）。</summary>
        private string? Jacket()
        {
            if (covers is null || work.ThumbnailMode is not (ThumbnailMode.Image or ThumbnailMode.ZipFirstImage) || library.PlaceOf(work, roots) is not { } path)
                return null;
            // 作品の場所から相対パスを除いたものが、登録したフォルダー（登録していないフォルダーの作品は、どちらも絶対パス）
            var root = Path.IsPathFullyQualified(work.SourcePath) ? "" : path[..^work.SourcePath.Length];
            if (covers.RenderCover(work, root, 600) is not { } cover)
                return null;
            var file = NewFile(".png");
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(cover) } };
            using var stream = File.Create(file);
            encoder.Save(stream);
            return file;
        }

        /// <summary>動く絵が入っているか（はじめの 3 つまで見る）。</summary>
        public bool Moves()
        {
            if (IsPicture)
                return IsMoving(Place);
            var candidates = Pages.Where(i => Path.GetExtension(_book!.Pages[i]).ToLowerInvariant() is ".gif" or ".webp" or ".png" or ".apng" or ".avif").Take(3);
            return candidates.Any(i => IsMoving(Page(i)!));
        }

        private static bool IsMoving(string file)
        {
            Span<byte> head = stackalloc byte[4096];
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                head = head[..stream.ReadAtLeast(head, head.Length, false)];
            if (head.Length > 8 && head[0] == 0x89 && head[1..4].SequenceEqual("PNG"u8))
                return head.IndexOf("acTL"u8) >= 0; // 動く PNG の印は、絵より前にある
            if (head.Length > 12 && head[4..8].SequenceEqual("ftyp"u8))
                return head[8..12].SequenceEqual("avis"u8);
            using var codec = SKCodec.Create(file);
            return codec?.FrameCount > 1;
        }

        public void Dispose()
        {
            _book?.Dispose();
            if (_folder is null)
                return;
            try
            {
                Directory.Delete(_folder, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 一時フォルダーなので、Windows が片付ける
            }
        }
    }
}
