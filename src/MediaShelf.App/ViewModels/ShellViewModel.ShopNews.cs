using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;

namespace MediaShelf.App.ViewModels;

/// <summary>画面に出す、作者の新作の 1 件。</summary>
/// <param name="Author">今の登録の、作者の名前。</param>
/// <param name="Picture">絵（なければ null）。</param>
/// <param name="Blur">ぼかす強さ（ぼかさなければ 0）。</param>
public sealed record ShopNewsCard(ShopNewsItem News, string Author, ImageSource? Picture = null, double Blur = 0)
{
    public string Title => News.Item.Title;
    public string Note => string.Join("・", new[] { Author, Shops.NameOf(News.Item.Shop), News.Item.Price }.OfType<string>());
    public bool IsNew => !News.IsSeen;
    public string FoundText => HomeViewModel.DescribeTime(News.FoundAt.LocalDateTime, DateTime.Now) + " に見つけました";
}

/// <summary>
/// 作者の新作（2026-12-23 ユーザー希望「登録している作者の新しいアイテムが出たら通知する機能」。中身は <see cref="ShopNewsWatcher"/>）。
/// 起動して 2 分たったら、作者に登録した店のページを裏で読み、1 時間ごとに、読むころ（1 日に 1 回）のページを読む。
/// 新しい品があればホームにカードを、おすすめに段を出す。設定の「集める」で止められる。
/// 店をまだ登録していない作者は、作者名・サークル名・別名義で店を探し、本人のものと分かった店だけを足す（<see cref="ShopFinder"/>）。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string ShopNewsLabel = "作者の新作";

    private readonly Dictionary<string, ImageSource?> _shopPictures = new(StringComparer.OrdinalIgnoreCase);
    private ShopNewsWatcher? _shopWatcher;
    private Task? _shopLoop;
    private CancellationTokenSource? _shopStop;
    private bool _checkShopNews = true, _findAuthorShops = true, _shopNewsAdult, _canWatchShops;

    /// <summary>作者の新作（新しく見つけた順）。</summary>
    public IReadOnlyList<ShopNewsCard> ShopNews { get; private set; } = [];

    /// <summary>登録した作者の新作を調べる（設定）。外すと、調べるのをやめてカードと段も消す。</summary>
    public bool CheckShopNews
    {
        get => _checkShopNews;
        set
        {
            if (!SetProperty(ref _checkShopNews, value))
                return;
            SaveSettings();
            if (value)
                StartShopNewsWatch(TimeSpan.FromSeconds(3)); // 切ったまま起動していても、ここから始める
            else
            {
                _shopStop?.Cancel();
                PutShopNews([]);
            }
        }
    }

    /// <summary>作者の店を自動で探して登録する（設定）。</summary>
    public bool FindAuthorShops
    {
        get => _findAuthorShops;
        set
        {
            if (!SetProperty(ref _findAuthorShops, value))
                return;
            SaveSettings();
            RestartShopNews();
        }
    }

    /// <summary>R-18 の店・品も見る（設定と「店を探す」。18 歳以上の人がオンにしたときだけ、成人向けのページを読む）。</summary>
    public bool ShopNewsAdult
    {
        get => _shopNewsAdult;
        set
        {
            if (!SetProperty(ref _shopNewsAdult, value))
                return;
            SaveSettings();
            RestartShopNews();
            WakeDlsiteLookup(); // 成人向けの売り場でも探せるようになった
        }
    }

    /// <summary>「店を探す」が使う（店ごとの間隔を、見張りと合わせる）。データのフォルダーがなければ null。</summary>
    internal ShopNewsWatcher? ShopWatcher => _shopWatcher ??= string.IsNullOrEmpty(_dataDirectory) ? null : new ShopNewsWatcher(_dataDirectory);

    /// <summary>作者の新作を調べ始める（ライブラリを読み終えたあと。調べている途中なら何もしない）。</summary>
    internal void StartShopNewsWatch(TimeSpan? firstDelay = null, ShopNewsWatcher? watcher = null)
    {
        _canWatchShops |= !IsDetachedWindow && !string.IsNullOrEmpty(_dataDirectory);
        if (!CheckShopNews || !IsFeatureOn(Core.Features.Feature.Collect) || IsDetachedWindow || string.IsNullOrEmpty(_dataDirectory) || _shopLoop is { IsCompleted: false } && _shopStop is { IsCancellationRequested: false })
            return;
        _shopWatcher = watcher ?? ShopWatcher;
        _shopStop = new CancellationTokenSource();
        _shopLoop = WatchShopsAsync(firstDelay ?? TimeSpan.FromMinutes(2), _shopStop.Token);
    }

    /// <summary>「集める」を入れた・切った: 調べ始める・やめて、カードと段も消す。</summary>
    private void FollowCollectFeature()
    {
        if (IsFeatureOn(Core.Features.Feature.Collect))
        {
            if (_canWatchShops)
                StartShopNewsWatch(TimeSpan.FromSeconds(3));
            return;
        }
        _shopStop?.Cancel();
        PutShopNews([]);
    }

    /// <summary>店を登録した・設定を変えた: 今の回をやめて、すぐ調べ直す（読んだばかりのページは、読み直さない）。</summary>
    internal void RestartShopNews()
    {
        if (_shopLoop is null)
            return; // まだ始めていない（ライブラリを読み終えたら始まる）
        _shopStop?.Cancel();
        StartShopNewsWatch(TimeSpan.FromSeconds(3));
    }

    /// <summary>1 回りを終えるまで（テスト用）。</summary>
    internal Task ShopNewsRound { get; private set; } = Task.CompletedTask;

    private async Task WatchShopsAsync(TimeSpan firstDelay, CancellationToken ct)
    {
        try
        {
            ShopNewsRound = ReadShopNewsAsync(ct); // 前に見つけた分は、すぐ出す
            await ShopNewsRound;
            await Task.Delay(firstDelay, ct);
            while (!ct.IsCancellationRequested)
            {
                ShopNewsRound = CheckShopsAsync(ct);
                await ShopNewsRound;
                await Task.Delay(TimeSpan.FromHours(1), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 設定で止めた・アプリを閉じる
        }
    }

    private async Task CheckShopsAsync(CancellationToken ct)
    {
        try
        {
            var finding = FindAuthorShops ? FillShopsAsync(ct) : Task.FromResult(false); // 登録したばかりの作者を待たせないよう、並べて進める
            await CheckPagesAsync(ct);
            if (await finding)
                await CheckPagesAsync(ct); // 足した店に今並んでいる品を覚える（次からの新しい品が分かる）
            await ReadShopNewsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.Write($"作者の新作を調べられなかった: {ex.Message}"); // 1 回の失敗で、次に起動するまで止めない
        }
    }

    private async Task CheckPagesAsync(CancellationToken ct)
    {
        var authors = await Task.Run(ReadShopAuthors, ct);
        using var shown = new LookupActivity(this, "登録した作者の新作を調べています");
        await _shopWatcher!.CheckAsync([.. authors.Keys], ShopNewsAdult, () => _ = ReadShopNewsAsync(ct), ct, shown.Left);
    }

    /// <summary>1 人ずつ知らせる人数（まとめて見つけたときは、終わってから数だけを知らせる）。</summary>
    private const int ShopNoticesAtOnce = 3;

    /// <summary>まだ探していない作者の店を探して足す。足したら true。</summary>
    private async Task<bool> FillShopsAsync(CancellationToken ct)
    {
        if (_dataDirectory is null || !CollectTakeover.IsOwned(_dataDirectory))
            return false;
        var store = new Store(Path.Combine(_dataDirectory, CollectImport.FileName));
        var found = new Dictionary<long, List<string>>();
        IProgress<(CreatorSummary Creator, IReadOnlyList<AccountRef> Added)> notice = new Progress<(CreatorSummary Creator, IReadOnlyList<AccountRef> Added)>(n =>
        {
            if (!found.TryGetValue(n.Creator.Id, out var shops))
                found[n.Creator.Id] = shops = [];
            shops.AddRange(n.Added.Select(a => Shops.NameOf(Shops.Find(a.Url)!.Value.Shop)));
            if (found.Count <= ShopNoticesAtOnce)
                StatusText = $"「{n.Creator.Name}」の店を見つけて登録しました（{string.Join("・", shops.Distinct())}）";
            Creators?.AccountsChanged();
        });
        var added = await _shopWatcher!.FillAsync(store, ShopNewsAdult, (creator, accounts) => notice.Report((creator, accounts)), ct);
        if (found.Count > ShopNoticesAtOnce)
            StatusText = $"作者 {found.Count:N0} 人の店を見つけて登録しました（{found.Values.Sum(s => s.Count):N0} 件）";
        return added.Added > 0;
    }

    /// <summary>店を登録した作者（URL → 名前）。</summary>
    private Dictionary<string, string> ReadShopAuthors()
    {
        var authors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_dataDirectory is null || !CollectTakeover.IsOwned(_dataDirectory))
            return authors;
        foreach (var creator in new Store(Path.Combine(_dataDirectory, CollectImport.FileName)).GetCreators())
            foreach (var account in creator.Accounts.Where(a => Shops.Find(a.Url) is not null))
                authors.TryAdd(account.Url, creator.Name);
        return authors;
    }

    /// <summary>見つけてある品を読んで出す（登録を外した店・見ない設定の成人向けの品は出さない）。</summary>
    private async Task ReadShopNewsAsync(CancellationToken ct)
    {
        try
        {
            var (watcher, adult, blur) = (_shopWatcher!, ShopNewsAdult && ShowR18, BlurEnabled ? BlurRadius : 0);
            var known = new Dictionary<string, ImageSource?>(_shopPictures, StringComparer.OrdinalIgnoreCase);
            var cards = await Task.Run(() =>
            {
                var authors = ReadShopAuthors();
                return watcher.Items().Where(i => authors.ContainsKey(i.Account) && (adult || !i.Item.Adult)).Select(i =>
                {
                    ImageSource? picture = null;
                    if (watcher.PictureOf(i) is { } path && !known.TryGetValue(path, out picture))
                        known[path] = picture = SitePicture.Load(path, 320);
                    return new ShopNewsCard(i, authors[i.Account], picture, i.Item.Adult ? blur : 0);
                }).ToList();
            }, ct);
            if (ct.IsCancellationRequested)
                return;
            foreach (var (path, picture) in known)
                _shopPictures[path] = picture;
            PutShopNews(cards);
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            CrashLog.Write($"作者の新作を読めなかった: {ex.Message}");
        }
    }

    internal void PutShopNews(IReadOnlyList<ShopNewsCard> cards)
    {
        if (cards.SequenceEqual(ShopNews))
            return;
        ShopNews = cards;
        OnPropertyChanged(nameof(ShopNews));
        if (IsHomePage)
            Home.Show();
        RefreshRecommend();
    }

    /// <summary>年齢の絞り込み・ぼかしを変えた。</summary>
    private void RefreshShopNews()
    {
        if (_shopLoop is not null && CheckShopNews && _shopStop is { IsCancellationRequested: false } stop)
            _ = ReadShopNewsAsync(stop.Token);
    }

    /// <summary>ホームのカード: 一覧を出し、出した分を「見た」にする。</summary>
    internal void ShowShopNews()
    {
        if (ShopNews.Count == 0)
            return;
        var shown = ShopNews;
        _dialogs.ShowShopNews(shown, OpenShopItem);
        SeenShopNews(shown);
    }

    /// <summary>品のページをブラウザーで開く。</summary>
    internal void OpenShopItem(ShopNewsCard card)
    {
        SeenShopNews([card]);
        try
        {
            Process.Start(new ProcessStartInfo(card.News.Item.Url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusText = $"ページを開けませんでした: {e.Message}";
        }
    }

    /// <summary>「見た」にする（ホームのカードの数から外れる）。</summary>
    internal void SeenShopNews(IReadOnlyList<ShopNewsCard> cards)
    {
        if (cards.All(c => c.News.IsSeen))
            return;
        var ids = cards.Select(c => (c.News.Item.Shop, c.News.Item.Id)).ToHashSet();
        PutShopNews([.. ShopNews.Select(c => ids.Contains((c.News.Item.Shop, c.News.Item.Id)) ? c with { News = c.News with { IsSeen = true } } : c)]);
        _ = KeepSeenAsync([.. cards.Select(c => c.News)]);
    }

    private async Task KeepSeenAsync(IReadOnlyList<ShopNewsItem> items)
    {
        if (_shopWatcher is not { } watcher)
            return;
        try
        {
            await Task.Run(() => watcher.MarkSeen(items));
            RefreshShopNews(); // 書く前に読み始めていた分があると、「新しい」に戻るため
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"作者の新作の「見た」を書けなかった: {ex.Message}");
        }
    }

    /// <summary>作者の「店を探す」の窓を出し、選んだサークルを返す（選ばなければ空）。</summary>
    internal IReadOnlyList<ShopCircle> FindShops(string author, IReadOnlyList<string> names, Func<ShopCircle, string?> taken, Action<string> open)
    {
        if (ShopWatcher is not { } watcher)
            return [];
        var finder = new ShopFindViewModel(author, names, ShopNewsAdult, watcher.SearchAsync, taken, open, adult => ShopNewsAdult = adult);
        return _dialogs.FindShops(finder) ? finder.Picked : [];
    }
}
