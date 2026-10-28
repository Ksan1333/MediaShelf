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
}
