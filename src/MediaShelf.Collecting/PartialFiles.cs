namespace MediaShelf.Collecting;

/// <summary>
/// 保存の途中で残ったファイル（「タイトル.mp4.part」「.作品ID-1.part」など）の片付け（2026-11-11 ユーザー希望「1 でお願いします」）。
/// アプリを閉じると、ダウンロードの途中のファイルを消す処理が動かずに残る。保存待ちに戻った作品は同じ名前で上書きするが、
/// キャンセル・記録の消去などで取り直さなかった作品のものは残り続けるので、起動したときに保存先から消す。
/// 今書いているもの・少し前まで書いていたもの（別のアプリのダウンロードも含む）は消さない。
/// </summary>
public static class PartialFiles
{
    /// <summary>これより新しく書かれた途中のファイルは消さない（ほかのアプリがまだ書いているかもしれない）。</summary>
    public static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(10);

    /// <summary>
    /// folders の中（下のフォルダーも）の「*.part」のうち、before より前に書かれ、keep が false のものを消す。消した数を返す。
    /// 読めないフォルダー・使用中のファイルは飛ばす。
    /// </summary>
    public static int Cleanup(IEnumerable<string> folders, DateTime before, Func<string, bool>? keep = null, CancellationToken ct = default)
    {
        var limit = before - MinimumAge;
        var deleted = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint, MatchType = MatchType.Simple };
        foreach (var folder in folders.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => Path.GetFullPath(f).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(folder))
                continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.part", options); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!file.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || !seen.Add(file) || keep?.Invoke(file) == true)
                    continue;
                try
                {
                    if (File.GetLastWriteTime(file) >= limit)
                        continue;
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return deleted;
    }
}
