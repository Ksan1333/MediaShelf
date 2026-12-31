using System.Text.Json;

namespace MediaShelf.App.Collect;

/// <summary>サイトで開いているページの種類。窓の上の帯（<see cref="RouteBar"/>）に何を出すかを決める。</summary>
internal enum SitePageKind
{
    /// <summary>作品が 1 つもないページ（ログインの画面・お知らせなど）。</summary>
    None,

    /// <summary>作品が並ぶページ。</summary>
    List,

    /// <summary>作者のページ（作品が並び、まとめて保存もできる）。</summary>
    Creator,

    /// <summary>作品のページ。</summary>
    Item,
}

/// <summary>開いている作品の、保存の状態。</summary>
internal enum SiteItemState { None, Queued, Busy, Saved, Failed, Stopped }

/// <summary>
/// サイトの画面の帯の中身。ページの overlay.js が送る（type: bar）。
/// ページから来た値なので、型が違えば 0 か空にし、数はマイナスにせず、文字は長さを切る。
/// </summary>
/// <param name="Shown">ページにある作品の数（隠しているものも数える）。</param>
/// <param name="Fresh">そのうち、まだ確認済み・保存済みでないもの。</param>
/// <param name="Seen">そのうち、開いたときにはもう見ていたもの（隠す・薄くする対象）。</param>
/// <param name="Next">次のページの番号（なければ 0）。</param>
/// <param name="Bulk">「〇〇を全部保存」の作者の名前（なければ空）。</param>
/// <param name="Percent">保存の進み具合（分からなければ -1）。</param>
internal sealed record PageBarState(SitePageKind Kind, int Shown = 0, int Fresh = 0, int Seen = 0, int Next = 0, string Bulk = "",
    SiteItemState Item = SiteItemState.None, int Percent = -1)
{
    /// <summary>作者の名前が分からないときに、overlay.js が Bulk に入れる言葉。</summary>
    public const string ThisUser = "このユーザー";

    /// <summary>自分のライブラリ（BOOTH で買った商品の一覧）のときの、同じ言葉。</summary>
    public const string Library = "ライブラリ";

    /// <summary>ページにあった、サイト自身の期間のリンク（Pawchive）。</summary>
    public IReadOnlyList<MediaShelf.Collecting.SiteOffer> Offers { get; init; } = Array.Empty<MediaShelf.Collecting.SiteOffer>();

    public static PageBarState Parse(JsonElement root)
    {
        string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
        int Number(string name, int missing = 0) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? Math.Max(missing, n) : missing;
        var kind = Text("kind") switch { "list" => SitePageKind.List, "creator" => SitePageKind.Creator, "item" => SitePageKind.Item, _ => SitePageKind.None };
        var item = Text("item") switch
        {
            "queued" => SiteItemState.Queued, "busy" => SiteItemState.Busy, "saved" => SiteItemState.Saved, "failed" => SiteItemState.Failed, "stopped" => SiteItemState.Stopped,
            _ => SiteItemState.None,
        };
        var bulk = Text("bulk");
        var shown = Number("shown");
        return new(kind, shown, Math.Min(Number("fresh"), shown), Math.Min(Number("seen"), shown), Number("next"), bulk.Length > 40 ? bulk[..40] : bulk,
            item, Math.Min(Number("percent", missing: -1), 100)) { Offers = ReadOffers(root) };
    }

    static MediaShelf.Collecting.SiteOffer[] ReadOffers(JsonElement root) =>
        !root.TryGetProperty("offers", out var list) || list.ValueKind != JsonValueKind.Array ? []
        : [.. list.EnumerateArray().Take(20).Where(o => o.ValueKind == JsonValueKind.Array && o.GetArrayLength() == 2 && o[0].ValueKind == JsonValueKind.String && o[1].ValueKind == JsonValueKind.String)
            .Select(o => new MediaShelf.Collecting.SiteOffer(o[0].GetString()!, o[1].GetString()!)).Where(o => o.Value.Length is > 0 and < 20 && o.Url.Length < 500)];
}
