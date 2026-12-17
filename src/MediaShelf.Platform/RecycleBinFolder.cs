using System.Text;
using MediaShelf.Core.Platform;

namespace MediaShelf.Platform;

/// <summary>
/// ドライブのごみ箱のフォルダー（<c>X:\$Recycle.Bin\&lt;SID&gt;</c>）を読み、ごみ箱へ移したものを元の場所へ戻す（2026-11-20「削除の取り消し」）。
/// Windows Vista 以降のごみ箱は、移したもの 1 つごとに、中身（<c>$Rxxxxxx.拡張子</c>。フォルダーならフォルダー）と、
/// 元のパス・移した日時・大きさを書いた情報（<c>$Ixxxxxx.拡張子</c>）を同じフォルダーに置く。エクスプローラーの「元に戻す」も同じく、
/// 中身を元のパスへ移して情報を消す。同じドライブの中の名前の付け替えなので、大きなものでもすぐ済む。
/// </summary>
public static class RecycleBinFolder
{
    /// <summary>情報（$I）の 1 つを読む。形式が違えば null。</summary>
    public static RecycledItem? Read(string infoPath)
    {
        var name = Path.GetFileName(infoPath);
        if (!name.StartsWith("$I", StringComparison.OrdinalIgnoreCase))
            return null;
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(infoPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (bytes.Length < 24)
            return null;
        var version = BitConverter.ToInt64(bytes, 0);
        var size = BitConverter.ToInt64(bytes, 8);
        var time = BitConverter.ToInt64(bytes, 16);
        string path;
        if (version == 1)
        {
            // Vista・7: 260 文字ぶん（520 バイト）の場所に NUL で終わるパス
            path = Encoding.Unicode.GetString(bytes, 24, Math.Min(520, bytes.Length - 24) & ~1);
        }
        else if (version == 2)
        {
            // 8・10・11: 文字数（NUL を含む）のあとにパス
            if (bytes.Length < 28)
                return null;
            var chars = BitConverter.ToInt32(bytes, 24);
            if (chars <= 0 || 28L + (chars * 2L) > bytes.Length)
                return null;
            path = Encoding.Unicode.GetString(bytes, 28, chars * 2);
        }
        else
        {
            return null;
        }
        var end = path.IndexOf('\0');
        if (end >= 0)
            path = path[..end];
        if (path.Length == 0)
            return null;
        DateTime deleted;
        try
        {
            deleted = DateTime.FromFileTimeUtc(time);
        }
        catch (ArgumentOutOfRangeException)
        {
            deleted = DateTime.MinValue;
        }
        var data = Path.Combine(Path.GetDirectoryName(infoPath) ?? "", "$R" + name[2..]);
        return new RecycledItem(infoPath, data, path, deleted, size);
    }

    /// <summary>情報（$I）を書く（2 の形式。テストでごみ箱のフォルダーを作るのに使う）。</summary>
    public static void WriteInfo(string infoPath, string originalPath, DateTime deletedUtc, long size)
    {
        var path = Encoding.Unicode.GetBytes(originalPath + "\0");
        using var stream = File.Create(infoPath);
        using var writer = new BinaryWriter(stream);
        writer.Write(2L);
        writer.Write(size);
        writer.Write(deletedUtc.ToFileTimeUtc());
        writer.Write(path.Length / 2);
        writer.Write(path);
    }

    /// <summary>
    /// ごみ箱のフォルダー bin から、originals（元のフルパス）を元の場所へ戻す。deletedAfterUtc より後に入ったものだけを見て、
    /// 同じパスが何度も入っていれば一番新しいものを戻す。戻したパスと、戻せなかったものの理由（最初の 1 つ）を返す。
    /// </summary>
    public static (IReadOnlyList<string> Restored, string? Error) Restore(string bin, IReadOnlyList<string> originals, DateTime deletedAfterUtc)
    {
        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var original in originals)
            wanted.TryAdd(Normalize(original), original);
        var found = new Dictionary<string, RecycledItem>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count > 0 && Directory.Exists(bin))
        {
            // 情報の名前は元の拡張子を保つので、拡張子で絞ってから読む（ごみ箱に数千あっても、合うものだけ読む）
            var extensions = wanted.Keys.Select(Path.GetExtension).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
            var slack = deletedAfterUtc - TimeSpan.FromSeconds(5); // 情報の更新日時は移した時刻（少しの差は許す）
            foreach (var pattern in extensions.Contains("") ? ["$I*"] : extensions.Select(e => "$I*" + e))
            {
                IEnumerable<FileInfo> infos;
                try
                {
                    infos = new DirectoryInfo(bin).EnumerateFiles(pattern, options).Where(f => f.LastWriteTimeUtc >= slack).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (var info in infos)
                {
                    if (Read(info.FullName) is not { } item || item.DeletedUtc < deletedAfterUtc - TimeSpan.FromSeconds(2))
                        continue;
                    var key = Normalize(item.OriginalPath);
                    if (!wanted.ContainsKey(key) || !(File.Exists(item.DataPath) || Directory.Exists(item.DataPath)))
                        continue;
                    if (!found.TryGetValue(key, out var seen) || item.DeletedUtc > seen.DeletedUtc)
                        found[key] = item;
                }
            }
        }

        var restored = new List<string>();
        string? error = null;
        foreach (var (key, original) in wanted)
        {
            var name = Path.GetFileName(key);
            if (!found.TryGetValue(key, out var item))
            {
                error ??= $"「{name}」がごみ箱に見つかりません";
                continue;
            }
            if (RestoreOne(item, key) is { } failed)
            {
                error ??= failed;
                continue;
            }
            restored.Add(original);
        }
        return (restored, error);
    }

