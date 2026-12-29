using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>投稿の絵 1 枚と、保存する種類（null なら保存しない）。</summary>
/// <param name="large">もっと大きい元の絵の URL（お品書きにするときに受け取る）。</param>
public sealed partial class TweetShot(int number, BitmapSource image, bool offersCut, Action<TweetShot> picked, string? large = null) : ObservableObject
{
    public int Number { get; } = number;
    internal string? Large { get; } = large;
    public BitmapSource Image { get; } = image;

    /// <summary>保存したファイル（まだなら null）と、保存したサークル。</summary>
    internal string? Path { get; set; }
    internal ComikeEntry? SavedTo { get; private set; }
    internal bool IsSaved => SavedTo is not null;

    /// <summary>保存したあとは、お品書き・新刊・サンプルの間だけを移せる（カットは形が違う）。</summary>
    public Visibility KindVisibility => Shown(!IsSaved || kind != ComikePictureKind.Cut);
    public Visibility CutVisibility => Shown(offersCut && (!IsSaved || kind == ComikePictureKind.Cut));
    public Visibility NoneVisibility => Shown(!IsSaved);
    public Visibility SavedVisibility => Shown(IsSaved);

    static Visibility Shown(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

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

    internal void MarkSaved(ComikeEntry entry, string path)
    {
        (SavedTo, Path) = (entry, path);
        OnPropertyChanged(string.Empty);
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
/// 開いた投稿・作品の絵を、右の欄で種類ごとに分けて保存する。X は自動の読み取りを断っているので、利用者が貼った・押して開いたものだけを読み、画面の外で取りに行くことはしない。
/// 動きは 1 つだけ（2026-12-28 ユーザー「保存どうやるの」「全体的に使いづらい」）：X の投稿か pixiv の作品を開いている間は、どこから開いても右が保存の欄になり、離れればサークルの欄に戻る。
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

    /// <summary>保存の欄に出している投稿（null なら、投稿を開いていない）。貼ったものなら何件か、ページで開いたもの（<see cref="tweetBrowsing"/>）なら 1 件。</summary>
    List<PostLink>? tweets;
    int tweetAt, tweetLooks, tweetCalm, tweetStill, tweetHidden, tweetMost = FirstPages, tweetTotal, tweetComing;
    bool tweetSaving, tweetLooking, tweetChosen, tweetSeen, tweetBrowsing, tweetFound, tweetUnreadable, tweetChecked;
    string tweetWhy = "", tweetSaid = "";
    string? tweetUser, tweetAwaiting, tweetLeaving, tweetText;

    /// <summary>投稿の文から見つけた値段（選んだものだけを買うものに入れる）。</summary>
    internal IReadOnlyList<ComikeMenuPick> TweetPickList { get; private set; } = [];

    IReadOnlyList<string> TweetLines => [.. TweetPickList.Select(p => p.Line).OfType<string>()];

    /// <summary>絵を入れるサークルと、始めたときに選んでいたサークル（投稿した人から分からないときに使う）。</summary>
    ComikeEntry? tweetEntry, tweetFallback;

    /// <summary>途中でやめたときの、残りの投稿（「…」の「途中の ○ 件を続ける」で開く）。</summary>
    IReadOnlyList<PostLink> tweetRest = [];

    /// <summary>サークルの欄の「登録」で貼った投稿の、保存する先。だれの投稿でもそのサークルに、絵がそろったら自動で保存する。</summary>
    readonly Dictionary<string, ComikeEntry> tweetInto = [];

    bool TweetAuto => Tweet is { } tweet && tweetInto.ContainsKey(tweet.Key);

    bool HasNextTweet => tweets is not null && tweetAt + 1 < tweets.Count;

    /// <summary>自分で選んだ、投稿した人（サイトと名前）のサークル（同じ人の次の投稿にも使う）。</summary>
    readonly Dictionary<string, ComikeEntry> tweetOwners = new(StringComparer.OrdinalIgnoreCase);

    static string OwnerKey(PostLink post, string user) => post.Site + ":" + user;

    PostLink? Tweet => tweets is { } list && tweetAt < list.Count ? list[tweetAt] : null;

    /// <summary>「…」の、何人分もまとめて保存する入口（サークルは、投稿した人から決める）と、途中でやめた残り。</summary>
    void AddPostsItem(ContextMenu menu)
    {
        if (favorites.Count == 0 && circles.Count == 0)
            return;
        if (PhonePosts() is { Count: > 0 } waiting)
            menu.Items.Add(Item($"スマホで登録した {waiting.Count:N0} 件の絵を保存…", SavePhonePosts));
        menu.Items.Add(Item("コピーした X・pixiv の URL をまとめて保存…", () =>
        {
            if (ClipboardText() is { } text && PostLink.Find(text).Count > 0)
                StartTweets(text);
            else
                status("先に、X の投稿か pixiv の作品の URL をコピーしてください（何件でも）。");
        }));
        if (tweetRest.Count > 0)
            menu.Items.Add(Item($"途中の {tweetRest.Count:N0} 件を続ける", () => StartTweets(null)));
    }

    /// <summary>スマホで登録して、まだ PC で開いていない投稿・作品と、そのサークル（2026-12-29 ユーザー希望「スマホでも登録できるようにしたい」）。</summary>
    List<(PostLink Post, ComikeEntry Into)> PhonePosts() =>
        [.. files.ReadPosts().SelectMany(c => c.Value.Where(p => p.Value).SelectMany(p => PostLink.Find(p.Key)).Select(p => (Post: p, Id: c.Key))).DistinctBy(p => p.Post.Key)
            .Select(p => (p.Post, Circle: byId.GetValueOrDefault(p.Id) ?? entries.GetValueOrDefault(p.Id)?.Circle)).Where(p => p.Circle is not null).Select(p => (p.Post, EntryOf(p.Circle!)))];

    /// <summary>スマホで登録した投稿を、1 件ずつ開いて、登録したサークルに保存する（サークルの欄の「登録」と同じ動き）。</summary>
    internal void SavePhonePosts()
    {
        var waiting = PhonePosts();
        StartTweets([.. waiting.Select(p => p.Post)], post => waiting.Find(p => p.Post.Key == post.Key).Into);
    }

    void OnRegisterPosts(object sender, RoutedEventArgs e) => RegisterPosts();

    /// <summary>
    /// サークルの欄の「登録」：貼った投稿・作品は、開いて、絵がそろったらこのサークルに保存する。
    /// アカウントのページは、このサークルの X・pixiv として覚える（2026-12-29。前は「見つかりません」と断っていた）。
    /// </summary>
    internal void RegisterPosts()
    {
        var text = PostBox.Text;
        if (selected is not { } entry || text.Trim().Length == 0)
            return;
        var (posts, accounts) = (PostLink.Find(text).Count > 0, ComikeAccounts.Find(text));
        if (!posts && accounts is null)
        {
            status("X か pixiv の URL が見つかりません。投稿（https://x.com/…/status/…）・作品（https://www.pixiv.net/artworks/…）か、アカウント（https://x.com/…、https://www.pixiv.net/users/…）のページを貼ってください。");
            return;
        }
        PostBox.Clear();
        if (accounts is not null)
            AccountsSaved = SetAccountsAsync(entry, accounts);
        if (!posts)
            return;
        swapped = true; // ダブルクリックの 2 回目を、入れ替わった右の欄に効かせない
        StartTweets(text, into: entry);
    }

    /// <summary>X・pixiv を入れたあとの読み直し（テストで待つ）。</summary>
    internal Task AccountsSaved { get; private set; } = Task.CompletedTask;

    /// <summary>サークルの X・pixiv を入れる（null なら、自分で入れたものを外して一覧のものに戻す）。</summary>
    internal async Task SetAccountsAsync(ComikeEntry entry, ComikeAccounts? accounts)
    {
        var (current, circle) = (files, entry.Circle);
        try
        {
            var next = await Run(() =>
            {
                current.SetAccounts(circle.Id, accounts);
                if (accounts is null)
                    current.RemovePosts(circle.Id);
                var changed = accounts?.On(circle) ?? current.LoadCircles().FirstOrDefault(c => c.Id == circle.Id) ?? circle with { X = null, Pixiv = null };
                store.UpdateComikeCircles(current.EventId, [changed]); // お気に入りなら、覚えてある中身も
                return changed;
            });
            if (!ReferenceEquals(current, files))
                return; // その間に、別の回へ切り替えた
            entry.Update(next);
            await ReloadAsync(); // 同じアカウントの作者とも結び付ける
            if (Mode == View.Site)
                UpdateSiteBar();
            status(accounts is null ? $"「{entry.Name}」に入れた X・pixiv を外しました。"
                : $"「{entry.Name}」に {string.Join("と ", new[] { accounts.X is { } x ? $"X（@{x}）" : "", accounts.Pixiv is { } pixiv ? $"pixiv（{pixiv}）" : "" }.Where(t => t.Length > 0))}を登録しました。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            status("X・pixiv を登録できませんでした：" + ex.Message);
        }
    }

    void OnPostBoxChanged(object sender, TextChangedEventArgs e) => PostButton.IsEnabled = PostBox.Text.Trim().Length > 0;

    void OnPostBoxKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        RegisterPosts();
    }

    /// <summary>何行あっても、投稿・作品とアカウントの URL だけを 1 行に並べる（1 行の欄なので、そのままだと最初の行しか入らない）。</summary>
    void OnPostPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text || PostLink.Find(text).Count == 0 && ComikeAccounts.Find(text) is null)
            return;
        e.CancelCommand();
        text = PostBox.Text + "\n" + text;
        PostBox.Text = string.Join(' ', PostLink.Find(text).Select(p => p.Url).Concat(ComikeAccounts.Find(text)?.Urls ?? []));
        PostBox.CaretIndex = PostBox.Text.Length;
    }

