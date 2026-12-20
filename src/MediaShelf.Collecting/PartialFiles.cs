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
    /// 読めないフォルダー・使用中のファイルは飛ばす。step はフォルダーを 1 つ見るたびに呼ぶ（休む・止めるため）。
    /// </summary>
    public static int Cleanup(IEnumerable<string> folders, DateTime before, Func<string, bool>? keep = null, Action? step = null)
    {
        var limit = before - MinimumAge;
        var deleted = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint, MatchType = MatchType.Simple };
        foreach (var folder in folders.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => Path.GetFullPath(f).TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var places = new Stack<string>([folder]);
            while (places.TryPop(out var place))
            {
                step?.Invoke();
                if (!seen.Add(place))
                    continue; // 保存先が入れ子のとき、同じフォルダーを二度見ない
                List<FileSystemInfo> entries;
                try { entries = [.. new DirectoryInfo(place).EnumerateFileSystemInfos("*", options)]; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var entry in entries)
                {
                    if (entry is DirectoryInfo)
                        places.Push(entry.FullName);
                    else if (entry.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && entry.LastWriteTime < limit && keep?.Invoke(entry.FullName) != true)
                    {
                        try
                        {
                            entry.Delete();
                            deleted++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
        }
        return deleted;
    }
}
