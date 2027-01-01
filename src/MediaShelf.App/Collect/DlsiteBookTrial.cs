using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MediaShelf.App.Remote;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect;

/// <summary>試しで調べた 1 冊。</summary>
/// <param name="Name">手元の名前。</param>
/// <param name="Choice">今の決め方での結果。</param>
/// <param name="Near">似ている順の品（今の決め方では候補に出さないものも。値を決めるために見る）。</param>
internal sealed record DlsiteBookTry(string Name, DlsiteBookSubject Subject, DlsiteBookChoice Choice, IReadOnlyList<DlsiteBookMatch> Near);

/// <summary>
/// 同人誌・CG 集を DLsite の題名で探す決め方の試し（docs/design/features/doujin-info.md の段 1。<c>tools\dlsite-books-trial.ps1</c>）。
/// 選んだメディアの本を何冊かだけ調べて、結果の表を HTML に書き出す。ライブラリには何も書かない。
/// </summary>
internal static class DlsiteBookTrial
{
    public const string Arg = "--try-dlsite-books";

    /// <summary>表に出す、いちばん低い似かた（候補に出す値より低いものも見て、値を決める）。</summary>
    private const double LeastShown = 0.5;

    private const int MostShown = 8;

    /// <summary>名前から同じ本と分かるもの（同じ題名で同じサークル）を除き、全体からまんべんなく選ぶ。</summary>
    public static IReadOnlyList<DlsiteBookSubject> Pick(IEnumerable<DlsiteBookSubject> subjects, int count)
    {
        var all = subjects.Where(s => s is { Id: null, Title: not null })
            .DistinctBy(s => (NewReleases.FoldTitle(s.Title!), string.Join('\n', s.People.Select(CreatorSiteSearch.Key))))
            .OrderBy(s => s.Work.SourcePath, StringComparer.OrdinalIgnoreCase).ToList();
        return all.Count <= count ? all : [.. Enumerable.Range(0, count).Select(i => all[(int)((long)i * all.Count / count)])];
    }

    /// <summary>順に調べる。断られた・混んでいる・つながらないときは、そこでやめる（それまでの分は返す）。</summary>
    public static async Task<(IReadOnlyList<DlsiteBookTry> Tries, bool IsCut)> RunAsync(IReadOnlyList<DlsiteBookSubject> books, ShopReader reader, Func<Task>? beforeEach, Action<IReadOnlyList<DlsiteBookTry>>? done, CancellationToken ct = default)
    {
        var tries = new List<DlsiteBookTry>();
        foreach (var book in books)
        {
            if (beforeEach is not null)
                await beforeEach();
            var page = DlsiteBooks.SearchPage(book.Title!, book.Floor!);
            if (await reader.ReadAsync(page, ct) is not { } html)
                return (tries, true);
            var ranked = DlsiteBooks.Rank(book.Title!, book.People, Shops.DlsiteWorksOn(html));
            tries.Add(new(Path.GetFileName(book.Work.SourcePath), book, book.Choose(book.Title!, ranked.Select(r => r.Work)),
                [.. ranked.Where(m => m.IsSame || m.Score >= LeastShown).Take(MostShown)]));
            done?.Invoke(tries);
        }
        return (tries, false);
    }

    /// <summary>結果の表（1 つの HTML）。合っているかを押すと、その場で数える。</summary>
    public static string ToHtml(IReadOnlyList<DlsiteBookTry> tries, string note)
    {
        using var stream = typeof(DlsiteBookTrial).Assembly.GetManifestResourceStream("MediaShelf.dlsite-book-trial.html")!;
        using var reader = new StreamReader(stream);
        var data = JsonSerializer.Serialize(new
        {
            note,
            longTitle = DlsiteBooks.LongTitle,
            similar = DlsiteBooks.Similar,
            similarBySamePerson = DlsiteBooks.SimilarBySamePerson,
            rows = tries.Select(t => new
            {
                name = t.Name,
                title = t.Subject.Title,
                people = t.Subject.People,
                length = NewReleases.FoldTitle(t.Subject.Title!).Length,
                sure = t.Choice.Sure?.Work.Id,
                offered = t.Choice.Others.Select(o => o.Work.Id),
                near = t.Near.Select(m => new
                {
                    id = m.Work.Id,
                    title = m.Work.Title,
                    maker = m.Work.Maker,
                    people = m.Work.People ?? [],
                    same = m.IsSame,
                    person = m.HasSamePerson,
                    score = Math.Round(m.Score, 3),
                    url = Dlsite.WorkUrl(m.Work.Id),
                }),
            }),
        });
        return reader.ReadToEnd().Replace("{\"rows\":[]}", data, StringComparison.Ordinal); // JsonSerializer は < > & を逃がすので、題名でページは壊れない
    }

    // ---- 別の起動（MediaShelf.exe --try-dlsite-books 出力.html --media 名前 [--count 100]） ----

