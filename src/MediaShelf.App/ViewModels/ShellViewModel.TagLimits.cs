using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// ---- 多すぎるタグとランダムのタグ（2026-11-24 ユーザー希望「タグ別で余りにも一致件数が多すぎるというか一般的過ぎるタグは外したいような気もする。
// また、20件以上登録されているタグをランダムで表示するものもギャラリーに混ぜてほしい」。同日の回答: タグ別の一覧で隠す（作品からは外さない）・
// ランダムのタグは「タグ別の一番目に出すとか」）----
// 1. 設定の件数（既定 5,000 件）以上の作品に付いているタグは、タグ別の「すべて」「AI タグ」「自分で付けたタグ」に出さず、「多すぎるタグ」にまとめる。
//    作品のタグ・絞り込みには今までどおり使える。設定で「隠さない」にもできる。
// 2. タグ別を開くたびに、今のまとまりの 20 件以上のタグ（多すぎるタグは除く）から 1 つをランダムに選び、一覧の一番目に「ランダム」の印を付けて出す。
public sealed partial class ShellViewModel
{
    public const string CommonTagsGroup = "多すぎるタグ";

    /// <summary>ランダムに出すタグの、作品の数の下限。</summary>
    public const int RandomTagMinimum = 20;

    /// <summary>設定の「多すぎるタグ」の件数の選び（0 は隠さない）。</summary>
    public static readonly IReadOnlyList<TagLimitOption> TagLimitOptions =
    [
        new(1_000, "1,000 件以上"), new(2_000, "2,000 件以上"), new(5_000, "5,000 件以上"), new(10_000, "10,000 件以上"),
        new(20_000, "20,000 件以上"), new(0, "隠さない"),
    ];

    private int _tagCommonLimit = 5_000;

    /// <summary>この件数以上の作品に付いているタグを「多すぎるタグ」にする（0 は隠さない）。</summary>
    public TagLimitOption TagCommonLimit
    {
        get => TagLimitOptions.FirstOrDefault(o => o.Count == _tagCommonLimit) ?? TagLimitOptions[2];
        set
        {
            if (value is not null)
                SetTagCommonLimit(value.Count);
        }
    }

    /// <summary>多すぎるタグの件数を変える（0 は隠さない。テストからも使う）。</summary>
    public void SetTagCommonLimit(int count)
    {
        {
            if (count == _tagCommonLimit)
                return;
            _tagCommonLimit = count;
            OnPropertyChanged(nameof(TagCommonLimit));
            SaveSettings();
            _randomTagKey = null;
            if (!HasCommonTags && TagGroup == CommonTagsGroup)
                TagGroup = AllTagsGroup;
            RebuildTagTree();
            RaiseTagList();
        }
    }

    /// <summary>多すぎるタグか（隠さない設定なら false）。</summary>
    private bool IsCommonTag(TagItem tag) => _tagCommonLimit > 0 && tag.Info.Count >= _tagCommonLimit && AuthorTags.NameOf(tag.Name) is null;

    private bool HasCommonTags => _tagCommonLimit > 0 && BaseTagItems.Any(IsCommonTag);

    /// <summary>ランダムに選んだタグ（名前の鍵。タグ別を離れたら忘れ、次に開いたときに選び直す）。</summary>
    private string? _randomTagKey;

    /// <summary>今のまとまりのタグから、ランダムのタグを選ぶ（前に選んだタグがまだあればそのまま）。検索中・候補がなければ null。</summary>
    private TagItem? RandomTagItem(IReadOnlyList<TagItem> chosen)
    {
        if (!IsTagsPage || !string.IsNullOrWhiteSpace(TagSearchText) || TagGroup == CommonTagsGroup)
            return null;
        if (_randomTagKey is { } key && chosen.FirstOrDefault(t => TagNames.Key(t.Name) == key) is { } kept)
            return kept;
        var candidates = chosen.Where(t => t.Info.Count >= RandomTagMinimum && !IsCommonTag(t)).ToList();
        if (candidates.Count == 0)
            return null;
        var picked = candidates[Random.Shared.Next(candidates.Count)];
        _randomTagKey = TagNames.Key(picked.Name);
        return picked;
    }

    /// <summary>タグ別を開いた・離れた: 次に一覧を出すときに選び直す。</summary>
    private void ResetRandomTag() => _randomTagKey = null;

    /// <summary>ランダムのカードの右クリック「ほかのタグにする」: 選び直す。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ShuffleRandomTag()
    {
        var before = _randomTagKey;
        var candidates = ChosenTagItems.Where(t => t.Info.Count >= RandomTagMinimum && !IsCommonTag(t)).ToList();
        if (candidates.Count > 1)
        {
            do
                _randomTagKey = TagNames.Key(candidates[Random.Shared.Next(candidates.Count)].Name);
            while (_randomTagKey == before);
        }
        RaiseTagList();
    }

    private void RaiseTagList()
    {
        OnPropertyChanged(nameof(VisibleTagItems));
        OnPropertyChanged(nameof(TagCountText));
        OnPropertyChanged(nameof(HasMoreTags));
    }
}

/// <summary>設定の「多すぎるタグ」の選び 1 つ。</summary>
public sealed record TagLimitOption(int Count, string Label)
{
    public override string ToString() => Label;
}
