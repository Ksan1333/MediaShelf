using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>投稿の絵 1 枚と、入れる種類（null なら入れない）。</summary>
/// <param name="large">もっと大きい元の絵の URL（お品書きにするときに受け取る）。</param>
public sealed partial class TweetShot(int number, BitmapSource image, bool offersCut, Action<TweetShot> picked, string? large = null) : ObservableObject
{
    public int Number { get; } = number;
    internal string? Large { get; } = large;
    public BitmapSource Image { get; } = image;
    public Visibility CutVisibility { get; } = offersCut ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>自分で選んだ（見当で付け直さない）。</summary>
    internal bool Picked { get; private set; }

    ComikePictureKind? kind;

    public ComikePictureKind? Kind
    {
        get => kind;
        internal set
        {
            if (kind == value)
                return;
            kind = value;
            OnPropertyChanged(string.Empty);
        }
    }

    public bool IsMenu { get => kind == ComikePictureKind.Menu; set => Pick(value, ComikePictureKind.Menu); }
    public bool IsNew { get => kind == ComikePictureKind.New; set => Pick(value, ComikePictureKind.New); }
    public bool IsSample { get => kind == ComikePictureKind.Sample; set => Pick(value, ComikePictureKind.Sample); }
    public bool IsCut { get => kind == ComikePictureKind.Cut; set => Pick(value, ComikePictureKind.Cut); }
    public bool IsNone { get => kind is null; set => Pick(value, null); }

    void Pick(bool on, ComikePictureKind? value)
    {
        if (!on || kind == value)
            return;
        Picked = true;
        Kind = value;
        picked(this);
    }
}

/// <summary>
/// 「X・pixiv から入れる」（2026-12-26 ユーザー希望「ツイートを入力したらカット、品書き、サンプルを登録できる機能もほしい」、
/// 2026-12-27「ツイートだけでなくピクシブからも登録できるようにしたい」）。
/// 貼った投稿・作品を、アプリの中の X と pixiv（利用者のログイン）で 1 件ずつ開き、出ている絵を種類ごとに分けて入れる。X は自動の読み取りを断っているので、
/// 利用者が貼った・押して開いたものだけを読み、画面の外で取りに行くことはしない。
/// </summary>
public partial class ComikePage
{
    static readonly TimeSpan Often = TimeSpan.FromMilliseconds(700), Seldom = TimeSpan.FromSeconds(2);

    /// <summary>これだけ見て何も出なければ、読めないものとして扱う（8 秒ほど）。</summary>
    const int GiveUp = 12;

    /// <summary>何枚もある作品の、はじめに出す枚数（残りはボタンで出す）。</summary>
    const int FirstPages = 10;

    readonly DispatcherTimer tweetTimer = new(DispatcherPriority.Background) { Interval = Often };
    readonly ObservableCollection<TweetShot> tweetShots = [];

    /// <summary>入れている途中の投稿（null なら、ふだんの「サイト」）。</summary>
    List<PostLink>? tweets;
    int tweetAt, tweetLooks, tweetCalm, tweetMost = FirstPages, tweetTotal, tweetComing;
    bool tweetSaving, tweetLooking, tweetChosen, tweetSeen, tweetBrowsing, tweetFound, tweetUnreadable;
    string tweetWhy = "", tweetSaid = "";
    string? tweetUser, tweetAwaiting, tweetLeaving, tweetText;

    /// <summary>投稿の文から見つけた値段（選んだものだけを買うものに入れる）。</summary>
    internal IReadOnlyList<ComikeMenuPick> TweetPickList { get; private set; } = [];

    IReadOnlyList<string> TweetLines => [.. TweetPickList.Select(p => p.Line).OfType<string>()];

    /// <summary>絵を入れるサークルと、始めたときに選んでいたサークル（投稿した人から分からないときに使う）。</summary>
    ComikeEntry? tweetEntry, tweetFallback;

    /// <summary>途中でやめたときの、残りの投稿（「…」の「X・pixiv の URL から入れる…」で、続きから開く）。</summary>
    IReadOnlyList<PostLink> tweetRest = [];