    /// <summary>1 つを original へ戻す（上書きしない）。戻せなければ理由。</summary>
    private static string? RestoreOne(RecycledItem item, string original)
    {
        var name = Path.GetFileName(original);
        if (File.Exists(original) || Directory.Exists(original))
            return $"「{name}」と同じ名前のものが元の場所にあるため、戻しません（上書きしません）";
        try
        {
            if (Path.GetDirectoryName(original) is { Length: > 0 } parent)
                Directory.CreateDirectory(parent); // 入っていたフォルダーも消えていれば作り直す（エクスプローラーと同じ）
            if (Directory.Exists(item.DataPath))
                Directory.Move(item.DataPath, original);
            else
                File.Move(item.DataPath, original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"「{name}」を戻せませんでした: {ex.Message}";
        }
        DeleteInfo(item);
        return null;
    }

    /// <summary>情報（$I）を消す。残っても、ごみ箱の一覧には中身のないものを出さないので困らない。</summary>
    private static void DeleteInfo(RecycledItem item)
    {
        try
        {
            File.Delete(item.InfoPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>ごみ箱のフォルダーに入っているもの（中身のない情報は除く）。</summary>
    public static IReadOnlyList<RecycledItem> List(string bin)
    {
        if (!Directory.Exists(bin))
            return [];
        try
        {
            return [.. Directory.EnumerateFiles(bin, "$I*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }).Select(Read).OfType<RecycledItem>()
                .Where(i => File.Exists(i.DataPath) || Directory.Exists(i.DataPath))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>選んだものを元の場所へ戻す。</summary>
    public static (IReadOnlyList<RecycledItem> Done, string? Error) Restore(IReadOnlyList<RecycledItem> items) => Each(items, i => RestoreOne(i, Normalize(i.OriginalPath)));

    /// <summary>選んだものを完全に消す（戻せない）。</summary>
    public static (IReadOnlyList<RecycledItem> Done, string? Error) Purge(IReadOnlyList<RecycledItem> items) => Each(items, PurgeOne);

    private static (IReadOnlyList<RecycledItem> Done, string? Error) Each(IReadOnlyList<RecycledItem> items, Func<RecycledItem, string?> act)
    {
        var done = new List<RecycledItem>();
        string? error = null;
        foreach (var item in items)
        {
            if (act(item) is { } failed)
                error ??= failed;
            else
                done.Add(item);
        }
        return (done, error);
    }

    private static string? PurgeOne(RecycledItem item)
    {
        // 消してよいのは、情報の隣にある、ごみ箱の名前（$R…）のものだけ
        var name = Path.GetFileName(item.OriginalPath);
        if (!Path.GetFileName(item.DataPath).StartsWith("$R", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(item.DataPath), Path.GetDirectoryName(item.InfoPath), StringComparison.OrdinalIgnoreCase))
            return $"「{name}」はごみ箱のものではないため、消しません";
        try
        {
            if (Directory.Exists(item.DataPath))
            {
                var folder = new DirectoryInfo(item.DataPath);
                if (!folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    // 読み取り専用のファイルがあると消せないので、先に外す（リンクの先には触れない）
                    foreach (var file in folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }))
                        if (file.IsReadOnly)
                            file.IsReadOnly = false;
                }
                folder.Delete(recursive: true);
            }
            else if (File.Exists(item.DataPath))
            {
                File.SetAttributes(item.DataPath, FileAttributes.Normal);
                File.Delete(item.DataPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"「{name}」を消せませんでした: {ex.Message}";
        }
        DeleteInfo(item);
        return null;
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
