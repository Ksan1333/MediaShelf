using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>貼った 1 行と、その候補。</summary>
public sealed record ComikeBulkLine(string Line, string Note, IReadOnlyList<ComikeBulkPick> Picks);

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

/// <summary>まとめて登録（2026-12-27 ユーザー希望）：サークル名や X の ID を貼って、お気に入りに入れる。探し方は <see cref="ComikeLookup"/>。</summary>
public partial class ComikePage
{
    bool bulkOpen;

    /// <summary>探す処理（テストで待つため）。</summary>
    internal Task BulkTask { get; private set; } = Task.CompletedTask;

    internal void OpenBulk()
    {
        (bulkOpen, planOpen) = (true, false);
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
        var found = await Run(() => ComikeLookup.Find(text, all));
        BulkFind.IsEnabled = true;
        if (!ReferenceEquals(from, files))
            return; // 探している間に、別の回へ切り替えた
        BulkLines.ItemsSource = found.Select(f =>
        {
            var picks = f.Circles.Select(c => EntryOf(c)).Select(e => new ComikeBulkPick(e, (comike.DayCount > 1 ? $"{e.Circle.Day}日目 " : "") + e.PlaceText, f.Sure && !e.IsFavorite && off?.Contains(e) != true)).ToList();
            foreach (var pick in picks)
                pick.PropertyChanged += (_, _) => ShowBulkCount();
            return new ComikeBulkLine(f.Line, picks.Count == 0 ? "見つかりません" : picks.All(p => !p.IsNew) ? "もう入っています" : f.Sure ? "" : "合うものを選んでください", picks);
        }).ToList();
        ShowBulkCount();
    }

    IEnumerable<ComikeEntry> Chosen => (BulkLines.ItemsSource as IEnumerable<ComikeBulkLine> ?? []).SelectMany(l => l.Picks).Where(p => p.IsNew && p.IsChecked && !p.Entry.IsFavorite).Select(p => p.Entry).Distinct(); // 探したあとで付けた印は、変えない

    ComikePriority BulkMark => BulkMust.IsChecked == true ? ComikePriority.Must : BulkMaybe.IsChecked == true ? ComikePriority.Maybe : ComikePriority.Want;

    void OnBulkMark(object sender, RoutedEventArgs e) => ShowBulkCount();

    void ShowBulkCount()
    {
        var count = Chosen.Count();
        BulkSave.Content = count == 0 ? "選んで入れる" : $"{count} 件を入れる";
        BulkSave.IsEnabled = count > 0;
        BulkFooter.Visibility = BulkLines.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnBulkSave(object sender, RoutedEventArgs e) => BulkTask = SaveBulkAsync();

    async Task SaveBulkAsync()
    {
        var (chosen, mark) = (Chosen.ToList(), BulkMark);
        if (chosen.Count == 0)
            return;
        var (from, off) = (files, (BulkLines.ItemsSource as IEnumerable<ComikeBulkLine> ?? []).SelectMany(l => l.Picks).Where(p => p.IsNew && !p.IsChecked).Select(p => p.Entry).ToHashSet());
        SaveMemo();
        store.SaveComikeFavorites(comike.Id, [.. chosen.Select(c => (c.Circle, mark))]);
        foreach (var entry in chosen)
            if (entry.Creator is { } creator)
                store.SetComikeCreator(comike.Id, entry.Circle.Id, creator.Id);
        await ReloadAsync();
        status($"{chosen.Count:N0} サークルを {Comike.MarkOf(mark)} {Comike.NameOf(mark)} で入れました。");
        if (ReferenceEquals(from, files))
            await FindBulkAsync(off); // 入ったものは「もう入っています」に変わる。残りを続けて選べる
    }
}
