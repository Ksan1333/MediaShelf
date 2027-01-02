using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.Playback;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 画面書き出し・テスト用の架空ライブラリを作る（§10: 架空のタイトルと自作の短い素材だけ）。
/// 画像はプログラムで描いた抽象的なグラデーション。アニメ 2 話と音声作品 1 件は再生できる本物の短い素材（試験パターンと正弦波）、
/// ほかの動画・音声・EXE はダミーのバイト列（再生すると「壊れている」になる）で、実行もしない。
/// </summary>
public static class DemoLibrary
{
    public const string RootName = "デモライブラリ";

    public static string Create(string parentDirectory)
    {
        var root = Path.Combine(parentDirectory, RootName);
        if (Directory.Exists(root))
            throw new IOException($"既に存在します: {root}");

        File(root, @"10_video\星見サークル; 夜明けの記録.mp4", 42_000);
        File(root, @"10_video\星見サークル; 夜明けの記録.ja.srt", 2_000);
        File(root, @"10_video\@ジャンル^ほのぼの\Touhou^ 架空の弾幕 (sm12345678)_1080p.mp4", 30_000);
        File(root, @"10_video\ABC-123 架空の品番作品 (1).mp4", 25_000);
        File(root, @"70_youtube\27 旅行\20240105 - 架空の旅行記 [abcDEF12345].mp4", 52_000);
        File(root, @"70_youtube\27 旅行\20240105 - 架空の旅行記 [abcDEF12345].info.json", 8_000);
        Image(root, @"70_youtube\27 旅行\20240105 - 架空の旅行記 [abcDEF12345].jpg", 640, 360, seed: 1);
        Media(root, @"20_anime\架空アニメ\架空アニメ - 01.mkv", hue: 0, tone: 440);
        Media(root, @"20_anime\架空アニメ\架空アニメ - 02.mkv", hue: 120, tone: 523);

        Zip(root, @"30_manga\架空作者 (架空サークル)\202401 架空のまんが 第1巻.zip", seed: 2, "001.png", "002.png", "003.png");
        Zip(root, @"30_manga\架空作者 (架空サークル)\202402 架空のまんが 第2巻.cbz", seed: 3, "001.png", "002.png");
        using (var pdf = Create(root, @"30_manga\架空作者 (架空サークル)\架空の画集.pdf"))
            pdf.Write(Pdf(pages: 4, seed: 11, size: 15_000, outline: DemoOutline));

        Image(root, @"40_voice\[RJ00000001] 架空の音声作品\cover.jpg", 480, 480, seed: 4);
        Media(root, @"40_voice\[RJ00000001] 架空の音声作品\mp3\01 はじまり.mp3", hue: 0, tone: 330);
        Media(root, @"40_voice\[RJ00000001] 架空の音声作品\mp3\02 おわり.mp3", hue: 0, tone: 392);
        // 同じ曲の WAV 版（再生では mp3 を使うので、ダミーのまま）
        File(root, @"40_voice\[RJ00000001] 架空の音声作品\wav\01 はじまり.wav", 90_000);
        File(root, @"40_voice\[RJ00000001] 架空の音声作品\wav\02 おわり.wav", 90_000);
        // ブラウザで開く形式の作品（HTML ＋ data の動画・音声。走査でも再生でも HTML は開かない）
        Text(root, @"20_anime\架空サイト\架空の夏休み\架空の夏休み.html", "<!doctype html><title>架空の夏休み</title><p>デモ用</p>\n");
        Text(root, @"20_anime\架空サイト\架空の夏休み\readme.txt", "デモ用の架空の作品です。\n");
        Media(root, @"20_anime\架空サイト\架空の夏休み\A_教室.mkv", hue: 0, tone: 440);
        Media(root, @"20_anime\架空サイト\架空の夏休み\data\video\A_1a.mkv", hue: 120, tone: 523);
        Media(root, @"20_anime\架空サイト\架空の夏休み\data\voice\A_01.mp3", hue: 0, tone: 330);
        Media(root, @"20_anime\架空サイト\架空の夏休み\data\voice\A_02.mp3", hue: 0, tone: 392);
        File(root, @"40_voice\単体\架空サークル - 20240301 - 架空の朗読 [V0001].mp3", 60_000);
        AudioZip(root, @"40_voice\RJ00000004.zip", "架空のささやき", seed: 12);
        File(root, @"40_voice\RJ00000003 架空の動画作品\本編.mp4", 70_000);
        File(root, @"40_voice\RJ00000003 架空の動画作品\おまけ\特典.mp4", 20_000);

        File(root, @"50_game\架空のゲーム [RJ00000002] v1.0\架空のゲーム\Game.exe", 20_000, "NOT-A-REAL-EXE");
        File(root, @"50_game\架空のゲーム [RJ00000002] v1.0\架空のゲーム\readme.txt", 1_000);
        File(root, @"50_game\架空のゲーム [RJ00000002] v1.0\架空のゲーム\unins000.exe", 2_000, "NOT-A-REAL-EXE"); // 主 EXE の候補にしない
        // 同じ階層に EXE が 2 つ（起動のときに選ぶ）
        File(root, @"50_game\架空のRPG 体験版\RPG.exe", 20_000, "NOT-A-REAL-EXE");
        File(root, @"50_game\架空のRPG 体験版\RPG_設定.exe", 8_000, "NOT-A-REAL-EXE");
        // Flash（SWF）: 単体のファイルと、設定ファイル付きのフォルダー（中身はダミー。起動しない）
        File(root, @"50_game\架空のパズル.swf", 4_000, "NOT-A-REAL-SWF");
        File(root, @"50_game\架空のシューティング\shooting.swf", 6_000, "NOT-A-REAL-SWF");
        File(root, @"50_game\架空のシューティング\config.xml", 200, "<config />");
        Zip(root, @"50_game\架空の体験版.zip", seed: 5, "demo/game.exe", "demo/data.bin");

        Image(root, @"60_picture\架空のCG集\001.png", 480, 360, seed: 6);
        Image(root, @"60_picture\架空のCG集\002.png", 480, 360, seed: 7);
        Image(root, @"60_picture\架空のCG集\003.png", 360, 480, seed: 8);
        Image(root, @"60_picture\@camera\20240101_120000_1.jpg", 640, 480, seed: 9);
        Image(root, @"60_picture\@camera\20240101_120005_2.jpg", 640, 480, seed: 10);

        File(root, @"90_other\壊れた.zip", 10, "broken");
        return root;
    }

