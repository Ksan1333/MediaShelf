using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Core.Bundles;

/// <summary>フォルダーの名前だけから分かること（日付・巻や期・種類の名前）。</summary>
internal static partial class FolderNames
{
    public static string Normalize(string name) => name.Normalize(NormalizationForm.FormKC).Trim();

    /// <summary>全角の英数字・記号・空白を半角にする。長さは変えないので、見つけた位置で元の文字から切り出せる。</summary>
    public static string Fold(string text) => string.Create(text.Length, text, (to, from) =>
    {
        for (var i = 0; i < from.Length; i++)
            to[i] = from[i] switch { >= '\uFF01' and <= '\uFF5E' => (char)(from[i] - 0xFEE0), '\u3000' => ' ', var c => c };
    });

    /// <summary>「2024」「2024年8月」「12月」「Season 2」「第3巻」のように、時期か順番だけの名前。</summary>
    public static bool IsPeriod(string name) => PeriodPattern().IsMatch(Normalize(name));

    /// <summary>「2024-08-03 旅行」のように、日付で始まるできごとの名前。</summary>
    public static bool IsEvent(string name) => EventPattern().IsMatch(Normalize(name));

    /// <summary>「動画」「01_manga」「downloads」のように、中身の種類か置き場だけを表す名前。</summary>
    public static bool IsGeneric(string name)
    {
        var word = Normalize(name).ToLowerInvariant();
        word = LeadingMarks().Replace(word, "");
        word = LeadingNumber().Replace(word, "");
        return Generic.Contains(TrailingNumber().Replace(word, ""));
    }

    private static readonly HashSet<string> Generic = [.. """
        動画 映像 ムービー アニメ 映画 ドラマ 音声 音楽 ボイス 曲 漫画 マンガ まんが コミック 同人誌 商業誌 本 書籍 電子書籍 小説 画像 絵 イラスト 写真 カメラ スマホ
        スマートフォン ゲーム ダウンロード デスクトップ ドキュメント その他 その他いろいろ 未整理 整理前 新しいフォルダー お気に入り 購入 古い
        video videos movie movies anime film films tv music audio voice sound picture pictures photo photos image images art illust manga comic comics book
        books novel dojinshi doujin game games download downloads desktop documents other others misc tmp temp inbox new unsorted favorite favorites bought
        camera smartphone mobile fan flash gif
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    [GeneratedRegex(@"^(?:(?:19|20)\d{2}(?:[\s,、・~～\-]+(?:19|20)\d{2})*(?:年(?:\s*\d{1,2}\s*月(?:分)?)?|[-_.]\d{1,2}|\d{2})?|\d{1,2}月|(?:season|disc|disk|cd|vol\.?|part|第)?\s*\d{1,3}\s*(?:期|巻|部|話)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex PeriodPattern();

    [GeneratedRegex(@"^(?:19|20)\d{2}[-_.]?\d{2}[-_.]?\d{2}\s*[ _　\-]\s*\S")]
    private static partial Regex EventPattern();

    [GeneratedRegex(@"^[@_\-\s]+")]
    private static partial Regex LeadingMarks();

    [GeneratedRegex(@"^\d{1,3}[_\-.\s]+")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"\s*\(?\d*\)?$")]
    private static partial Regex TrailingNumber();
}
