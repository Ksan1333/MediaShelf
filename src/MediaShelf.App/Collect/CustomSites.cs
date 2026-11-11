using MediaShelf.Collecting;
using System.Text.Json;

namespace MediaShelf.App.Collect;

/// <summary>サイドバーに自分で登録したサイト（よく見るサイト）。</summary>
public sealed record CustomSite(string Id, string Name, string Url);

/// <summary>登録したサイトの一覧を設定（custom_sites、JSON）に保存する。</summary>
public static class CustomSites
{
    const string Key = "custom_sites";

    public static List<CustomSite> Load(Store store)
    {
        try
        {
            var list = JsonSerializer.Deserialize<List<CustomSite>>(store.GetSetting(Key) ?? "[]") ?? [];
            return list.Where(s => !string.IsNullOrWhiteSpace(s.Id) && Normalize(s.Url) != null).ToList();
        }
        catch (JsonException) { return []; }
    }

    public static void Save(Store store, IEnumerable<CustomSite> sites) => store.SetSetting(Key, JsonSerializer.Serialize(sites.ToList()));

    /// <summary>入力された URL を http(s) の絶対 URL にする（「example.com」なら https:// を付ける）。だめなら null。</summary>
    public static string? Normalize(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://")) text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.Host.Contains('.') ? u.ToString() : null;
    }

    /// <summary>名前を入れなかったときの名前（ホスト名から www. を外したもの）。</summary>
    public static string DefaultName(string url) => new Uri(url).Host is var h && h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : new Uri(url).Host;

    public static string IconKey(CustomSite site) => "custom-" + site.Id;
}
