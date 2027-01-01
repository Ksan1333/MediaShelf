using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using MediaShelf.App.Services;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 公式の地図を読む部分の試し（docs/design/features/event-route.md の段 1。<c>tools\comike-map-trial.ps1</c>）。公式サイトの PDF を読み、数を書き出す。
/// コミケラボの配置図がある回（C109）は、ブロック・番号・a と b の向きが同じかも比べる。何も保存しない。
/// </summary>
internal static class ComikeMapTrial
{
    public const string Arg = "--try-comike-maps";

    public static int RunProcess(IReadOnlyList<string> args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var root = Path.Combine(CollectView.CollectFolder(Directory.Exists(AppComposition.DefaultDataDirectory) ? AppComposition.DefaultDataDirectory : AppComposition.PreviousDataDirectory), "comike");
        var events = args.Skip(args.ToList().IndexOf(Arg) + 1).Select(Comike.EventIn).OfType<string>().ToList();
        return RunAsync(events.Count > 0 ? events : ["C109"], root, new EventFinder(root), MapLetters.Read(), Console.WriteLine).GetAwaiter().GetResult();
    }

    internal static async Task<int> RunAsync(IReadOnlyList<string> events, string root, EventFinder finder, IReadOnlyList<MapLetter> letters, Action<string> write)
    {
        var failed = 0;
        foreach (var id in events)
        {
            try
            {
                var sources = await finder.FindMapsAsync(id, CancellationToken.None).ConfigureAwait(false);
                if (sources.Count == 0)
                    write($"{id}：公式の地図は、まだ公開されていません。");
                foreach (var source in sources)
                {
                    var bytes = await finder.ReadMapAsync(source, CancellationToken.None).ConfigureAwait(false);
                    var clock = Stopwatch.StartNew();
                    try
                    {
                        var draft = ComikeMapReader.Read(PdfDrawing.Read(bytes), letters);
                        write($"{id} {source.Hall.Name}：{Describe(draft)}・{clock.Elapsed.TotalSeconds:0.0} 秒");
                        foreach (var doubt in draft.Doubts)
                            write($"　確かめる所：{doubt.Kind} {doubt.Block}{(doubt.From > 0 ? doubt.From : "")} {doubt.Count} 台");
                        if (new ComikeFiles(root, id) is { HasWholeList: true } files && files.LoadMap(source.Hall.Key) is { } known)
                            write("　" + Compare(draft, known));
                    }
                    catch (FormatException ex)
                    {
                        failed++;
                        write($"{id} {source.Hall.Name}：{ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                failed++;
                write($"{id}：つながりません（{ex.Message}）");
            }
        }
        return failed == 0 ? 0 : 1;
    }

    static string Describe(ComikeMapDraft draft)
    {
        var (islands, walls) = (draft.Map.Desks.Where(d => !d.Wall).ToList(), draft.Map.Desks.Where(d => d.Wall).ToList());
        return $"机 {draft.Map.Desks.Count:N0}（島 {islands.Count:N0}・壁 {walls.Count:N0}）・ブロック {string.Concat(islands.Select(d => d.Block).Distinct().Order(StringComparer.Ordinal))}"
            + $"・壁 {string.Concat(walls.Select(d => d.Block).Distinct())}・合った割合 {draft.Agree:P0}・1 m は {draft.Map.Meter:0.00}";
    }

    /// <summary>前からある配置図と、同じ番号の机があるか、a と b の向きが同じか。図そのものの向きが違えば（C109 の東7 と西1・2 は 90 度）、回してから比べる。</summary>
    internal static string Compare(ComikeMapDraft draft, ComikeMap known)
    {
        var mine = draft.Map.Desks.GroupBy(d => (d.Block, d.Number)).ToDictionary(g => g.Key, g => g.First());
        var theirs = known.Desks.GroupBy(d => (d.Block, d.Number)).ToDictionary(g => g.Key, g => g.First());
        var both = mine.Keys.Where(theirs.ContainsKey).ToList();
        string Some(IEnumerable<(string Block, int Number)> keys) => keys.Order().ToList() is { Count: > 0 } list ? $"（{string.Join("・", list.Take(12).Select(k => $"{k.Block}{k.Number}"))}{(list.Count > 12 ? " ほか" : "")}）" : "";
        var (extra, lost) = (mine.Keys.Except(theirs.Keys).ToList(), theirs.Keys.Except(mine.Keys).Except(draft.Pillars).ToList());
        var pillars = theirs.Keys.Intersect(draft.Pillars).ToList();
        var quarters = QuartersTo([.. both.Select(k => (mine[k].Rect.Center, theirs[k].Rect.Center))]);
        var turned = both.Where(k => Turn(Toward(mine[k]), quarters) != Toward(theirs[k])).ToList();
        return $"手元の配置図と{(quarters == 0 ? "" : $"（{quarters * 90} 度回して）")}：同じ番号 {both.Count:N0}・こちらだけ {extra.Count:N0}{Some(extra)}・手元だけ {lost.Count:N0}{Some(lost)}・a と b の向きが違う {turned.Count:N0}{Some(turned)}"
            + (pillars.Count > 0 ? $"・手元の図では机で、公式の図では黒い柱 {pillars.Count:N0}{Some(pillars)}" : "");

        // a から b へ向かう向き
        static (int X, int Y) Toward(ComikeDesk d) => d.Stacked ? (0, d.Reversed ? -1 : 1) : (d.Reversed ? -1 : 1, 0);
        static (int X, int Y) Turn((int X, int Y) v, int quarters)
        {
            for (var i = 0; i < quarters; i++)
                v = (-v.Y, v.X);
            return v;
        }
    }

    /// <summary>前の図を 90 度ずつ何回まわすと、あとの図と机の並びが合うか。</summary>
    static int QuartersTo(IReadOnlyList<(MapPoint From, MapPoint To)> desks)
    {
        if (desks.Count < 2)
            return 0;
        var (fx, fy, tx, ty) = (desks.Average(d => d.From.X), desks.Average(d => d.From.Y), desks.Average(d => d.To.X), desks.Average(d => d.To.Y));
        var along = desks.Sum(d => (d.From.X - fx) * (d.To.X - tx) + (d.From.Y - fy) * (d.To.Y - ty));
        var aside = desks.Sum(d => (d.From.X - fx) * (d.To.Y - ty) - (d.From.Y - fy) * (d.To.X - tx));
        return Math.Abs(along) >= Math.Abs(aside) ? along >= 0 ? 0 : 2 : aside > 0 ? 1 : 3;
    }
}
