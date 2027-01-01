using System.IO;
using System.Windows;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 開いている X のプロフィールの名前か、X・pixiv の投稿に場所が書いてあれば、「東ア12a（1日目）で入れる」を出す（2027-01-01 ユーザー希望。docs/design/features/event-route.md の段 2）。
/// 利用者が開いたページに出ているものだけを読む。裏で取りに行くことはしない。
/// </summary>
public sealed partial class ComikePage
{
    /// <summary>ボタンを押したあとの読み直し（テストで待つ）。</summary>
    internal Task WrittenTask { get; private set; } = Task.CompletedTask;

    /// <summary>まだ入れていない場所のボタン。日が書いていなければ、日ごとに出す。1 日に 2 か所以上なら、本人の告知ではない（まとめの投稿など）ので出さない。</summary>
    List<ComikeJump> WrittenIn(IReadOnlyList<ComikeNotice> found) => found.Count > comike.DayCount ? []
        : [.. found.Where(n => n.Day > 0 || !favorites.Exists(f => f.Circle.Place == n.Place)).SelectMany(n => n.Day > 0 ? [n] : Enumerable.Range(1, comike.DayCount).Select(d => n with { Day = d }))
            .Where(n => !favorites.Exists(f => f.Circle.Day == n.Day && f.Circle.Place == n.Place))
            .Select(n => new ComikeJump($"{n.Place}（{ComikeEvent.DayName(n.Day)}）で入れる", $"「{n.Name}」を {Comike.MarkOf(ComikePriority.Want)} で入れる", () => WrittenTask = AddWrittenAsync(n)))];

    /// <summary>プロフィールを開いているとき：ページの上に出す。</summary>
    void ShowWrittenBar()
    {
        var jumps = comike.IsComike && Mode == View.Site && tweets is null && ComikeNotices.ProfileOf(browser.Url, browser.Title) is var (shown, user)
            ? WrittenIn(ComikeNotices.OfPost(shown, new(X: user), "", comike)) : [];
        WrittenJumps.ItemsSource = jumps;
        WrittenBar.Visibility = jumps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>投稿・作品を開いているとき：保存の欄の、サークルの下に出す。</summary>
    void ShowTweetWritten(ComikeTweet found)
    {
        var jumps = comike.IsComike && !TweetAuto && Tweet is { } tweet && found.User is { } user
            ? WrittenIn(ComikeNotices.OfPost(found.Name ?? found.Shown, tweet.IsPixiv ? new(Pixiv: user) : new(X: user), found.Text, comike)) : [];
        if (TweetJumps.ItemsSource is not List<ComikeJump> shown || !shown.Select(j => j.Text).SequenceEqual(jumps.Select(j => j.Text)))
            TweetJumps.ItemsSource = jumps; // 絵を待つ間、何度も読む
    }

    internal async Task AddWrittenAsync(ComikeNotice notice)
    {
        ComikeEntry entry;
        if (circles.FirstOrDefault(c => c.Day == notice.Day && c.Place == notice.Place) is { } known)
        {
            entry = EntryOf(known);
            AddFavorite(entry, ComikePriority.Want);
            MarkChanged(entry);
        }
        else
        {
            var (id, browsing, queue, into) = (comike.Id, tweetBrowsing, tweets?.Skip(tweetAt).ToList(), tweetInto.ToDictionary(t => t.Key, t => t.Value.Circle));
            IReadOnlyList<ComikeCircle> added;
            try { added = new ComikeFiles(root, comike.Id).AddCircles([notice.ToCircle(comike.Id)]); } // files の控えと変えて、ReloadAsync にホールが増えたことを気付かせる
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                status("サークルを足せません：" + ex.Message);
                return;
            }
            SaveMemo();
            store.SaveComikeFavorites(comike.Id, [.. added.Select(c => (c, ComikePriority.Want))]);
            shell.RestartEvents(); // 作者別の人と結び付ける
            await ReloadAsync();
            if (!comike.Id.Equals(id, StringComparison.OrdinalIgnoreCase) || added is not [var circle, ..])
                return; // 別の回へ切り替えた
            if (Mode != View.Site) // ホールが増えると、画面を組み直して一覧に戻る。見ていたところへ戻す
            {
                if (queue is not null && !browsing)
                    StartTweets(queue, p => into.TryGetValue(p.Key, out var c) ? EntryOf(c) : null);
                else
                    BackToPage();
            }
            entry = EntryOf(byId.GetValueOrDefault(circle.Id) ?? circle);
        }
        if (tweets is null)
            Select(entry, open: false); // 開いているのは、もうその人のページ
        else
            ChooseTweetCircle(entry);
        TweetJumps.ItemsSource = null;
        UpdateSiteBar();
        status($"「{entry.Name}」を、{entry.PlaceText}（{ComikeEvent.DayName(entry.Circle.Day)}）に {Comike.MarkOf(ComikePriority.Want)} で入れました。");
    }

    /// <summary>ブラウザーに開いたままのページへ戻る（<see cref="GoTo"/> だと、選んでいるサークルのページを開いてしまう）。</summary>
    void BackToPage()
    {
        over = View.Site;
        ShowCards();
        ShowEmpty();
        UpdateSiteBar();
        FollowTweet();
    }

    /// <summary>見本：場所の書いてある投稿を開いたところ（名前に場所がある人のページの帯も、一緒に出す）。</summary>
    void ShowWrittenSample()
    {
        (tweets, tweetAt, tweetBrowsing) = ([.. PostLink.Find("https://x.com/fic_sample/status/1000000001")], 0, true);
        over = View.Site;
        ResetTweet();
        ShowEmpty();
        UpdateSiteBar();
        TakeTweet(new("fic_sample", "C110 土曜日 西い-12a「架空サークル」で参加します！ お品書きです", [new(1, Diagnostics.DemoComike.Picture(4, 600, 840, "架空のお品書き"), false)]) { Shown = "架空の作者" });
        WrittenJumps.ItemsSource = WrittenIn(ComikeNotices.OfPost("架空の作者@土曜西い12a", new(X: "fic_sample"), "", comike));
        WrittenBar.Visibility = Visibility.Visible;
    }
}