    /// <summary>貼った文字の中の投稿と作品を、1 件ずつ開く。1 つもなければ、途中でやめた残りの続きを開く。</summary>
    /// <param name="into">保存するサークル（言わなければ、投稿した人から決める）。</param>
    internal void StartTweets(string? text, ComikeEntry? into = null) => StartTweets(PostLink.Find(text), _ => into);

    void StartTweets(IReadOnlyList<PostLink> found, Func<PostLink, ComikeEntry?> into)
    {
        foreach (var post in found)
            if (into(post) is { } entry)
                tweetInto[post.Key] = entry;
            else
                tweetInto.Remove(post.Key);
        if (tweets is not null && !tweetBrowsing)
        {
            if (found.Count == 0)
                return;
            var added = found.Where(t => tweets.All(o => o.Key != t.Key)).ToList();
            var next = tweets.Count;
            // 今の投稿を読んでいる途中・まだ次がある間は、後ろに足すだけ（前は、読んでいる投稿が飛ばされた）
            var idle = Tweet is null || TweetDone || tweetShots.Count == 0 && tweetLooks >= GiveUp;
            tweets.AddRange(added);
            if (added.Count > 0 && idle && tweetAt >= next - 1)
                OpenTweet(next);
            else if (added.Count == 0 && idle)
                OpenTweet(tweets.FindIndex(t => t.Key == found[0].Key));
            else
                status(added.Count > 0 ? $"{added.Count:N0} 件を後ろに足しました。" : "もう入っている投稿です。");
            ShowTweet();
            return;
        }
        EndTweets();
        if (found.Count == 0)
            (found, tweetRest) = (tweetRest, []);
        if (found.Count == 0)
            return;
        SaveMemo();
        ShowLarge(null);
        (tweets, tweetAt, tweetBrowsing, tweetFallback) = ([.. found], 0, false, selected);
        over = View.Site;
        ShowCards();
        ShowEmpty();
        OpenTweet(0);
        UpdateSiteBar();
    }

