using System.IO;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>1 曲ずつの音声の作品が並ぶフォルダー。一覧では 1 枚のカードにして、開くと中の曲を並べる（docs/spec/list.md）。</summary>
/// <param name="Folder">ルートからの相対パス。「作品名\mp3」のように分けたフォルダーなら「作品名」。</param>
public sealed record AudioAlbum(string RootId, string Folder)
{
    public string Title => Path.GetFileName(Folder);

    /// <summary>フォルダーの階層のカードと同じ形の鍵。</summary>
    public string Key => $"{RootId}|{Folder}";

    /// <summary>
    /// 作品の入っているフォルダー。1 曲だけの作品でないもの・音楽フォルダーの曲と、作品の名前ではないフォルダー（ルート・作者のフォルダー）は null。
    /// </summary>
    public static AudioAlbum? Of(WorkSummary work)
    {
        if (work is not { Kind: MediaKind.Audio, Unit: WorkUnit.File, Policy.IsMusic: false } || work.RootId.Length == 0 || FileClassifier.Classify(work.SourcePath) != FileCategory.Audio)
            return null;
        var folder = FolderOf(work.SourcePath);
        return folder.Length == 0 || AuthorFolders.NameOf(Path.GetFileName(folder)) is not null ? null : new(work.RootId, folder);
    }

    /// <summary>曲の入っているフォルダー（「mp3」「本編」のような、分けるためのフォルダーは上へたどる）。</summary>
    internal static string FolderOf(string track)
    {
        var folder = Path.GetDirectoryName(track) ?? "";
        while (DlsiteLookup.IsPartName(Path.GetFileName(folder)) && Path.GetDirectoryName(folder) is { Length: > 0 } parent)
            folder = parent;
        return folder;
    }

    public bool IsSame(AudioAlbum? other) => other is not null && RootId == other.RootId && string.Equals(Folder, other.Folder, StringComparison.OrdinalIgnoreCase);
}

/// <summary>フォルダーと、その中の曲（名前の順。どれも 1 曲だけの作品）。</summary>
internal sealed record AlbumTracks(AudioAlbum Album, IReadOnlyList<WorkSummary> Tracks)
{
    /// <summary>フォルダーを開いている間、画面が相手にする作品（最初の曲）。</summary>
    public WorkSummary Lead => Tracks[0];

    public bool Contains(string workId) => Tracks.Any(t => t.Id == workId);
}
