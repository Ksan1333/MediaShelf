namespace MediaShelf.Remote.Shelf;

/// <summary>PC が保存した、コミケのお役立ち情報（2026-12-23）。中身は PC の画面と同じ JSON のファイルで、そのまま渡す。</summary>
public interface IEventGuide
{
    /// <summary>目次（ページの並び・更新日・版）。まだ読んでいなければ null。</summary>
    byte[]? Index();

    /// <summary>ページ 1 つ。知らない名前なら null。</summary>
    byte[]? Page(string slug);

    /// <summary>絵のファイル（中身から種類を見分ける。名前は、絵の URL の SHA-256 の先頭 40 文字）。</summary>
    string? PictureFile(string name);
}
