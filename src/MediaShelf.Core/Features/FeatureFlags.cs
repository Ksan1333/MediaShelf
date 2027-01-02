namespace MediaShelf.Core.Features;

/// <summary>設定の「機能」で入れ外しできるまとまり（docs/design/features/feature-toggles.md）。できた機能だけを並べる。</summary>
public enum Feature
{
    Collect,
    Create,
    Phone,
    Comike,
    AiTags,
    Recovery,
    Records,
    Watch,
    Recommend,
    SimilarVideos,
    ContentSearch,
    SemanticSearch,
    Transcripts,
    Shrink,
    Collections,
    LibrarySetup,
}

/// <param name="OnForNew">新しく入れた人の初めの値。</param>
/// <param name="OnForExisting">前から使っている人の、更新したときの値（今までの機能は入、足した機能は切）。</param>
public sealed record FeatureInfo(Feature Id, string Key, string Name, bool OnForNew, bool OnForExisting, params Feature[] Needs);

/// <summary>
/// 機能の入・切。サイドバー・右クリック・お手入れ・裏の作業・Go は、どれもここを見る。
/// 設定に書いてない機能は初めの値にするので、あとから足した機能も、前から使っている人には切で始まる。
/// </summary>
public sealed class FeatureFlags
{
    /// <remarks>
    /// 新しい人の初めは、イベント・作る・集めるを切、ツールは記録だけ入（2027-01-02 ユーザー指定「イベント、作る、集めるを標準でオフにして
    /// オンにすればすべて使える形が良い。ツールは記録だけオンにしてほしい」）。
    /// </remarks>
    public static IReadOnlyList<FeatureInfo> All { get; } =
    [
        new(Feature.Collect, "collect", "集める", false, true),
        new(Feature.Create, "create", "作る", false, true),
        new(Feature.Phone, "phone", "スマホから見る", false, true),
        new(Feature.Comike, "comike", "イベント（即売会・撮影会）", false, true),
        new(Feature.AiTags, "ai-tags", "AI のタグ", false, true),
        new(Feature.Recovery, "recovery", "データの救出", false, true),
        new(Feature.Records, "records", "記録", true, false),
        new(Feature.Watch, "watch", "ファイルの見張り", false, false),
        new(Feature.Recommend, "recommend", "おすすめ", true, false),
        new(Feature.SimilarVideos, "similar-videos", "似ている動画", false, false),
        new(Feature.ContentSearch, "content-search", "中身の文字で探す", true, false),
        new(Feature.SemanticSearch, "semantic-search", "意味で探す", true, false),
        new(Feature.Transcripts, "transcripts", "動画と音声を文字に起こす", true, false),
        new(Feature.Shrink, "shrink", "容量を減らす", false, false),
        new(Feature.Collections, "collections", "コレクション", true, false),
        // 試しの画面（2026-12-25）。新しい人には出さず、今使っている人がすぐ試せるように入で始める
        new(Feature.LibrarySetup, "library-setup", "はじめの準備（試し）", false, true),
    ];

    private readonly Dictionary<Feature, bool> _on;

    /// <param name="saved">settings.json の features（キー → 入）。知らないキーは読み飛ばす。</param>
    /// <param name="existing">前から使っている（設定やライブラリがある）。</param>
    public FeatureFlags(IReadOnlyDictionary<string, bool>? saved, bool existing) =>
        _on = All.ToDictionary(f => f.Id, f => saved is not null && saved.TryGetValue(f.Key, out var on) ? on : existing ? f.OnForExisting : f.OnForNew);

    private FeatureFlags(Dictionary<Feature, bool> on) => _on = on;

    public bool IsOn(Feature feature) => _on[feature];

    public static FeatureInfo InfoOf(Feature feature) => All.First(f => f.Id == feature);

    /// <summary>入れるときに、一緒に入れる要る機能（もう入っているものは除く）。</summary>
    public IReadOnlyList<Feature> MissingFor(Feature feature) =>
        [.. InfoOf(feature).Needs.SelectMany(n => MissingFor(n).Append(n)).Distinct().Where(n => !IsOn(n))];

    /// <summary>切るときに、一緒に切る、これに頼っている機能。</summary>
    public IReadOnlyList<Feature> DependentsOf(Feature feature) =>
        [.. All.Where(f => IsOn(f.Id) && f.Needs.Contains(feature)).SelectMany(f => DependentsOf(f.Id).Append(f.Id)).Distinct()];

    /// <summary>入れる（要る機能も）・切る（頼っている機能も）。</summary>
    public FeatureFlags With(Feature feature, bool on)
    {
        var next = new Dictionary<Feature, bool>(_on) { [feature] = on };
        foreach (var other in on ? MissingFor(feature) : DependentsOf(feature))
            next[other] = on;
        return new(next);
    }

    public Dictionary<string, bool> ToSaved() => All.ToDictionary(f => f.Key, f => _on[f.Id]);
}
