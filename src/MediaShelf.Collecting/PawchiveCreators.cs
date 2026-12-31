using System.Text.Json;

namespace MediaShelf.Collecting;

/// <summary>
/// Pawchive に載っている作者の一覧（/api/v1/creators）。作者のほかのアカウントから、Pawchive の作者ページを探す。
/// <list type="bullet">
/// <item>pixiv のユーザー ID は、FANBOX のユーザー ID と同じ（Pawchive の fanbox の ID）。</item>
/// <item>FANBOX（abc.fanbox.cc）・Patreon（patreon.com/abc）は、Pawchive の public_id と同じ。</item>
/// <item>アカウントで見つからなければ、名前か X のユーザー名が同じ作者を探す（1 人だけ当てはまるときだけ使う）。</item>
/// </list>
/// </summary>
public sealed class PawchiveCreators
{
    public sealed record Entry(string Service, string Id, string Name, string? PublicId)
    {
        public string Url => $"https://pawchive.pw/{Service}/user/{Id}";

        /// <summary>名前（か、サイトでの名前）が、この言葉そのものか。</summary>
        public bool IsNamed(string words) => Squeeze(words) is { Length: > 0 } key && (Squeeze(Name) == key || Squeeze(PublicId) == key);
    }

    readonly Dictionary<(string, string), Entry> byId = [];
    readonly Dictionary<(string, string), Entry> byPublicId = [];
    readonly Dictionary<string, List<Entry>> byName = [];

    public int Count { get; private set; }

    /// <summary>作者の一覧の JSON を読む。読めない項目は飛ばす。</summary>
    public static PawchiveCreators Parse(string json)
    {
        var result = new PawchiveCreators();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException("Pawchive の作者の一覧を読めませんでした。");
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var service = Str(e, "service");
            var id = Str(e, "id");
            if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(id) || !service.All(char.IsAsciiLetterLower)) continue;
            var entry = new Entry(service, id, Str(e, "name") ?? "", Str(e, "public_id"));
            result.Add(entry);
        }
        return result;
    }

    void Add(Entry e)
    {
        Count++;
        byId[(e.Service, e.Id)] = e;
        if (!string.IsNullOrEmpty(e.PublicId)) byPublicId[(e.Service, e.PublicId.ToLowerInvariant())] = e;
        foreach (var key in new[] { Key(e.Name), Key(e.PublicId) }.Distinct())
        {
            if (key is null) continue;
            if (!byName.TryGetValue(key, out var list)) byName[key] = list = [];
            if (!list.Contains(e)) list.Add(e);
        }
    }

    /// <summary>作品 ID（service.作者.投稿）の作者の名前。一覧に載っていなければ null。</summary>
    public string? NameOf(string itemId) =>
        itemId.Split('.') is [var service, var user, _] && byId.TryGetValue((service, user), out var e) && !string.IsNullOrWhiteSpace(e.Name) ? e.Name.Trim() : null;

    /// <summary>名前に言葉が入っている作者。名前が同じ、言葉で始まる、入っている、の順。同じ順の中では、名前の短いものから。</summary>
    public IReadOnlyList<Entry> Search(string words, int limit)
    {
        var key = Squeeze(words);
        if (key.Length == 0) return [];
        int Rank(string? name) => Squeeze(name) is var n && n == key ? 0 : n.StartsWith(key, StringComparison.Ordinal) ? 1 : n.Contains(key, StringComparison.Ordinal) ? 2 : 3;
        return [.. byId.Values.Where(e => !string.IsNullOrWhiteSpace(e.Name)).Select(e => (Entry: e, Rank: Math.Min(Rank(e.Name), Rank(e.PublicId))))
            .Where(t => t.Rank < 3).OrderBy(t => t.Rank).ThenBy(t => t.Entry.Name.Length).ThenBy(t => t.Entry.Name, StringComparer.Ordinal).ThenBy(t => t.Entry.Service, StringComparer.Ordinal)
            .Take(limit).Select(t => t.Entry)];
    }

    /// <summary>
    /// 作者の名前とアカウントから、Pawchive の作者ページ（アカウント）を探す。すでに持っているアカウントは返さない。
    /// </summary>
    public List<AccountRef> Find(string name, IEnumerable<AccountRef> accounts)
    {
        var have = accounts.ToList();
        var found = new List<Entry>();
        void Take(Entry? e) { if (e != null && !found.Contains(e)) found.Add(e); }
        foreach (var a in have)
        {
            if (a.Source == CreatorAccounts.Pixiv) Take(byId.GetValueOrDefault(("fanbox", a.AccountId)));
            if (a.Source != Sources.Web) continue;
            var id = a.AccountId; // ホスト＋パス（小文字）
            if (id.EndsWith(".fanbox.cc", StringComparison.Ordinal) && id.Count(ch => ch == '.') == 2)
                Take(byPublicId.GetValueOrDefault(("fanbox", id[..^".fanbox.cc".Length])));
            else if (id.StartsWith("patreon.com/user?u=", StringComparison.Ordinal))
                Take(byId.GetValueOrDefault(("patreon", id["patreon.com/user?u=".Length..])));
            else if (id.StartsWith("patreon.com/", StringComparison.Ordinal) && !id[12..].Contains('/'))
                Take(byPublicId.GetValueOrDefault(("patreon", id[12..])));
        }
        if (found.Count == 0)
        {
            // 名前や X のユーザー名が同じ作者（同じ名前の別人がいるときは使わない）
            var candidates = new List<Entry>();
            foreach (var key in have.Where(a => a.Source == Sources.X).Select(a => Key(a.AccountId)).Prepend(Key(name)).Distinct())
                if (key != null && byName.TryGetValue(key, out var list))
                    foreach (var e in list) if (!candidates.Contains(e)) candidates.Add(e);
            if (candidates.Count == 1) found.Add(candidates[0]);
        }
        return found
            .Select(e => new AccountRef(Sources.Pawchive, $"{e.Service}.{e.Id}", $"{Pawchive.Origin}/{e.Service}/user/{Uri.EscapeDataString(e.Id)}"))
            .Where(r => !have.Any(a => a.Source == r.Source && a.AccountId == r.AccountId))
            .ToList();
    }

    /// <summary>名前を比べるための形（大文字小文字・空白を無視）。短すぎる名前は別人と取り違えやすいので使わない。</summary>
    static string? Key(string? name)
    {
        var k = Squeeze(name);
        return k.Length >= 3 ? k : null;
    }

    static string Squeeze(string? name) => string.IsNullOrWhiteSpace(name) ? "" : string.Concat(name.Where(ch => !char.IsWhiteSpace(ch))).ToLowerInvariant();

    static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.GetRawText(),
        _ => null,
    } : null;
}
