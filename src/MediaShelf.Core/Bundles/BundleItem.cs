using MediaShelf.Core.Model;

namespace MediaShelf.Core.Bundles;

/// <summary>まとまりを決めるときに見る 1 作品。</summary>
/// <param name="Source">入れたフォルダーの番号（<see cref="BundleTree.Build"/> に渡した順）。</param>
/// <param name="Folder">入れたフォルダーからの道筋（すぐ下なら空）。</param>
/// <param name="Name">拡張子のない名前。</param>
/// <param name="Date">撮った日か、ファイルの日付。</param>
/// <param name="IsShot">Date が撮った日か。</param>
/// <param name="Tag">呼ぶ側の持ち物（作品など）。</param>
public sealed record BundleItem(int Source, IReadOnlyList<string> Folder, string Name, MediaKind Kind, WorkUnit Unit, DateTime Date,
    bool IsShot = false, long SizeBytes = 0, object? Tag = null);

/// <summary>作品の入っているフォルダー（下の階層も含む木）。</summary>
public sealed class BundleFolder(string name, string path, BundleFolder? parent)
{
    public string Name { get; } = name;

    /// <summary>PC のパス。</summary>
    public string Path { get; } = path;

    public BundleFolder? Parent { get; } = parent;

    /// <summary>入れたフォルダーが 0。</summary>
    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;

    public Dictionary<string, BundleFolder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>じかに入っている作品。</summary>
    public List<BundleItem> Items { get; } = [];

    /// <summary>下の階層も含めた作品の数。</summary>
    public int Total { get; internal set; }

    public IEnumerable<BundleItem> AllItems() => Items.Concat(Folders.Values.SelectMany(f => f.AllItems()));

    public IEnumerable<BundleFolder> Below() => Folders.Values.SelectMany(f => f.Below().Prepend(f));
}

/// <summary>入れたフォルダーごとの木。</summary>
public static class BundleTree
{
    /// <param name="sources">入れたフォルダーのパス。</param>
    /// <param name="skipped">出さないフォルダーのパス（中も出さない）。</param>
    public static IReadOnlyList<BundleFolder> Build(IReadOnlyList<string> sources, IEnumerable<BundleItem> items, IReadOnlySet<string>? skipped = null)
    {
        var roots = sources.Select(s => new BundleFolder(LastName(s), s, null)).ToList();
        var skip = skipped ?? new HashSet<string>();
        var hidden = new Dictionary<BundleFolder, bool>();
        foreach (var item in items)
        {
            var at = roots[item.Source];
            var path = new List<BundleFolder> { at };
            foreach (var name in item.Folder)
            {
                if (!at.Folders.TryGetValue(name, out var next))
                    at.Folders[name] = next = new BundleFolder(name, System.IO.Path.Combine(at.Path, name), at);
                path.Add(at = next);
            }
            if (path.Any(Hidden))
                continue;
            at.Items.Add(item);
            foreach (var folder in path)
                folder.Total++;
        }
        foreach (var root in roots)
            DropEmpty(root);
        return roots;

        bool Hidden(BundleFolder folder)
        {
            if (!hidden.TryGetValue(folder, out var value))
                hidden[folder] = value = skip.Contains(folder.Path);
            return value;
        }

        static void DropEmpty(BundleFolder folder)
        {
            foreach (var (name, child) in folder.Folders.ToList())
            {
                if (child.Total == 0)
                    folder.Folders.Remove(name);
                else
                    DropEmpty(child);
            }
        }
    }

    private static string LastName(string path) =>
        System.IO.Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path;
}
