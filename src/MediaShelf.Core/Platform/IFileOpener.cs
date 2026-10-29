namespace MediaShelf.Core.Platform;

public enum OpenResult
{
    Opened,
    NotFound,
    /// <summary>EXE・スクリプト等。「既定のアプリで開く」では実行しない。</summary>
    Blocked,
    Failed,
}

/// <summary>ファイルを既定のアプリで、フォルダーをエクスプローラーで開く。ユーザー操作時だけ呼ぶ。</summary>
public interface IFileOpener
{
    OpenResult Open(string fullPath);

    /// <summary>エクスプローラーで親フォルダーを開き、その項目を選んだ状態にする（右クリックの「ファイルの場所を開く」）。</summary>
    OpenResult Reveal(string fullPath);

    /// <summary>エクスプローラーでごみ箱を開く（§5.13「ごみ箱を開く」。完全削除はユーザーがそこで行う）。</summary>
    OpenResult OpenRecycleBin() => OpenResult.Failed;
}
