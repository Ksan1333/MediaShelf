namespace MediaShelf.Core.Platform;

/// <summary>
/// ごみ箱への移動（§5.13）。アプリの「削除」はこれだけを使い、完全削除はしない。
/// ごみ箱が使えないドライブ（ネットワーク等）では削除を拒否する。
/// </summary>
public interface IRecycleBin
{
    /// <summary>そのパスのドライブでごみ箱が使えるか。使えなければ理由を返す。</summary>
    string? CheckAvailable(string fullPath);

    /// <summary>
    /// bytes の大きさのものを、確認の画面を出さずにそのパスのドライブのごみ箱へ入れられるか（2026-11-23。入らなければ理由）。
    /// ごみ箱の上限より大きいもの・「すぐに削除する」設定のドライブは、Windows が完全に削除するかを聞いてくるので入れない。
    /// </summary>
    string? CheckFits(string fullPath, long bytes) => CheckAvailable(fullPath);

    /// <summary>ごみ箱へ移動する。失敗したら理由を返す（null は成功）。</summary>
    string? MoveToRecycleBin(IReadOnlyList<string> fullPaths);

    /// <summary>
    /// ごみ箱へ移したもの（元のフルパス）を元の場所へ戻す（2026-11-20 ユーザー指摘「削除の取り消しができない」）。
    /// deletedAfterUtc より後にごみ箱へ入ったものだけを探し、同じパスが何度も入っていれば一番新しいものを戻す。
    /// 元の場所に同じ名前のものがあれば上書きしない。戻せなかったものがあれば理由を返す（null はすべて戻せた）。
    /// </summary>
    string? Restore(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc) => "ごみ箱から戻せません";
}
