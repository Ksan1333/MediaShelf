using System.Text.Json;

namespace MediaShelf.Collecting;

/// <summary>アプリの中のブラウザーで使う拡張機能（<see cref="SettingKeys.Extensions"/> に JSON で覚える）。</summary>
/// <param name="Id">ブラウザーの中の ID。まだ入れていなくて分からないときは空。</param>
/// <param name="Place">写したもののフォルダー（拡張機能の置き場からの相対パス）。</param>
/// <param name="Added">ブラウザーに入れてある <paramref name="Place"/>。違えば、入れ直す。</param>
/// <param name="IsRemoved">使うのをやめた（ブラウザーから外すまで覚えておく）。</param>
public sealed record UsedExtension(string Id, string Name, string Version, string Place, string? Page = null, bool ReadsAllSites = false, string? Added = null, bool IsRemoved = false)
{
    public static IReadOnlyList<UsedExtension> FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<UsedExtension>>(json) is { } list ? [.. list.Where(e => e is { Id: not null, Name: not null, Place.Length: > 0 })] : []; }
        catch (JsonException) { return []; }
    }

    public static string? ToJson(IReadOnlyCollection<UsedExtension> list) => list.Count == 0 ? null : JsonSerializer.Serialize(list);

    /// <summary>
    /// ブラウザーに入っているもの（ID と、動いているか）を、使うものに合わせるためにすること。
    /// ここに書いていないもの（ブラウザーが自分で入れている PDF の表示など）には触らない。
    /// </summary>
    /// <returns>外すもの・入れるもの・止まっているので動かすもの。</returns>
    public static (IReadOnlyList<string> Remove, IReadOnlyList<UsedExtension> Add, IReadOnlyList<string> Enable) Plan(IReadOnlyList<UsedExtension> all, IReadOnlyList<(string Id, bool IsEnabled)> installed)
    {
        var wanted = all.Where(e => !e.IsRemoved).ToList();
        var add = wanted.Where(w => w.Added != w.Place || !installed.Any(i => i.Id == w.Id)).ToList();
        return ([.. installed.Select(i => i.Id).Where(id => all.Any(e => e.IsRemoved && e.Id == id))], add,
            [.. installed.Where(i => !i.IsEnabled && wanted.Exists(w => w.Id == i.Id) && !add.Exists(a => a.Id == i.Id)).Select(i => i.Id)]);
    }
}
