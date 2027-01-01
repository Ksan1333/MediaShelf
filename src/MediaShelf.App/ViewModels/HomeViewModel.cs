using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>ホームの下に並ぶカード 1 枚（今の様子。押すと Page の画面へ）。</summary>
public sealed record HomeCard(string Page, string Glyph, string Title, string Detail, bool NeedsAttention = false);

/// <summary>
/// ホーム（docs/spec/window.md の 6.19）。検索欄・よく使う画面のアイコン・今の様子のカード 4 枚。数は裏で読み、ホームを出している間だけ読み直す。
/// </summary>
public sealed partial class HomeViewModel : ObservableObject
{
    private static readonly string[] ShortcutLabels =
    [
        ShellViewModel.AuthorsLabel, ShellViewModel.ComikeLabel, ShellViewModel.ShootLabel, ShellViewModel.EventGuideLabel, ShellViewModel.GenerateLabel,
        ShellViewModel.SitesLabel, "新着の整理", ShellViewModel.CareLabel, ShellViewModel.StatsLabel,
    ];

    private readonly ShellViewModel _shell;

    private HomeNumbers _numbers = HomeNumbers.Unknown;

    private bool _again;

    public HomeViewModel(ShellViewModel shell)
    {
        _shell = shell;
        Cards = Shown(Describe(_numbers, null, DateTime.UtcNow));
    }

    /// <summary>よく使う画面（左の一覧の項目と同じ名前・アイコン・色。色の順に並べる）。</summary>
    public IReadOnlyList<NavItem> Shortcuts => [.. ShortcutLabels.Where(_shell.CanShowPage).Select(label => _shell.NavItems.First(n => n.Label == label)).OrderBy(Views.NavTiles.RainbowOrder)];

    [ObservableProperty]
    public partial IReadOnlyList<HomeCard> Cards { get; private set; }

    /// <summary>数を読み終えるまで（テスト・画面の書き出し用）。</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    /// <summary>数を読み直す（読んでいる途中なら、終わってからもう 1 回だけ）。</summary>
    public void Refresh()
    {
        _again = true;
        if (Loading.IsCompleted)
            Loading = ReadAsync();
    }

    private async Task ReadAsync()
    {
        while (_again)
        {
            _again = false;
            _numbers = await Task.Run(_shell.HomeReader());
            Show();
        }
    }

    /// <summary>カードの文だけを書き直す（バックアップの進み具合が変わったとき）。</summary>
    internal void Show()
    {
        var cards = Shown(Describe(_numbers, _shell.BackupProgress is { } p ? p.IsIndeterminate ? "" : $"{Math.Floor(p.Percent):0}%" : null, DateTime.UtcNow, _shell.NewVolumes, _shell.UndecidedSeries, _shell.AwayLimitDays, _shell.ShopNews,
            ShellViewModel.NextEvent(_shell.EventState, DateOnly.FromDateTime(DateTime.Today)), _shell.ShootState.NewWithPeople,
            _shell.UndecidedDlsite, _shell.GroupableAlbums, _shell.UndecidedBooks));
        if (!cards.SequenceEqual(Cards))
            Cards = cards;
    }

    /// <summary>切った機能のカードは出さない（新刊・題名の候補は、画面を持たないのでいつも出す）。色の順に並べる。</summary>
    private IReadOnlyList<HomeCard> Shown(IReadOnlyList<HomeCard> cards) =>
        [.. cards.Where(c => ShellViewModel.FeatureOf(c.Page) is not { } feature || _shell.IsFeatureOn(feature)).OrderBy(c => Views.NavTiles.RainbowOrder(c.Page))];

    /// <summary>機能を入れた・切ったとき。</summary>
    internal void RaiseFeatures()
    {
        OnPropertyChanged(nameof(Shortcuts));
        Show();
    }

