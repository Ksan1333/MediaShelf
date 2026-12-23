namespace MediaShelf.Core.Catalog;

/// <summary>まとめ方のチェック（設計 docs/design/media-definitions.md §5。上から順に当てる）。</summary>
[Flags]
public enum GroupingRules
{
    /// <summary>チェックなし = 今の判定（おまかせ。作品フォルダー・ファイル 1 つなど）。</summary>
    None = 0,
    /// <summary>フォルダーが同じ → フォルダー 1 つを 1 作品（深さを選ぶ。D17）。</summary>
    Folder = 1,
    /// <summary>ファイル名が同じで番号だけ違う → 1 作品（フォルダーの形式の名前の型。形式がなければ「名前＋番号」）。</summary>
    NumberedNames = 2,
    /// <summary>ファイル名が同じで拡張子だけ違う → 1 作品（動画と字幕など）。</summary>
    ExtensionSiblings = 4,
}

/// <summary>
/// フォルダーに付けるまとめ方（v0.55.0。D16: まとめ方はメディアではなくフォルダーに持たせる。1 フォルダーに 1 つ。下のフォルダーへ受け継ぐ）。
/// Depth は「フォルダーが同じ」の深さ（D17）。付けたフォルダーから何階層目のフォルダーを 1 作品にするか。<see cref="Leaf"/> は「いちばん下のフォルダーごと」。
/// どのチェックにも当たらないファイルは、ファイル 1 つで 1 作品（ファイルを一覧から落とさないため、いつも当てる）。
/// </summary>
public sealed record FolderGrouping(GroupingRules Rules, int Depth = FolderGrouping.Leaf)
{
    public const int Leaf = 0;

    /// <summary>付けたフォルダーそのものを 1 作品にする深さ（中のフォルダーも全部入れる）。</summary>
    public const int Self = -1;

    public const int MaxDepth = 9;

    /// <summary>今の判定（おまかせ）。親のまとめ方を受け継がない印にもなる。</summary>
    public static FolderGrouping Auto { get; } = new(GroupingRules.None);

    /// <summary>このフォルダーで 1 作品。</summary>
    public static FolderGrouping Whole { get; } = new(GroupingRules.Folder, Self);

    public bool IsAuto => Rules == GroupingRules.None;

    public bool Has(GroupingRules rule) => (Rules & rule) == rule;

    /// <summary>保存用の文字列（"auto" / "folder:2|numbered|siblings" / "folder:leaf" / "folder:self"）。</summary>
    public string ToText()
    {
        if (IsAuto)
            return "auto";
        var parts = new List<string>();
        if (Has(GroupingRules.Folder))
            parts.Add("folder:" + (Depth == Leaf ? "leaf" : Depth == Self ? "self" : Depth.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (Has(GroupingRules.NumberedNames))
            parts.Add("numbered");
        if (Has(GroupingRules.ExtensionSiblings))
            parts.Add("siblings");
        return string.Join('|', parts);
    }

    /// <summary>保存用の文字列を読む（読めないものは null = 設定なし）。</summary>
    public static FolderGrouping? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (text.Trim() == "auto")
            return Auto;
        var rules = GroupingRules.None;
        var depth = Leaf;
        foreach (var part in text.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("folder", StringComparison.Ordinal))
            {
                rules |= GroupingRules.Folder;
                var value = part.Contains(':') ? part[(part.IndexOf(':') + 1)..] : "leaf";
                depth = value == "self" ? Self : int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                    ? Math.Clamp(n, 1, MaxDepth)
                    : Leaf;
            }
            else if (part == "numbered")
            {
                rules |= GroupingRules.NumberedNames;
            }
            else if (part == "siblings")
            {
                rules |= GroupingRules.ExtensionSiblings;
            }
        }
        return new FolderGrouping(rules, rules.HasFlag(GroupingRules.Folder) ? depth : Leaf);
    }

    /// <summary>画面に出す説明（例「フォルダーごと（2 段目）・番号違い」。2026-11-23 ユーザー希望で短く）。</summary>
    public string Describe()
    {
        if (IsAuto)
            return "おまかせ";
        var parts = new List<string>();
        if (Has(GroupingRules.Folder))
            parts.Add(Depth == Leaf ? "フォルダーごと（いちばん下）" : Depth == Self ? "このフォルダーで 1 作品" : $"フォルダーごと（{Depth} 段目）");
        if (Has(GroupingRules.NumberedNames))
            parts.Add("番号違い");
        if (Has(GroupingRules.ExtensionSiblings))
            parts.Add("拡張子違い");
        if (parts.Count == 0)
            parts.Add("ファイルごと");
        return string.Join("・", parts);
    }
}