    /// <summary>
    /// 図形だけの小さな PDF（ページごとに色の違う背景と四角・円。文字やフォントは使わない）。
    /// size を指定すると、先頭のコメント行で埋めてその大きさにする（一覧の容量の見本）。
    /// outline を渡すと目次（しおり）を付ける（v0.36.0。読む順に、深さ付きで。Page が -1 の項目はページでなく URL へ飛ぶ）。
    /// </summary>
    public static byte[] Pdf(int pages, int seed, int size = 0, IReadOnlyList<(string Title, int Page, int Depth)>? outline = null)
    {
        var random = new Random(seed);
        string Value() => random.NextDouble().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        string Color() => $"{Value()} {Value()} {Value()}";
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{3 + i * 2} 0 R"))}] /Count {pages} >>",
        };
        for (var i = 0; i < pages; i++)
        {
            // 背景・斜めの帯・円（ベジェで近似）
            var content = $"{Color()} rg 0 0 360 500 re f {Color()} rg 0 120 m 360 300 l 360 380 l 0 200 l f "
                + $"{Color()} rg 260 400 m 260 433 233 460 200 460 c 167 460 140 433 140 400 c 140 367 167 340 200 340 c 233 340 260 367 260 400 c f";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 360 500] /Contents {4 + i * 2} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }
        if (outline is { Count: > 0 })
            AddOutline(objects, outline);

        string Build(int padding)
        {
            var text = new StringBuilder("%PDF-1.4\n");
            if (padding > 0)
                text.Append('%').Append('-', padding).Append('\n');
            var offsets = new List<int>();
            for (var i = 0; i < objects.Count; i++)
            {
                offsets.Add(text.Length);
                text.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
            }
            var xref = text.Length;
            text.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
            foreach (var offset in offsets)
                text.Append($"{offset:D10} 00000 n \n");
            text.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            return text.ToString();
        }

        var bare = Build(0);
        return Encoding.ASCII.GetBytes(size > bare.Length + 2 ? Build(size - bare.Length - 2) : bare);
    }

    /// <summary>架空の画集の目次（v0.36.0）。</summary>
    public static readonly IReadOnlyList<(string Title, int Page, int Depth)> DemoOutline =
        [("表紙", 0, 0), ("第 1 章 架空の朝", 1, 0), ("扉絵", 1, 1), ("見開き", 2, 1), ("第 2 章 架空の夜", 3, 0)];

    /// <summary>目次の木（/Outlines と各項目。親・前後・最初と最後の子でつなぐ）を足し、カタログから指す。</summary>
    private static void AddOutline(List<string> objects, IReadOnlyList<(string Title, int Page, int Depth)> outline)
    {
        var root = objects.Count + 1;
        int Number(int item) => item < 0 ? root : root + 1 + item;
        var parents = new int[outline.Count];
        var children = new Dictionary<int, List<int>> { [-1] = [] };
        var stack = new List<int>();
        for (var i = 0; i < outline.Count; i++)
        {
            var depth = Math.Min(outline[i].Depth, stack.Count);
            stack.RemoveRange(depth, stack.Count - depth);
            parents[i] = depth == 0 ? -1 : stack[^1];
            children[parents[i]].Add(i);
            children[i] = [];
            stack.Add(i);
        }
        string Links(int item) => children[item] is { Count: > 0 } kids
            ? $" /First {Number(kids[0])} 0 R /Last {Number(kids[^1])} 0 R /Count {kids.Count}"
            : "";
        objects.Add($"<< /Type /Outlines{Links(-1)} >>");
        for (var i = 0; i < outline.Count; i++)
        {
            var (title, page, _) = outline[i];
            var siblings = children[parents[i]];
            var at = siblings.IndexOf(i);
            var text = new StringBuilder($"<< /Title <FEFF{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(title))}> /Parent {Number(parents[i])} 0 R");
            if (at > 0)
                text.Append($" /Prev {Number(siblings[at - 1])} 0 R");
            if (at < siblings.Count - 1)
                text.Append($" /Next {Number(siblings[at + 1])} 0 R");
            text.Append(Links(i));
            text.Append(page >= 0 ? $" /Dest [{3 + page * 2} 0 R /Fit] >>" : " /A << /S /URI /URI (https://example.invalid/) >> >>");
            objects.Add(text.ToString());
        }
        objects[0] = $"<< /Type /Catalog /Pages 2 0 R /Outlines {root} 0 R >>";
    }

    /// <summary>音楽フォルダーの見本の場所（v0.25.0。画面書き出しで使う。テストの架空ライブラリには入れない）。</summary>
    public const string MusicFolder = "80_music";

    /// <summary>1 曲ずつの音声の作品が並ぶフォルダーを 2 つ足す（画面書き出しの --dialog audio-albums）。</summary>
    public static void AddAudioAlbums(string root)
    {
        foreach (var (name, i) in new[] { "はじまりの潮騒", "灯台の夜話", "おやすみの波" }.Select((n, i) => (n, i)))
            Media(root, $@"40_voice\架空の海辺の町でゆっくり眠る朗読\音声\{name}.mp3", hue: 0, tone: 294 + i * 40);
        Image(root, @"40_voice\架空の海辺の町でゆっくり眠る朗読\表紙.jpg", 480, 480, seed: 9);
        File(root, @"40_voice\架空の海辺の町でゆっくり眠る朗読\台本.txt", 900);
        Media(root, @"40_voice\架空の雪の駅\雪の朝.mp3", hue: 0, tone: 330);
        Media(root, @"40_voice\架空の雪の駅\汽車の音.mp3", hue: 0, tone: 392);
    }

    /// <summary>架空のアルバム（曲番号の書き方がそろっていない 3 曲とジャケット画像）を足す。</summary>
    public static void AddMusicAlbum(string root)
    {
        Media(root, MusicFolder + @"\架空アーティスト\架空アルバム\1. 架空の曲.mp3", hue: 0, tone: 330);
        Media(root, MusicFolder + @"\架空アーティスト\架空アルバム\02 架空の歌.mp3", hue: 0, tone: 392);
        Media(root, MusicFolder + @"\架空アーティスト\架空アルバム\track3_架空のうた.mp3", hue: 0, tone: 294);
        Image(root, MusicFolder + @"\架空アーティスト\架空アルバム\cover.jpg", 400, 400, 21);
    }

    /// <summary>フォルダーの形式の見本の場所（v0.44.0。画面書き出しで使う。テストの架空ライブラリには入れない）。</summary>
    public const string FanFolder = "65_fan";

    /// <summary>ファンサイトから落とした形の架空の投稿（名前の最後に番号の付いた画像が並ぶ作者のフォルダーと、投稿ごとのフォルダー）を足す。</summary>
    public static void AddFanPosts(string root)
    {
        for (var i = 0; i < 4; i++)
            Image(root, FanFolder + $@"\架空作者C\2024-08-11_架空の夏の投稿_{i}.jpg", 600, 800, 40 + i);
        for (var i = 0; i < 3; i++)
            Image(root, FanFolder + $@"\架空作者C\2024-09-01_架空の秋の投稿_{i}.png", 800, 600, 50 + i);
        File(root, FanFolder + @"\架空作者C\2024-09-01_架空の秋の投稿.txt", 200);
        for (var i = 0; i < 2; i++)
            Image(root, FanFolder + $@"\架空作者D\架空の冬の投稿\{i + 1:00}.jpg", 700, 700, 60 + i);
        // 動画だけが並ぶ作者のフォルダー（v0.48.0: 1 ファイルで 1 投稿）と、日付のない「タイトル_番号」の束
        File(root, FanFolder + @"\架空作者E\架空の配信 その1.mp4", 20_000);
        File(root, FanFolder + @"\架空作者E\架空の配信 その2.mp4", 20_000);
        for (var i = 1; i <= 3; i++)
            Image(root, FanFolder + $@"\架空作者F\架空の差分_{i}.png", 600, 600, 70 + i);
        for (var i = 1; i <= 2; i++)
            Image(root, FanFolder + $@"\架空作者F\架空のラフ_{i}.png", 600, 600, 80 + i);
        // 画像・ZIP・動画の混ざった投稿（2026-11-13。ビューアで ZIP の中と動画も同じ並びに）
        Image(root, FanFolder + @"\架空作者C\20241005-架空の混ざった投稿_1.png", 600, 800, 85);
        Zip(root, FanFolder + @"\架空作者C\20241005-架空の混ざった投稿_2.zip", seed: 86, "差分01.png", "差分02.png");
        File(root, FanFolder + @"\架空作者C\20241005-架空の混ざった投稿_3.mp4", 20_000);
    }

    /// <summary>品番のある動画の見本。</summary>
    public static void AddProducts(string root)
    {
        string[] names = ["KAKU-012 架空の海の記録", "KAKU-013 架空の山の記録", "KAKU-027 架空の空の記録", "MIHO-101 見本の散歩", "MIHO-104 見本の朝", "SORA-008 架空の一日"];
        foreach (var (name, i) in names.Select((n, i) => (n, i)))
            Media(root, $@"20_anime\品番の見本\{name}.mkv", hue: 40 * i, tone: 440);
    }

    /// <summary>作者の見本（v1.15.0）: マンガ・アニメ・ファンサイトの 3 つのフォルダーに同じ架空の作者のフォルダーと、マンガだけの作者。</summary>
    public static void AddAuthorFolders(string root)
    {
        Zip(root, @"30_manga\作者^架空作家G\架空の短編集 第1巻.zip", seed: 31, "001.png", "002.png");
        Zip(root, @"30_manga\作者^架空作家G\架空の短編集 第2巻.zip", seed: 32, "001.png", "002.png");
        Media(root, @"20_anime\作者^架空作家G\架空作家G - 架空の短いアニメ.mkv", hue: 200, tone: 440);
        for (var i = 0; i < 3; i++)
            Image(root, FanFolder + $@"\作者^架空作家G\2024-10-01_架空の秋の絵_{i}.jpg", 600, 800, 90 + i);
        Zip(root, @"30_manga\作者^架空作家H\架空の読み切り.zip", seed: 33, "001.png");
    }

    /// <summary>「集める」が保存した、登録していない作者の pixiv の作品（4 枚で 1 作品）。</summary>
    public static void AddPixivPost(string root)
    {
        for (var i = 0; i < 4; i++)
            Image(root, $@"60_picture\@tmp\架空の絵師\20260102-架空の風景_p{i}.jpg", 800, 600, 120 + i);
    }

    /// <summary>集めるが登録していない作者の作品を入れた @tmp のフォルダー。</summary>
    public static void AddTmpAuthors(string root)
    {
        for (var i = 0; i < 2; i++)
            Image(root, FanFolder + $@"\@tmp\架空の投稿者\2024-09-0{i + 1}_架空の下描き.jpg", 600, 800, 110 + i);
        Image(root, @"30_manga\@tmp\架空サークルQ\架空の表紙.png", 600, 800, 120);
    }

    /// <summary>漫画の ZIP（作者の棚の見本）。</summary>
    internal static void AddComic(string root, string relativePath, int seed) => Zip(root, relativePath, seed, "001.png", "002.png");

    private static readonly Dictionary<(string, int, double), byte[]> MediaCache = [];
    private static readonly Lock MediaGate = new();

    /// <summary>
    /// 再生できる本物の短い動画・音声（3 秒。試験パターンと正弦波を mpv で書き出す）。
    /// 同じ形式・色・音のものは、プロセスの中で一度だけ作って使い回す。
    /// </summary>
    private static void Media(string root, string relativePath, int hue, double tone)
    {
        using var stream = Create(root, relativePath);
        stream.Write(MediaBytes(Path.GetExtension(relativePath), hue, tone));
    }

    /// <summary>
    /// 音声作品の ZIP（DLsite の RJ….zip と同じく、名前は UTF-8 の印のない Shift_JIS）。
    /// 中身は 作品名/SEあり/mp3/曲.mp3（本物）、作品名/SEあり/wav/曲.wav（同じ曲。ダミー）、作品名/SEなし/mp3/曲.mp3、イラスト、台本（Shift_JIS）。
    /// </summary>
    private static void AudioZip(string root, string relativePath, string title, int seed)
    {
        using var archive = new ZipArchive(Create(root, relativePath), ZipArchiveMode.Create, leaveOpen: false,
            MediaShelf.Core.Model.ZipNames.NameEncoding);
        void Add(string name, byte[] bytes)
        {
            using var output = archive.CreateEntry($"{title}/{name}").Open();
            output.Write(bytes);
        }
        using (var image = new MemoryStream())
        {
            Encode(image, "表紙.png", 480, 480, seed);
            Add("イラスト/表紙.png", image.ToArray());
        }
        Add("SEあり/mp3/01 おはよう.mp3", MediaBytes(".mp3", 0, 330));
        Add("SEあり/mp3/02 おやすみ.mp3", MediaBytes(".mp3", 0, 392));
        Add("SEあり/wav/01 おはよう.wav", Encoding.ASCII.GetBytes("MEDIASHELF-DEMO"));
        Add("SEあり/wav/02 おやすみ.wav", Encoding.ASCII.GetBytes("MEDIASHELF-DEMO"));
        Add("SEなし/mp3/01 おはよう.mp3", MediaBytes(".mp3", 0, 294));
        Add("台本.txt", ZipNamesEncoding("デモ用の架空の台本です。\r\n1. おはよう\r\n2. おやすみ\r\n"));
    }

    /// <summary>DLsite の台本と同じく Shift_JIS で書く（中身の画面で読めるか確かめるため）。</summary>
    private static byte[] ZipNamesEncoding(string text) => MediaShelf.Core.Model.ZipNames.NameEncoding.GetBytes(text);

    private static byte[] MediaBytes(string extension, int hue, double tone)
    {
        extension = extension.ToLowerInvariant();
        byte[] bytes;
        lock (MediaGate)
        {
            if (!MediaCache.TryGetValue((extension, hue, tone), out bytes!))
            {
                var temp = Path.Combine(Path.GetTempPath(), $"mediashelf-demo-{Guid.NewGuid():N}{extension}");
                try
                {
                    if (FileClassifierIsAudio(extension))
                        TestMedia.WriteAudio(temp, tone: tone);
                    else
                        TestMedia.WriteVideo(temp, hue: hue, tone: tone);
                    bytes = System.IO.File.ReadAllBytes(temp);
                }
                finally
                {
                    System.IO.File.Delete(temp);
                }
                MediaCache[(extension, hue, tone)] = bytes;
            }
        }
        return bytes;
    }

    private static bool FileClassifierIsAudio(string extension) =>
        MediaShelf.Core.Model.FileClassifier.Classify("x" + extension) == MediaShelf.Core.Model.FileCategory.Audio;

    /// <summary>指定サイズのダミーファイル（先頭の目印以外はゼロ。容量を食わないよう小さくする）。</summary>
    private static void File(string root, string relativePath, long size, string marker = "MEDIASHELF-DEMO")
    {
        using var stream = Create(root, relativePath);
        var bytes = Encoding.ASCII.GetBytes(marker);
        stream.Write(bytes);
        stream.SetLength(Math.Max(size, bytes.Length));
    }

    private static void Text(string root, string relativePath, string text)
    {
        using var stream = Create(root, relativePath);
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>絵を 1 つ足す（ほかの見本から）。</summary>
    internal static void AddImage(string root, string relativePath, int width, int height, int seed) => Image(root, relativePath, width, height, seed);

    private static void Image(string root, string relativePath, int width, int height, int seed)
    {
        using var stream = Create(root, relativePath);
        Encode(stream, relativePath, width, height, seed);
    }

    private static void Zip(string root, string relativePath, int seed, params string[] entries)
    {
        using var archive = new ZipArchive(Create(root, relativePath), ZipArchiveMode.Create);
        foreach (var (entry, index) in entries.Select((e, i) => (e, i)))
        {
            using var output = archive.CreateEntry(entry).Open();
            if (entry.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                // MemoryStream を挟む（ZIP のエントリはシークできないため）
                using var buffer = new MemoryStream();
                Encode(buffer, entry, 360, 500, seed * 10 + index);
                buffer.Position = 0;
                buffer.CopyTo(output);
            }
            else
            {
                output.Write(Encoding.ASCII.GetBytes("MEDIASHELF-DEMO"));
            }
        }
    }

    private static FileStream Create(string root, string relativePath)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write);
    }

    /// <summary>編集の見本の GIF（夕日が左から右へ動く 65 コマ）。</summary>
    public static void AddGif(string root)
    {
        const int Width = 480, Height = 270, Frames = 65;
        var encoder = new GifBitmapEncoder();
        for (var i = 0; i < Frames; i++)
        {
            var scene = new DrawingVisual();
            using (var dc = scene.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x2B, 0x2F, 0x55), Color.FromRgb(0xF0, 0x8A, 0x5D), 90), null, new(0, 0, Width, Height));
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xFF, 0xE3, 0xA8)), null, new(60 + (i * 5.5), 160 - (Math.Sin(i * Math.PI / Frames) * 100)), 26, 26);
                dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x46, 0x46, 0x74)), null, Geometry.Parse("M 0,270 L 0,210 L 100,130 L 190,215 L 290,110 L 400,215 L 480,160 L 480,270 Z"));
                dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x1E, 0x22, 0x40)), null, Geometry.Parse("M 0,270 L 0,235 L 130,195 L 260,240 L 370,190 L 480,240 L 480,270 Z"));
            }
            var picture = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
            picture.Render(scene);
            encoder.Frames.Add(BitmapFrame.Create(picture));
        }
        using var stream = Create(root, @"60_picture\架空の夕日.gif");
        encoder.Save(stream);
    }

    /// <summary>この PC にある ffmpeg（見本の動画を作る・帯の小さい絵を読む）。</summary>
    public static string Ffmpeg { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".ksanhub\MediaShelf\collect\tools\ffmpeg.exe");

    /// <summary>編集の見本の動画（見本の GIF をゆっくり流した、音つきの 1 分 56 秒）。tall なら縦長にする。</summary>
    public static void AddVideo(string root, bool tall)
    {
        AddGif(root);
        var picture = tall ? "crop=152:270:120:0,scale=720:1280:flags=lanczos" : "scale=1920:1080:flags=lanczos";
        string[] arguments = ["-hide_banner", "-loglevel", "error", "-y", "-i", Path.Combine(root, @"60_picture\架空の夕日.gif"), "-f", "lavfi", "-i", "sine=f=220:d=116",
            "-vf", $"setpts=N*1.8/TB,{picture},fps=30,format=yuv420p", "-t", "116", "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-c:a", "aac", Path.Combine(root, @"10_video\架空の夕暮れ.mp4")];
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Ffmpeg, arguments) { UseShellExecute = false, CreateNoWindow = true })!;
        process.WaitForExit();
    }

    private static void Encode(Stream stream, string name, int width, int height, int seed)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, Art(width, height, seed), width * 4);
        BitmapEncoder encoder = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            ? new PngBitmapEncoder()
            : new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }

    /// <summary>種から決まる抽象画（斜めのグラデーション＋柔らかい円）。</summary>
    private static byte[] Art(int width, int height, int seed)
    {
        var random = new Random(seed);
        var hue = random.NextDouble() * 360;
        var (r1, g1, b1) = Hsv(hue, 0.65, 0.95);
        var (r2, g2, b2) = Hsv((hue + 70 + random.NextDouble() * 80) % 360, 0.75, 0.35);
        var circles = Enumerable.Range(0, 4).Select(_ => (
            X: random.NextDouble() * width, Y: random.NextDouble() * height,
            R: (0.15 + random.NextDouble() * 0.3) * Math.Min(width, height),
            Color: Hsv((hue + random.NextDouble() * 120) % 360, 0.5, 1.0))).ToArray();

        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var t = (x / (double)width + y / (double)height) / 2;
                double r = r1 + (r2 - r1) * t, g = g1 + (g2 - g1) * t, b = b1 + (b2 - b1) * t;
                foreach (var c in circles)
                {
                    var d = Math.Sqrt((x - c.X) * (x - c.X) + (y - c.Y) * (y - c.Y)) / c.R;
                    if (d < 1)
                    {
                        var a = (1 - d) * (1 - d) * 0.55;
                        r += (c.Color.R - r) * a;
                        g += (c.Color.G - g) * a;
                        b += (c.Color.B - b) * a;
                    }
                }
                var i = (y * width + x) * 4;
                pixels[i] = (byte)Math.Clamp(b, 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(g, 0, 255);
                pixels[i + 2] = (byte)Math.Clamp(r, 0, 255);
                pixels[i + 3] = 255;
            }
        }
        return pixels;
    }

    private static (double R, double G, double B) Hsv(double h, double s, double v)
    {
        var c = v * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = v - c;
        var (r, g, b) = (h / 60) switch
        {
            < 1 => (c, x, 0d),
            < 2 => (x, c, 0d),
            < 3 => (0d, c, x),
            < 4 => (0d, x, c),
            < 5 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return ((r + m) * 255, (g + m) * 255, (b + m) * 255);
    }
}
