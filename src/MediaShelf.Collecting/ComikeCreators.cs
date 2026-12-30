using System.Text;

namespace MediaShelf.Collecting;

/// <summary>お気に入りのサークルを作者別に登録した結果。</summary>
/// <param name="Added">新しく登録した作者の数。</param>
/// <param name="Updated">前から登録してあった作者の数（お気に入り・タグ・足りないアカウントだけを足した）。</param>
/// <param name="Creators">登録した・足した作者の ID（保存済みの作品を、作者のフォルダーへ移すのに使う）。</param>
public sealed record ComikeRegisterResult(int Added, int Updated, IReadOnlyList<long> Creators)
{
    /// <summary>ほかの作者に付いていたのを、サークルの本人へ移した X。</summary>
    public IReadOnlyList<ComikeAccountMove> Moved { get; init; } = [];
}

/// <summary>ほかの作者（<paramref name="From"/>）に付いていたのを、サークルの本人（<paramref name="To"/>）へ移したアカウント。</summary>
public sealed record ComikeAccountMove(AccountRef Account, string From, string To);

/// <summary>
/// コミケのサークルと作者別の作者をつなぐ（2026-12-15 ユーザー希望「ここに在るサークルをお気に入りアーティストに登録し、タグ付けしてくれないか？」
/// 「C109コミケ参加者を日ごとに分けてくれないか」）。
/// </summary>
public static class ComikeCreators
{
    /// <summary>サークルの pixiv・X・DLsite・FANZA を、作者のアカウントにしたもの。</summary>
    public static IReadOnlyList<AccountRef> Accounts(ComikeCircle circle) =>
        new[] { circle.PixivUrl, circle.XUrl, circle.DlsiteUrl, circle.FanzaUrl, circle.Url ?? "" }
            .Where(u => u.Length > 0).Select(CreatorAccounts.Parse).OfType<AccountRef>().ToList();

    /// <summary>作者に付けるタグ（回・日・ジャンル）。</summary>
    public static IReadOnlyList<string> Tags(string eventId, ComikeCircle circle) =>
        [.. EventTags(eventId, circle), .. Comike.GenreTags(circle)];

    /// <summary>回のタグ（コミケは日のタグも）。</summary>
    public static IReadOnlyList<string> EventTags(string eventId, ComikeCircle circle) =>
        Comike.IsComike(eventId) ? [eventId, Comike.DayTag(eventId, circle.Day)] : [eventId];

    /// <summary>作者のメモに足す行（作者別の検索は、メモの中のサークル名でも見つかる）。</summary>
    public static string MemoLine(string eventId, ComikeCircle circle) => Comike.IsComike(eventId)
        ? $"{eventId} {ComikeEvent.DayName(circle.Day)} {circle.Place} {circle.Name}" : string.Join(' ', new[] { eventId, circle.Place, circle.Name }.Where(t => t.Length > 0));

    /// <summary>
    /// アカウントの重なり方から、このサークルが作者本人のものといえるか。作者の 2 つ目からの X は、X の自己紹介の「@ほかの人」を自動で足したものがあり、
    /// 別の人のサークルが結び付いた（2026-12-30 ユーザー指摘「絶望!まくらちゃんとももももがなぜか紐づいてる」）。そこだけが同じなら、名前も合うときだけ本人とみなす。
    /// </summary>
    public static bool IsOwn(CreatorSummary creator, ComikeCircle circle)
    {
        var mainX = creator.Accounts.FirstOrDefault(a => a.Source == Sources.X)?.AccountId;
        var shared = Accounts(circle).Where(a => a.Source != Sources.Web && creator.Accounts.Any(b => b.Source == a.Source && b.AccountId == a.AccountId)).ToList();
        return shared.Count == 0 || shared.Exists(a => a.Source != Sources.X || a.AccountId == mainX) || SharesName(creator, circle);
    }

