using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- タグ別の絞り込み（2026-11-13 ユーザー希望「タグ別でもお気に入りのみ、年齢区分、メディアを出してほしい」）----
// タグ別の上にも、一覧と同じ「お気に入りのみ」「年齢区分」「メディア」を出す。絞り込んでいるあいだは、合う作品だけでタグを数え直し
// （24 万件・タグ数百万個なので裏で数える）、合う作品のないタグは出さない。カードの件数・絵も合う作品から。
// タグを押してタグの作品の画面に移っても、同じ絞り込みのまま（作品の一覧と同じ条件）。
public sealed partial class ShellViewModel
{
    /// <summary>作品そのものの絞り込み（お気に入り・年齢区分・メディア）をしているか（タグ・検索は含めない）。</summary>
    public bool HasWorkFilter => FavoritesOnly || IsAgeFiltered || HasMediaFilter || IsRatingFiltered || IsSpeechFiltered;

    /// <summary>絞り込みに合う作品だけで数えたタグ（絞り込んでいなければ・数えている途中なら null）。</summary>
    private IReadOnlyList<TagItem>? _filteredTagItems;

    private int _filteredTagsVersion;

    private Task _filteredTagsTask = Task.CompletedTask;

    /// <summary>タグ別に出すもとのタグ（絞り込んでいれば、合う作品から数え直したもの）。</summary>
    private IReadOnlyList<TagItem> BaseTagItems => HasWorkFilter && _filteredTagItems is { } filtered ? filtered : TagItems;

    /// <summary>タグ別の絞り込みを数え終えるまで待つ（テスト用）。</summary>
    public Task WhenTagsFiltered() => _filteredTagsTask;

    /// <summary>作品そのものの絞り込み（お気に入り・年齢区分・メディア）の関数。</summary>
    private Func<WorkSummary, bool> MakeWorkFilter()
    {
        var favoritesOnly = FavoritesOnly;
        var (minRating, colors) = (MinRating, _colorFilter.Count == 0 ? null : _colorFilter.ToHashSet());
        var media = MediaFilters.Where(m => m.IsChecked).Select(m => m.Contains).ToList();
        var (general, r15, r18, unrated) = (ShowGeneral, ShowR15, ShowR18, ShowUnrated);
        var speech = MakeSpeechFilter();
        return work =>
        {
            if (favoritesOnly && !work.IsFavorite)
                return false;
            if (speech is not null && !speech(work))
                return false;
            if (work.Rating < minRating || (colors is not null && !colors.Contains(work.ColorLabel)))
                return false; // 2026-11-22: ★評価・色ラベル
            if (media.Count > 0 && !media.Exists(contains => contains(work)))
                return false;
            return work.EffectiveAgeRating switch
            {
                AgeRating.General => general,
                AgeRating.R15 => r15,
                AgeRating.R18 => r18,
                _ => unrated,
            };
        };
    }

    /// <summary>タグ別で絞り込みが変わった・タグを読み直した: 合う作品でタグを数え直す（絞り込んでいなければ元に戻す）。</summary>
    private void RefreshFilteredTags()
    {
        var version = ++_filteredTagsVersion;
        if (!HasWorkFilter)
        {
            if (_filteredTagItems is not null)
            {
                _filteredTagItems = null;
                NotifyTagItemsShown();
            }
            return;
        }
        var works = _allWorks;
        var filter = MakeWorkFilter();
        var items = TagItems;
        var loading = BeginLoading("絞り込みに合うタグを数えています…");
        _filteredTagsTask = Count();

        async Task Count()
        {
            try
            {
                var index = await Task.Run(() => WorkTagIndex.Build([.. works.Where(filter)]));
                if (version != _filteredTagsVersion)
                    return;
                var counts = index.Counts.ToDictionary(c => TagNames.Key(c.Name), c => c.Count, StringComparer.Ordinal);
                _filteredTagItems = items
                    .Select(t => (Item: t, Count: counts.GetValueOrDefault(TagNames.Key(t.Name))))
                    .Where(t => t.Count > 0)
                    .OrderByDescending(t => t.Count)
                    .Select(t => index.Covers.TryGetValue(TagNames.Key(t.Item.Name), out var cover)
                        ? new TagItem(t.Item.Info with { Count = t.Count }) { CoverSource = () => RowFor(cover) }
                        : new TagItem(t.Item.Info with { Count = t.Count }))
                    .ToList();
                NotifyTagItemsShown();
            }
            finally
            {
                loading.Dispose();
            }
        }
    }

    /// <summary>タグ別に出すタグが変わった（カード・件数・左のツリー）。</summary>
    private void NotifyTagItemsShown()
    {
        _tagShownLimit = ShownPageSize;
        RebuildTagTree();
        OnPropertyChanged(nameof(VisibleTagItems));
        OnPropertyChanged(nameof(TagCountText));
        OnPropertyChanged(nameof(HasMoreTags));
        OnPropertyChanged(nameof(HasActiveFilter));
    }
}
