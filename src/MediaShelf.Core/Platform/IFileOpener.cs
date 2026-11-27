namespace MediaShelf.Core.Platform;

public enum OpenResult
{
    Opened,
    NotFound,
    /// <summary>EXE・スクリプト等。「既定のアプリで開く」では実行しない。</summary>
    Blocked,
    Failed,
    /// <summary>
    /// 既定のアプリが MediaShelf 自身なので開かなかった（2026-11-28。アプリ内で開けないファイルを既定のアプリに渡すと、
    /// MediaShelf がまた開いて既定のアプリに渡す…をくり返すため）。「プログラムから開く」でほかのアプリを選んでもらう。
    /// </summary>
    SelfAssociated,
}

/// <summary>ファイルを既定のアプリで、フォルダーをエクスプローラーで開く。ユーザー操作時だけ呼ぶ。</summary>
public interface IFileOpener
{
    OpenResult Open(string fullPath);

    /// <summary>エクスプローラーで親フォルダーを開き、その項目を選んだ状態にする（右クリックの「ファイルの場所を開く」）。</summary>
    OpenResult Reveal(string fullPath);

    /// <summary>エクスプローラーでごみ箱を開く（§5.13「ごみ箱を開く」。完全削除はユーザーがそこで行う）。</summary>
    OpenResult OpenRecycleBin() => OpenResult.Failed;

    /// <summary>「プログラムから開く」の画面を出す（v1.14.0。エクスプローラーから開いたファイルの右クリック）。</summary>
    OpenResult OpenWith(string fullPath) => OpenResult.Failed;

    /// <summary>エクスプローラーと同じプロパティの画面を出す（v1.14.0）。</summary>
    OpenResult ShowProperties(string fullPath) => OpenResult.Failed;
}
