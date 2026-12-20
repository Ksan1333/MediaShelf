using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 漫画の題名と作者の自動設定（2026-12-19 ユーザー「タイトルや作者を検索を通して自動設定してほしい」。調べるのは <see cref="SeriesInfoWatcher"/>）。
/// 完全に同じものが見つかったシリーズだけに入れ、迷うものはホームのカードか右クリックで選んでもらう。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string SeriesCandidatesLabel = "題名の候補";

    private const string KeepNameText = "元の名前のままにする";

    /// <summary>見つけた題名をまとめて作品に入れる間隔（1 シリーズごとに一覧を作り直さない）。</summary>
    private static readonly TimeSpan SeriesBatch = TimeSpan.FromSeconds(30);

    private LookupWeb? _lookupWeb;
    private SeriesInfoWatcher? _seriesInfo;
    private Task? _seriesLoop;
    private CancellationTokenSource? _seriesStop;
    private bool _lookUpSeriesNames = true;

    /// <summary>新刊の検知と分け合う、調べる相手。</summary>
    private LookupWeb LookupWeb => _lookupWeb ??= new LookupWeb();

    /// <summary>選んでもらうのを待っているシリーズの数（ホームのカード）。</summary>
    public int UndecidedSeries { get; private set; }

    /// <summary>漫画の題名と作者を調べて入れる（設定）。外すと、調べるのをやめる（入れた題名と作者は残る）。</summary>
    public bool LookUpSeriesNames
    {
        get => _lookUpSeriesNames;
        set
        {
            if (!SetProperty(ref _lookUpSeriesNames, value)) return;
            SaveSettings();
            if (value) StartSeriesLookup();
            else _seriesStop?.Cancel();
        }
    }

    /// <summary>前に調べた題名を使えるようにして（走査のたびに重ねる）、調べ始める。ライブラリを読み終えたあと、走査の前に呼ぶ。</summary>
    internal void StartSeriesLookup(TimeSpan? firstDelay = null, SeriesInfoWatcher? watcher = null)
    {
        if (IsDetachedWindow || string.IsNullOrEmpty(_dataDirectory))
            return;
        _seriesInfo = watcher ?? _seriesInfo ?? new SeriesInfoWatcher(_dataDirectory, LookupWeb);
        _library.SeriesNames = _seriesInfo.NamingOf;
        ShowUndecidedSeries();
        if (!LookUpSeriesNames || _seriesLoop is { IsCompleted: false } && _seriesStop is { IsCancellationRequested: false })
            return;
        _seriesStop = new CancellationTokenSource();
        _seriesLoop = LookUpSeriesAsync(_seriesInfo, firstDelay ?? TimeSpan.FromSeconds(30), _seriesStop.Token);
    }

    /// <summary>調べ終えるまで（テスト用）。</summary>
    internal Task SeriesLookupLoop => _seriesLoop ?? Task.CompletedTask;

    private async Task LookUpSeriesAsync(SeriesInfoWatcher info, TimeSpan firstDelay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(firstDelay, ct);
            while (true)
            {
                TimeSpan pause;
                try
                {
                    var works = LookupWorks();
                    var roots = _roots;
                    var owned = await Task.Run(() => SeriesInfoWatcher.SeriesOf(works.Select(w => (w.Title, _library.FullPathOf(w, roots), w.FirstFact(Core.Catalog.NameFields.Author) is not null))), ct);
                    var waiting = new HashSet<string>(StringComparer.Ordinal);
                    var last = DateTime.UtcNow;
                    // 見つけた分をためて、まとめて入れる。途中で止まっても、次の回か次の走査で入る
                    foreach (var chunk in info.Due(owned).Chunk(5))
                    {
                        var found = new List<SeriesInfo>();
                        var done = await info.CheckAsync(chunk, (i, _, _) => found.Add(i), ct);
                        waiting.UnionWith(found.Where(i => i.IsUsed).Select(i => i.Key));
                        ShowUndecidedSeries();
                        if (waiting.Count > 0 && DateTime.UtcNow - last >= SeriesBatch)
                        {
                            await ApplySeriesNamesAsync(waiting);
                            waiting.Clear();
                            last = DateTime.UtcNow;
                        }
                        if (done < chunk.Length)
                            break; // つながらない・回数の制限。休んでから続ける
                    }
                    if (waiting.Count > 0)
                        await ApplySeriesNamesAsync(waiting);
                    var left = info.Due(owned).Count > 0;
                    var rest = LookupWeb.RestUntil - DateTimeOffset.Now;
                    pause = !left ? TimeSpan.FromHours(6) : rest > TimeSpan.Zero ? rest + TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(30);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    CrashLog.Write($"漫画の題名を調べられなかった: {ex.Message}"); // 1 回の失敗で、次に起動するまで止めない
                    pause = TimeSpan.FromMinutes(30);
                }
                await Task.Delay(pause, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 設定で止めた・アプリを閉じる
        }
    }

    /// <summary>
    /// 名前を外へ送って調べてよい漫画。基本のメディア（書類）に入っていて、自分で足したメディア（同人誌など。「巻をまとめる」を入れたものも）には
    /// 入っていない作品だけ。R18 とつながっていないドライブの作品も除く。
    /// </summary>
    internal List<Core.Catalog.WorkSummary> LookupWorks()
    {
        var shelves = _matchers.Where(m => !m.Media.Hidden && m.Media.BuiltinKey == BuiltinMedia.Document).ToList();
        var added = _matchers.Where(m => !m.Media.IsBuiltin).ToList();
        return [.. _allWorks.Where(w => w.Kind == MediaKind.Manga && w.Availability == Availability.Online && w.AgeRating != AgeRating.R18 && shelves.Any(m => m.Contains(w))
            && !added.Any(m => m.Contains(w)))];
    }

    /// <summary>鍵か、前に入れた題名が合う漫画に、今の結果を入れて、一覧のその行だけを読み直す。変わった作品の数を返す。</summary>
    private async Task<int> ApplySeriesNamesAsync(IReadOnlySet<string> keys)
    {
        var works = LookupWorks();
        var changed = await Task.Run(() =>
        {
            try
            {
                return _library.ApplySeriesNames([.. works.Where(w => SeriesLookup.KeyOf(SeriesGrouper.Parse(w.Title).BaseTitle) is { } series && keys.Contains(series.Key))]);
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                return []; // DB が使用中。次の走査で入る
            }
        });
        if (changed.Count == 0)
            return 0;
        await RefreshWorksAsync(changed);
        StatusText = $"漫画 {changed.Count:N0} 作品に、調べた題名と作者を入れました";
        return changed.Count;
    }

    private void ShowUndecidedSeries() => ShowUndecidedSeries(_seriesInfo?.Undecided.Count ?? 0);

    internal void ShowUndecidedSeries(int count)
    {
        if (count == UndecidedSeries)
            return;
        UndecidedSeries = count;
        OnPropertyChanged(nameof(UndecidedSeries));
        if (IsHomePage) Home.Show();
    }

    /// <summary>ホームの「題名の候補」: シリーズを 1 つ選び、候補から題名を決める。終わるまでくり返す。</summary>
    internal async Task ChooseSeriesNamesAsync()
    {
        while (_seriesInfo is { } info && info.Undecided is { Count: > 0 } waiting)
        {
            var lines = waiting.Select(i => $"{i.Name}　→　{Describe(i.Candidates[0])}{(i.Candidates.Count > 1 ? $" ほか {i.Candidates.Count - 1}" : "")}").ToList();
            var picked = _dialogs.Choose(SeriesCandidatesLabel, "完全に同じ題名が見つからなかったシリーズです。1 つ選ぶと、入れる題名を決められます。", lines, lines[0], "候補を見る");
            if (picked is null || waiting.ElementAtOrDefault(lines.IndexOf(picked)) is not { } series || !await ChooseSeriesNameAsync(info, series))
                return;
        }
    }

    /// <summary>1 シリーズの題名を候補から決める。やめたら false。</summary>
    private async Task<bool> ChooseSeriesNameAsync(SeriesInfoWatcher info, SeriesInfo series)
    {
        var lines = series.Candidates.Select(c => $"{Describe(c)} — {c.Source}").Distinct().Append(KeepNameText).ToList();
        var now = series.State == SeriesInfoState.Declined ? lines.Count - 1 : series.Title is null ? 0 : Math.Max(0, series.Candidates.ToList().FindIndex(c => c.Title == series.Title));
        var picked = _dialogs.Choose($"「{series.Name}」の題名と作者", "選んだ題名と作者を、このシリーズの全部の巻に入れます。ファイルの名前は変えません。", lines, lines[now], "この題名にする");
        if (picked is null)
            return false;
        var decided = info.Decide(series, picked == KeepNameText ? null : series.Candidates[lines.IndexOf(picked)]);
        var keys = new HashSet<string>(StringComparer.Ordinal) { decided.Key };
        if (series.Title is { } before) // 前に入れた題名の作品も、入れ直す
            keys.Add(NewReleases.FoldTitle(before));
        ShowUndecidedSeries();
        await ApplySeriesNamesAsync(keys);
        return true;
    }

    private static string Describe(SeriesCandidate c) => c.Authors.Count > 0 ? $"{c.Title}（{string.Join("・", c.Authors)}）" : c.Title;

    /// <summary>右クリックの「題名と作者を調べる…」。前に調べていればすぐに、まだなら調べてから候補を出す。</summary>
    [RelayCommand]
    internal async Task LookUpSeriesNameAsync(WorkRow? row)
    {
        row ??= SelectedWork;
        if (row is null || _seriesInfo is not { } info)
            return;
        var work = row.Work;
        if (!LookupWorks().Any(w => w.Id == work.Id))
        {
            StatusText = $"「{row.Title}」は調べられません（R18 の作品と、自分で足したメディアの作品の名前は、外へ送りません）";
            return;
        }
        var original = await Task.Run(() => _library.NameTitleOf(work));
        var roots = _roots;
        var owned = await Task.Run(() => NewReleaseWatcher.OwnedSeriesOf([(original, _library.FullPathOf(work, roots))], finished: true));
        if (SeriesLookup.KeyOf(SeriesGrouper.Parse(original).BaseTitle) is not { } key)
            return;
        StatusText = $"「{key.Name}」の題名と作者を調べています…";
        var found = await info.AskAsync(owned.FirstOrDefault(s => s.Key == key.Key) ?? new OwnedSeries(key.Key, key.Name, 0), CancellationToken.None);
        StatusText = "";
        if (found is null)
            StatusText = LookupWeb.IsResting ? "国立国会図書館サーチか Wikipedia が混んでいるので、1 時間ほど休んでいます。あとで試してください" : "国立国会図書館サーチか Wikipedia につながりませんでした";
        else if (found.Candidates.Count == 0)
            StatusText = $"「{key.Name}」の題名は見つかりませんでした";
        else
            await ChooseSeriesNameAsync(info, found);
    }
}
