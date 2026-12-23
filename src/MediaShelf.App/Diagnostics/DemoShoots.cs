using System.Windows.Media;
using MediaShelf.Collecting;

namespace MediaShelf.App.Diagnostics;

/// <summary>「イベント › 撮影会」の見本。主催者・人・場所はすべて架空。</summary>
internal static class DemoShoots
{
    /// <summary>登録した人（この人の名前が入った日程に札が付く）。</summary>
    public const string Person = "架空 花子";

    /// <summary>架空の絵（取りに行かない）。</summary>
    public static Task<ImageSource?> Picture(string url) => Task.FromResult<ImageSource?>(DemoComike.Picture(url.Sum(c => c), 480, 330, null));

    public static void Write(Store store, DateOnly today, bool studios = true)
    {
        store.SaveCreator(null, new CreatorDraft(Person, null, false, ["コスプレ"], []));
        ShootEntry Entry(int days, string title, string place = "", string area = "") =>
            new(today.AddDays(days), title, $"https://example.com/shoot/{days}", place, area, title.StartsWith("海野", StringComparison.Ordinal) ? "" : $"https://example.com/picture/{title}");
        if (studios)
        {
            var one = store.AddShootSource(ShootKind.Studio, "架空スタジオ撮影会", "https://example.com/studio", "モデルは 18 歳以上の方に限ります");
            List<ShootEntry> first = [Entry(3, "星野 架子"), Entry(3, "月見 仮名"), Entry(4, Person), Entry(10, "雪原 例子（中止）")];
            store.SaveShoots(one, first);
            store.SaveShoots(one, [.. first, Entry(11, Person, "架空スタジオ 渋谷", "東京都"), Entry(11, "海野 見本", "架空スタジオ 渋谷", "東京都")]); // 2 回目に増えたものは新着
            var two = store.AddShootSource(ShootKind.Studio, "見本フォトセッション", "https://example.com/session", "18歳以上の女性モデル募集");
            store.SaveShoots(two, [Entry(4, "個人撮影 風間 試子", "見本ハウススタジオ", "神奈川県"), Entry(18, "新春 団体撮影会", "見本ハウススタジオ", "神奈川県")]);
        }
        var list = store.AddShootSource(ShootKind.Cosplay, ShootFinder.CosplayName, ShootFinder.CosplayUrl, null);
        store.SaveShoots(list,
        [
            Entry(3, "架空コスフェス in 臨海", "架空臨海公園（東京都）", "東京都"), Entry(4, "見本コスプレ撮影会 冬", "見本遊園地（大阪府）", "大阪府"),
            Entry(4, "架空城下町コスプレ", "架空城（愛知県）", "愛知県"), Entry(25, "春待ちコス", "見本植物園（東京都）", "東京都"),
        ]);
    }
}
