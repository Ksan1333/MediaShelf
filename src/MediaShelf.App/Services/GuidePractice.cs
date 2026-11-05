using System.IO;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Services;

/// <summary>練習の木の 1 項目（フォルダーかファイル）。</summary>
public sealed class PracticeNode(string name, bool isFolder)
{
    public string Name { get; internal set; } = name;

    public bool IsFolder { get; } = isFolder;

    public PracticeNode? Parent { get; internal set; }

    public List<PracticeNode> Children { get; } = [];

    /// <summary>このフォルダーに直接付けた扱い（null なら親から受け継ぐ）。</summary>
    public FolderHandling? Handling { get; internal set; }

    /// <summary>ライブラリの一番上からのパス（一番上は ""）。</summary>
    public string Path => Parent is null ? "" : Parent.Parent is null ? Name : Parent.Path + "\\" + Name;

    public IEnumerable<PracticeNode> SelfAndDescendants() => Children.SelectMany(c => c.SelfAndDescendants()).Prepend(this);

    public bool IsSelfOrAncestorOf(PracticeNode node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current == this)
                return true;
        }
        return false;
    }

    internal PracticeNode Add(PracticeNode child)
    {
        child.Parent = this;
        Children.Add(child);
        return child;
    }
}

/// <summary>練習の題（ガイドの章ごと。v0.45.0）。</summary>
public enum PracticeTopic
{
    /// <summary>3 章 フォルダー構成。</summary>
    Structure,
    /// <summary>5 章 受信箱で仕分ける。</summary>
    Inbox,
    /// <summary>8 章 保管とぼかし。</summary>
    Keep,
}

/// <summary>「やってみよう」の 1 段。Done はいまの木で済んでいるか。Tip は済んだあとに出す、アプリでの同じ操作。</summary>
public sealed record PracticeMission(string Title, string Hint, string Tip, Func<GuidePractice, bool> Done);

/// <summary>
/// ガイドの「画面で試す」（v0.43.0。2026-10-30 ユーザー希望: エクスプローラーのような画面で、フォルダー構成と保管の操作を架空のデータで実際に試せるように）。
/// 架空のライブラリの木をメモリの中にだけ持つ（本物のファイルは作らず、触れない）。操作はアプリと同じ決まりで検査する:
/// 同じ名前は上書きしない、使えない文字は拒む、保管のフォルダーの中は名前の変更・移動・削除をしない（保管へ入れるのはよい）。
/// </summary>
public sealed class GuidePractice
{
    public const string InboxName = "@inbox";

    public const string NewManga = "架空のまんが 第3巻.zip";

    public const string NewMangaRenamed = "202403 架空のまんが 第3巻.zip";

    public const string AuthorFolder = @"30_manga\架空作者 (架空サークル)";

    public const string Junk = "ダウンロード中.tmp";

    private readonly HashSet<string> _visited = new(StringComparer.OrdinalIgnoreCase);

    private GuidePractice(PracticeNode root)
    {
        Root = root;
        _visited.Add("");
    }

    public PracticeNode Root { get; }

    /// <summary>ごみ箱へ移した項目（元の場所のパス）。</summary>
    public List<string> Trash { get; } = [];

    /// <summary>保管のフォルダーの中で名前の変更・移動・削除をしようとして止められたか（6 段目）。</summary>
    public bool WasBlockedByKeep { get; private set; }

    /// <summary>
    /// 章ごとの練習の課題（v0.45.0。2026-10-30 ユーザー指摘: 章ごとに同じ練習を開くと同じ操作を何度もすることになる → 章ごとに別の練習）。
    /// </summary>
    public static IReadOnlyList<PracticeMission> MissionsFor(PracticeTopic topic) => topic switch
    {
        PracticeTopic.Structure => StructureMissions,
        PracticeTopic.Keep => KeepMissions,
        _ => InboxMissions,
    };

    /// <summary>3 章「フォルダー構成」: 媒体 → 作者 → 作品の順にたどり、上へ戻る。</summary>
    public static IReadOnlyList<PracticeMission> StructureMissions { get; } =
    [
        new("媒体のフォルダー「30_manga」を開く",
            "左の木か一覧で「30_manga」をダブルクリックします。1 段目は媒体（動画・アニメ・マンガ…）で分けます。",
            "番号は 10 刻みなので、あとから「35_同人誌」のように間に足せます。",
            p => p.HasVisited("30_manga")),
        new("作者のフォルダー「架空作者 (架空サークル)」を開く",
            "2 段目は作者・シリーズのフォルダーです。「作者 (サークル)」の形にします。",
            "アプリの移動先プリセットで「作者ごとに小分け」にすると、このフォルダーを自動で作って移します。",
            p => p.HasVisited(AuthorFolder)),
        new("「上へ」でライブラリの一番上に戻る",
            "上の「↑」か Backspace を 2 回押します。場所の帯の「ライブラリ」を押しても戻れます。",
            "アプリのフォルダー画面も同じ操作です（Alt+← で戻る、Backspace で上へ）。",
            p => p.HasVisited(AuthorFolder) && p.CurrentPath.Length == 0),
    ];