    /// <summary>サークルの欄の「登録」から入れる投稿の、入れる先（だれの投稿でも、そのサークルに入れる）。</summary>
    readonly Dictionary<string, ComikeEntry> tweetInto = [];

    /// <summary>自分で選んだ、投稿した人（サイトと名前）のサークル（同じ人の次の投稿にも使う）。</summary>
    readonly Dictionary<string, ComikeEntry> tweetOwners = new(StringComparer.OrdinalIgnoreCase);

    static string OwnerKey(PostLink post, string user) => post.Site + ":" + user;

    PostLink? Tweet => tweets is { } list && tweetAt < list.Count ? list[tweetAt] : null;

    /// <summary>前に「X・pixiv の URL から入れる…」を押したときのクリップボード（コピーし直していなければ、同じ投稿をまた開かない）。</summary>
    string? tweetCopied;

    /// <summary>「…」の、何人分もまとめて入れる入口（サークルは、投稿した人から決める）。サークルがまだなければ出さない。</summary>
    void AddPostsItem(ContextMenu menu)
    {
        if (favorites.Count == 0 && circles.Count == 0)
            return;
        menu.Items.Add(Item("X・pixiv の URL から入れる…" + (tweetRest.Count > 0 ? $"（残り {tweetRest.Count:N0} 件）" : ""), () =>
        {
            var text = ClipboardText();
            StartTweets(text == tweetCopied ? null : text);
            tweetCopied = text;
        }));
    }

    void OnRegisterPosts(object sender, RoutedEventArgs e) => RegisterPosts();

    /// <summary>サークルの欄の「登録」：貼った投稿・作品を開き、このサークルに入れる。</summary>
    internal void RegisterPosts()
    {
        if (selected is not { } entry || !HasPost(PostBox.Text))
            return;
        var text = PostBox.Text;
        PostBox.Clear();
        swapped = true; // ダブルクリックの 2 回目を、入れ替わった右の欄に効かせない
        StartTweets(text, into: entry);
    }

    void OnPostBoxChanged(object sender, TextChangedEventArgs e) => PostButton.IsEnabled = PostBox.Text.Trim().Length > 0;

