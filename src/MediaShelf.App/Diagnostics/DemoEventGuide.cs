using System.IO;
using System.Windows.Media.Imaging;
using MediaShelf.Collecting;

namespace MediaShelf.App.Diagnostics;

/// <summary>お役立ち情報の見本。書いてあることは全部架空。</summary>
public static class DemoEventGuide
{
    private const string Site = "https://akihabara-bc.jp/";

    private static GuideRun T(string text) => new(text);

    private static GuideRun B(string text) => new(text, null, true);

    private static GuideRun A(string text, string path) => new(text, Site + path);

    private static GuideBlock H(int level, string text, string? id = null) => new(GuideKinds.Heading) { Level = level, Runs = [T(text)], Ids = id is null ? null : [id] };

    private static GuideBlock P(params GuideRun[] runs) => new(GuideKinds.Text) { Runs = runs };

    private static GuideBlock Li(string mark, params GuideRun[] runs) => new(GuideKinds.Item) { Mark = mark == "・" ? null : mark, Runs = runs };

    private static GuideCell C(string text, bool head = false, int across = 1) => new([T(text)], head, across);

    public static void Write(string folder)
    {
        var files = new EventGuideFiles(folder);
        var now = DateTimeOffset.Now;
        List<(GuidePage Page, string Label, bool IsOld)> pages =
        [
            (new("comiket", Site + "comiket/", "架空の即売会 総合ガイド", now.AddHours(-3),
            [
                new(GuideKinds.Note) { Runs = [B("お知らせ："), T("2 日目の入場口が東側に変わりました。"), A("入場チケット", "demo-entry/#gate"), T("のページに地図があります。")] },
                P(T("架空の即売会の、当日までに決めることを順番にまとめました。はじめての人は、券・持ち物・回り方の順に読むと迷いません。")),
                H(2, "開催日と時刻", "dates"),
                new(GuideKinds.Table) { Rows = [[C("日", true), C("入場", true), C("終了", true), C("主な内容", true)], [C("1 日目"), C("10:30"), C("16:00"), C("ゲーム・アニメ・音楽の見本サークル")], [C("2 日目"), C("10:30"), C("16:00"), C("創作・コスプレ・評論の見本サークル")], [C("企業ブース", true), C("両日とも 10:30 から 17:00 まで", across: 3)]] },
                H(2, "持ち物", "items"),
                Li("・", B("小銭と千円札"), T("（お釣りがいらないように、多めに）")), Li("・", T("折りたたみの袋と、本が折れない箱")), Li("・", T("飲み物・カイロ・手袋。くわしくは"), A("寒さ対策", "demo-cold/")),
                H(2, "会場までの道"),
                new(GuideKinds.Picture) { Image = Site + "pic/demo-map.png", Alt = "会場の案内図（架空）", Runs = [T("会場の案内図（架空）。押すと大きく見られます。")] },
                new(GuideKinds.Diagram) { Url = Site + "comiket/#walk", Runs = [T("駅からの歩き方の図")] },
                H(2, "よくある質問", "faq"),
                new(GuideKinds.Fold) { Runs = [T("途中で外に出られますか？")], Blocks = [P(T("出られます。もう一度入るときは、腕に付けた券を見せます。"))] },
                new(GuideKinds.Fold) { Runs = [T("荷物は預けられますか？")], Blocks = [P(T("会場の中に預かり所があります。昼までにいっぱいになることが多いので、駅の近くも調べておきます。"))] },
            ]), "総合ガイド", false),
            (new("demo-entry", Site + "demo-entry/", "入場チケットの種類と買い方", now.AddDays(-1),
            [
                P(T("券は 3 種類です。朝いちばんに入りたいなら、前売りの早い券を選びます。")),
                H(2, "券の種類"), Li("1.", B("早い券"), T("：10:30 から")), Li("2.", B("午前の券"), T("：11:00 から")), Li("3.", B("午後の券"), T("：12:30 から。当日も買えます")),
                H(2, "入場口", "gate"), P(T("1 日目は西側、2 日目は東側です。")),
            ]), "入場チケット", false),
            (new("demo-booth", Site + "demo-booth/", "企業ブースの一覧", now.AddDays(-2),
            [
                H(2, "南1ホール"),
                new(GuideKinds.Card) { Ids = ["booth-1"], Blocks = [H(3, "見本ゲームス"), P(B("南1 1111"), T("　整理券：なし")), Li("・", T("架空の作品のアクリルスタンド 1,500 円")), Li("・", T("タペストリー 3,000 円")), new(GuideKinds.Fold) { Runs = [T("ステージの予定 2 件")], Blocks = [Li("・", T("11:00 声の出演者のあいさつ")), Li("・", T("14:00 新作の発表"))] }] },
                new(GuideKinds.Card) { Ids = ["booth-2"], Blocks = [H(3, "見本出版"), P(B("南1 1204"), T("　整理券："), A("朝 8 時から配る", "demo-entry/#gate")), Li("・", T("画集の先行販売 4,400 円"))] },
            ]), "企業ブース", false),
            (new("demo-cold", Site + "demo-cold/", "寒さ対策と服装", now.AddDays(-4),
            [
                H(2, "並んでいる間"), P(T("風が強いので、首と手首を隠します。会場の中は暖かいので、脱げる上着にします。")),
                H(2, "あると助かるもの"), Li("・", T("貼るカイロ 2 枚")), Li("・", T("折りたたみの座布団")),
            ]), "寒さ対策", false),
            (new("demo-summer", Site + "demo-summer/", "夏の回の暑さ対策（前の回）", now.AddDays(-130), [H(2, "飲み物"), P(T("凍らせた飲み物を 2 本。塩の入ったあめも。"))]), "夏の暑さ・雨対策", true),
        ];
        files.Save(new([.. pages.Select(p => new GuideEntry(p.Page.Slug, p.Page.Url, p.Label, p.Page.Title, p.IsOld, p.Page.Updated, files.SavePage(p.Page)))], now, now));
        var picture = files.PicturePath(EventGuideFiles.PictureName(Site + "pic/demo-map.png"))!;
        Directory.CreateDirectory(Path.GetDirectoryName(picture)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(DemoComike.Picture(7, 1280, 520, "架空の会場の案内図")));
        using var stream = File.Create(picture);
        encoder.Save(stream);
    }
}
