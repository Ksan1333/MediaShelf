using System.IO;
using System.Text;
using MediaShelf.App.SemanticSearch;
using MediaShelf.Data;

namespace MediaShelf.Tests;

/// <summary>意味で探す部品。モデルの重みは配布物に入れないので、元のモデルとの一致は tools/clip-export.py と手元の比べで確かめる。</summary>
public sealed class SemanticSearchTests
{
    /// <summary>小さな語の一覧（protobuf の ModelProto）。番号は並びの順。</summary>
    private static byte[] Words(params (string Piece, float Score, int Type)[] words)
    {
        using var all = new MemoryStream();
        foreach (var (piece, score, type) in words)
        {
            var text = Encoding.UTF8.GetBytes(piece);
            byte[] one = [0x0A, (byte)text.Length, .. text, 0x15, .. BitConverter.GetBytes(score), 0x18, (byte)type];
            all.Write([0x0A, (byte)one.Length, .. one]);
        }
        all.Write([0x12, 2, 0x18, 1]); // ほかの項目は飛ばす
        return all.ToArray();
    }

    private static readonly ClipTokenizer Tokenizer = new(Words(("<unk>", 0, 2), ("<s>", 0, 3), ("</s>", 0, 3), ("[PAD]", 0, 3), ("[CLS]", 0, 4),
        ("\u2581", -3, 1), ("夕", -6, 1), ("日", -6, 1), ("夕日", -7, 1), ("\u2581海", -5, 1), ("abc", -4, 1)));

    [Fact]
    public void Tokenizer_PicksTheBestPieces_AndJoinsUnknownLetters()
    {
        Assert.Equal([4, 9, 8], Tokenizer.Encode("海夕日"));
        Assert.Equal([4, 9, 5, 10], Tokenizer.Encode("  海\u3000ＡＢＣ ")); // 全角・大文字・空白をそろえる
        Assert.Equal([4, 5, 0, 7], Tokenizer.Encode("\U0001F33Aい日"));
        Assert.Equal([4], Tokenizer.Encode("  "));
        Assert.Equal(ClipTokenizer.MaxTokens, Tokenizer.Encode(new string('日', 200)).Length);
    }

    [Fact]
    public void Picture_IsShrunkToTheLongerSide_AndPaddedWithBlack()
    {
        var white = new byte[400 * 200 * 4];
        Array.Fill(white, (byte)255);
        var pixels = ClipModel.Prepare(white, 400, 200, 400 * 4);
        float At(int x, int y) => pixels[(y * 224) + x]; // 赤
        var (black, full) = (-0.48145466f / 0.26862954f, (1 - 0.48145466f) / 0.26862954f);
        Assert.Equal([black, full, full, black], new[] { At(100, 55), At(0, 56), At(223, 167), At(100, 168) }, new Near());
    }

    [Fact]
    public void Search_ReturnsTheClosest_AndLeavesOutWhatIsNotAccepted()
    {
        using var temp = new TempDirectory();
        var index = new IndexStore(temp.Combine("index.db"));
        float[] V(float x) => [x, MathF.Sqrt(1 - (x * x))];
        index.SaveClipVectors("m", [new("A", 1, "t", V(0.9f)), new("B", 1, "t", V(0.2f)), new("C", 1, "t", V(0.6f)), new("D", 1, "t", V(1f)), new("読めない", 1, "t", null)]);
        index.SaveClipVectors("別のモデル", [new("E", 1, "t", V(1f))]);
        Assert.Equal(["A", "C"], index.SearchClip("m", [1, 0], 2, k => k != "D").Select(h => h.Key));
        Assert.Equal(5, index.GetClipStamps("m").Count); // 読めなかったものも覚えて、作り直さない
        index.ForgetClipVectors(["A"]);
        Assert.Equal(["D", "C", "B"], index.SearchClip("m", [1, 0], 9, _ => true).Select(h => h.Key));
    }

    /// <summary>ファイルを移しても、調べた結果は付いていく（HDD から読み直さない）。移した先に残っていた古い結果は捨てる。</summary>
    [Fact]
    public void MovedFiles_KeepWhatWasRead()
    {
        using var temp = new TempDirectory();
        var index = new IndexStore(temp.Combine("index.db"));
        index.SaveClipVectors("m", [new(@"E:\前\A.JPG", 1, "t", [1f, 0f]), new(@"E:\前の\B.JPG", 1, "t", [1f, 0f]), new(@"E:\後\A.JPG", 9, "古い", [0f, 1f])]);
        index.SavePhotos([new(@"E:\前\A.JPG", 1, "t", true, new DateTime(2026, 1, 2), null, null)]);
        index.RelocateTexts([(@"E:\前", @"E:\後")]);
        var stamps = index.GetClipStamps("m");
        Assert.Equal([@"E:\前の\B.JPG", @"E:\後\A.JPG"], stamps.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((1L, "t"), stamps[@"E:\後\A.JPG"]);
        Assert.Equal([@"E:\後\A.JPG"], index.GetPhotoStamps().Keys);
    }

    private sealed class Near : IEqualityComparer<float>
    {
        public bool Equals(float x, float y) => Math.Abs(x - y) < 0.01f;

        public int GetHashCode(float value) => 0;
    }
}
