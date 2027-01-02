using System.Globalization;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>一覧で文字を打ったときに飛ぶ項目を決める（2026-12-19 ユーザー希望「ギャラリーでキーボード入力したら、該当するファイルまで飛ばしてほしい」）。</summary>
public sealed class GalleryFind
{
    private const long ContinueMs = 1000;
    private const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;
    private static readonly CompareInfo Japanese = CultureInfo.GetCultureInfo("ja-JP").CompareInfo;

    private long _typedAt = long.MinValue / 2;

    /// <summary>続けて打っている文字。</summary>
    public string Text { get; private set; } = "";

    /// <summary>打っている途中か（この間は、続きの文字として受け取る）。</summary>
    public bool IsActive(long now) => Text.Length > 0 && now - _typedAt < ContinueMs;

    /// <summary>
    /// typed を足して、飛ぶ項目を返す（なければ null）。続きを打っている間は今の項目から、打ち始めと同じ 1 文字の繰り返しは次の項目から探し、終わりまで来たら先頭へ回る。
    /// </summary>
    public GalleryItem? Type(string typed, long now, IReadOnlyList<GalleryItem> items, GalleryItem? current)
    {
        var continues = IsActive(now);
        _typedAt = now;
        var repeats = continues && Text == typed && new StringInfo(typed).LengthInTextElements == 1;
        if (!repeats)
            Text = continues ? Text + typed : typed;
        var at = -1;
        for (var i = 0; i < items.Count && at < 0; i++)
            if (ReferenceEquals(items[i], current))
                at = i;
        var start = continues && !repeats ? Math.Max(0, at) : at + 1;
        return Find(items, start, i => Japanese.IsPrefix(i.DisplayName, Text, Loose) || Japanese.IsPrefix(i.Title, Text, Loose)
                || i is WorkRow { HiddenFileName: { } file } && Japanese.IsPrefix(file, Text, Loose))
            ?? (Text.Length < 2 ? null : Find(items, start, i => i.DisplayName.Contains(Text, StringComparison.OrdinalIgnoreCase)));
    }

    private static GalleryItem? Find(IReadOnlyList<GalleryItem> items, int start, Func<GalleryItem, bool> matches)
    {
        for (var i = 0; i < items.Count; i++)
            if (items[(start + i) % items.Count] is var item && matches(item))
                return item;
        return null;
    }
}
