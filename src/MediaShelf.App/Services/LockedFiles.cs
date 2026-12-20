using System.IO;

namespace MediaShelf.App.Services;

/// <summary>鍵のかかったコレクションの作品のファイルとフォルダー（フルパス）。</summary>
public sealed class LockedFiles(IReadOnlySet<string> paths)
{
    public static LockedFiles None { get; } = new(new HashSet<string>());

    /// <summary>そのもの、または入っているフォルダーのどれかが、鍵の作品か。</summary>
    public bool Contains(string fullPath)
    {
        if (paths.Count == 0)
            return false;
        for (var path = fullPath; path is { Length: > 0 }; path = Path.GetDirectoryName(path))
            if (paths.Contains(path))
                return true;
        return false;
    }
}
