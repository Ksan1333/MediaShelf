using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>メディアの色の元（中の作品でいちばん多い年齢区分）。同じメディアの項目・行・カードで 1 つを分け合う。</summary>
public sealed class MediaTone
{
    public AgeRating Age { get; internal set; }
}

/// <summary>
/// メディアのアイコンの色（2027-01-02 ユーザー指定「R-18 だったらピンク、R-15 だったら黄色、全年齢だったら緑色」）。
/// 中の作品の年齢区分でいちばん多いものの色にする（区分の分からない作品は数えない。どれも分からなければ、ライブラリの青）。
/// 前は 12 色から自分で選べた（v1.12.0）。設定を減らすためにやめた。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>これより多いライブラリは、裏で数える（15 万件で 0.1 秒ほど）。</summary>
    private const int CountAgesInline = 3_000;

    private readonly Dictionary<string, MediaTone> _tones = new(StringComparer.Ordinal);

    private bool _agesWaiting;

    /// <summary>数え終えて、色を替えるまで（テスト用）。</summary>
    internal Task MediaAgesRead { get; private set; } = Task.CompletedTask;

    private MediaTone ToneOf(MediaDefinition media)
    {
        if (!_tones.TryGetValue(media.Id, out var tone))
            _tones[media.Id] = tone = new();
        return tone;
    }

    /// <summary>作品かメディアが変わった: 色を決め直す。</summary>
    private void ReadMediaAges()
    {
        if (_allWorks.Count <= CountAgesInline)
            UseMediaAges(MainAges(_allWorks, _matchers));
        else if (!_agesWaiting)
        {
            _agesWaiting = true;
            MediaAgesRead = ReadSoonAsync();
        }

        async Task ReadSoonAsync()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300)); // 続けて変わったときは、まとめて 1 回
            _agesWaiting = false;
            var (works, matchers) = (_allWorks, _matchers);
            UseMediaAges(await Task.Run(() => MainAges(works, matchers)));
        }
    }

    /// <summary>メディアの Id → 中の作品でいちばん多い年齢区分（同じ数なら年齢の高いほう。分かるものがなければ入れない）。</summary>
    internal static Dictionary<string, AgeRating> MainAges(IReadOnlyList<WorkSummary> works, IReadOnlyList<MediaMatcher> matchers)
    {
        var counts = new Dictionary<(string Media, AgeRating Age), int>();
        foreach (var work in works)
        {
            if (work.EffectiveAgeRating is not (AgeRating.General or AgeRating.R15 or AgeRating.R18))
                continue;
            foreach (var matcher in matchers)
                if (matcher.Contains(work))
                    counts[(matcher.Media.Id, work.EffectiveAgeRating)] = counts.GetValueOrDefault((matcher.Media.Id, work.EffectiveAgeRating)) + 1;
        }
        return counts.GroupBy(c => c.Key.Media).ToDictionary(g => g.Key,
            g => g.OrderByDescending(c => c.Value).ThenByDescending(c => c.Key.Age).First().Key.Age, StringComparer.Ordinal);
    }

    private void UseMediaAges(Dictionary<string, AgeRating> ages)
    {
        var changed = false;
        foreach (var media in _media)
        {
            var (tone, age) = (ToneOf(media), ages.GetValueOrDefault(media.Id, AgeRating.Unrated));
            changed |= tone.Age != age;
            tone.Age = age;
        }
        if (!changed)
            return;
        // 色は変換で決まるので、出ているものを作り直して描き直す
        RefreshMediaRows();
        foreach (var card in Items.OfType<GroupCard>())
            card.RaiseMediaColor();
        if (_places.Count > 0)
            ShowPinned();
        Home.RaiseColors();
    }
}
