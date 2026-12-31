using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.App.Collect;

/// <summary>
/// 持っている漫画のシリーズの題名と作者を調べて、データのフォルダーの series-info.json に覚える（docs/spec/authors-collect.md）。
/// 送るのはシリーズの名前だけ。決まったものは調べ直さない。
/// </summary>
internal sealed class SeriesInfoWatcher(string dataDirectory, LookupWeb web)
{
    public const string FileName = "series-info.json";

    private readonly SeriesInfoStore _store = new(Path.Combine(dataDirectory, FileName));

    public SeriesInfo? Get(string key) => _store.Get(key);

    /// <summary>選んでもらうのを待っているシリーズ。</summary>
    public IReadOnlyList<SeriesInfo> Undecided => [.. _store.All().Where(i => i.State == SeriesInfoState.Undecided).OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>
    /// 題名と名前から読んだ値に、調べた題名と作者を重ねる。ローマ字の題名だけを置き換え（巻の印は残す）、もともと日本語の題名は変えない。
    /// 名前から作者を読めていれば、そちらを使う。previous は、前に入れた題名（選び直したときに、それも置き換える）。
    /// </summary>
    internal static SeriesNaming? NamingOf(string title, Func<string, SeriesInfo?> find)
    {
        var mark = SeriesGrouper.Parse(title);
        if (SeriesLookup.KeyOf(mark.BaseTitle) is not { } series || find(series.Key) is not { IsUsed: true, Title: { } found } info)
            return null;
        var keep = info.State == SeriesInfoState.Sure && !series.Name.All(char.IsAscii);
        return new(keep ? title : mark.Label is { Length: > 0 } label ? $"{found} {label}" : found, info.Authors);
    }

    public SeriesNaming? NamingOf(string title) => NamingOf(title, _store.Get);

    /// <summary>調べるシリーズ。日本語の題名に置き換えたもの（もう調べた）は除く。</summary>
    internal IReadOnlyList<OwnedSeries> Due(IReadOnlyList<OwnedSeries> owned)
    {
        var all = _store.All();
        var applied = all.Where(i => i.IsUsed).Select(i => NewReleases.FoldTitle(i.Title!)).ToHashSet(StringComparer.Ordinal);
        var known = all.ToDictionary(i => i.Key);
        return [.. owned.Where(s => !applied.Contains(s.Key) && SeriesLookup.IsDue(known.GetValueOrDefault(s.Key), web.Now))];
    }

    /// <summary>順に調べる。つながらない・回数の制限のときは、そこでやめる（次の回に続きから）。調べた数を返す。</summary>
    public async Task<int> CheckAsync(IReadOnlyList<OwnedSeries> owned, Action<SeriesInfo, int, int>? found, CancellationToken ct)
    {
        var due = Due(owned);
        for (var i = 0; i < due.Count; i++)
        {
            if (await LookUpAsync(due[i], ct) is not { } info)
                return i;
            if (_store.Get(info.Key) is not { State: SeriesInfoState.Chosen or SeriesInfoState.Declined }) // 調べている間に、持ち主が決めた
                _store.Put(info);
            found?.Invoke(info, i + 1, due.Count);
        }
        return due.Count;
    }

    /// <summary>持ち主が決めた。candidate がなければ、元の名前のまま。</summary>
    public SeriesInfo Decide(SeriesInfo info, SeriesCandidate? candidate)
    {
        var decided = info with { State = candidate is null ? SeriesInfoState.Declined : SeriesInfoState.Chosen, Title = candidate?.Title, Authors = candidate?.Authors ?? [] };
        _store.Put(decided);
        return decided;
    }

    /// <summary>1 シリーズを調べて、覚える（持ち主が頼んだとき。決めてあるものは変えない）。つながらなければ null。</summary>
    public async Task<SeriesInfo?> AskAsync(OwnedSeries series, CancellationToken ct)
    {
        if (_store.Get(series.Key) is { Candidates.Count: > 0 } known)
            return known;
        if (await LookUpAsync(series, ct) is not { } info)
            return null;
        _store.Put(info);
        return info;
    }

    /// <summary>調べる。はじめに日本語版 Wikipedia、次に国立国会図書館サーチ、決まらなければ英語版 Wikipedia。途中で止まったら null（覚えない）。</summary>
    private async Task<SeriesInfo?> LookUpAsync(OwnedSeries s, CancellationToken ct)
    {
        var candidates = new List<SeriesCandidate>();
        SeriesInfo Result(SeriesInfoState state, SeriesCandidate? sure = null)
        {
            var list = candidates.Prepend(sure).OfType<SeriesCandidate>().DistinctBy(c => NewReleases.FoldTitle(c.Title)).Take(6).ToList();
            return new(s.Key, s.Name, web.Now, state, sure?.Title, sure?.Authors ?? [], list);
        }

        var isRomaji = s.Name.All(char.IsAscii);
        var words = isRomaji ? SeriesLookup.SpokenQuery(s.Name) is { } spoken ? $"\"{spoken}\"" : null : $"{s.Name} 漫画";
        if (words is not null)
        {
            if (await web.WikipediaAsync(SeriesLookup.JapaneseSearchUrl(words), ct) is not { } json || SeriesLookup.ParseArticles(json) is not { } articles)
                return null;
            if (SeriesLookup.Exact(s.Name, articles) is { } exact)
                return Result(SeriesInfoState.Sure, exact);
            var query = isRomaji ? NewReleases.ToKatakana(s.Name)! : s.Name;
            if (await web.BooksAsync(SeriesLookup.NdlUrl(query), ct) is not { } books)
                return null;
            var (sure, others) = SeriesLookup.FromBooks(query, isRomaji, books, s.Last);
            if (sure is not null)
                return Result(SeriesInfoState.Sure, sure);
            candidates.AddRange(others);
        }
        if (isRomaji)
        {
            if (await web.WikipediaAsync(SeriesLookup.EnglishSearchUrl(s.Name), ct) is not { } json || SeriesLookup.ParseEnglish(json) is not { } articles)
                return null;
            foreach (var (article, match) in articles.Select(a => (a, SeriesLookup.Match(s.Name, a))).Where(a => SeriesLookup.IsSimilar(a.Item2)).OrderByDescending(a => a.Item2).Take(2))
            {
                if (await web.WikipediaAsync(SeriesLookup.JapaneseArticleUrl(article.JapaneseTitle), ct) is not { } page || SeriesLookup.ParseArticles(page) is not { } japanese)
                    return null;
                if (japanese.Count == 0)
                    continue; // 漫画の記事ではない
                if (match >= 1 && candidates.Count == 0)
                    return Result(SeriesInfoState.Sure, SeriesLookup.Of(japanese[0]));
                candidates.Add(SeriesLookup.Of(japanese[0]));
            }
        }
        return Result(candidates.Count > 0 ? SeriesInfoState.Undecided : SeriesInfoState.NotFound);
    }

    /// <summary>
    /// 名前を外へ送って調べてよい漫画。基本のメディア（書類）に入っていて、自分で足したメディア（同人誌など。「巻をまとめる」を入れたものも）には
    /// 入っていない作品だけ。R18 とつながっていないドライブの作品も除く。
    /// </summary>
    internal static Func<WorkSummary, bool> Covers(IReadOnlyCollection<MediaMatcher> media)
    {
        var shelves = media.Where(m => !m.Media.Hidden && m.Media.BuiltinKey == BuiltinMedia.Document).ToList();
        var added = media.Where(m => !m.Media.IsBuiltin).ToList();
        return w => w.Kind == MediaKind.Manga && w.Availability == Availability.Online && w.AgeRating != AgeRating.R18 && shelves.Any(m => m.Contains(w)) && !added.Any(m => m.Contains(w));
    }

    /// <summary>
    /// 題名を調べるシリーズ（番号のある巻と、巻をまとめた作品。終わったシリーズも入れる）。1 冊だけの本の名前は送らない。
    /// </summary>
    internal static IReadOnlyList<OwnedSeries> SeriesOf(IEnumerable<(string Title, string? Path, bool HasAuthor)> works, Func<string, IReadOnlyList<string>>? entries = null)
    {
        var list = works.ToList();
        var wanted = list.Where(w => !(w.HasAuthor && !w.Title.All(char.IsAscii))).Select(w => (w.Title, w.Path)); // 日本語の題名で作者もあるものは、足すものがない
        return NewReleaseWatcher.OwnedSeriesOf(wanted, entries, finished: true);
    }
}
