using MediaShelf.Core.Bundles;

namespace MediaShelf.App.SemanticSearch;

/// <summary>
/// 画像のベクトル（<see cref="ClipModel"/>）を言葉のベクトルと比べて、写真か絵か・写っているものを決める。
/// 言葉と境目は、手元の写真・同人誌・実写とアニメの動画で当たり具合を測って決めた（docs/spec/library-setup.md）。
/// </summary>
public sealed class PictureSense
{
    /// <summary>「写真らしさ − 絵らしさ」がこれより大きければ写真。動画のコマは、ぼけや字幕で絵に寄りにくいので高くする。</summary>
    public const float PhotoCut = 0.04f, VideoCut = 0.10f;

    private static readonly string[] PhotoWords = ["写真", "カメラで撮った写真", "実写", "スマホで撮った写真"];

    private static readonly string[] DrawingWords = ["イラスト", "アニメの絵", "漫画のページ", "絵", "CG イラスト"];

    private static readonly (string Key, string[] Words)[] SubjectWords =
    [
        ("person", ["人の写真", "女性の写真", "男性の写真", "自撮り", "集合写真", "モデルの写真"]),
        ("animal", ["動物の写真", "猫の写真", "犬の写真", "鳥の写真"]),
        ("food", ["料理の写真", "食べ物の写真", "ラーメンの写真", "ケーキの写真", "飲み物の写真"]),
        ("scenery", ["風景の写真", "山の写真", "海の写真", "空の写真", "花の写真", "夜景の写真"]),
        ("building", ["建物の写真", "街並みの写真", "駅の写真", "部屋の中の写真", "お寺や神社の写真"]),
        ("vehicle", ["車の写真", "電車の写真", "飛行機の写真", "バイクの写真"]),
        ("text", ["書類", "文字だけの画像", "レシートの写真", "ポスター", "本のページ", "メモ"]),
        ("screen", ["スクリーンショット", "スマホの画面", "パソコンの画面", "ゲームの画面", "ウェブページ", "チャットの画面"]),
        (SplitParts.Drawing, ["イラスト", "アニメの絵", "漫画のページ", "CG イラスト"]),
    ];

    private readonly float[] _photo, _drawing;
    private readonly (string Key, float[] Vector)[] _subjects;

    public PictureSense(ISemanticModel model)
    {
        ModelName = model.ModelName;
        (_photo, _drawing) = (Mean(model, PhotoWords), Mean(model, DrawingWords));
        _subjects = [.. SubjectWords.Select(s => (s.Key, Mean(model, s.Words)))];
    }

    public string ModelName { get; }

    public string SubjectOf(float[] picture) => _subjects.MaxBy(s => Dot(s.Vector, picture)).Key;

    public string PhotoOf(float[] picture) => PhotoOf([picture], PhotoCut);

    /// <summary>何枚か見たときは、平均で決める。</summary>
    public string PhotoOf(IReadOnlyList<float[]> pictures, float cut) =>
        pictures.Average(p => Dot(_photo, p) - Dot(_drawing, p)) > cut ? SplitParts.Photo : SplitParts.Drawing;

    private static float[] Mean(ISemanticModel model, string[] words)
    {
        float[] sum = [];
        foreach (var word in words)
        {
            var vector = model.EmbedText(word);
            if (sum.Length == 0)
                sum = new float[vector.Length];
            for (var i = 0; i < sum.Length; i++)
                sum[i] += vector[i];
        }
        var length = MathF.Sqrt(sum.Sum(x => x * x));
        return length > 0 ? [.. sum.Select(x => x / length)] : sum;
    }

    private static float Dot(float[] a, float[] b)
    {
        var sum = 0f;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            sum += a[i] * b[i];
        return sum;
    }
}
