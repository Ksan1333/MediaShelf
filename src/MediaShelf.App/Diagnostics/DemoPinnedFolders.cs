using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Platform;

namespace MediaShelf.App.Diagnostics;

/// <summary>見本の画面のお気に入り（架空のフォルダー。この PC のエクスプローラーのものは読まない）。</summary>
internal sealed class DemoPinnedFolders(string data) : IPinnedFolders
{
    public IReadOnlyList<PinnedFolder> Read() =>
        [.. new[] { "同人誌の置き場", "資料の写真", "聴きかけの音声" }.Select(name => new PinnedFolder(Path.Combine(data, name), name))];

    public bool Set(string path, bool pinned) => false;
}
