namespace MediaShelf.Core.Platform;

/// <summary>
/// ごみ箱への移動（§5.13）。アプリの「削除」はこれだけを使い、完全削除はしない。
/// ごみ箱が使えないドライブ（ネットワーク等）では削除を拒否する。
/// </summary>
public interface IRecycleBin
{
    /// <summary>そのパスのドライブでごみ箱が使えるか。使えなければ理由を返す。</summary>
    string? CheckAvailable(string fullPath);

    /// <summary>ごみ箱へ移動する。失敗したら理由を返す（null は成功）。</summary>
    string? MoveToRecycleBin(IReadOnlyList<string> fullPaths);
}
