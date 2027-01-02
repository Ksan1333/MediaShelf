using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.ViewModels;

/// <summary>同人誌・CG 集の情報を調べるメディアの 1 つ（設定の一覧）。</summary>
public sealed partial class BookMediaChoice(string id, string name, int count, Action? changed = null) : ObservableObject
{
    public string Id { get; } = id;

    public string Text { get; } = $"{name}（{count:N0} 冊）";

    public int Count { get; } = count;

    [ObservableProperty]
    public partial bool IsPicked { get; set; }

    partial void OnIsPickedChanged(bool value) => changed?.Invoke();
}

/// <summary>
/// 同人誌・CG 集の情報（docs/design/features/doujin-info.md。調べるのは <see cref="BookInfoWatcher"/>）。音声作品のあとに、同じ間隔で調べる。
/// 名前を送ってよい本は <see cref="DlsiteBookShelf.SubjectsOf"/> だけで決め、送る直前にもう一度確かめる。
/// </summary>
public sealed partial class ShellViewModel
{
    /// <summary>自分で足したメディアのうち、同人誌の印かサークルのある本がこの割合より多いものを、はじめに選ぶ。</summary>
    private const double DoujinShare = 0.3;

    private BookInfoWatcher? _bookInfo;
    private IReadOnlyList<DlsiteBookSubject> _bookSubjects = [];
    private HitomiCreators _hitomiCreators = HitomiCreators.None;
    private bool _lookUpBookInfo, _lookUpBooksOnHitomi, _isListingBookMedia;

    /// <summary>調べるメディア（1 度もオンにしていなければ null）。</summary>
    private IReadOnlyList<string>? _bookMedia;

    /// <summary>どの作品かを選んでもらうのを待っている本の数（ホームのカード）。</summary>
    public int UndecidedBooks { get; private set; }

    /// <summary>同人誌・CG 集の情報を DLsite で調べて入れる（設定。はじめはオフ）。外すと、調べるのをやめる（入れた情報は残る）。</summary>
    public bool LookUpBookInfo
    {
        get => _lookUpBookInfo;
        set
        {
            if (!SetProperty(ref _lookUpBookInfo, value)) return;
            SaveSettings();
            BookListing = value ? ListAndStartAsync() : Task.CompletedTask;
            if (!value)
                RestartDlsiteLookup();

            async Task ListAndStartAsync()
            {
                await ListBookMediaAsync();
                RestartDlsiteLookup();
            }
        }
    }

    /// <summary>DLsite にない本を hitomi.la で調べる（設定。はじめはオフ）。</summary>
    public bool LookUpBooksOnHitomi
    {
        get => _lookUpBooksOnHitomi;
        set
        {
            if (!SetProperty(ref _lookUpBooksOnHitomi, value)) return;
            SaveSettings();
            WakeDlsiteLookup();
        }
    }

    /// <summary>「2,000 冊のうち 120 冊を調べました」。</summary>
    [ObservableProperty]
    public partial string BookInfoProgress { get; set; } = "";

    public ObservableCollection<BookMediaChoice> BookMedia { get; } = [];

    /// <summary>オンにしたときの、メディアの一覧ができるまで（テスト用）。</summary>
    internal Task BookListing { get; private set; } = Task.CompletedTask;

    /// <summary>設定に出すメディアの一覧を作る。はじめてオンにしたときは、調べるメディアもここで決める。</summary>
    internal async Task ListBookMediaAsync()
    {
        if (!LookUpBookInfo)
            return;
        var works = _allWorks;
        var (rows, picked) = await Task.Run(() =>
        {
            var locked = _library.LockedWorks(evenOpened: true);
            var books = works.Where(w => DlsiteBookShelf.IsBook(w) && !locked(w)).ToList();
            var rows = _library.GetMediaDefinitions().Where(m => !m.Hidden).Select(m =>
            {
                var matcher = new MediaMatcher(m);
                var own = books.Where(matcher.Contains).ToList();
                return (Media: m, own.Count, Doujin: own.Count(DlsiteBookShelf.LooksLikeDoujin));
            }).Where(m => m.Count > 0).ToList();
            return (rows, rows.Where(m => m.Media.BuiltinKey is null && m.Doujin >= m.Count * DoujinShare).Select(m => m.Media.Id).ToList());
        });
        if (_bookMedia is null)
        {
            _bookMedia = picked;
            SaveSettings();
        }
        _isListingBookMedia = true;
        BookMedia.Clear();
        foreach (var (media, count, _) in rows)
            BookMedia.Add(new(media.Id, media.Name, count, PickBookMedia) { IsPicked = _bookMedia.Contains(media.Id) });
        _isListingBookMedia = false;
    }

