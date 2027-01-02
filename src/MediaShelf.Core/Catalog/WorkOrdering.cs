using MediaShelf.Core.Model;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// 作品の一覧の並び（2026-11-20 ユーザー指摘「ギャラリーの名前での並び順などがエクスプローラーの並び方と一致しない」）。
/// エクスプローラーと同じく、フォルダーの作品が先（ファイル・ファイルの束は後）、次に名前（ファイル名・フォルダー名。拡張子も含む）を <see cref="ExplorerOrder"/> で比べる。
/// 前はタイトル（名前から作者・日付などを除いた表示用の名前）の自然順（文字コードの順）だったので、「[サークル] …」のような名前や、かな・漢字の並びが
/// エクスプローラーと違っていた。ローマ字の名前に日本語の題名を出す作品（<see cref="NameOf"/>）は、画面に出る題名の位置に並べる。名前が同じなら場所、それでも同じなら ID の順（いつも同じ並びにする。起動のキャッシュと DB の一覧をバイト列で比べるため）。
/// 並べ替えの「名前」はこの並び、ほかの並べ方も同じ値ならこの並び（ShellViewModel.Sort）。
/// </summary>
public static class WorkOrdering
{
    public static readonly IComparer<WorkSummary> Comparer = Comparer<WorkSummary>.Create(Compare);

    /// <summary>エクスプローラーと同じくフォルダーが先: フォルダーの作品は 0、ファイル・ファイルの束は 1。</summary>
    public static int FolderRank(WorkSummary work) => work.Unit == WorkUnit.Folder ? 0 : 1;

    /// <summary>
    /// 画面に出し、並べるのに使う名前。場所のいちばん下の名前（拡張子つき）そのもので、ドライブのいちばん上などで名前がなければタイトル。
    /// 名前に日本語がなく（ローマ字・番号だけ）、調べるか手で付けた日本語の題名があれば、その題名（ファイルなら拡張子を付ける。
    /// 2027-01-02 ユーザー希望「商業誌がローマ字になってると思うんだけど日本語名にしてくんない？」。ファイルの名前は変えない）。
    /// </summary>
    public static ReadOnlySpan<char> NameOf(WorkSummary work)
    {
        var name = FileNameOf(work);
        if (name.IsEmpty)
            return work.Title;
        if (HasJapanese(name) || !HasJapanese(work.Title))
            return name;
        return work.Unit == WorkUnit.File ? string.Concat(work.Title, Path.GetExtension(name)) : work.Title;
    }

    /// <summary>ファイル・フォルダーの名前そのもの（拡張子つき。なければ空）。</summary>
    public static ReadOnlySpan<char> FileNameOf(WorkSummary work) => Path.GetFileName(work.SourcePath.AsSpan().TrimEnd('\\'));

    /// <summary>かな・漢字があるか（記号と全角の英数字は数えない）。</summary>
    private static bool HasJapanese(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (c is >= '\u3041' and <= '\u3096' or >= '\u30A1' and <= '\u30FA' or >= '\uFF66' and <= '\uFF9D' or >= '\u3400' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF')
                return true;
        return false;
    }

    public static int Compare(WorkSummary? a, WorkSummary? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;
        var byRank = FolderRank(a).CompareTo(FolderRank(b));
        if (byRank != 0)
            return byRank;
        var byName = ExplorerOrder.Compare(NameOf(a), NameOf(b));
        return byName != 0 ? byName : Tie(a, b);
    }

    /// <summary>
    /// 並べる（並べ替えのキーを 1 件 1 回だけ作ってから並べる。比べるたびに作ると 15 万件で 0.5 秒かかるところ、0.1 秒ほど）。
    /// </summary>
    public static void Sort(List<WorkSummary> works)
    {
        if (works.Count < 2)
            return;
        if (!ExplorerOrder.IsAvailable)
        {
            works.Sort(Comparer);
            return;
        }
        var keys = new byte[works.Count][];
        if (works.Count >= 4_096)
            Parallel.For(0, works.Count, i => keys[i] = ExplorerOrder.KeyOf(NameOf(works[i])));
        else
        {
            for (var i = 0; i < works.Count; i++)
                keys[i] = ExplorerOrder.KeyOf(NameOf(works[i]));
        }
        var order = new int[works.Count];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;
        Array.Sort(order, (x, y) =>
        {
            var (a, b) = (works[x], works[y]);
            var byRank = FolderRank(a).CompareTo(FolderRank(b));
            if (byRank != 0)
                return byRank;
            var byName = ExplorerOrder.CompareKeys(keys[x], NameOf(a), keys[y], NameOf(b));
            return byName != 0 ? byName : Tie(a, b);
        });
        var sorted = new WorkSummary[works.Count];
        for (var i = 0; i < order.Length; i++)
            sorted[i] = works[order[i]];
        works.Clear();
        works.AddRange(sorted);
    }

    /// <summary>名前が同じとき: 場所のコードの順、それでも同じなら ID の順。</summary>
    private static int Tie(WorkSummary a, WorkSummary b) =>
        string.CompareOrdinal(a.SourcePath, b.SourcePath) is var c && c != 0 ? Math.Sign(c) : Math.Sign(string.CompareOrdinal(a.Id, b.Id));
}
