namespace MediaShelf.App.ViewModels;

/// <summary>作品の情報の 1 行（「声優」と、その名前）。</summary>
public sealed record CreditLine(string Label, IReadOnlyList<CreditItem> Items);

/// <summary>押すとそのタグの作品を出す名前（タグのないもの［公開日など］は文だけ）。</summary>
public sealed record CreditItem(string Text, WorkInfoTag? Tag)
{
    public bool HasTag => Tag is not null;
}

// ジャケットの下の、作品の情報（2027-01-02 ユーザー希望「Dlsiteからタグや作者、声優、イラストレーター、公開日などの情報を載せてほしい」）。
// 作品に付いているタグから作るので、自分で付けた・外したタグもそのまま出る。
public sealed partial class WorkContentsViewModel
{
    private static readonly string[] CreditKinds = ["作者", "声優", "イラスト", "シリーズ", "ジャンル"];

    public IReadOnlyList<CreditLine> Credits
    {
        get
        {
            var tags = Work.Work.Tags;
            var lines = CreditKinds.Select(kind => new CreditLine(kind, [.. tags.Where(t => t.StartsWith(kind + ":", StringComparison.Ordinal)).Select(t => new CreditItem(t[(kind.Length + 1)..], new(t, null)))])).ToList();
            if (lines[0].Items.Count == 0 && HasCreator)
                lines[0] = new(CreditKinds[0], [new(Creator, null)]);
            lines.Insert(lines.Count - 1, new("公開日", Work.PostDateText is { Length: > 0 } date ? [new(date, null)] : []));
            lines.Add(new("タグ", [.. tags.Where(t => !CreditKinds.Any(k => t.StartsWith(k + ":", StringComparison.Ordinal))).Select(t => new CreditItem(t, new(t, null)))]));
            return [.. lines.Where(l => l.Items.Count > 0)];
        }
    }

    public bool HasCredits => Credits.Count > 0;
}
