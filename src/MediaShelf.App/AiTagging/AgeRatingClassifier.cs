using System.Collections.Frozen;
using MediaShelf.Core.Model;

namespace MediaShelf.App.AiTagging;

/// <summary>
/// AI が読み取ったタグから年齢区分（一般 = SFW・R15・R18）を決める（2026-11-21 ユーザー希望「AI分析でSFWかR-15かR-18か自動でタグ付けして保存するようにしてほしい。
/// ロジックはMediaShelfPocketを参考にして」）。MediaShelf Pocket の AgeRatingClassifier と同じ決め方で、表もそのまま写した。
/// <list type="bullet">
/// <item>確からしさが <see cref="KeywordThreshold"/> 以上のタグのうち、性的な内容を直接示すタグ（<see cref="R18Tags"/>）があれば R18、
/// 下着・水着・露出の多い服装など（<see cref="R15Tags"/>）があれば R15。タグの名前の完全一致だけで見る
/// （Pocket は前に部分一致で「collar」が「collarbone」に当たり、ほとんどの画像に R15・R18 が付いていた）。</item>
/// <item>モデルの年齢区分のタグ（general・sensitive = 一般、questionable = R15、explicit = R18）のうち、いちばん確からしいものが
/// <see cref="RatingScoreThreshold"/> を超えていれば、それも使う。</item>
/// <item>両方のうち高いほう。どちらにも当たらなければ一般。</item>
/// </list>
/// </summary>
public static class AgeRatingClassifier
{
    /// <summary>区分を決めるのに使うタグの確からしさ（Pocket のタグを付けるしきい値と同じ 60%）。</summary>
    public const float KeywordThreshold = 0.60f;

    /// <summary>モデルの年齢区分のタグは、いちばん確からしいものがこの値を超えたときだけ使う（Pocket と同じ）。</summary>
    public const float RatingScoreThreshold = 0.3f;

    /// <summary>性的な行為や性器などを直接示すタグ（Danbooru の書き方。Pocket の R18_TAGS と同じ）。</summary>
    public static readonly FrozenSet<string> R18Tags = new[]
    {
        "nipples", "pussy", "penis", "testicles", "anus", "clitoris", "erection", "nude", "completely_nude",
        "sex", "vaginal", "anal", "oral", "fellatio", "irrumatio", "cunnilingus", "anilingus", "handjob",
        "paizuri", "footjob", "masturbation", "fingering", "groping", "rape",
        "cum", "cum_in_pussy", "cum_in_mouth", "cum_on_body", "cum_on_hair", "cum_on_breasts", "cumdrip",
        "ejaculation", "internal_cumshot", "facial", "bukkake", "creampie", "after_sex", "pussy_juice",
        "pussy_juice_drip_through_clothes", "wet_pussy", "spread_pussy", "spread_anus", "cleft_of_venus",
        "double_penetration", "triple_penetration", "group_sex", "threesome", "gangbang", "tentacle_sex",
        "object_insertion", "dildo", "vibrator", "sex_toy", "egg_vibrator",
        "missionary", "doggystyle", "cowgirl_position", "reverse_cowgirl_position", "standing_sex",
        "sex_from_behind", "clothed_sex", "girl_on_top", "boy_on_top",
        "large_penis", "veiny_penis", "huge_penis", "penis_awe", "testicle_sucking", "testicle_grab",
        "futanari", "nipple_piercing", "clitoris_piercing", "labia_piercing", "crotchless_panties",
        "crotchless_pantyhose", "ahegao", "orgasm", "female_orgasm", "cum_inflation", "stomach_bulge",
        "bestiality", "guro", "scat", "urine", "peeing",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>下着・水着・露出の多い服装など、性的な見せ方を示すタグ（Pocket の R15_TAGS と同じ）。</summary>
    public static readonly FrozenSet<string> R15Tags = new[]
    {
        "cleavage", "underboob", "sideboob", "covered_nipples", "nipple_slip", "breast_slip",
        "bikini", "micro_bikini", "swimsuit", "one-piece_swimsuit", "school_swimsuit", "competition_swimsuit",
        "slingshot_swimsuit", "highleg_swimsuit", "see-through_swimsuit", "bikini_top_only", "bikini_bottom_only",
        "lingerie", "bra", "panties", "thong", "string_panties", "micro_panties", "micro_bra", "pasties",
        "underwear_only", "no_bra", "no_panties", "topless", "bottomless", "naked_apron", "naked_towel",
        "panties_aside", "panty_pull", "pantyshot", "upskirt", "cameltoe", "thong_aside", "wardrobe_malfunction",
        "skirt_lift", "dress_lift", "clothes_lift", "shirt_lift", "bra_lift", "bikini_lift", "bikini_pull",
        "see-through", "see-through_shirt", "wet_clothes", "wet_shirt", "wet_panties", "wet_swimsuit",
        "garter_belt", "nipple_cutout", "breast_grab", "grabbing_own_breast", "breast_press",
        "ass_grab", "ass_focus", "groin", "bondage", "bdsm", "shibari",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, AgeRating> RatingTags = new Dictionary<string, AgeRating>
    {
        ["general"] = AgeRating.General,
        ["sensitive"] = AgeRating.General,
        ["questionable"] = AgeRating.R15,
        ["explicit"] = AgeRating.R18,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>大文字・小文字と、空白とアンダースコアの違いをそろえる。</summary>
    public static string Normalize(string tag) => tag.Trim().ToLowerInvariant().Replace(' ', '_');

    /// <summary>1 つのタグが示す区分（完全一致）。当てはまらなければ一般。</summary>
    public static AgeRating ForKeyword(string tag) => Normalize(tag) switch
    {
        var name when R18Tags.Contains(name) => AgeRating.R18,
        var name when R15Tags.Contains(name) => AgeRating.R15,
        _ => AgeRating.General,
    };

    /// <summary>モデルの年齢区分のタグ（"explicit" など。古い書き方の "rating:explicit" も）の区分。年齢区分のタグでなければ null。</summary>
    public static AgeRating? ForRatingTag(string name)
    {
        var key = Normalize(name);
        if (key.StartsWith("rating:", StringComparison.Ordinal))
            key = key["rating:".Length..];
        return RatingTags.TryGetValue(key, out var rating) ? rating : null;
    }

    /// <summary>
    /// 区分を決める。tags は一般・キャラクターのタグ（しきい値はここで見る）、ratings はモデルの年齢区分のタグ（general など）とその確からしさ。
    /// </summary>
    public static AgeRating Classify(IEnumerable<AiTagScore> tags, IEnumerable<AiTagScore> ratings)
    {
        var rating = AgeRating.General;
        foreach (var tag in tags)
        {
            if (tag.Score < KeywordThreshold)
                continue;
            rating = Max(rating, ForKeyword(tag.Name));
            if (rating == AgeRating.R18)
                break;
        }
        var top = ratings.MaxBy(r => r.Score);
        if (top is not null && top.Score > RatingScoreThreshold && ForRatingTag(top.Name) is { } model)
            rating = Max(rating, model);
        return rating;
    }

    private static AgeRating Max(AgeRating a, AgeRating b) => b > a ? b : a;
}
