using System.IO;
using System.IO.Compression;
using System.Text;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 画面書き出し・テスト用の架空ライブラリを作る（§10: 架空のタイトルと自作の短い素材だけ）。
/// 中身はダミーのバイト列で、EXE も実行できる内容ではない（実行もしない）。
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
        File(root, @"70_youtube\27 旅行\20240105 - 架空の旅行記 [abcDEF12345].mp4", 52_000);
        File(root, @"70_youtube\27 旅行\20240105 - 架空の旅行記 [abcDEF12345].info.json", 8_000);
        File(root, @"70_youtube\27 旅行\20240105 - 架空の旅行記 [abcDEF12345].webp", 30_000);
        File(root, @"20_anime\架空アニメ\架空アニメ - 01.mkv", 310_000);
        File(root, @"20_anime\架空アニメ\架空アニメ - 02.mkv", 305_000);

        Zip(root, @"30_manga\架空作者 (架空サークル)\202401 架空のまんが 第1巻.zip", "001.png", "002.png", "003.png");
        Zip(root, @"30_manga\架空作者 (架空サークル)\202402 架空のまんが 第2巻.cbz", "001.jpg", "002.jpg");
        File(root, @"30_manga\架空作者 (架空サークル)\架空の画集.pdf", 15_000, "%PDF-1.4\n");

        File(root, @"40_voice\[RJ00000001] 架空の音声作品\cover.jpg", 12_000);
        File(root, @"40_voice\[RJ00000001] 架空の音声作品\mp3\01 はじまり.mp3", 90_000);
        File(root, @"40_voice\[RJ00000001] 架空の音声作品\mp3\02 おわり.mp3", 80_000);
        File(root, @"40_voice\単体\架空サークル - 20240301 - 架空の朗読 [V0001].mp3", 60_000);

        File(root, @"50_game\架空のゲーム [RJ00000002] v1.0\架空のゲーム\Game.exe", 20_000, "NOT-A-REAL-EXE");
        File(root, @"50_game\架空のゲーム [RJ00000002] v1.0\架空のゲーム\readme.txt", 1_000);
        Zip(root, @"50_game\架空の体験版.zip", "demo/game.exe", "demo/data.bin");

        File(root, @"60_picture\架空のCG集\001.png", 8_000);
        File(root, @"60_picture\架空のCG集\002.png", 8_200);
        File(root, @"60_picture\架空のCG集\003.png", 7_900);
        File(root, @"60_picture\@camera\20240101_120000_1.jpg", 30_000);
        File(root, @"60_picture\@camera\20240101_120005_2.jpg", 31_000);

        File(root, @"90_other\壊れた.zip", 10, "broken");
        return root;
    }

    /// <summary>指定サイズのダミーファイルを作る（先頭の目印以外はゼロ。容量を食わないよう小さくする）。</summary>
    private static void File(string root, string relativePath, long size, string marker = "MEDIASHELF-DEMO")
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        var bytes = Encoding.ASCII.GetBytes(marker);
        stream.Write(bytes);
        stream.SetLength(Math.Max(size, bytes.Length));
    }

    private static void Zip(string root, string relativePath, params string[] entries)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entry).Open());
            writer.Write("MEDIASHELF-DEMO");
        }
    }
}
