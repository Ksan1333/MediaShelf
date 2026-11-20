namespace MediaShelf.Core.Platform;

/// <summary>
/// ファイル ID を読む（2026-11-20 完全バックアップの改善の段階④）。NTFS のファイル ID は、名前を変えても・同じドライブの中で移しても変わらないので、
/// 前回の完全バックアップで記録した ID が別の場所にあれば、名前を変えた・移したファイルだと分かる（規則 2。FreeFileSync と同じ方式）。
/// </summary>
public interface IFileIdReader
{
    /// <summary>
    /// フォルダーのあるドライブでファイル ID を使えるなら、そのボリュームのシリアル番号。使えない（NTFS でない・読めない）なら null。
    /// FAT・exFAT では、フォルダーを移すとファイル ID が変わるので使わない。
    /// </summary>
    uint? VolumeSerial(string folder);

    /// <summary>フォルダーのすぐ下のファイルの名前 → ファイル ID（下のフォルダーの中は含めない）。読めなければ null。</summary>
    IReadOnlyDictionary<string, long>? ReadFolder(string folder);
}