    /// <summary>アイコンの色を変えたとき（並べ直して描き直す）。</summary>
    internal void RaiseColors()
    {
        OnPropertyChanged(nameof(Shortcuts));
        Cards = Shown(Cards);
    }

    /// <param name="backupRunning">バックアップの途中なら、その割合（分からなければ空）。</param>
    /// <param name="newVolumes">持っている漫画の新刊（あれば 5 枚目のカードを出す）。</param>
    /// <param name="shopNews">登録した作者の新作（あればカードを出す）。</param>
    /// <param name="nextEvent">登録した作者が出る、いちばん近い即売会（なければカードを出さない）。</param>
    /// <param name="newShoots">まだ見ていない、登録した人が出る撮影会（あるときだけカードを出す）。</param>
    /// <param name="undecidedSeries">題名を選んでもらうのを待っているシリーズの数（あれば最後にカードを出す）。</param>
    /// <param name="undecidedDlsite">どの作品かを選んでもらうのを待っている音声作品の数。</param>
    /// <param name="undecidedBooks">同じく、同人誌・CG 集の数。</param>
    /// <param name="albums">曲をまとめて 1 作品にできるフォルダーの数。</param>
    internal static IReadOnlyList<HomeCard> Describe(HomeNumbers n, string? backupRunning, DateTime nowUtc, IReadOnlyList<Collect.NewVolume>? newVolumes = null, int undecidedSeries = 0, int awayLimitDays = BackupPlaces.DefaultLimit,
        IReadOnlyList<ShopNewsCard>? shopNews = null, (ComikeEvent Event, int People, bool IsNew)? nextEvent = null, IReadOnlyList<Collect.ShootItem>? newShoots = null, int undecidedDlsite = 0, int albums = 0, int undecidedBooks = 0) =>
    [
        new("新着の整理", "", n.Inbox is { } inbox ? $"{inbox:N0} 件" : "…", n.Inbox == 0 ? "新着はありません" : "新着を整理する"),
        new(ShellViewModel.DownloadsLabel, "",
            n.Downloads is not { } d ? "…" : d.Active > 0 ? $"保存中 {d.Active:N0} 件" : "保存待ちなし",
            n.Downloads is { Failed: > 0 and var failed } ? $"取れなかったもの {failed:N0} 件" : "ダウンロードを見る", n.Downloads is { Failed: > 0 }),
        new(ShellViewModel.ResultsLabel, "", n.Unrated is { } images ? $"{images:N0} 枚" : "…", "選んでいない生成結果"),
        Backup(n.Backups, backupRunning, nowUtc, n.AwayCopyUtc is { } away && (int)(nowUtc - away).TotalDays is var old && old > awayLimitDays ? old : null),
        .. NewVolumesCard(newVolumes, DateOnly.FromDateTime(nowUtc.ToLocalTime())),
        .. ShopNewsCards(shopNews),
        .. nextEvent is var (next, people, isNew) ? [new HomeCard(ShellViewModel.EventNewsLabel, "\uE719", $"{next.Title}　{people:N0} 人", $"{(next.DateSpan is { Length: > 0 } days ? days + "・" : "")}登録した作者が出ます", isNew)] : Array.Empty<HomeCard>(),
        .. newShoots is [var shoot, ..] ? [new HomeCard(ShellViewModel.ShootNewsLabel, "\uE722", $"撮影会 {newShoots.Count:N0} 件", $"{shoot.Entry.Date:M/d} {shoot.Entry.Title}", true)] : Array.Empty<HomeCard>(),
        .. undecidedSeries > 0 ? [new HomeCard(ShellViewModel.SeriesCandidatesLabel, "\uE8D2", $"{undecidedSeries:N0} シリーズ", "題名と作者を選ぶ")] : Array.Empty<HomeCard>(),
        .. undecidedDlsite + undecidedBooks > 0 ? [new HomeCard(ShellViewModel.DlsiteCandidatesLabel, "\uE721", $"作品の候補 {undecidedDlsite + undecidedBooks:N0} 件",
            string.Join("・", new[] { undecidedDlsite > 0 ? $"音声作品 {undecidedDlsite:N0} 件" : "", undecidedBooks > 0 ? $"本 {undecidedBooks:N0} 冊" : "" }.Where(n => n.Length > 0)))] : Array.Empty<HomeCard>(),
        .. albums > 0 ? [new HomeCard(ShellViewModel.AlbumsLabel, "\uE8B7", $"音声作品 {albums:N0} 件", "曲をまとめて 1 作品にする")] : Array.Empty<HomeCard>(),
    ];