    /// <summary>5 章「受信箱で仕分ける」: 受信箱を開き、作品を作者のフォルダーへ移し、名前を直し、要らないものを捨てる。</summary>
    public static IReadOnlyList<PracticeMission> InboxMissions { get; } =
    [
        new("受信箱「@inbox」を開く",
            "左の木か一覧で「@inbox」をダブルクリックします。新しく手に入れたものは、まずここに入れます。",
            "アプリでは、サイドバーの「受信箱」に、ここにある確かめていない作品が出ます。",
            p => p.HasVisited(InboxName)),
        new($"「{NewManga}」を作者のフォルダーへ移す",
            "ファイルを左の木の「30_manga › 架空作者 (架空サークル)」へドラッグします（右クリックの「移動先」でも移せます）。",
            "アプリでは、受信箱で移動先プリセットの番号（1〜9）を押すと、計画に積んでから移せます。",
            p => p.Find(AuthorFolder)?.Children.Any(c => c.Name.Contains("第3巻", StringComparison.Ordinal)) == true),
        new($"名前を「{NewMangaRenamed}」にする",
            "移したファイルを選んで F2（右クリックの「名前の変更」）を押し、頭に年月「202403 」を付けます。",
            "アプリでも、作品を右クリックの「名前の変更」（F2）で直せます。前の名前は覚えていて、「前の名前に戻す」で戻せます。",
            p => p.Find(AuthorFolder + "\\" + NewMangaRenamed) is not null),
        new($"要らない「{Junk}」をごみ箱へ",
            "「@inbox」の中のファイルを選んで Delete を押します（右クリックの「ごみ箱へ」でも）。",
            "アプリでの削除も、そのドライブのごみ箱へ移すだけです。本当に消すのはごみ箱から行います。",
            p => p.Trash.Any(t => t.EndsWith(Junk, StringComparison.Ordinal))),
    ];

    /// <summary>8 章「保管とぼかし」: 保管にする → 中の変更が止められる → 保管へ入れるのはできる。</summary>
    public static IReadOnlyList<PracticeMission> KeepMissions { get; } =
    [
        new("「30_manga」を保管にする",
            "「30_manga」を右クリックし、「扱い › 保管」を選びます。中のフォルダーとファイルも保管になります。",
            "アプリでも、フォルダー画面でフォルダーを右クリックし「扱い」で決めます。",
            p => p.Find("30_manga") is { } manga && p.HandlingOf(manga) == FolderHandling.Keep),
        new("保管の中のファイルの名前を変えてみる",
            "保管にした「30_manga」の中のファイルで、名前の変更か削除をしてみます。止められるのが正しい動きです。",
            "保管にしたものは、アプリから名前の変更・移動・削除をしません。整理を終えたものを守るための扱いです。",
            p => p.WasBlockedByKeep),
        new($"受信箱の「{NewManga}」を、保管の作者のフォルダーへ入れる",
            "「@inbox」を開き、ファイルを木の「架空作者 (架空サークル)」へドラッグします。保管へ入れることはできます。",
            "保管は「中を変えない」扱いです。新しいものを入れるのは止めません。",
            p => p.Find(AuthorFolder)?.Children.Any(c => c.Name.Contains("第3巻", StringComparison.Ordinal)) == true
                && p.Find("30_manga") is { } manga && p.HandlingOf(manga) == FolderHandling.Keep),
    ];

    /// <summary>架空のライブラリ（F-A の構成）。</summary>
    public static GuidePractice CreateSample()
    {
        var root = new PracticeNode("ライブラリ", true) { Handling = FolderHandling.Organize };
        var inbox = root.Add(new PracticeNode(InboxName, true) { Handling = FolderHandling.Inbox });
        inbox.Add(new PracticeNode(NewManga, false));
        inbox.Add(new PracticeNode("20240301 - 架空の旅行記 [abcDEF12345].mp4", false));
        inbox.Add(new PracticeNode(Junk, false));
        root.Add(new PracticeNode("10_video", true)).Add(new PracticeNode("架空作者 - 架空の動画.mp4", false));
        var anime = root.Add(new PracticeNode("20_anime", true)).Add(new PracticeNode("架空アニメ", true));
        anime.Add(new PracticeNode("架空アニメ - 01.mkv", false));
        anime.Add(new PracticeNode("架空アニメ - 02.mkv", false));
        var author = root.Add(new PracticeNode("30_manga", true)).Add(new PracticeNode("架空作者 (架空サークル)", true));
        author.Add(new PracticeNode("202401 架空のまんが 第1巻.zip", false));
        author.Add(new PracticeNode("202402 架空のまんが 第2巻.zip", false));
        var voice = root.Add(new PracticeNode("40_voice", true)).Add(new PracticeNode("[RJ01234567] 架空の音声作品", true));
        voice.Add(new PracticeNode("01 はじまり.mp3", false));
        voice.Add(new PracticeNode("02 おわり.mp3", false));
        root.Add(new PracticeNode("50_game", true)).Add(new PracticeNode("架空のゲーム [RJ01234568] v1.0", true)).Add(new PracticeNode("Game.exe", false));
        root.Add(new PracticeNode("60_picture", true));
        root.Add(new PracticeNode("70_youtube", true));
        root.Add(new PracticeNode("90_other", true));
        return new GuidePractice(root);
    }