    void OnPostBoxKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        RegisterPosts();
    }

    /// <summary>何行あっても、投稿と作品の URL だけを 1 行に並べる（1 行の欄なので、そのままだと最初の行しか入らない）。</summary>
    void OnPostPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || PostLink.Find(text) is not { Count: > 0 } found)
            return;
        e.CancelCommand();
        PostBox.Text = string.Join(' ', PostLink.Find(PostBox.Text).Concat(found).DistinctBy(p => p.Key).Select(p => p.Url));
        PostBox.CaretIndex = PostBox.Text.Length;
    }

    /// <summary>投稿か作品の URL があるか。何か書いてあるのになければ、形を知らせる。</summary>
    bool HasPost(string text)
    {
        if (text.Trim().Length == 0)
            return false;
        if (PostLink.Find(text).Count > 0)
            return true;
        status("X の投稿か pixiv の作品の URL が見つかりません（https://x.com/…/status/… か https://www.pixiv.net/artworks/… の形です）。");
        return false;
    }

    /// <summary>貼った文字の中の投稿と作品を、1 件ずつ開く。なければ X か pixiv を開き、利用者が押したものを読む。</summary>
    /// <param name="page">投稿がないときに開くページ（言わなければ、今開いている X か pixiv、選んだサークルの X か pixiv）。</param>
    /// <param name="into">入れるサークル（言わなければ、投稿した人から決める）。</param>
    internal void StartTweets(string? text, string? page = null, ComikeEntry? into = null)
    {
        var found = PostLink.Find(text);
        foreach (var post in found)
            if (into is null)
                tweetInto.Remove(post.Key);
            else
                tweetInto[post.Key] = into;
        if (tweets is not null)
        {
            var added = found.Where(t => tweets.All(o => o.Key != t.Key)).ToList();
            var next = tweets.Count;
            // 今の投稿を読んでいる途中・まだ次がある間は、後ろに足すだけ（前は、読んでいる投稿が飛ばされた）
            var idle = Tweet is null || TweetDone || tweetShots.Count == 0 && tweetLooks >= GiveUp;
            tweets.AddRange(added);
            if (added.Count > 0 && idle && tweetAt >= next - 1)
                OpenTweet(next);
            else if (added.Count == 0 && idle && found.Count > 0)
                OpenTweet(tweets.FindIndex(t => t.Key == found[0].Key));
            else if (found.Count > 0)
                status(added.Count > 0 ? $"{added.Count:N0} 件を後ろに足しました。" : "もう入っている投稿です。");
            ShowTweet();
            return;
        }
        SaveMemo();
        ShowLarge(null);
        if (tweetRest.Count > 0 && page is null && into is null)
        {
            if (found.Count > 0)
                status($"前の残りの {tweetRest.Count:N0} 件も、後ろに入れました。");
            (found, tweetRest) = ([.. found, .. tweetRest.Where(t => found.All(f => f.Key != t.Key))], []);
        }
        tweets = [.. found];
        (tweetBrowsing, tweetFallback, tweetSaid) = (found.Count == 0, selected, "");
        TweetShots.ItemsSource = tweetShots;
        over = View.Site;
        ShowCards();
        TweetBar.Visibility = Visibility.Visible;
        SiteBar.Visibility = Visibility.Collapsed;
        ResetTweet();
        ShowEmpty();
        if (found.Count > 0)
            OpenTweet(0);
        else if (page is null && Uri.TryCreate(browser.Url, UriKind.Absolute, out var now) && now.Host is ("x.com" or "twitter.com" or "www.pixiv.net"))
        {
            _ = browser.MarkFirstAsync();
            FollowTweet(); // もう投稿を開いていれば、それを読む
        }
        else
            browser.Open(page ?? (selected?.Circle.XUrl is { Length: > 0 } x ? x : selected is { } circle && Comike.PixivWorksUrl(circle.Circle) is { Length: > 0 } works ? works : "https://x.com/home"));
    }

    void EndTweets()
    {
        if (tweets is null)
            return;
        if (tweets.Skip(tweetBrowsing || TweetDone ? tweetAt + 1 : tweetAt).ToList() is { Count: > 0 } rest)
        {
            tweetRest = [.. rest, .. tweetRest.Where(t => rest.All(r => r.Key != t.Key))];
            status($"残りの {tweetRest.Count:N0} 件は、右上の「…」の「X・pixiv の URL から入れる…」で続きから開きます。");
        }
        tweets = null;
        tweetTimer.Stop();
        tweetShots.Clear();
        (tweetEntry, tweetFallback, tweetAwaiting, tweetLeaving, tweetSaid) = (null, null, null, null, "");
        ReadPrices(null);
        TweetBar.Visibility = Visibility.Collapsed;
        SiteBar.Visibility = Visibility.Visible;
    }

    void OnTweetsClose(object sender, RoutedEventArgs e) => CloseOver();

    void OpenTweet(int index)
    {
        tweetAt = index;
        ResetTweet();
        if (Tweet is not { } tweet)
            return;
        (tweetLeaving, tweetAwaiting) = (PostLink.KeyOf(browser.Url), tweet.Key);
        browser.Open(tweet.Url);
        WatchTweet();
    }

    /// <summary>最後の投稿を入れ終えて、そのまま出している（保存しただけでは画面を動かさない。2026-12-28 ユーザー希望「保存したときに一画面戻るのやめてほしい」）。</summary>
    bool TweetDone => tweetSaid.Length > 0;

    /// <summary>今の投稿は、前に入れたものか（テスト用）。</summary>
    internal bool TweetWasSaved => tweetSeen;

    void ResetTweet()
    {
        tweetShots.Clear();
        tweetTimer.Interval = Often;
        (tweetLooks, tweetCalm, tweetChosen, tweetSeen, tweetFound, tweetUnreadable, tweetEntry, tweetUser, tweetWhy) = (0, 0, false, false, false, false, null, null, "");
        (tweetMost, tweetTotal, tweetComing, tweetSaid) = (FirstPages, 0, 0, "");
        if (Tweet is { } tweet && tweetInto.TryGetValue(tweet.Key, out var into))
            (tweetEntry, tweetChosen, tweetWhy) = (into, true, "「登録」を押したサークルです");
        TweetFinder.Visibility = Visibility.Collapsed;
        ReadPrices(null);
        ShowTweet();
        CheckSeen();
    }

    /// <summary>前に入れた投稿なら知らせる（同じ絵を 2 度入れないように、「入れない」から始める）。</summary>
    async void CheckSeen()
    {
        if (Tweet is not { } tweet)
            return;
        var from = files;
        if (!await Run(() => from.HasSource(tweet.Key)) || Tweet?.Key != tweet.Key)
            return;
        tweetSeen = true;
        foreach (var shot in tweetShots.Where(s => !s.Picked))
            shot.Kind = null;
        ShowTweet();
    }

    /// <summary>左の画面で利用者が別の投稿・作品を開いたら、そちらを読む。</summary>
    void FollowTweet()
    {
        if (tweets is null)
            return;
        var now = PostLink.Find(browser.Url).FirstOrDefault();
        if (now?.Key == tweetAwaiting)
            tweetAwaiting = null;
        if (now is not null && now.Key == tweetLeaving) // 移る前の投稿がまだ出ている
            return;
        if (tweetAwaiting is null)
            tweetLeaving = null;
        if (now is null || now.Key == Tweet?.Key)
            return;
        (tweetAwaiting, tweetLeaving) = (null, null);
        var at = tweets.FindIndex(t => t.Key == now.Key);
        if (at < 0)
            tweets.Insert(at = Tweet is null ? tweets.Count : tweetAt + 1, now);
        tweetAt = at;
        ResetTweet();
        WatchTweet();
    }

    /// <summary>見えている間だけ、投稿の絵が出るのを待つ。</summary>
    void WatchTweet() => tweetTimer.IsEnabled = IsVisible && Tweet is not null && Mode == View.Site;

    async Task LookAtTweetAsync()
    {
        if (tweetLooking || Tweet is not { } tweet || Mode != View.Site)
            return;
        tweetLooking = true;
        try
        {
            var found = await browser.ReadPostAsync(tweet, tweetShots.Select(s => s.Number).ToHashSet(), tweetMost);
            if (Tweet?.Key == tweet.Key)
                TakeTweet(found);
        }
        finally { tweetLooking = false; }
    }

    /// <summary>投稿の文の値段を並べる。「さらに表示」で文が伸びても、直した名前や印は残す。</summary>
    void ReadPrices(string? text)
    {
        if (text == tweetText)
            return;
        tweetText = text;
        var old = TweetPickList.ToList();
        TweetPickList = [.. ComikeMenuText.ReadPost(text).Select(i =>
        {
            if (old.Find(p => p.Read == (i.Name, i.Price)) is { } same)
            {
                old.Remove(same);
                return same;
            }
            var pick = new ComikeMenuPick(i.Name, i.Price);
            pick.PropertyChanged += (_, _) => ShowTweet();
            return pick;
        })];
        TweetPicks.ItemsSource = TweetPickList;
        TweetPrices.Visibility = TweetPickList.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>読めた投稿（まだ出ていなければ null）を、右の欄に出す。</summary>
    internal void TakeTweet(ComikeTweet? found)
    {
        tweetLooks++;
        if (found is not null)
        {
            tweetFound = true;
            if (found.Text.Length > 0 || tweetText is null) // 描き直している間の空の文で、選んだものを消さない
                ReadPrices(found.Text);
            if (found.User is { } user && user != tweetUser)
            {
                tweetUser = user;
                if (!tweetChosen)
                    FindCircle(user, found.Name);
            }
            var before = tweetShots.Count;
            foreach (var photo in found.Photos.Where(p => p.Image is not null && tweetShots.All(s => s.Number != p.Number)))
                tweetShots.Insert(tweetShots.Count(s => s.Number < photo.Number), new TweetShot(photo.Number, photo.Image!, comike.IsComike, PickedKind, photo.Large));
            tweetUnreadable = found.Photos.Any(p => p is { Failed: true, Image: null });
            (tweetTotal, tweetComing) = (found.Total, found.Total > 0 ? found.Photos.Count(p => p is { Failed: false, Image: null }) : 0);
            if (tweetShots.Count != before && !tweetSeen)
                foreach (var (shot, kind) in tweetShots.Zip(PostLink.GuessKinds(found.Text, tweetShots.Count, Tweet?.IsPixiv == true ? ComikePictureKind.Sample : ComikePictureKind.Menu)).Where(p => !p.First.Picked))
                    shot.Kind = shot.Number > FirstPages ? null : kind; // 「残りも出す」で足した絵は、選んだものだけを入れる
            tweetCalm = (tweetShots.Count > 0 || tweetUnreadable) && tweetShots.Count == before && found.Photos.All(p => p.Failed) ? tweetCalm + 1 : 0;
            if (tweetCalm >= 5)
                tweetTimer.Interval = Seldom; // そろったか、受け取れない。あとは「さらに表示」で文が伸びるのを、ゆっくり見る
        }
        ShowTweet();
    }

    /// <summary>カットは 1 枚だけなので、別の絵をカットにしたら、前のものは外す。</summary>
    void PickedKind(TweetShot shot)
    {
        if (shot.Kind == ComikePictureKind.Cut)
            foreach (var other in tweetShots.Where(s => s != shot && s.Kind == ComikePictureKind.Cut))
                other.Kind = null;
        ShowTweet();
    }

    /// <summary>「残りも出す」：何枚もある作品の、続きの絵も出す。</summary>
    void OnTweetMore(object sender, RoutedEventArgs e)
    {
        (tweetMost, tweetCalm, tweetTimer.Interval) = (int.MaxValue, 0, Often);
        ShowTweet();
        WatchTweet();
    }

    /// <summary>投稿した人の X か pixiv から、入れるサークルを決める。</summary>
    /// <param name="name">画面に出す名前（pixiv）。</param>
    void FindCircle(string user, string? name = null)
    {
        if (Tweet is not { } tweet)
            return;
        bool Same(string? id) => user.Equals(id, StringComparison.OrdinalIgnoreCase);
        bool Mine(ComikeCircle c) => Same(tweet.IsPixiv ? c.Pixiv : c.X);
        var who = tweet.IsPixiv ? $"「{name ?? user}」" : "@" + user;
        var same = favorites.Concat(known).Where(e => Mine(e.Circle) || e.Creator?.Accounts.Any(a => a.Source == tweet.Site && (Same(a.AccountId) || Same(a.Url.TrimEnd('/').Split('/')[^1]))) == true)
            .Concat(circles.Where(Mine).Select(EntryOf)).Distinct().ToList();
        if (tweetOwners.TryGetValue(OwnerKey(tweet, user), out var owner))
        {
            (tweetEntry, tweetWhy) = (owner, $"前に {who} の投稿で選んだサークルです");
            return;
        }
        // 何件も貼ったときは、だれの投稿か分からないものを、選んでいたサークルに入れない
        var alone = tweetBrowsing || tweets is not { Count: > 1 };
        tweetEntry = tweetFallback is { } chosen && (same.Count == 0 ? alone : same.Contains(chosen)) ? chosen : same.FirstOrDefault();
        tweetWhy = same.Count > 1 ? $"投稿した {who} のサークルです（ほかに {same.Count - 1} つあります。違えば「変える」）"
            : same.Count == 1 ? $"投稿した {who} のサークルです"
            : tweetEntry is not null ? $"{who} のサークルは見つからないので、選んでいたサークルにしています" : $"{who} のサークルは見つかりません。「変える」で選んでください";
        if (tweetEntry is null && name is { Length: > 0 })
            _ = GuessCircleAsync(tweet, name, who);
    }

    /// <summary>pixiv の番号が一覧に載っていない人は、名前（「架空の作者＠告知」の「＠」より前）が 1 つのサークルにぴったり合えば、それにする。別の pixiv が載っているサークルは違う人。</summary>
    async Task GuessCircleAsync(PostLink tweet, string name, string who)
    {
        var all = circles;
        name = name.Split('@', '＠', '/', '／', '|', '｜', '(', '（', '【')[0].Trim();
        if (name.Length < 3)
            return;
        var found = await Run(() => ComikeLookup.Find(name, all));
        if (found is not [{ Sure: true, Circles: [{ Pixiv: null } circle] }] || Tweet?.Key != tweet.Key || tweetEntry is not null || !ReferenceEquals(all, circles))
            return;
        (tweetEntry, tweetWhy) = (EntryOf(circle), $"投稿した {who} と名前が同じサークルです（違えば「変える」）");
        ShowTweet();
    }

    void ShowTweet()
    {
        if (tweets is null)
            return;
        var last = tweetAt >= tweets.Count - 1;
        TweetCount.Text = tweets.Count > 0 ? $"{tweets.Count:N0} 件中 {Math.Min(tweetAt + 1, tweets.Count):N0} 件目" : "";
        TweetReload.IsEnabled = Tweet is not null;
        TweetCircle.Text = tweetEntry is { } entry ? $"{entry.PlaceText}　{entry.Name}" : Tweet is null ? "投稿を選んでください" : "サークルを選んでください";
        TweetWhy.Text = tweetWhy;
        TweetWhy.Visibility = tweetWhy.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TweetChange.IsEnabled = Tweet is not null;
        var waiting = Tweet is not null && tweetShots.Count == 0;
        var pixiv = Tweet?.IsPixiv == true;
        TweetMore.Visibility = tweetTotal > tweetMost ? Visibility.Visible : Visibility.Collapsed;
        TweetMore.Content = $"残り {tweetTotal - tweetMost:N0} 枚も出す";
        TweetLoading.Visibility = waiting && tweetLooks < GiveUp || tweetComing > 0 ? Visibility.Visible : Visibility.Collapsed;
        TweetNote.Text = Tweet is null ? "上の欄に投稿か作品の URL を貼るか、左の画面で X の投稿か pixiv の作品を開いてください。"
            : TweetDone ? $"{tweetSaid}続けて入れるときは、上の欄に URL を貼るか、左の画面で次の投稿を開いてください。"
            : tweetComing > 0 ? $"絵を読んでいます…（{Math.Min(tweetTotal, tweetMost) - tweetComing:N0} / {Math.Min(tweetTotal, tweetMost):N0} 枚）"
            : tweetShots.Count > 0 ? tweetSeen ? "この投稿の絵は、前に入れてあります。入れ直す絵だけ、種類を選んでください。"
                : tweetUnreadable ? "絵ごとに種類を選んでください。受け取れない絵は、左の画面で右クリックして入れてください。" : "絵ごとに種類を選んでください。"
            : tweetUnreadable ? "絵を受け取れませんでした。左の画面で絵を右クリックして「この画像をお品書きにする」などを選んでください。"
            : tweetLooks < GiveUp ? "投稿を読んでいます…"
            : tweetFound && pixiv ? "この作品の絵を受け取れません。左の画面で pixiv にログインして、「開き直す」を押してください。"
            : tweetFound ? "この投稿の絵がまだ見えません。左の画面に「表示」が出ていたら押してください。絵のない投稿なら、" + (TweetPickList.Count > 0 ? "値段だけ入れられます。" : "飛ばしてください。")
            : $"投稿がまだ見えません。左の画面で {(pixiv ? "pixiv" : "X")} にログインするか、「開き直す」を押してください。";
        var (count, buys) = (tweetShots.Count(s => s.Kind is not null), TweetLines.Count);
        var what = string.Join("・", new[] { count > 0 ? $"{count} 枚" : "", buys > 0 ? $"買うもの {buys} つ" : "" }.Where(t => t.Length > 0));
        TweetSave.Content = what.Length == 0 ? "入れる" : last ? $"{what}を入れる" : $"{what}を入れて次へ";
        TweetSave.IsEnabled = what.Length > 0 && tweetEntry is not null && !tweetSaving;
        TweetSkip.Content = Tweet is null || TweetDone ? LeaveText : last ? "入れずに終える" : "飛ばす";
        TweetSkip.ToolTip = Tweet is null || TweetDone ? "サイトを閉じる（Esc）" : "この投稿からは入れない";
    }

    async void OnTweetSave(object sender, RoutedEventArgs e) => await SaveTweetAsync();

    internal async Task SaveTweetAsync()
    {
        var shots = tweetShots.Where(s => s.Kind is not null).Select(s => (Kind: s.Kind!.Value, s.Image, s.Large)).ToList();
        var lines = TweetLines;
        if (tweetSaving || shots.Count == 0 && lines.Count == 0 || tweetEntry is not { } entry || Tweet is not { } tweet)
            return;
        tweetSaving = true; // 続けて 2 回押しても、1 回だけ入れる
        ShowTweet();
        try
        {
            var from = files;
            var chosen = new List<(ComikePictureKind, BitmapSource)>();
            foreach (var (kind, image, large) in shots) // お品書きは小さい字を読むので、元の大きさで（受け取れなければ、出ている絵）
                chosen.Add((kind, kind == ComikePictureKind.Menu && large is not null ? await browser.ReadLargeAsync(large) ?? image : image));
            if (ReferenceEquals(from, files))
                await SaveTweetAsync(entry, tweet, chosen, lines);
        }
        finally
        {
            tweetSaving = false;
            ShowTweet();
        }
    }

    async Task SaveTweetAsync(ComikeEntry entry, PostLink tweet, IReadOnlyList<(ComikePictureKind Kind, BitmapSource Image)> chosen, IReadOnlyList<string> lines)
    {
        var (from, before) = (files, entry.Priority);
        if (chosen.Count > 0 && !await AddPicturesAsync(entry, chosen, (tweet with { User = tweetUser ?? tweet.User }).Url, quiet: true))
            return;
        if (!ReferenceEquals(from, files))
            return; // 入れている間に、別の回へ切り替えた
        if (lines.Count > 0)
        {
            MarkWanted(entry); // 買うものは、お気に入りに付ける
            SaveMemo(); // 書いている途中の文のあとに足す
            lines = NewBuys(entry, lines);
            if (lines.Count > 0)
                AddBuys(entry, lines);
        }
        if (chosen.Count == 0 && lines.Count == 0)
            status($"「{entry.Name}」の買うものに、もう入っています。");
        else
            SayAdded(entry, chosen.Select(c => c.Kind), lines.Count, entry.Priority != before);
        tweetRest = [.. tweetRest.Where(t => t.Key != tweet.Key)];
        if (Tweet?.Key == tweet.Key)
            NextTweet(entry);
    }

    void OnTweetSkip(object sender, RoutedEventArgs e)
    {
        if (Tweet is null || TweetDone)
            CloseOver();
        else
            NextTweet(null);
    }

    /// <summary>次の投稿へ。最後の投稿を入れたら、その投稿を出したままにする（戻るのは、「一覧へ戻る」を押したとき）。</summary>
    void NextTweet(ComikeEntry? saved)
    {
        if (tweets is null)
            return;
        if (tweetAt + 1 < tweets.Count)
            OpenTweet(tweetAt + 1);
        else if (saved is not null)
        {
            (tweetSaid, tweetSeen) = ($"「{saved.Name}」に入れました。", true);
            foreach (var shot in tweetShots) // もう一度押しても、同じ絵を 2 度入れない
                shot.Kind = null;
            foreach (var pick in TweetPickList)
                pick.IsChecked = false;
            Select(saved); // 閉じたら、入れたサークルの欄が出る
            ShowTweet();
        }
        else
        {
            tweetAt = tweets.Count; // 最後まで見た（残りはない）
            CloseOver();
        }
    }

    void OnTweetReload(object sender, RoutedEventArgs e) => OpenTweet(tweetAt);

    async void OnTweetBack(object sender, RoutedEventArgs e) => await BackInSiteAsync();

    /// <summary>貼った文字は、何行あっても全部読む（1 行の欄なので、そのままだと最初の行しか入らない）。</summary>
    void OnTweetPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || PostLink.Find(text).Count == 0)
            return;
        e.CancelCommand();
        TweetBox.Clear();
        StartTweets(text);
    }

    void OnTweetBoxKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || TweetBox.Text.Trim().Length == 0)
            return;
        e.Handled = true;
        if (!HasPost(TweetBox.Text))
            return;
        var text = TweetBox.Text;
        TweetBox.Clear();
        StartTweets(text);
    }

    // ───────────── サークルを変える ─────────────

    void OnTweetChange(object sender, RoutedEventArgs e)
    {
        TweetFinder.Visibility = TweetFinder.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        TweetSearch.Clear();
        ShowFound();
        if (TweetFinder.Visibility == Visibility.Visible)
            TweetSearch.Focus();
    }

    void OnTweetSearch(object sender, TextChangedEventArgs e) => ShowFound();

    /// <summary>お気に入りを先に、30 サークルまで。</summary>
    void ShowFound()
    {
        var words = ComikeEntry.WordsOf(TweetSearch.Text);
        TweetFound.ItemsSource = favorites.Concat(known).Concat(words.Count == 0 ? [] : circles.Select(EntryOf)).Where(e => e.Matches(words)).Distinct().Take(30).ToList();
    }

    void OnTweetFound(object sender, SelectionChangedEventArgs e)
    {
        if (TweetFound.SelectedItem is ComikeEntry entry)
            ChooseTweetCircle(entry);
    }

    internal void ChooseTweetCircle(ComikeEntry entry)
    {
        (tweetEntry, tweetChosen, tweetWhy) = (entry, true, "自分で選んだサークルです");
        if (tweetUser is { } user && Tweet is { } tweet)
            tweetOwners[OwnerKey(tweet, user)] = entry;
        TweetFinder.Visibility = Visibility.Collapsed;
        ShowTweet();
    }

    /// <summary>見本：X を開かずに、右の欄だけを出す。</summary>
    /// <param name="saved">1 件を入れ終えたところ。</param>
    void ShowTweetSample(bool pixiv, bool saved)
    {
        var pictures = favorites.Select(e => ShotsOf(files, e, 0, 400).Where(s => s.Kind != ComikePictureKind.Cut).ToList()).FirstOrDefault(s => s.Count > 2) ?? [];
        (tweets, tweetFallback) = ([.. PostLink.Find("https://x.com/fic_sample/status/1000000001 https://x.com/i/status/1000000002 https://x.com/i/status/1000000003")], pictures.FirstOrDefault()?.Entry);
        TweetShots.ItemsSource = tweetShots;
        over = View.Site;
        TweetBar.Visibility = Visibility.Visible;
        SiteBar.Visibility = Visibility.Collapsed;
        ResetTweet();
        ShowEmpty();
        if (pixiv)
            (tweets, tweetAt) = ([.. PostLink.Find("https://www.pixiv.net/artworks/1000000001")], 0);
        if (saved)
            tweets = [.. tweets.Take(1)];
        TakeTweet(new(pixiv ? tweetFallback?.Circle.Pixiv ?? "1" : tweetFallback?.Circle.X ?? "fic_sample", "お品書きと新刊のサンプルです\n新刊セット 1,500円\n既刊 500円", [.. pictures.Take(3).Select((s, i) => new ComikeTweetPhoto(i + 1, s.Image as BitmapSource, false))], pixiv ? "架空の作者" : null, pixiv ? 24 : 0));
        if (saved)
            NextTweet(tweetEntry);
    }
}
