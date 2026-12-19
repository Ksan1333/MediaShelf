using System.Collections.Concurrent;
using System.Numerics;

namespace MediaShelf.Organizing;

/// <summary>
/// ベクトルの粗い見本（256 ビット。決まった 256 の向きとの内積の正負）。違うビットの数は 2 つのベクトルの角度でだいたい決まるので、
/// 明らかに違うものを、ベクトルを読まずに速くふるい落とせる。
/// </summary>
public readonly record struct FrameSketch(ulong A, ulong B, ulong C, ulong D)
{
    private const int Bits = 256;

    /// <summary>一致度 90% の 2 つで違うのは平均 37 ビット（標準偏差 5.6）。余裕を見て、これより多く違うものだけを落とす。</summary>
    private const int Near = 62;

    private static readonly ConcurrentDictionary<int, float[][]> Directions = new();

    public static FrameSketch? Of(float[]? vector)
    {
        if (vector is null)
            return null;
        var directions = Directions.GetOrAdd(vector.Length, Make);
        Span<ulong> bits = stackalloc ulong[4];
        for (var i = 0; i < Bits; i++)
            if (Side(vector, directions[i]))
                bits[i >> 6] |= 1UL << (i & 63);
        return new(bits[0], bits[1], bits[2], bits[3]);
    }

    /// <summary>内積が正か（<see cref="SimilarImageFinder.Dot"/> は 1 で頭打ちになるが、正負は変わらない）。</summary>
    private static bool Side(float[] vector, float[] direction) => SimilarImageFinder.Dot(vector, direction, vector.Length) > 0;

    /// <summary>向きの成分は正規分布（どの方向にも偏らない）。いつも同じになるように、種を決めておく。</summary>
    private static float[][] Make(int length)
    {
        var random = new Random(256);
        return [.. Enumerable.Range(0, Bits).Select(_ => Enumerable.Range(0, length)
            .Select(_ => (float)(Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()))).ToArray())];
    }

    public bool IsNear(FrameSketch other) =>
        BitOperations.PopCount(A ^ other.A) + BitOperations.PopCount(B ^ other.B) + BitOperations.PopCount(C ^ other.C) + BitOperations.PopCount(D ^ other.D) <= Near;
}