    public bool HasVisited(string path) => _visited.Contains(path);

    /// <summary>今開いているフォルダーのパス（"" は一番上）。</summary>
    public string CurrentPath { get; private set; } = "";

    /// <summary>フォルダーを開いた（1 段目の判定に使う）。</summary>
    public void Visit(PracticeNode folder)
    {
        _visited.Add(folder.Path);
        CurrentPath = folder.Path;
    }

    /// <summary>パス（"30_manga\作者" など）の項目。なければ null。"" は一番上。</summary>
    public PracticeNode? Find(string path)
    {
        var node = Root;
        foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node.Children.FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase));
            if (node is null)
                return null;
        }
        return node;
    }

    /// <summary>扱い（自分か、いちばん近い親に付けた値）。</summary>
    public FolderHandling HandlingOf(PracticeNode node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current.Handling is { } handling)
                return handling;
        }
        return FolderHandling.Organize;
    }

    /// <summary>扱いがどこから来たか（自分に付けたなら自分）。</summary>
    public PracticeNode HandlingFrom(PracticeNode node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current.Handling is not null)
                return current;
        }
        return Root;
    }

    public string? Rename(PracticeNode node, string newName)
    {
        if (node.Parent is null)
            return "ライブラリの一番上の名前は変えられません";
        if (KeptReason(node) is { } kept)
            return kept;
        var name = newName.Trim();
        if (NameError(name) is { } error)
            return error;
        if (name == node.Name)
            return "今と同じ名前です";
        if (node.Parent.Children.Any(c => c != node && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            return $"同じフォルダーに「{name}」があります（上書きしません）";
        node.Name = name;
        return null;
    }

    public string? Move(PracticeNode node, PracticeNode target)
    {
        if (node.Parent is null)
            return "ライブラリの一番上は移せません";
        if (!target.IsFolder)
            return "移動先はフォルダーにしてください";
        if (KeptReason(node) is { } kept)
            return kept;
        if (node.Parent == target)
            return "すでにこのフォルダーにあります";
        if (node.IsSelfOrAncestorOf(target))
            return "フォルダーを自分の中へは移せません";
        if (target.Children.Any(c => string.Equals(c.Name, node.Name, StringComparison.OrdinalIgnoreCase)))
            return $"移動先に「{node.Name}」があります（上書きしません）";
        node.Parent.Children.Remove(node);
        target.Add(node);
        return null;
    }

    /// <summary>ごみ箱へ（練習なので木から外して Trash に残すだけ）。</summary>
    public string? Delete(PracticeNode node)
    {
        if (node.Parent is null)
            return "ライブラリの一番上は消せません";
        if (KeptReason(node) is { } kept)
            return kept;
        Trash.Add(node.Path);
        node.Parent.Children.Remove(node);
        node.Parent = null;
        return null;
    }

    /// <summary>フォルダーの扱いを決める（null は親に従う）。保管のフォルダーにも付け直せる（アプリと同じ）。</summary>
    public string? SetHandling(PracticeNode folder, FolderHandling? handling)
    {
        if (!folder.IsFolder)
            return "扱いはフォルダーに付けます";
        if (folder.Parent is null && handling is null)
            return "ライブラリの一番上には、親がありません";
        folder.Handling = handling;
        return null;
    }

    /// <summary>保管のフォルダーの中なら理由（止めたことも覚える）。</summary>
    private string? KeptReason(PracticeNode node)
    {
        if (HandlingOf(node) != FolderHandling.Keep)
            return null;
        WasBlockedByKeep = true;
        var from = HandlingFrom(node);
        return from == node
            ? $"「{node.Name}」は保管なので、名前の変更・移動・削除はできません（扱いを変えればできます）"
            : $"「{from.Name}」が保管なので、中の項目の名前の変更・移動・削除はできません";
    }

    private static string? NameError(string name)
    {
        if (name.Length == 0)
            return "名前を入力してください";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "名前に使えない文字があります（\\ / : * ? \" < > |）";
        if (name.EndsWith('.') || name.EndsWith(' '))
            return "名前の最後に「.」や空白は使えません";
        return null;
    }
}
