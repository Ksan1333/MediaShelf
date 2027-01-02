namespace MediaShelf.Remote.Shelf;

/// <summary>フォルダーから開いた本。</summary>
/// <param name="Pages">ページの名前。</param>
/// <param name="Version">中身が変わると変わる値（サイズと更新日時）。</param>
/// <param name="Volumes">巻ごとの書庫をまとめた書庫なら、中の巻（ふつうの本は空）。</param>
public sealed record FileBook(IReadOnlyList<string> Pages, string Version, IReadOnlyList<ShelfBookVolume> Volumes);

/// <summary>
/// 公開フォルダーの中の書庫・PDF を、棚に入っていなくても 1 ページずつ読むもの（2026-12-16 ユーザー希望「PCデータを閲覧したい」）。
/// MediaShelf 本体の本の読み方で実装して差し込む。受け取る道は、公開フォルダーの中だと確かめたあとの絶対パス。
/// </summary>
public interface IBookFiles
{
    /// <summary>名前を見て、本として開けるものか（中は読まない）。</summary>
    bool CanOpen(string fileName);

    /// <summary>棚にある作品のファイルなら、その作品の ID（続きから・しおりを棚と同じにする）。なければ null。</summary>
    string? WorkOf(string path);

    /// <summary>棚にある 1 冊（巻ごとの書庫を入れたフォルダー）の中の巻なら、その作品の ID と、読み始めるページ（作品全体での番号）。なければ null。</summary>
    (string WorkId, int Page)? VolumeOf(string path) => null;

    /// <summary>読めるページがなければ null。</summary>
    FileBook? Open(string path);

    /// <summary>1 ページの画像（元のまま。PDF は描いた画像）。なければ null。</summary>
    Task<byte[]?> PageAsync(string path, int index, CancellationToken ct);
}