    private static bool SharesName(CreatorSummary creator, ComikeCircle circle)
    {
        var names = creator.Circles.Concat(creator.Aliases).Append(NameOnly(creator.Name)).Append(CircleIn(creator.Name) ?? "").Select(Key).Where(k => k.Length >= 2).ToList();
        return Authors(circle).Append(circle.Name).Select(Key).Where(k => k.Length >= 2).Any(k => names.Exists(n => n.Contains(k, StringComparison.Ordinal) || k.Contains(n, StringComparison.Ordinal)));
    }

    /// <summary>
    /// 登録してある作者の中から、このサークルの作者を探す。pixiv・X・DLsite のアカウントが同じ作者を先に、
    /// なければサークル名を登録してあるか「作者名 (サークル名)」と登録してあって、サークル名が同じ作者（4 文字以上。ありふれた短い名前は別の人のことがある）。
    /// </summary>
    public static CreatorSummary? Find(IReadOnlyList<CreatorSummary> creators, ComikeCircle circle)
    {
        var accounts = Accounts(circle).Where(a => a.Source != Sources.Web).ToList();
        foreach (var account in accounts)
            if (creators.FirstOrDefault(c => c.Accounts.Any(a => a.Source == account.Source && a.AccountId == account.AccountId) && IsOwn(c, circle)) is { } same)
                return same;
        var name = Key(circle.Name);
        return name.Length < 4 ? null : creators.FirstOrDefault(c => c.Circles.Any(n => Key(n) == name) || CircleIn(c.Name) is { } inner && Key(inner) == name);
    }

    /// <summary>「作者名 (サークル名)」のサークル名。</summary>
    public static string? CircleIn(string name)
    {
        var text = name.Trim().Replace('（', '(').Replace('）', ')');
        var open = text.IndexOf('(');
        return open > 0 && text.EndsWith(')') ? text[(open + 1)..^1].Trim() : null;
    }

    /// <summary>「作者名 (サークル名)」の作者名。</summary>
    public static string NameOnly(string name) => CircleIn(name) is null ? name : name[..name.IndexOfAny(['(', '（'])].Trim();

