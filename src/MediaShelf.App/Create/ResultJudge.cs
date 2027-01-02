using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>仕分けの 1 段（Key は PC のキー）。</summary>
internal sealed record JudgeLevel(string Id, string Label, int Rating, System.Windows.Input.Key Key);

/// <summary>
/// まだ★を付けていない画像の仕分け（2027-01-02 ユーザー「未評価のものですが、Tinder みたいに左右スワイプではじけるようにするのはどうでしょう？…実質４段階評価にする」）。
/// PC（<see cref="ResultDeck"/>）とスマホ（<see cref="PhoneCreate"/>）で同じ 4 段。★の数は、傾向の「★4 以上」と合うように決めた。
/// </summary>
internal static class ResultJudge
{
    public const string Undo = "undo";

    public static readonly IReadOnlyList<JudgeLevel> Levels =
    [
        new("out", "除外", 0, System.Windows.Input.Key.Down), new("soso", "いまいち", 2, System.Windows.Input.Key.Left),
        new("good", "いいね", 4, System.Windows.Input.Key.Right), new("great", "よい！", 5, System.Windows.Input.Key.Up),
    ];

    /// <summary>まだ★を付けていない、採用した画像（新しい順）。ライブラリに入れたものは、もう選んだものなので出さない（ホームの「選んでいない生成結果」と同じ）。</summary>
    public static List<KilnImage> Waiting(KilnStore store, Func<string, bool> isInLibrary) =>
        [.. store.Out(new OutFilter(OutTab.All) { Stars = [0] }, 4000).Select(o => o.Image).OfType<KilnImage>().Where(i => !isInLibrary(i.Path))];

    public static int RatingOf(string level) => Levels.FirstOrDefault(l => l.Id == level)?.Rating ?? 0;

    /// <summary>1 枚に付ける（<see cref="Undo"/> なら、まだ付けていない状態に戻す）。知らない段・ない画像なら false。</summary>
    public static bool Apply(KilnStore store, long id, string level)
    {
        if (level == Undo)
            return store.SetVerdict(id, "fired") && store.SetRating(id, 0);
        if (Levels.FirstOrDefault(l => l.Id == level) is not { } chosen)
            return false;
        return chosen.Rating == 0 ? store.SetVerdict(id, "bisque") : store.SetRating(id, chosen.Rating);
    }
}