    /// <summary>保存の欄を閉じる。貼った何件かの途中なら、残りを覚えておく。</summary>
    void EndTweets()
    {
        if (tweets is null)
            return;
        if (!tweetBrowsing && tweets.Count > 1 && tweets.Skip(TweetDone ? tweetAt + 1 : tweetAt).ToList() is { Count: > 0 } rest)
        {
            tweetRest = [.. rest, .. tweetRest.Where(t => rest.All(r => r.Key != t.Key))];
            status($"残りの {tweetRest.Count:N0} 件は、右上の「…」の「途中の {tweetRest.Count:N0} 件を続ける」で開きます。");
        }
        tweets = null;
        tweetTimer.Stop();
        tweetShots.Clear();
        (tweetEntry, tweetFallback, tweetAwaiting, tweetLeaving, tweetSaid) = (null, null, null, null, "");
        ReadPrices(null);
    }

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

    /// <summary>保存して、そのまま出している（保存しただけでは画面を動かさない。2026-12-28 ユーザー希望「保存したときに一画面戻るのやめてほしい」）。</summary>
    bool TweetDone => tweetSaid.Length > 0;

    /// <summary>今の投稿は、前に入れたものか（テスト用）。</summary>
    internal bool TweetWasSaved => tweetSeen;

    void ResetTweet()
    {
        TweetShots.ItemsSource = tweetShots;
        tweetShots.Clear();
        tweetTimer.Interval = Often;
        (tweetLooks, tweetCalm, tweetChosen, tweetSeen, tweetFound, tweetUnreadable, tweetEntry, tweetUser, tweetWhy) = (0, 0, false, false, false, false, null, null, "");
        (tweetMost, tweetTotal, tweetComing, tweetStill, tweetHidden, tweetSaid, tweetChecked) = (FirstPages, 0, 0, 0, 0, "", false);
        if (Tweet is { } tweet && tweetInto.TryGetValue(tweet.Key, out var into))
            (tweetEntry, tweetChosen, tweetWhy) = (into, true, "「登録」を押したサークルです");
        TweetFinder.Visibility = Visibility.Collapsed;
        ReadPrices(null);
        ShowTweet();
        CheckSeen();
    }

