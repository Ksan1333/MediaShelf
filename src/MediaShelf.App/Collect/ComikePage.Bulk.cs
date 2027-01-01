using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Collecting;
using Microsoft.Win32;

namespace MediaShelf.App.Collect;

/// <summary>貼った 1 行と、その候補。</summary>
public sealed record ComikeBulkLine(string Line, string Note, IReadOnlyList<ComikeBulkPick> Picks)
{
    /// <summary>一覧にないので、新しく足すサークル。</summary>
    public IReadOnlyList<ComikeBulkNew> News { get; init; } = [];

    /// <summary>カタログの色ごとにまとめた行（全部の印を一度に付け外しできる）。</summary>
    public bool IsGroup { get; init; }
    public Visibility FlipShown => IsGroup ? Visibility.Visible : Visibility.Collapsed;

    public IRelayCommand Flip => new RelayCommand(() => // 覚えておくと、with で写した行が、写す前の行の印を変える
    {
        var on = News.Any(n => !n.IsChecked) || Picks.Any(p => p.IsNew && !p.IsChecked);
        foreach (var pick in Picks.Where(p => p.IsNew)) pick.IsChecked = on;
        foreach (var one in News) one.IsChecked = on;
    });
}

/// <summary>告知の文かカタログの CSV から読んだ、一覧にないサークル。日と名前は、入れる前に直せる。</summary>
public sealed partial class ComikeBulkNew(ComikeCircle circle, ComikeEvent comike, string memo, bool isChecked) : ObservableObject
{
    public string Place => circle.Place;
    public string Author => circle.Author.Length > 0 ? circle.Author : circle.X is { } x ? "@" + x : "";
    public string Memo => memo;
    public IReadOnlyList<ComikeBulkDay> Days => field ??= [.. Enumerable.Range(1, comike.DayCount).Select(d => new ComikeBulkDay(d, comike.DayText(d), new RelayCommand(() => Day = d)) { IsOn = d == Day })];

    /// <summary>日を選ばないと入れられない。</summary>
    public bool NeedsDay => Day == 0;

    [ObservableProperty]
    public partial string Name { get; set; } = circle.Name == circle.Place ? "" : circle.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsDay))]
    public partial int Day { get; set; } = circle.Day;

    [ObservableProperty]
    public partial bool IsChecked { get; set; } = isChecked;

    partial void OnDayChanged(int value)
    {
        foreach (var day in Days) day.IsOn = day.Day == value;
        IsChecked = true;
    }

    public ComikeCircle ToCircle() => new ComikeNotice("", Day, circle.Place, Name.Trim()) { Author = circle.Author, Accounts = circle.X is null && circle.Pixiv is null ? null : new(circle.X, circle.Pixiv) }
        .ToCircle(comike.Id) with { Genre = circle.Genre, Url = circle.Url };
}

/// <summary>日の札 1 つ。</summary>
public sealed partial class ComikeBulkDay(int day, string text, IRelayCommand pick) : ObservableObject
{
    public int Day => day;
    public string Label => ComikeEvent.DayName(day);
    public string Text => text;
    public IRelayCommand Pick => pick;

    [ObservableProperty]
    public partial bool IsOn { get; set; }
}

/// <summary>候補のサークル 1 つ。</summary>
public sealed partial class ComikeBulkPick(ComikeEntry entry, string place, bool isChecked) : ObservableObject
{
    public ComikeEntry Entry => entry;
    public string Place => place;
    public string Text => string.Join("　", new[] { entry.Name, entry.Circle.Author }.Where(t => t.Length > 0));

    /// <summary>もうお気に入りにある（選べない）。</summary>
    public bool IsNew { get; } = !entry.IsFavorite;

    [ObservableProperty]
    public partial bool IsChecked { get; set; } = isChecked;
}

/// <summary>
/// まとめて登録（2026-12-27 ユーザー希望）：サークル名や X の ID を貼って、お気に入りに入れる。探し方は <see cref="ComikeLookup"/>。
/// コミケは、X の告知の文（<see cref="ComikeNotices"/>）とカタログの CSV（<see cref="ComikeCatalogCsv"/>）から、一覧にないサークルも足せる（2027-01-01 ユーザー希望）。
/// </summary>
public partial class ComikePage
{
    bool bulkOpen;

    /// <summary>探す処理（テストで待つため）。</summary>
    internal Task BulkTask { get; private set; } = Task.CompletedTask;

    internal void OpenBulk()
    {
        bulkOpen = true;
        BulkCsv.Visibility = comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        BulkFind.Content = !comike.IsComike || files.HasWholeList ? "サークルを探す" : "読み取る";
        BulkBox.PlaceholderText = !comike.IsComike || files.HasWholeList ? "1 行に 1 つ。サークル名・作者名・X の URL や @ID・場所（東ア05a）"
            : "X の告知の文をそのまま（「土曜日 東ア-12a「サークル名」で参加します」）。1 行に 1 つの一覧も貼れます";
        CloseOver();
        ShowPane();
        ShowMapList();
        BulkBox.Focus();
    }

