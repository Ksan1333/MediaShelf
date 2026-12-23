using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.Remote.Tests;

/// <summary>架空のお役立ち情報（形は、PC が保存する JSON と同じ）。</summary>
internal sealed class DevGuide(string folder) : IEventGuide
{
    private const string Site = "https://akihabara-bc.jp/", Picture = Site + "pic/demo-map.png";

    private static string Name(string url) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..40];

    public static readonly string PictureName = Name(Picture);

    private static JsonObject T(string text, string? url = null, bool bold = false)
    {
        var run = new JsonObject { ["text"] = text };
        if (url is not null) run["url"] = url;
        if (bold) run["bold"] = true;
        return run;
    }

    private static JsonObject B(string kind, params JsonObject[] runs) => runs.Length == 0 ? new() { ["kind"] = kind } : new() { ["kind"] = kind, ["runs"] = new JsonArray([.. runs]) };

    private static JsonObject H(int level, string text, string? id = null)
    {
        var h = B("h", T(text));
        h["level"] = level;
        if (id is not null) h["ids"] = new JsonArray(id);
        return h;
    }

    private static JsonObject Box(string kind, string? title, params JsonObject[] blocks)
    {
        var box = title is null ? B(kind) : B(kind, T(title));
        box["blocks"] = new JsonArray([.. blocks]);
        return box;
    }

    private static JsonObject Table(params string[][] rows) => new()
    {
        ["kind"] = "table",
        ["rows"] = new JsonArray([.. rows.Select((r, i) => (JsonNode)new JsonArray([.. r.Select(c => (JsonNode)new JsonObject { ["runs"] = new JsonArray(T(c)), ["head"] = i == 0 })]))]),
    };

    private readonly List<(string Slug, string Label, bool IsOld, string Title, JsonObject[] Blocks)> _pages =
    [
        ("comiket", "総合ガイド", false, "架空の即売会 総合ガイド",
        [
            B("note", T("お知らせ：", bold: true), T("2 日目の入場口が東側に変わりました。"), T("入場チケット", Site + "demo-entry/#gate"), T("のページに地図があります。")),
            B("p", T("架空の即売会の、当日までに決めることを順番にまとめました。はじめての人は、券・持ち物・回り方の順に読むと迷いません。")),
            H(2, "開催日と時刻", "dates"),
            Table(["日", "入場", "終了", "主な内容"], ["1 日目", "10:30", "16:00", "ゲーム・アニメ・音楽の見本サークル"], ["2 日目", "10:30", "16:00", "創作・評論・手作りの見本サークル"]),
            H(2, "持ち物", "items"),
            B("li", T("小銭と千円札", bold: true), T("（お釣りがいらないように、多めに）")), B("li", T("折りたたみの袋と、本が折れない箱")), B("li", T("飲み物・カイロ・手袋。くわしくは "), T("案内のサイト", "https://example.com/items")),
            H(2, "会場までの道"),
            new() { ["kind"] = "img", ["image"] = Picture, ["alt"] = "会場の案内図（架空）" },
            new() { ["kind"] = "map", ["url"] = Site + "comiket/#walk", ["runs"] = new JsonArray(T("駅からの歩き方の図")) },
            H(2, "よくある質問", "faq"),
            Box("fold", "途中で外に出られますか？", B("p", T("出られます。もう一度入るときは、腕に付けた券を見せます。"))),
            Box("fold", "荷物は預けられますか？", B("p", T("会場の中に預かり所があります。昼までにいっぱいになることが多いです。"))),
        ]),
        ("demo-entry", "入場チケット", false, "入場チケットの種類と買い方",
        [
            B("p", T("券は 3 種類です。朝いちばんに入りたいなら、前売りの早い券を選びます。")),
            H(2, "券の種類"), .. Enumerable.Range(1, 14).Select(i => { var li = B("li", T($"見本の券 {i}", bold: true), T($"：{10 + i / 4}:{i % 4 * 15:00} から入れます。")); li["mark"] = $"{i}."; return li; }),
            H(2, "入場口", "gate"), B("p", T("1 日目は西側、2 日目は東側です。")),
        ]),
        ("demo-booth", "企業ブース", false, "企業ブースの一覧",
        [
            H(2, "南1ホール"),
            .. Enumerable.Range(1, 8).Select(i => Box("card", null, H(3, $"見本ゲームス {i}"), B("p", T($"南1 11{i:00}", bold: true), T("　整理券：なし")), B("li", T("架空の作品のアクリルスタンド 1,500 円")))),
        ]),
        ("demo-summer", "夏の暑さ・雨対策", true, "夏の回の暑さ対策（前の回）", [H(2, "飲み物"), B("p", T("凍らせた飲み物を 2 本。塩の入ったあめも。"))]),
    ];

    private byte[] PageBytes(int i) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["slug"] = _pages[i].Slug, ["url"] = $"{Site}{_pages[i].Slug}/", ["title"] = _pages[i].Title, ["updated"] = "2026-12-23T08:58:00+09:00",
        ["blocks"] = new JsonArray([.. _pages[i].Blocks.Select(b => b.DeepClone())]),
    }.ToJsonString());

    public byte[]? Index() => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["pages"] = new JsonArray([.. _pages.Select((p, i) => (JsonNode)new JsonObject
        {
            ["slug"] = p.Slug, ["url"] = $"{Site}{p.Slug}/", ["label"] = p.Label, ["title"] = p.Title, ["isOld"] = p.IsOld, ["updated"] = "2026-12-23T08:58:00+09:00",
            ["version"] = Convert.ToHexStringLower(SHA256.HashData(PageBytes(i)))[..12],
        })]),
        ["checkedAt"] = DateTimeOffset.Now.AddHours(-2).ToString("O"),
    }.ToJsonString());

    public byte[]? Page(string slug) => _pages.FindIndex(p => p.Slug == slug) is >= 0 and var i ? PageBytes(i) : null;

    public string? PictureFile(string name)
    {
        if (name != PictureName) return null;
        var file = Path.Combine(folder, name + ".img");
        if (!File.Exists(file))
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(file, Samples.NoisyJpegAsync(1200, 560).GetAwaiter().GetResult() ?? Samples.TinyJpeg);
        }
        return file;
    }
}