    /// <summary>新刊のカード（新刊がなければ出さない）。1 か月以内に出た・出る巻があれば目立たせる。</summary>
    private static IEnumerable<HomeCard> NewVolumesCard(IReadOnlyList<Collect.NewVolume>? volumes, DateOnly today)
    {
        if (volumes is not { Count: > 0 } || volumes[0] is not { } latest) yield break;
        var soon = today.AddMonths(-1).ToString("yyyy-MM-dd");
        yield return new HomeCard(ShellViewModel.NewReleasesLabel, "\uE8F1", $"{volumes.Count:N0} シリーズ",
            $"「{latest.Title}」{Collect.NewReleaseWatcher.Number(latest.Volume)} 巻", volumes.Any(v => string.CompareOrdinal(v.Issued ?? "", soon) >= 0));
    }

    /// <summary>作者の新作のカード（なければ出さない）。まだ見ていない品があれば目立たせ、見たあとも、見返せるように残す。</summary>
    private static IEnumerable<HomeCard> ShopNewsCards(IReadOnlyList<ShopNewsCard>? cards)
    {
        if (cards is not { Count: > 0 })
            yield break;
        var fresh = cards.Where(c => c.IsNew).ToList();
        yield return fresh.Count > 0
            ? new HomeCard(ShellViewModel.ShopNewsLabel, "\uE719", $"新作 {fresh.Count:N0} 件", $"{fresh[0].Author}「{fresh[0].Title}」", true)
            : new HomeCard(ShellViewModel.ShopNewsLabel, "\uE719", "作者の新作", $"最近の {cards.Count:N0} 件を見る");
    }

    private static HomeCard Backup(IReadOnlyList<BackupRun?>? runs, string? running, DateTime nowUtc, int? awayDays)
    {
        HomeCard Card(string title, string detail, bool attention = false) => new(ShellViewModel.BackupLabel, attention ? "" : "", title, detail, attention);
        if (running is not null)
            return Card($"実行中 {running}".TrimEnd(), "バックアップしています");
        if (runs is null)
            return Card("…", "バックアップ");
        if (runs.Count == 0)
            return Card("未設定", "バックアップ先を決めてください", true);
        if (runs.OfType<BackupRun>().MaxBy(r => r.AtUtc) is not { } last)
            return Card("まだです", "バックアップをまだしていません", true);
        var at = DescribeTime(last.AtUtc.ToLocalTime(), nowUtc.ToLocalTime());
        if (runs.Count(r => r is null) is > 0 and var never)
            return Card(at, $"{never:N0} 組がまだです", true);
        if (awayDays is { } old)
            return Card(at, $"別の場所のコピーが {old:N0} 日前のままです", true);
        if (runs.Any(r => r!.State != BackupRun.Done))
            return Card(at, "前回は途中までです", true);
        var days = (int)(nowUtc - last.AtUtc).TotalDays;
        return days >= 14 ? Card(at, $"{days:N0} 日行っていません", true) : Card(at, "バックアップは済んでいます");
    }

    internal static string DescribeTime(DateTime at, DateTime now) => (now.Date - at.Date).Days switch
    {
        0 => $"今日 {at:H:mm}",
        1 => $"昨日 {at:H:mm}",
        _ => at.Year == now.Year ? $"{at:M/d H:mm}" : $"{at:yyyy/M/d}",
    };
}