    /// <summary>前に保存した投稿なら知らせる（同じ絵を 2 度保存しないように、「保存しない」から始める）。</summary>
    async void CheckSeen()
    {
        if (Tweet is not { } tweet)
            return;
        var from = files;
        var seen = await Run(() => from.HasSource(tweet.Key));
        if (Tweet?.Key != tweet.Key)
            return;
        tweetChecked = true;
        if (!seen || TweetDone)
            return;
        tweetSeen = true;
        foreach (var shot in tweetShots.Where(s => !s.Picked))
            shot.Kind = null;
        ShowTweet();
    }

    /// <summary>左の画面で利用者が投稿・作品を開いたら、それを読む。ページで開いたものは、離れたら保存の欄を閉じる。</summary>
    void FollowTweet()
    {
        if (Mode != View.Site)
            return;
        var now = PostLink.Find(browser.Url).FirstOrDefault();
        if (tweets is null || tweetBrowsing)
        {
            if (browser.IsOpening || now?.Key == Tweet?.Key) // 開いている途中は、まだ前のページの URL
                return;
            EndTweets();
            if (now is not null)
            {
                (tweets, tweetAt, tweetBrowsing, tweetFallback) = ([now], 0, true, selected);
                tweetInto.Remove(now.Key);
                ResetTweet();
                WatchTweet();
            }
            ShowPane();
            return;
        }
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
        ShowPicks([.. ComikeMenuText.ReadPost(text).Select(i =>
        {
            if (old.Find(p => p.Read == (i.Name, i.Price)) is { } same)
            {
                old.Remove(same);
                return same;
            }
            var pick = new ComikeMenuPick(i.Name, i.Price);
            pick.PropertyChanged += (_, _) => ShowTweet();
            return pick;
        })]);
    }