    /// <summary>一覧の作者の欄の、1 人ずつ（「A, B」「A・B」）。</summary>
    public static IEnumerable<string> Authors(ComikeCircle circle) => circle.Author.Split([',', '，', '、', '/', '／'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>名前を比べるときの形（全角・半角、大文字・小文字、空白・記号の違いを見ない）。</summary>
    public static string Key(string name) =>
        string.Concat(name.Nfkc().Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>新しく登録するときの名前。作者名（「A, B」のように並んでいれば最初の名前）、なければサークル名。同じ名前の別の作者がいれば「作者名 (サークル名)」。</summary>
    public static string NewName(IReadOnlyList<CreatorSummary> creators, ComikeCircle circle)
    {
        var author = circle.Author.Split([',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        var name = author.Length > 0 ? author : circle.Name.Trim();
        return author.Length > 0 && circle.Name.Trim() is { Length: > 0 } booth && Key(booth) != Key(name)
            && creators.Any(c => Key(c.Name) == Key(name)) ? $"{name} ({booth})" : name;
    }

    /// <summary>
    /// お気に入りのサークルを作者別に登録する。前からの作者は、名前・今あるタグとアカウントを変えず、タグ・足りないアカウント・メモの 1 行だけを足す。
    /// サークルの X が別の人に付いていたら（<see cref="IsOwn"/> でない）、その人から外して本人に付ける。前は、登録がそこで止まり、残りの人も登録できなかった（2026-12-31 ユーザー指摘）。
    /// 作者のお気に入りは付けも外しもしない（2026-12-19: まとめて登録すると、作者のお気に入りが一度に 152 人増えて、見分けに使えなくなった。行くサークルはコミケの画面とタグで分かる）。
    /// </summary>
    public static ComikeRegisterResult Register(Store store, string eventId, IReadOnlyList<ComikeFavorite> favorites)
    {
        var creators = store.GetCreators();
        var ids = new HashSet<long>();
        var (added, updated) = (0, 0);
        var moved = new List<ComikeAccountMove>();
        foreach (var item in favorites)
        {
            var circle = item.Circle;
            var tags = Tags(eventId, circle);
            var existing = creators.FirstOrDefault(c => c.Id == item.CreatorId && IsOwn(c, circle)) ?? Find(creators, circle);
            var strangers = store.TakenAccounts(Accounts(circle), existing?.Id)
                .Where(t => t.Account.Source == Sources.X && creators.Find(c => c.Id == t.OwnerId) is { } owner && !IsOwn(owner, circle)).ToList();
            foreach (var stranger in strangers)
                LeaveTo(store, eventId, circle, creators.First(c => c.Id == stranger.OwnerId), stranger.Account);
            long id;
            if (existing is not null)
            {
                id = existing.Id;
                store.AddToCreator(id, tags, MemoLine(eventId, circle));
                store.AddFoundCreatorAccounts(id, Accounts(circle));
                store.AddCreatorCircles(id, [circle.Name]);
                updated++;
            }
            else
            {
                // 共通の Web ページなど、ほかの作者にも付いているものは付けない
                var others = store.TakenAccounts(Accounts(circle)).Select(t => t.Account).ToList();
                id = store.SaveCreator(null, new(NewName(creators, circle), MemoLine(eventId, circle), false, tags, [.. Accounts(circle).Except(others)], circle.Adult));
                store.AddCreatorCircles(id, [circle.Name]);
                added++;
            }
            if (existing is null || strangers.Count > 0)
                creators = store.GetCreators(); // 同じ作者のサークルが 2 つあれば、次からは今の作者に足す
            moved.AddRange(strangers.Select(s => new ComikeAccountMove(s.Account, s.Owner, creators.Find(c => c.Id == id)?.Name ?? circle.Name)));
            store.SetComikeCreator(eventId, circle.Id, id);
            ids.Add(id);
        }
        return new(added, updated, [.. ids]) { Moved = moved };
    }

    /// <summary>別の人（<paramref name="creator"/>）に付いていたアカウントを外す。そのサークルから付いた回と日のタグ・メモの行も、本人のほかのサークルのものでなければ外す。</summary>
    static void LeaveTo(Store store, string eventId, ComikeCircle circle, CreatorSummary creator, AccountRef account)
    {
        var own = store.GetEventLinks().Where(l => l.Event == eventId && l.CreatorId == creator.Id).Select(l => l.Circle)
            .Concat(store.GetComikeFavorites(eventId).Where(f => f.CreatorId == creator.Id).Select(f => f.Circle)).Where(c => c.Id != circle.Id && IsOwn(creator, c));
        store.RemoveFromCreator(creator.Id, [account], EventTags(eventId, circle).Except(own.SelectMany(c => EventTags(eventId, c)), StringComparer.OrdinalIgnoreCase), MemoLine(eventId, circle));
    }

    /// <summary>作者別に登録してある作者のうち、この回に出る人（お気に入りに入れていない人を見つけるのに使う。見分け方は <see cref="EventMatcher"/>）。</summary>
    /// <param name="wrong">「この人ではない」としたもの（サークルの番号と、作者の ID）。</param>
    public static List<(CreatorSummary Creator, ComikeCircle Circle)> Attending(IReadOnlyList<CreatorSummary> creators, IEnumerable<ComikeCircle> circles, IReadOnlySet<(long, long)>? wrong = null)
    {
        var byId = creators.ToDictionary(c => c.Id);
        return [.. EventMatcher.Match(creators, circles as IReadOnlyList<ComikeCircle> ?? [.. circles]).Where(m => wrong?.Contains((m.Circle.Id, m.CreatorId)) != true).Select(m => (byId[m.CreatorId], m.Circle))];
    }
}