    void OnBulkClose(object sender, RoutedEventArgs e)
    {
        bulkOpen = false;
        ShowPane();
        ShowMapList();
    }

    void OnBulkFind(object sender, RoutedEventArgs e) => BulkTask = FindBulkAsync();

    /// <param name="off">印を外してあった候補（入れたあとに並べ直しても、外したままにする）。</param>
    async Task FindBulkAsync(IReadOnlySet<ComikeEntry>? off = null)
    {
        var from = files;
        // 「すべてのサークル」をまだ取っていなければ、手元にある人（お気に入りと作者別の人）から探す
        var (text, all) = (BulkBox.Text, circles.Count > 0 ? circles : [.. favorites.Concat(known).Select(e => e.Circle).DistinctBy(c => c.Id)]);
        BulkFind.IsEnabled = false;
        // 一覧のない回は、告知の文として読んでから、残りの行を探す。ある回は、見つからなかった行だけを告知の文として読む
        var (notices, rest) = comike.IsComike && !from.HasWholeList ? await Run(() => ComikeNotices.ReadWithRest(text, comike)) : ([], text);
        var found = await Run(() => ComikeLookup.Find(rest, all));
        BulkFind.IsEnabled = true;
        if (!ReferenceEquals(from, files))
            return; // 探している間に、別の回へ切り替えた
        var lines = notices.Select(n => LineOf(n.Text, [n.ToCircle(comike.Id)], "", off));
        ShowBulk([.. lines, .. found.Select(f =>
        {
            if (f.Circles.Count == 0 && comike.IsComike && ComikeNotices.Read(f.Line, comike) is { Count: > 0 } written)
                return LineOf(f.Line, [.. written.Select(n => n.ToCircle(comike.Id))], "一覧にありません", off);
            var picks = f.Circles.Select(c => PickOf(c, f.Sure, off)).ToList();
            return new ComikeBulkLine(f.Line, picks.Count == 0 ? "見つかりません" : picks.All(p => !p.IsNew) ? "もう入っています" : f.Sure ? "" : "合うものを選んでください", picks);
        })]);
    }

    ComikeBulkPick PickOf(ComikeCircle circle, bool sure, IReadOnlySet<ComikeEntry>? off)
    {
        var entry = EntryOf(circle);
        return new(entry, (comike.DayCount > 1 ? $"{entry.Circle.Day}日目 " : "") + entry.PlaceText, sure && !entry.IsFavorite && off?.Contains(entry) != true);
    }

    /// <summary>読んだサークルの 1 行：もう一覧にある場所はそのサークルを、ない場所は新しく足すものを並べる。</summary>
    ComikeBulkLine LineOf(string line, IReadOnlyList<ComikeCircle> read, string note, IReadOnlySet<ComikeEntry>? off, Func<ComikeCircle, string>? memo = null, bool group = false)
    {
        var (picks, news) = (new List<ComikeBulkPick>(), new List<ComikeBulkNew>());
        foreach (var circle in read)
            if (circles.FirstOrDefault(c => c.Day == circle.Day && c.Place == circle.Place) is { } known)
                picks.Add(PickOf(known, true, off));
            else
                news.Add(new(circle, comike, memo?.Invoke(circle) ?? "", circle.Day > 0));
        return new(line, news.Any(n => n.NeedsDay) ? "日を選んでください" : news.Count > 0 ? note : picks.All(p => !p.IsNew) ? "もう入っています" : "", picks) { News = news, IsGroup = group };
    }

    void ShowBulk(IReadOnlyList<ComikeBulkLine> lines)
    {
        foreach (var pick in lines.SelectMany(l => l.Picks))
            pick.PropertyChanged += (_, _) => ShowBulkCount();
        foreach (var one in lines.SelectMany(l => l.News))
            one.PropertyChanged += (_, _) => ShowBulkCount();
        BulkLines.ItemsSource = lines;
        ShowBulkCount();
    }

    void OnBulkCsv(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "カタログの「お気に入りデータ」を選ぶ", Filter = "CSV|*.csv|すべてのファイル|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            BulkTask = ReadCsvAsync(dialog.FileName);
    }