    private void PickBookMedia()
    {
        if (_isListingBookMedia)
            return;
        // 一覧に出していないもの（隠したメディアなど）の選び方は残す
        _bookMedia = [.. (_bookMedia ?? []).Where(id => BookMedia.All(m => m.Id != id)), .. BookMedia.Where(m => m.IsPicked).Select(m => m.Id)];
        SaveSettings();
        WakeDlsiteLookup();
    }

    private void UseHitomiCreators(IReadOnlyList<CreatorSummary> creators)
    {
        _hitomiCreators = new(creators);
        if (_bookInfo is { } books)
            books.Creators = _hitomiCreators;
    }

    // ---- 調べる ----

    /// <summary>今の設定で、名前か番号を送ってよい本。</summary>
    private IReadOnlyList<DlsiteBookSubject> BookSubjectsOf(IReadOnlyList<WorkSummary> works, bool pressed = false)
    {
        IReadOnlyDictionary<string, string?> saved = new Dictionary<string, string?>();
        if (works.Count > 0 && ReadDlsiteFiles() is { Count: > 0 } files)
            saved = files.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => (string?)g.First().Id, StringComparer.OrdinalIgnoreCase);
        var roots = _roots;
        return [.. DlsiteBookShelf.SubjectsOf(works, _library.GetMediaDefinitions(), (_bookMedia ?? []).ToHashSet(StringComparer.Ordinal), _library.LockedWorks(evenOpened: true), SearchesAdultFloor,
            saved.Count == 0 ? null : w => _library.FullPathOf(w, roots) is { } path && saved.GetValueOrDefault(path) is { } id && Dlsite.IsValidId(id) ? id : null, pressed)];
    }

    /// <summary>まだの本を順に調べて、入れる。途中で作品が増えたら、音声作品から始め直す。最後まで調べたら true（つながらない・混んでいるときは false）。</summary>
    private async Task<bool> LookUpBooksAsync(BookInfoWatcher books, CancellationToken ct)
    {
        var works = _allWorks;
        _bookSubjects = await Task.Run(() => BookSubjectsOf(works), ct);
        ShowDlsiteCards();
        await ApplyBooksAsync(books, [.. works.Where(DlsiteBookShelf.IsBook)], ct); // 前に調べた分（走査で増えた本）
        var last = DateTime.UtcNow;
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        var isReached = true;
        using var shown = new LookupActivity(this, "同人誌・CG 集の情報を調べています");
        while (!_dlsiteWake.Task.IsCompleted && await Task.Run(() => books.Due(_bookSubjects, LookUpBooksOnHitomi), ct) is [var next, ..] due)
        {
            shown.Left(due.Count);
            // 調べている間に、鍵・R-18・メディアの選び方・名前が変わっているかもしれない
            var current = _allWorks.FirstOrDefault(w => w.Id == next.Work.Id);
            var now = current is null ? null : await Task.Run(() => BookSubjectsOf([current]).FirstOrDefault(), ct);
            _bookSubjects = [.. _bookSubjects.Where(s => s.Work.Id != next.Work.Id), .. now is null ? [] : new[] { now }];
            if (now is null || books.Due([now], LookUpBooksOnHitomi).Count == 0)
                continue;
            if (await books.LookUpAsync(now, LookUpBooksOnHitomi, ct) is not { } found)
            {
                isReached = false;
                break;
            }
            if (found.IsUsed)
                waiting.Add(found.Key);
            ShowDlsiteCards();
            // 見つけた分をためて、まとめて入れる（1 冊ごとに一覧を作り直さない）
            if (waiting.Count > 0 && DateTime.UtcNow - last >= SeriesBatch)
            {
                await ApplyFoundAsync();
                last = DateTime.UtcNow;
            }
        }
        await ApplyFoundAsync();
        return isReached && !(LookUpBooksOnHitomi && books.IsHitomiResting);

        async Task ApplyFoundAsync()
        {
            if (waiting.Count == 0)
                return;
            var ids = _bookSubjects.Where(s => waiting.Contains(s.Key!)).Select(s => s.Work.Id).ToHashSet(StringComparer.Ordinal);
            waiting.Clear();
            await ApplyBooksAsync(books, [.. _allWorks.Where(w => ids.Contains(w.Id))], ct);
        }
    }

    /// <summary>見つけてある情報を本に入れて、変わった行だけを読み直す。</summary>
    private async Task ApplyBooksAsync(BookInfoWatcher books, IReadOnlyList<WorkSummary> works, CancellationToken ct = default)
    {
        if (works.Count == 0 || books.IsEmpty)
            return;
        await SaveCoversAsync(works, books.CoverKeyOf, books.SaveCoverAsync, ct);
        if (await ApplySiteInfoAsync(works, ct) is > 0 and var count)
            StatusText = $"同人誌・CG 集 {count:N0} 冊に、調べた情報を入れました";
    }

    private async Task<int> ApplySiteInfoAsync(IReadOnlyList<WorkSummary> works, CancellationToken ct)
    {
        var changed = await Task.Run(() =>
        {
            try
            {
                return _library.ApplySiteInfo(works);
            }
            catch (SqliteException)
            {
                return []; // DB が使用中。次の回か、次の走査で入る
            }
        }, ct);
        if (changed.Count > 0)
            await RefreshWorksAsync(changed, select: false);
        return changed.Count;
    }

    // ---- 選ぶ ----

    private IReadOnlyList<BookInfo> WaitingBooks() => _bookInfo is not { } books || !LookUpBookInfo ? []
        : [.. _bookSubjects.Where(s => ShowR18 || s.Work.EffectiveAgeRating != AgeRating.R18).Select(s => books.Get(s.Key!)).OfType<BookInfo>().Where(i => i.State == DlsiteInfoState.Undecided && i.Choices.Count > 0)
            .DistinctBy(i => i.Key).OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)];

    private void ShowBookProgress()
    {
        if (_bookInfo is { } books && _bookSubjects.DistinctBy(s => s.Key).ToList() is { Count: > 0 } all)
            BookInfoProgress = $"{all.Count:N0} 冊のうち {all.Count(s => books.Get(s.Key!) is not null):N0} 冊を調べました";
        else
            BookInfoProgress = "";
    }

    private static string Describe(HitomiBookInfo book) => book.Accounts.Count == 0 ? book.Title : $"{book.Title}（{string.Join("・", book.PeopleIn("artist").Concat(book.PeopleIn("group")).Select(p => p.Name).Distinct().Take(3))}）";

    /// <summary>どの作品かを決めて、入れる。やめたら false。</summary>
    private async Task<bool> ChooseBookAsync(BookInfoWatcher books, BookInfo one)
    {
        var choices = one.Choices.Select(c => (c.Id, Text: Describe(c))).ToList();
        (string Id, string Text)? now = one.Work is { } work ? (work.Id, Describe(new DlsiteCandidate(work.Id, work.Title, work.MakerName))) : one.Hitomi is { } book ? (BookInfos.HitomiId(book.Id), Describe(book)) : null;
        if (now is { } known)
            choices = [known, .. choices.Where(c => c.Id != known.Id)];
        List<string> lines = [.. choices.Select(c => $"{c.Text} — {(BookInfos.HitomiIdIn(c.Id) is { } number ? $"hitomi.la {number}" : c.Id)}"), TypeNumberText, NoneOfTheseText];
        var picked = _dialogs.Choose($"「{one.Name}」の情報", "選んだ作品のサークル・作者・原作・ジャンルなどを入れます。ファイルの名前は変えません。", lines,
            one.State == DlsiteInfoState.Declined ? NoneOfTheseText : lines[0], "決める");
        if (picked is null)
            return false;
        if (picked == NoneOfTheseText)
            books.Decline(one);
        else
        {
            var id = lines.IndexOf(picked) is var at && at < choices.Count ? choices[at].Id : null;
            if (id is null)
            {
                if (_dialogs.PromptText("作品を番号で決める", "DLsite の作品番号（RJ01234567 など）か、DLsite・hitomi.la の作品のページの URL を入れてください。", "", "調べる", [],
                    t => BookIdOf(t) is null ? "作品番号か、作品のページの URL を入れてください" : null) is not { } text)
                    return false;
                id = BookIdOf(text)!;
            }
            StatusText = "作品の情報を読んでいます…";
            var (isRead, decided) = await books.ChooseAsync(one, id, CancellationToken.None);
            StatusText = "";
            if (decided is null)
            {
                StatusText = isRead ? "その番号の作品は見つかりませんでした" : "サイトにつながらないか、混んでいます。あとで試してください";
                return false;
            }
        }
        ShowDlsiteCards();
        await ApplyBooksAsync(books, [.. _allWorks.Where(w => DlsiteBookShelf.IsBook(w) && DlsiteBookShelf.KeyOf(w.SourcePath, w.Unit) == one.Key)]);
        return true;
    }

    private static string? BookIdOf(string text) =>
        DlsiteIdOf(text) ?? (Sources.TryParseUrl(text.Trim(), out var source, out var id) && source == Sources.Hitomi && int.TryParse(id, out var number) ? BookInfos.HitomiId(number) : null);

    /// <summary>右クリックの「情報を調べる…」（本）。名前を送ってはいけない本は、番号か URL を入れてもらうだけ。</summary>
    private async Task LookUpBookAsync(WorkSummary work)
    {
        if (_bookInfo is not { } books)
            return;
        if (DlsiteBookShelf.KeyOf(work.SourcePath, work.Unit) is not { } key)
        {
            StatusText = $"「{work.Title}」は調べられません（名前から題名が読めません）";
            return;
        }
        var found = books.Get(key);
        if (found is null or { State: DlsiteInfoState.NotFound } && await Task.Run(() => BookSubjectsOf([work], pressed: true).FirstOrDefault()) is { } subject)
        {
            StatusText = $"「{subject.Name}」を調べています…";
            found = await books.LookUpAsync(subject, LookUpBooksOnHitomi, CancellationToken.None) ?? found;
            StatusText = "";
            if (found is null)
            {
                StatusText = DlsiteBusyText(books.IsResting);
                return;
            }
            if (found.IsUsed)
                await ApplyBooksAsync(books, [work]); // 決まったものは先に入れ、違えば下で選び直してもらう
        }
        await ChooseBookAsync(books, found ?? new BookInfo(key, DlsiteBookShelf.TitleOf(work), DateTimeOffset.Now, DlsiteInfoState.NotFound));
        ShowDlsiteCards();
    }

    // ---- 右クリックの項目（選んでいる作品のもの） ----

    /// <summary>「漫画の題名と作者」で調べる漫画か。同人誌の印のある本と、名前をそちらへ送らない本（R18・自分で足したメディア）は「情報を調べる…」にする。</summary>
    private bool UsesSeriesLookup(WorkSummary work) => SeriesInfoWatcher.Covers(_matchers)(work) && !DlsiteBookShelf.LooksLikeDoujin(work);

    /// <summary>「題名と作者を調べる…」を出すか。</summary>
    public bool CanLookUpSeriesName => SelectedWork is { } row && UsesSeriesLookup(row.Work);

    /// <summary>「情報を調べる…」を出すか（音声作品と、「題名と作者を調べる…」を出さない本と、品番のある動画）。</summary>
    public bool CanLookUpSiteInfo => SelectedWork is { } row && (row.IsAudio || HasShopSearch || HasVideoCode(row.Work));

    /// <summary>「店で探す」を出すか。</summary>
    public bool HasShopSearch => SelectedWork is { } row && DlsiteBookShelf.IsBook(row.Work) && !UsesSeriesLookup(row.Work);

    private void NotifyLookupMenus()
    {
        OnPropertyChanged(nameof(CanLookUpSeriesName));
        OnPropertyChanged(nameof(CanLookUpSiteInfo));
        OnPropertyChanged(nameof(CanPressSiteInfo));
        OnPropertyChanged(nameof(HasShopSearch));
        OnPropertyChanged(nameof(CanSearchShops));
    }

    // ---- 店で探す ----

    /// <summary>店を開く（テストで差し替える）。</summary>
    internal Action<string> OpenShopPage { get; set; } = MediaShelf.App.Create.CreatePages.OpenUrl;

    /// <summary>「店で探す」を使えるか：本を 1 つだけ選んでいて、題名が 2 文字以上のとき。</summary>
    public bool CanSearchShops => ShopSubject() is not null;

    private (string Title, bool Adult, string? Id)? ShopSubject()
    {
        if (!HasShopSearch || TargetsOf(null) is not [{ Work: var work }])
            return null;
        var found = DlsiteBookShelf.KeyOf(work.SourcePath, work.Unit) is { } key && _bookInfo?.Get(key) is { IsUsed: true, Work: { } known } ? known : null;
        var title = found?.Title ?? DlsiteBookShelf.BookTitleOf(work);
        return title is { Length: >= 2 } ? (title, work.EffectiveAgeRating == AgeRating.R18 || work.EffectiveAgeRating == AgeRating.Unrated && ShopNewsAdult, found?.Id) : null;
    }

    /// <summary>右クリックの「店で探す」：店のページを、いつものブラウザーで開く（アプリは店に何も聞かない）。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void SearchShop(string shop)
    {
        if (ShopSubject() is var (title, adult, id))
            OpenShopPage(Shops.WorkSearch(shop, title, adult, id));
    }

    /// <summary>見本の画面：スイッチを入れて、メディアを並べる。</summary>
    internal void PoseBookInfo(IReadOnlyList<(string Name, int Count, bool IsPicked)> media, int done)
    {
        foreach (var (name, count, isPicked) in media)
            BookMedia.Add(new(name, name, count) { IsPicked = isPicked });
        BookInfoProgress = $"{BookMedia.Where(m => m.IsPicked).Sum(m => m.Count):N0} 冊のうち {done:N0} 冊を調べました";
        (_lookUpBookInfo, _lookUpBooksOnHitomi) = (true, true);
        OnPropertyChanged(nameof(LookUpBookInfo));
        OnPropertyChanged(nameof(LookUpBooksOnHitomi));
    }
}
