namespace MediaShelf.Core.Bundles;

/// <summary>「出さないフォルダー」の候補。</summary>
/// <param name="IsSure">作品ではないと分かっているもの（先に印を付ける）。</param>
public sealed record SkipSuggestion(BundleFolder Folder, bool IsSure, string Why);

/// <summary>名前から、作品ではなさそうなフォルダーを挙げる（消さずに、一覧に出さないだけ）。</summary>
public static class SkipSuggestions
{
    private const int Most = 40;

    public static IReadOnlyList<SkipSuggestion> Find(IEnumerable<BundleFolder> roots)
    {
        var found = new List<SkipSuggestion>();
        foreach (var root in roots)
            Look(root);
        return [.. found.OrderByDescending(s => s.IsSure).ThenByDescending(s => s.Folder.Total).Take(Most)];

        void Look(BundleFolder folder)
        {
            foreach (var child in folder.Folders.Values)
            {
                if (WhyOf(child.Name) is { } why)
                    found.Add(new(child, why.Sure, why.Text));
                if (WhyOf(child.Name) is not { Sure: true })
                    Look(child);
            }
        }
    }

    private static (bool Sure, string Text)? WhyOf(string name)
    {
        var word = FolderNames.Normalize(name).ToLowerInvariant();
        if (word is ".thumbnails" or "thumbnails" or "thumbs" or "@eadir")
            return (true, "写真を早く出すための、縮小した写しです");
        if (word is "$recycle.bin" or "#recycle" or ".trash" or ".trashes" or ".trashed" || word.StartsWith(".trash-", StringComparison.Ordinal))
            return (true, "ごみ箱の中身です");
        if (word is "system volume information" or "found.000" or "lost.dir" or "__macosx" or ".git" or "node_modules" or "cache" or ".cache")
            return (true, "アプリやシステムが使うフォルダーです");
        if (word.StartsWith('.'))
            return (true, "ふだん隠れているフォルダーです");
        word = word.Trim('@', '_', '-', ' ');
        if (word is "tmp" or "temp" or "一時" or "ごみ" or "ゴミ" or "不要" or "削除予定" or "重複" or "backup" or "bak" or "バックアップ" or "控え" or "old")
            return (false, "名前から、置いておくだけのものかもしれません");
        return null;
    }
}
