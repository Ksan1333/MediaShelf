using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// 作者のタグ「作者:名前」（2027-01-02 ユーザー希望「作者もタグとして保存したい。フォルダで分けるという概念を消したいから」。ADR 0032）。
/// 作品の作者は、まずこのタグで決める。タグのない作品だけ、作者のフォルダー・読み取った値を見る。
/// </summary>
public static class AuthorTags
{
    public const string Prefix = "作者:";

    /// <summary>作者の名前のタグ。タグに使えない名前（長すぎるなど）なら null。</summary>
    public static string? Of(string name) =>
        TagNames.Clean(name) is { Length: > 0 } clean && TagNames.Validate(Prefix + clean) is null ? Prefix + clean : null;

    /// <summary>作者のタグなら、作者の名前。</summary>
    public static string? NameOf(string tag) => tag.Length > Prefix.Length && tag.StartsWith(Prefix, StringComparison.Ordinal) ? tag[Prefix.Length..] : null;

    /// <summary>タグの中の、作者の名前。</summary>
    public static IReadOnlyList<string> In(IReadOnlyList<string> tags)
    {
        List<string>? names = null; // 24 万件に当てるので、なければ何も作らない
        foreach (var tag in tags)
            if (NameOf(tag) is { } name)
                (names ??= []).Add(name);
        return names ?? (IReadOnlyList<string>)[];
    }

    /// <summary>作者のタグを先に並べる（タグが多くても、作者が見えるように）。</summary>
    public static IReadOnlyList<string> First(IReadOnlyList<string> tags) =>
        tags.Any(t => NameOf(t) is not null) ? [.. tags.OrderBy(t => NameOf(t) is null)] : tags;

    /// <summary>画面に出す作者: 作者のタグ → 作者のフォルダー → 読み取った作者 → サークル。なければ空。</summary>
    public static IReadOnlyList<string> NamesOf(WorkSummary work) =>
        In(work.Tags) is { Count: > 0 } tagged ? tagged
        : (AuthorFolders.Find(work.SourcePath)?.Name ?? work.FirstFact(NameFields.Author) ?? work.FirstFact(NameFields.Circle)) is { Length: > 0 } name ? [name] : [];
}