    public static int RunProcess(IReadOnlyList<string> args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var stored = Directory.Exists(AppComposition.DefaultDataDirectory) ? AppComposition.DefaultDataDirectory : AppComposition.PreviousDataDirectory;
        using var http = ShopNewsWatcher.CreateClient();
        return Run(args, () => DataMirror.Prepare(stored, DataMirror.FastDirectory(stored, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)), allowSeed: false).WorkDirectory,
            new ShopReader(http), IsAppOpen, Console.WriteLine);
    }

    internal static int Run(IReadOnlyList<string> args, Func<string> dataDirectory, ShopReader reader, Func<bool> isAppOpen, Action<string> write)
    {
        int Say(string text, int code)
        {
            write(text);
            return code;
        }
        var at = args.ToList().IndexOf(Arg);
        if (args.ElementAtOrDefault(at + 1) is not { Length: > 0 } output || output.StartsWith("--", StringComparison.Ordinal))
            return Say("書き出す HTML の場所を付けてください。", 1);
        var names = args.Select((a, i) => (a, i)).Where(x => x.a == "--media").Select(x => args.ElementAtOrDefault(x.i + 1)).OfType<string>().ToList();
        if (names.Count > 0 && isAppOpen())
            return Say("MediaShelf を閉じてから動かしてください（DLsite へ聞く間隔を、2 つで別々に数えないため）。", 1);
        var data = dataDirectory();
        var database = AppComposition.CreateDatabase(data);
        if (LibraryShelf.CheckDatabase(database) is { } problem)
            return Say(problem, 1);
        var library = AppComposition.CreateLibrary(data, database);
        var (works, media, locked) = (library.ListWorks(), library.GetMediaDefinitions(), library.LockedWorks(evenOpened: true));

        var picked = media.Where(m => !m.Hidden && names.Contains(m.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (picked.Count == 0 || picked.Count < names.Count)
        {
            write(names.Count == 0 ? "調べるメディアの名前を選んでください。" : "その名前のメディアがありません。");
            foreach (var m in media.Where(m => !m.Hidden).Select(m => new Core.Catalog.MediaMatcher(m)))
                if (works.Where(w => DlsiteBookShelf.IsBook(w) && m.Contains(w) && !locked(w)).ToList() is { Count: > 0 } books)
                    write($"  {m.Media.Name}（本 {books.Count:N0} 冊・同人誌の印かサークルのある名前 {books.Count(b => SplitNames.HasDoujinMark(b.Title) || b.FirstFact(Core.Catalog.NameFields.Circle) is not null) * 100 / books.Count}%）");
            return 2;
        }

        var adult = new ViewSettingsStore(Path.Combine(data, "settings.json")).Load().ShopNewsAdult;
        var ids = picked.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        List<DlsiteBookSubject> Subjects(bool withAdult) => [.. DlsiteBookShelf.SubjectsOf(works, media, ids, locked, withAdult)];
        var subjects = Subjects(adult);
        var byTitle = subjects.Count(s => s is { Id: null, Title: not null });
        var kept = adult ? 0 : Subjects(true).Count(s => s is { Id: null, Title: not null }) - byTitle;
        var count = args.ToList().IndexOf("--count") is >= 0 and var c && int.TryParse(args.ElementAtOrDefault(c + 1), out var n) ? Math.Clamp(n, 1, 100) : 100;
        var books100 = Pick(subjects, count);
        var note = $"メディア「{string.Join("・", picked.Select(m => m.Name))}」：題名で探す本 {byTitle:N0} 冊・作品番号の分かる本 {subjects.Count(s => s.Id is not null):N0} 冊"
            + (kept > 0 ? $"・R15 か R18 なので名前を送らない本 {kept:N0} 冊（「R-18 の店・品も見る」がオフ）" : "");
        write(note);
        if (books100.Count == 0)
            return Say("題名で探せる本がありません。", 1);
        write($"そのうち {books100.Count} 冊を調べます。10 秒に 1 冊なので、{books100.Count / 6.0:0} 分ほどかかります。止めるときは Ctrl+C（そこまでの表は残ります）。");

        void Save(IReadOnlyList<DlsiteBookTry> tries) => File.WriteAllText(output, ToHtml(tries, note), new UTF8Encoding(false));
        var (all, isCut) = RunAsync(books100, reader, () => WaitForTheAppToCloseAsync(isAppOpen, write), tries =>
        {
            Save(tries);
            write($"{tries.Count} / {books100.Count} 冊");
        }).GetAwaiter().GetResult();
        Save(all);
        return isCut
            ? Say($"DLsite に断られたか、つながらないので、{all.Count} 冊でやめました。続けて動かさず、1 日あけてください。表：{output}", all.Count > 0 ? 0 : 1)
            : Say($"終わりました（{all.Count} 冊）。表：{output}", 0);
    }

    private static bool IsAppOpen()
    {
        if (!Mutex.TryOpenExisting(SingleInstance.DefaultMutexName, out var mutex))
            return false;
        mutex.Dispose();
        return true;
    }

    /// <summary>途中で MediaShelf を開いたら、閉じるまで待つ。</summary>
    private static async Task WaitForTheAppToCloseAsync(Func<bool> isAppOpen, Action<string> write)
    {
        if (!isAppOpen())
            return;
        write("MediaShelf が開いているので、閉じるまで待ちます。");
        while (isAppOpen())
            await Task.Delay(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromSeconds(10)); // 閉じる前に聞いていた分
    }
}
