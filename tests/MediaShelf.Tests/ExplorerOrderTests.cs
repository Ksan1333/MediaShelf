using System.Runtime.InteropServices;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-20 ユーザー指摘「ギャラリーの名前での並び順などがエクスプローラーの並び方と一致しない」: 名前はエクスプローラーと同じ Windows の比べ方
/// （StrCmpLogicalW と同じ）で並べ、作品はフォルダーが先・ファイル名（拡張子も含む）の順にする。
/// </summary>
public sealed class ExplorerOrderTests
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string x, string y);

    // 記号・数字・全角・かな・漢字・大文字小文字・ハイフンなど（丸数字は数字と混ざると Windows の比べ方の推移律が破れるので、下の別のテストで確かめる）
    private static readonly string[] Names =
    [
        "a", "A", "b", "B", "z", "_a", "-a", "(a)", "[a]", "!a", "#a", "$a", "&a", "'a", "+a", ".a", "@a", "~a", " a",
        "1", "01", "001", "2", "10", "1a", "a1", "a01", "a2", "a10", "a 1", "a-1", "a_1", "a.1", "1.5", "1,000",
        "a.txt", "a (1).txt", "a (2).txt", "a - コピー.txt", "a.jpg", "a1.jpg", "a_1.jpg",
        "Ａ", "ａ", "１", "２", "１０", "＿", "（a）", "Ｂ",
        "あ", "ア", "ｱ", "か", "カ", "が", "ガ", "きゃ", "キャ", "あい", "アイ", "ん", "ン", "ヴ", "ぁ",
        "亜", "阿", "愛", "安", "一", "二", "三", "十", "百", "千", "東京", "日本", "漢字", "新着", "写真", "旅行", "架空",
        "[サークル] 作品", "【告知】", "「題」", "（仮）", "#1", "第1話", "第10話", "第2話", "Vol.1", "vol.10", "Vol.2",
        "2024-01-02", "2024_01_02", "20240102", "★", "☆", "♪", "α", "Ω", "é", "e", "E", "co-op", "coop", "x9", "x09", "x0",
    ];

    [Fact]
    public void AgreesWithExplorer_ForEveryPair()
    {
        foreach (var x in Names)
        {
            foreach (var y in Names)
            {
                var explorer = Math.Sign(StrCmpLogicalW(x, y));
                var ours = ExplorerOrder.Instance.Compare(x, y);
                // エクスプローラーで同じ（大文字小文字だけが違うなど）ものは、いつも同じ順になるようコードの順
                var expected = explorer != 0 ? explorer : Math.Sign(string.CompareOrdinal(x, y));
                Assert.True(expected == ours, $"「{x}」と「{y}」: エクスプローラー {explorer}、ExplorerOrder {ours}");
            }
        }
    }

    [Fact]
    public void Symbols_ThenNumbers_ThenLetters_ThenKana_ThenKanji()
    {
        string[] expected = ["(仮)", "[サークル] 作品", "_下書き", "1話", "2話", "10話", "abc", "ABD", "あ", "カ", "き", "漢字"];
        Assert.Equal(expected, expected.Reverse().Order(ExplorerOrder.Instance));
        // 前の比べ方（文字コードの順）では「_」が英字の後ろ、「10話」が「2話」の前にならないよう数は数として比べていたが、記号とかなの順が違った
        Assert.NotEqual(expected, expected.Reverse().Order(NaturalStringComparer.Instance));
    }

    /// <summary>
    /// Windows の比べ方は、丸数字と数字が混ざると推移律が破れる（「3第」＜「15」＜「②」なのに「3第」＞「②」）。キーで比べるので、
    /// どの順で並べても同じ並びになり、並べた一覧の二分探索で見つかる。
    /// </summary>
    [Fact]
    public void CircledNumbers_StillGiveOneConsistentOrder()
    {
        string[] names = ["3第", "15", "②", "①186", "105abc", "②作品", "2", "⑩", "1", "作品①", "作品2", "作品⑩", "作品10"];
        var sorted = names.Order(ExplorerOrder.Instance).ToList();
        for (var i = 0; i < sorted.Count; i++)
        {
            for (var j = i + 1; j < sorted.Count; j++)
                Assert.True(ExplorerOrder.Instance.Compare(sorted[i], sorted[j]) < 0, $"「{sorted[i]}」と「{sorted[j]}」");
        }
        Assert.Equal(sorted, ExplorerOrder.Sort(names.Reverse(), n => n));
        Assert.All(names, name => Assert.True(sorted.BinarySearch(name, ExplorerOrder.Instance) >= 0, name));
    }

    /// <summary>場所は区切りごとに比べる（フォルダーの木の順: 親が先・中のものは次の兄弟より先）。</summary>
    [Fact]
    public void Paths_AreInFolderTreeOrder()
    {
        string[] paths = [@"a1\x", @"A B", @"A\b10", @"A\B\C", @"A", @"A\b2", @"A\B"];
        Assert.Equal([@"A", @"A\B", @"A\B\C", @"A\b2", @"A\b10", @"A B", @"a1\x"], paths.Order(Comparer<string>.Create(ExplorerOrder.ComparePaths)));
        Assert.Equal(["ルート", "ルート › 2巻", "ルート › 10巻", "ルート › 10巻 › 特典", "ルート2"],
            new[] { "ルート2", "ルート › 10巻 › 特典", "ルート › 10巻", "ルート", "ルート › 2巻" }.Order(Comparer<string>.Create((x, y) => ExplorerOrder.CompareSegments(x, y, " › "))));
    }

    /// <summary>
    /// 作品はフォルダーが先、名前はタイトル（作者・日付などを除いた表示用）ではなくファイル名・フォルダー名（拡張子も含む）。同じ名前なら場所の順。
    /// </summary>
    [Fact]
    public void Works_FoldersFirst_ThenFileNamesWithExtensions()
    {
        static WorkSummary Work(string id, string path, WorkUnit unit, string title) =>
            new(id, "r", path, unit, MediaKind.Image, title, AgeRating.Unrated, false, null, Availability.Online, 0, DateTime.UnixEpoch);
        List<WorkSummary> works =
        [
            Work("1", @"E:\架空\a.jpg", WorkUnit.File, "a"),
            Work("2", @"E:\架空\a (1).jpg", WorkUnit.File, "a (1)"),
            Work("3", @"E:\架空\[B] あ", WorkUnit.Folder, "あ"),
            Work("4", @"E:\架空\[A] ゆ", WorkUnit.Folder, "ゆ"),
            Work("5", @"E:\架空\file10.png", WorkUnit.File, "file10"),
            Work("6", @"E:\架空\file2.png", WorkUnit.File, "file2"),
            Work("7", @"E:\別\a.jpg", WorkUnit.File, "a"),
            Work("8", @"E:\架空\2024-01-02_束", WorkUnit.Group, "束"),
            Work("9", @"E:\架空\Zzz_Romaji", WorkUnit.Folder, "い"), // ローマ字の名前は、画面に出る日本語の題名の位置
        ];
        var byComparer = works.Order(WorkOrdering.Comparer).Select(w => w.Id).ToList();
        WorkOrdering.Sort(works);

        // フォルダー（[A] ゆ・[B] あ・い）→ 2024-01-02_束 → a (1).jpg → a.jpg（E:\別 → E:\架空）→ file2.png → file10.png
        Assert.Equal(["4", "3", "9", "8", "2", "7", "1", "6", "5"], works.Select(w => w.Id));
        Assert.Equal(byComparer, works.Select(w => w.Id));
        Assert.All(works, w => Assert.Equal(works.IndexOf(w), works.BinarySearch(w, WorkOrdering.Comparer)));
    }
}