    /// <summary>スマホで登録した投稿なら、PC で開けたので、待ちから外す。</summary>
    static async void PhonePostOpened(ComikeFiles from, string key)
    {
        try
        {
            await Run(() =>
            {
                from.PostOpened(key);
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // 書けなければ、待ちのまま（もう一度開ける）
    }

    void ShowPicks(IReadOnlyList<ComikeMenuPick> picks)
    {
        TweetPicks.ItemsSource = TweetPickList = picks;
        TweetPrices.Visibility = picks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>読めた投稿（まだ出ていなければ null）を、右の欄に出す。</summary>
    internal void TakeTweet(ComikeTweet? found)
    {
        tweetLooks++;
        if (found is not null)
        {
            if (!tweetFound && Tweet is { } opened)
                PhonePostOpened(files, opened.Key);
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
            // 「表示」を押すまで出ない絵などは、読み込み中のまま残る。しばらく増えなければ、出ている分だけで進める
            tweetStill = tweetShots.Count > 0 && tweetShots.Count == before ? tweetStill + 1 : 0;
            tweetHidden = tweetComing == 0 && tweetStill >= GiveUp ? found.Photos.Count(p => p is { Failed: false, Image: null }) : 0;
            if (tweetCalm >= 5)
                tweetTimer.Interval = Seldom; // そろったか、受け取れない。あとは「さらに表示」で文が伸びるのを、ゆっくり見る
        }
        ShowTweet();
        // 「登録」で貼ったものは、絵がそろったら保存する（種類を自分で選び始めたら、押すまで待つ）
        if (TweetAuto && tweetChecked && !tweetSeen && !TweetDone && !tweetSaving && (tweetCalm >= 2 || tweetHidden > 0) && tweetShots.Count > 0 && tweetShots.All(s => !s.Picked))
            AutoSave = SaveTweetAsync(auto: true);
    }

    /// <summary>自動の保存（テストで待つ）。</summary>
    internal Task AutoSave { get; private set; } = Task.CompletedTask;

    /// <summary>種類を選んだ。保存した絵なら、その種類へ移す。カットは 1 枚だけなので、別の絵をカットにしたら、前のものは外す。</summary>
    void PickedKind(TweetShot shot)
    {
        if (shot is { SavedTo: { } entry, Kind: { } to })
            _ = MoveSavedAsync(shot, entry, to);
        else if (shot.Kind == ComikePictureKind.Cut)
            foreach (var other in tweetShots.Where(s => s != shot && !s.IsSaved && s.Kind == ComikePictureKind.Cut))
                other.Kind = null;
        ShowTweet();
    }

    async Task MoveSavedAsync(TweetShot shot, ComikeEntry entry, ComikePictureKind to)
    {
        if (await WriteAsync(entry, into => shot.Path = into.MovePicture(shot.Path!, to, entry.Circle.Id))) // 続けて選んでも、順に移す
            status($"{ComikeFiles.NameOf(to)}へ移しました。");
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
        // 開いていたサークルの X・pixiv が分かっていて、投稿した人と違うときも入れない（2026-12-29 ユーザー指摘「たまにサークル名と違う画像が紐づいてる」）
        var stranger = same.Count == 0 && alone && tweetFallback is { } open && HasAccount(open, tweet) ? open : null;
        tweetEntry = tweetFallback is { } chosen && (same.Count == 0 ? alone && stranger is null : same.Contains(chosen)) ? chosen : same.FirstOrDefault();
        if (tweetEntry is null)
            ShowFinder(true);
        tweetWhy = same.Count > 1 ? $"投稿した {who} のサークルです（ほかに {same.Count - 1} つあります。違えば「変える」）"
            : same.Count == 1 ? $"投稿した {who} のサークルです"
            : tweetEntry is not null ? $"{who} のサークルは見つからないので、開いていたサークルにしています（違えば「変える」）"
            : stranger is not null ? $"{who} は、開いていた「{stranger.Name}」の {(tweet.IsPixiv ? "pixiv" : "X")} とは違う人です。入れるサークルを下から選んでください" : $"{who} のサークルは見つかりません。下から選んでください";
        if (tweetEntry is null && name is { Length: > 0 })
            _ = GuessCircleAsync(tweet, name, who);
    }

    /// <summary>投稿のサイト（X か pixiv）のアカウントが分かっているサークル。</summary>
    static bool HasAccount(ComikeEntry entry, PostLink post) =>
        (post.IsPixiv ? entry.Circle.Pixiv : entry.Circle.X) is { Length: > 0 } || entry.Creator?.Accounts.Any(a => a.Source == post.Site) == true;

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
        ShowFinder(false);
        ShowTweet();
    }

    void ShowTweet()
    {
        if (tweets is null || Tweet is not { } tweet)
            return;
        var (next, pixiv, stuck) = (HasNextTweet, tweet.IsPixiv, tweetShots.Count == 0 && tweetLooks >= GiveUp);
        var left = tweetShots.Where(s => s.Kind is not null && !s.IsSaved).ToList();
        TweetHead.Text = pixiv ? "この作品を保存" : "この投稿を保存";
        TweetCount.Text = tweets.Count > 1 ? $"{tweets.Count:N0} 件中 {tweetAt + 1:N0} 件目" : "";
        TweetCircle.Text = tweetEntry is { } entry ? $"{entry.PlaceText}　{entry.Name}" : "サークルを選んでください";
        TweetChange.Content = tweetEntry is null ? "選ぶ" : "変える";
        TweetWhy.Text = tweetWhy;
        TweetWhy.Visibility = tweetWhy.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TweetMore.Visibility = tweetTotal > tweetMost ? Visibility.Visible : Visibility.Collapsed;
        TweetMore.Content = $"残り {tweetTotal - tweetMost:N0} 枚も出す";
        TweetLoading.Visibility = tweetShots.Count == 0 && !stuck || tweetComing > 0 || tweetSaving ? Visibility.Visible : Visibility.Collapsed;
        TweetReload.Visibility = stuck ? Visibility.Visible : Visibility.Collapsed;
        TweetNote.Text = TweetDone ? tweetSaid + (tweetShots.Any(s => s is { IsSaved: true, Kind: not ComikePictureKind.Cut }) ? "種類が違うときは、選び直すと移ります。" : "")
            : tweetComing > 0 ? $"絵を読んでいます…（{Math.Min(tweetTotal, tweetMost) - tweetComing:N0} / {Math.Min(tweetTotal, tweetMost):N0} 枚）"
            : tweetShots.Count > 0 ? tweetSeen ? "この投稿の絵は、前に保存してあります。もう一度保存する絵だけ、種類を選んでください。"
                : tweetUnreadable ? "受け取れない絵は、左の画面で右クリックして保存してください。"
                : TweetAuto && tweetShots.All(s => !s.Picked) ? "絵がそろったら、自動で保存します。" : "種類が違う絵だけ、選び直してください。"
            : tweetUnreadable ? "絵を受け取れませんでした。左の画面で絵を右クリックして「この画像をお品書きにする」などを選んでください。"
            : !stuck ? pixiv ? "作品を読んでいます…" : "投稿を読んでいます…"
            : tweetFound && pixiv ? "この作品の絵を受け取れません。左の画面で pixiv にログインして、「開き直す」を押してください。"
            : tweetFound ? "この投稿の絵がまだ見えません。左の画面に「表示」が出ていたら押してください。" + (TweetPickList.Count > 0 ? "値段だけを保存することもできます。" : "絵のない投稿なら、保存するものはありません。")
            : $"{(pixiv ? "作品" : "投稿")}がまだ見えません。左の画面で {(pixiv ? "pixiv" : "X")} にログインするか、「開き直す」を押してください。";
        if (tweetHidden > 0)
            TweetNote.Text += $"まだ見えない絵が {tweetHidden} 枚あります。左の画面で「表示」を押すと、ここに出ます。";
        var buys = TweetLines.Count;
        var what = string.Join("・", new[] { left.Count > 0 ? $"{left.Count} 枚" : "", buys > 0 ? $"買うもの {buys} つ" : "" }.Where(t => t.Length > 0));
        TweetSave.Content = tweetSaving ? "保存しています…" : what.Length > 0 ? $"{what}を保存{(next ? "して次へ" : "")}" : TweetDone ? "✓ 保存しました" : "保存";
        TweetSave.IsEnabled = what.Length > 0 && tweetEntry is not null && !tweetSaving;
        TweetSkip.Visibility = tweets.Count > 1 || TweetDone ? Visibility.Visible : Visibility.Collapsed;
        TweetSkip.Content = next ? TweetDone ? "次の投稿へ" : "保存しないで次へ" : TweetDone ? LeaveText : "保存しないで終える";
    }

    async void OnTweetSave(object sender, RoutedEventArgs e) => await SaveTweetAsync();

    /// <param name="auto">「登録」からの自動の保存。</param>
    internal async Task SaveTweetAsync(bool auto = false)
    {
        var shots = tweetShots.Where(s => s.Kind is not null && !s.IsSaved).Select(s => (Shot: s, Kind: s.Kind!.Value)).ToList();
        var lines = TweetLines;
        if (tweetSaving || shots.Count == 0 && lines.Count == 0 || tweetEntry is not { } entry || Tweet is not { } tweet)
            return;
        tweetSaving = true; // 続けて 2 回押しても、1 回だけ保存する
        ShowTweet();
        try
        {
            var from = files;
            var chosen = new List<(ComikePictureKind, BitmapSource)>();
            foreach (var (shot, kind) in shots) // お品書きは小さい字を読むので、元の大きさで（受け取れなければ、出ている絵）
                chosen.Add((kind, kind == ComikePictureKind.Menu && shot.Large is not null ? await browser.ReadLargeAsync(shot.Large) ?? shot.Image : shot.Image));
            if (ReferenceEquals(from, files) && await SaveTweetAsync(entry, tweet, chosen, lines) is { } paths)
            {
                foreach (var ((shot, kind), path) in shots.Zip(paths))
                {
                    shot.Kind = kind; // 保存している間に選び直した分は、保存したものに合わせる
                    shot.MarkSaved(entry, path);
                }
                tweetRest = [.. tweetRest.Where(t => t.Key != tweet.Key)];
                if (Tweet?.Key == tweet.Key)
                    AfterSave(entry, auto);
            }
        }
        finally
        {
            tweetSaving = false;
            ShowTweet();
        }
    }

    /// <summary>保存したら、絵のファイルを返す（できなければ null）。</summary>
    async Task<IReadOnlyList<string>?> SaveTweetAsync(ComikeEntry entry, PostLink tweet, IReadOnlyList<(ComikePictureKind Kind, BitmapSource Image)> chosen, IReadOnlyList<string> lines)
    {
        var (from, before, paths) = (files, entry.Priority, new List<string>());
        if (chosen.Count > 0 && !await AddPicturesAsync(entry, chosen, (tweet with { User = tweetUser ?? tweet.User }).Url, quiet: true, paths))
            return null;
        if (!ReferenceEquals(from, files))
            return null; // 保存している間に、別の回へ切り替えた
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
        return paths;
    }

    /// <summary>保存したあと：次の投稿があれば開く。なければ、その投稿を出したままにする。自動の保存で値段が残っていれば、次があっても選ぶのを待つ。</summary>
    void AfterSave(ComikeEntry saved, bool auto)
    {
        ShowPicks([.. TweetPickList.Where(p => !p.IsChecked)]);
        if (HasNextTweet && !(auto && TweetPickList.Count > 0))
        {
            OpenTweet(tweetAt + 1);
            return;
        }
        (tweetSaid, tweetSeen) = ($"「{saved.Name}」に保存しました。", true);
        if (!tweetBrowsing)
            Select(saved); // 閉じたら、保存したサークルの欄が出る（ページから開いたときは、見ていたサークルのまま）
    }

    void OnTweetSkip(object sender, RoutedEventArgs e)
    {
        if (HasNextTweet)
        {
            OpenTweet(tweetAt + 1);
            return;
        }
        if (tweets is not null && !TweetDone)
            tweetAt = tweets.Count; // 最後まで見た（残りはない）
        CloseOver();
    }

    void OnTweetReload(object sender, RoutedEventArgs e) => OpenTweet(tweetAt);

    // ───────────── サークルを変える ─────────────

    void OnTweetChange(object sender, RoutedEventArgs e)
    {
        ShowFinder(TweetFinder.Visibility != Visibility.Visible);
        if (TweetFinder.Visibility == Visibility.Visible)
            TweetSearch.Focus();
    }

    void ShowFinder(bool on)
    {
        TweetFinder.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        TweetSearch.Clear();
        if (on)
            ShowFound();
    }

    void OnTweetSearch(object sender, TextChangedEventArgs e) => ShowFound();

    /// <summary>開いていたサークル・お気に入りを先に、30 サークルまで。</summary>
    void ShowFound()
    {
        var words = ComikeEntry.WordsOf(TweetSearch.Text);
        TweetFound.ItemsSource = (tweetFallback is { } open ? [open] : Array.Empty<ComikeEntry>()).Concat(favorites).Concat(known).Concat(words.Count == 0 ? [] : circles.Select(EntryOf)).Where(e => e.Matches(words)).Distinct().Take(30).ToList();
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
    /// <param name="saved">1 件を保存したところ。</param>
    void ShowTweetSample(bool pixiv, bool saved)
    {
        var pictures = favorites.Select(e => ShotsOf(files, e, 0, 400).Where(s => s.Kind != ComikePictureKind.Cut).ToList()).FirstOrDefault(s => s.Count > 2) ?? [];
        (tweets, tweetFallback, tweetBrowsing) = ([.. PostLink.Find("https://x.com/fic_sample/status/1000000001 https://x.com/i/status/1000000002 https://x.com/i/status/1000000003")], pictures.FirstOrDefault()?.Entry, false);
        over = View.Site;
        ResetTweet();
        ShowEmpty();
        UpdateSiteBar();
        if (pixiv)
            (tweets, tweetAt) = ([.. PostLink.Find("https://www.pixiv.net/artworks/1000000001")], 0);
        if (saved)
            tweets = [.. tweets.Take(1)];
        TakeTweet(new(pixiv ? tweetFallback?.Circle.Pixiv ?? "1" : tweetFallback?.Circle.X ?? "fic_sample", "お品書きと新刊のサンプルです\n新刊セット 1,500円\n既刊 500円", [.. pictures.Take(3).Select((s, i) => new ComikeTweetPhoto(i + 1, s.Image as BitmapSource, false))], pixiv ? "架空の作者" : null, pixiv ? 24 : 0));
        if (!saved || tweetEntry is not { } entry)
            return;
        foreach (var shot in tweetShots.Where(s => s.Kind is not null))
            shot.MarkSaved(entry, "");
        AfterSave(entry, auto: true);
        ShowTweet();
    }
}
