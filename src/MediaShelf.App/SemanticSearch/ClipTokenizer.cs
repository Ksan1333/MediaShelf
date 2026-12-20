using System.IO;
using System.Text;

namespace MediaShelf.App.SemanticSearch;

/// <summary>
/// 言葉を、意味で探すモデル（LINE ヤフーの clip-japanese-base-v2）の番号の並びに分ける。分け方は sentencepiece の unigram で、
/// 語の一覧は配布元の spiece.model（protobuf）から読む。元の Python と 2,019 の文で比べ、2,016 が同じ（違うのは同点の分け方と「～」だけ）。
/// </summary>
public sealed class ClipTokenizer
{
    private const int Unknown = 0, Start = 4;
    private const char Space = '\u2581';

    /// <summary>モデルに渡す並びの長さの上限（始まりの印を含む）。</summary>
    public const int MaxTokens = 77;

    private readonly Dictionary<string, (int Id, float Score)> _pieces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Id, float Score)>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    private readonly float _unknownScore;
    private readonly int _longest;

    public ClipTokenizer(ReadOnlySpan<byte> model)
    {
        var lowest = 0f;
        for (int at = 0, id = 0; at < model.Length;)
        {
            var (field, wire) = Tag(model, ref at);
            if (field != 1 || wire != 2)
            {
                Skip(model, ref at, wire);
                continue;
            }
            var length = (int)Number(model, ref at);
            var (piece, score, type) = Piece(model.Slice(at, length));
            at += length;
            if (type is 1 or 4) // ふつうの語と、利用者が足した語
            {
                _pieces[piece] = (id, score);
                lowest = Math.Min(lowest, score);
                _longest = Math.Max(_longest, piece.Length);
            }
            id++;
        }
        if (_pieces.Count == 0)
            throw new InvalidDataException("言葉の一覧が読めません");
        _unknownScore = lowest - 10;
        _lookup = _pieces.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public int[] Encode(string text)
    {
        var words = text.ToLowerInvariant().Normalize(NormalizationForm.FormKC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return [Start];
        var source = Space + string.Join(Space, words);
        // 点の合計がいちばん高い分け方（字の切れ目 i までの最良を順に決める）
        var best = new double[source.Length + 1];
        var from = new int[source.Length + 1];
        var ids = new int[source.Length + 1];
        Array.Fill(best, double.NegativeInfinity);
        best[0] = 0;
        for (var i = 0; i < source.Length; i++)
        {
            if (double.IsNegativeInfinity(best[i]))
                continue; // 2 つ組の字の途中
            var letter = char.IsHighSurrogate(source[i]) && i + 1 < source.Length ? 2 : 1;
            var known = false;
            for (var end = i + letter; end <= source.Length && end - i <= _longest; end++)
            {
                if (!_lookup.TryGetValue(source.AsSpan(i, end - i), out var piece))
                    continue;
                known |= end == i + letter;
                Put(end, best[i] + piece.Score, piece.Id);
            }
            if (!known)
                Put(i + letter, best[i] + _unknownScore, Unknown);

            void Put(int end, double score, int id)
            {
                if (score > best[end])
                    (best[end], from[end], ids[end]) = (score, i, id);
            }
        }
        var tokens = new List<int>();
        for (var at = source.Length; at > 0; at = from[at])
            if (ids[at] != Unknown || tokens.Count == 0 || tokens[^1] != Unknown) // 続いた知らない字は 1 つにまとめる
                tokens.Add(ids[at]);
        tokens.Add(Start);
        tokens.Reverse();
        return [.. tokens.Take(MaxTokens)];
    }

    // ---- protobuf（要るところだけ） ----

    private static (string Piece, float Score, int Type) Piece(ReadOnlySpan<byte> data)
    {
        var (piece, score, type) = ("", 0f, 1);
        for (var at = 0; at < data.Length;)
        {
            var (field, wire) = Tag(data, ref at);
            switch (field)
            {
                case 1:
                    var length = (int)Number(data, ref at);
                    piece = Encoding.UTF8.GetString(data.Slice(at, length));
                    at += length;
                    break;
                case 2:
                    score = BitConverter.ToSingle(data[at..]);
                    at += 4;
                    break;
                case 3:
                    type = (int)Number(data, ref at);
                    break;
                default:
                    Skip(data, ref at, wire);
                    break;
            }
        }
        return (piece, score, type);
    }

    private static (int Field, int Wire) Tag(ReadOnlySpan<byte> data, ref int at)
    {
        var tag = (int)Number(data, ref at);
        return (tag >> 3, tag & 7);
    }

    private static ulong Number(ReadOnlySpan<byte> data, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var b = data[at++];
            value |= (ulong)(b & 127) << shift;
            if (b < 128)
                return value;
        }
    }

    private static void Skip(ReadOnlySpan<byte> data, ref int at, int wire)
    {
        switch (wire)
        {
            case 0: Number(data, ref at); break;
            case 1: at += 8; break;
            case 5: at += 4; break;
            default: at += (int)Number(data, ref at); break;
        }
    }
}