    /// <summary>カタログの CSV を読み、付けた色ごとに並べる（色ごとに ◎○△ を変えて入れられるように）。</summary>
    internal async Task ReadCsvAsync(string path)
    {
        var (from, info) = (files, comike);
        try
        {
            var (eventId, favorites) = await Run(() => ComikeCatalogCsv.Read(File.ReadAllBytes(path), info));
            if (!ReferenceEquals(from, files))
                return;
            if (eventId is not null && !eventId.Equals(comike.Id, StringComparison.OrdinalIgnoreCase))
            {
                status($"これは {eventId} のお気に入りです。上の回の名前で {eventId} に切り替えてから、読んでください。");
                return;
            }
            var memos = favorites.Where(f => f.Memo.Length > 0).GroupBy(f => f.Circle.Id).ToDictionary(g => g.Key, g => g.First().Memo);
            ShowBulk([.. favorites.GroupBy(f => f.Color).OrderBy(g => g.Key).Select(g =>
                LineOf($"{(g.Key == 0 ? "色なし" : $"色 {g.Key}")}　{g.Count():N0} 件", [.. g.Select(f => f.Circle).DistinctBy(c => c.Id)], "", null, c => memos.GetValueOrDefault(c.Id, ""), group: true))]);
            status(favorites.Count == 0 ? "この CSV には、お気に入りのサークルがありません。" : $"{favorites.Count:N0} サークルを読みました。色ごとに ◎○△ を選んで入れられます。");
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            status(ex is FormatException ? ex.Message : "CSV を読めません：" + ex.Message);
        }
    }

    IEnumerable<ComikeBulkNew> ChosenNews => (BulkLines.ItemsSource as IEnumerable<ComikeBulkLine> ?? []).SelectMany(l => l.News).Where(n => n.IsChecked && !n.NeedsDay);

    IEnumerable<ComikeEntry> Chosen => (BulkLines.ItemsSource as IEnumerable<ComikeBulkLine> ?? []).SelectMany(l => l.Picks).Where(p => p.IsNew && p.IsChecked && !p.Entry.IsFavorite).Select(p => p.Entry).Distinct(); // 探したあとで付けた印は、変えない

    ComikePriority BulkMark => BulkMust.IsChecked == true ? ComikePriority.Must : BulkMaybe.IsChecked == true ? ComikePriority.Maybe : ComikePriority.Want;

    void OnBulkMark(object sender, RoutedEventArgs e) => ShowBulkCount();

    void ShowBulkCount()
    {
        var count = Chosen.Count() + ChosenNews.Count();
        BulkSave.Content = count == 0 ? "選んで入れる" : $"{count} 件を入れる";
        BulkSave.IsEnabled = count > 0;
        BulkFooter.Visibility = BulkLines.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnBulkSave(object sender, RoutedEventArgs e) => BulkTask = SaveBulkAsync();

    async Task SaveBulkAsync()
    {
        var (chosen, news, mark) = (Chosen.ToList(), ChosenNews.ToList(), BulkMark);
        if (chosen.Count + news.Count == 0)
            return;
        var (from, off) = (files, (BulkLines.ItemsSource as IEnumerable<ComikeBulkLine> ?? []).SelectMany(l => l.Picks).Where(p => p.IsNew && !p.IsChecked).Select(p => p.Entry).ToHashSet());
        SaveMemo();
        IReadOnlyList<ComikeCircle> added = [];
        if (news.Count > 0)
        {
            try { added = new ComikeFiles(root, comike.Id).AddCircles(news.Select(n => n.ToCircle())); } // files の控えと変えて、ReloadAsync にホールが増えたことを気付かせる
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                status("サークルを足せません：" + ex.Message);
                return;
            }
            shell.RestartEvents(); // 作者別の人と結び付ける
        }
        store.SaveComikeFavorites(comike.Id, [.. chosen.Select(c => (c.Circle, mark)), .. added.Select(c => (c, mark))]);
        foreach (var (circle, one) in added.Zip(news).Where(a => a.Second.Memo.Length > 0))
            store.SetComikeMemo(comike.Id, circle.Id, one.Memo);
        foreach (var entry in chosen)
            if (entry.Creator is { } creator)
                store.SetComikeCreator(comike.Id, entry.Circle.Id, creator.Id);
        var left = (BulkLines.ItemsSource as IEnumerable<ComikeBulkLine> ?? []).Where(l => l.IsGroup).ToList();
        var written = BulkBox.Text;
        await ReloadAsync();
        status($"{chosen.Count + added.Count:N0} サークルを {Comike.MarkOf(mark)} {Comike.NameOf(mark)} で入れました。");
        if (!comike.Id.Equals(from.EventId, StringComparison.OrdinalIgnoreCase))
            return; // 別の回へ切り替えた
        if (!bulkOpen)
            OpenBulk(); // ホールが増えると、画面を組み直して閉じる
        if (left.Count > 0)
            ShowBulk([.. left.Select(l => l with { Picks = [.. l.Picks.Where(p => !chosen.Contains(p.Entry))], News = [.. l.News.Except(news)] }).Where(l => l.Picks.Count + l.News.Count > 0)]); // カタログの、まだ入れていない色
        else if (written.Trim().Length > 0)
        {
            BulkBox.Text = written;
            await FindBulkAsync(off); // 入ったものは「もう入っています」に変わる。残りを続けて選べる
        }
    }
}
