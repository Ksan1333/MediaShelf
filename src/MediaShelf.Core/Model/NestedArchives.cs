namespace MediaShelf.Core.Model;

/// <summary>
/// 書庫の中の書庫（巻ごとの書庫をまとめた書庫。ADR 0010。2026-11-28 ユーザー「これを開けない」: 第01〜04巻の RAR を無圧縮で 1 つにまとめた RAR）。
/// 外側の書庫に画像が 1 枚もなく、中に ZIP・RAR・7z があるときだけ、中の書庫を一時フォルダーに取り出して読む（元のファイルは変えない）。
/// 中の書庫の中の書庫は読まない（1 段だけ）。画像の入った書庫は今までどおり（中の書庫は見ない）。
/// </summary>
public static class NestedArchives
{
    /// <summary>
    /// 中の書庫（名前の自然順）。外側に画像が 1 枚でもあれば空（今までどおり画像だけを読む）。
    /// パスワード付きのもの・空のもの・分割された RAR の一部（1 つだけでは中身がそろわない）は入れない。
    /// </summary>
    public static IReadOnlyList<ArchiveItem> InnerOf(IReadOnlyList<ArchiveItem> items)
    {
        if (items.Any(i => FileClassifier.Classify(i.Name) == FileCategory.Image))
            return [];
        return items
            .Where(i => !i.Encrypted && i.Length > 0 && ArchiveFormats.Of(i.Name) != ArchiveFormat.None)
            .OrderBy(i => i.FullName, NaturalStringComparer.Instance)
            .ToList();
    }

    /// <summary>
    /// 圧縮率が異常に高い中の書庫か（展開後が checkFrom を超え、圧縮後の maxRatio 倍を超える。圧縮後の大きさが分からない 7z の中は false。
    /// 7z は書庫全体で見る）。
    /// </summary>
    public static bool IsTooCompressed(ArchiveItem item, long checkFrom, int maxRatio) =>
        item.Length > checkFrom && item.CompressedLength > 0 && item.Length / item.CompressedLength > maxRatio;

    /// <summary>
    /// 中の書庫を target に書き出す（content はその中身。target はまだないこと）。目録の大きさより多く出てくるものは書き出さず
    /// InvalidDataException。書けなければ IOException。失敗したら書きかけのファイルを消す。
    /// </summary>
    public static void Extract(Stream content, ArchiveItem item, string target)
    {
        try
        {
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[1024 * 1024];
            long copied = 0;
            int read;
            while ((read = content.Read(buffer, 0, buffer.Length)) > 0)
            {
                copied += read;
                if (copied > item.Length)
                    throw new InvalidDataException($"「{item.Name}」が目録の大きさより大きいため取り出しません");
                output.Write(buffer, 0, read);
            }
        }
        catch
        {
            ArchiveTemp.TryDeleteFile(target);
            throw;
        }
    }
}

/// <summary>
/// 書庫を読むときの一時フォルダー（ソリッドの書庫の通り過ぎたページ・取り出した中の書庫。ADR 0009・0010）。
/// 開くたびに親の下に別のフォルダーを作り、閉じるときに消す。落ちたときの残りは、次に作るときに古いものから消す。
/// </summary>
public static class ArchiveTemp
{
    /// <summary>一時フォルダーの親（%TEMP%\MediaShelf\archive-pages）。</summary>
    public static string Root { get; } = Path.Combine(Path.GetTempPath(), "MediaShelf", "archive-pages");

    /// <summary>残ったものを消すまでの時間（落ちたときの残り。開いているビューアのものは消さない長さ）。</summary>
    private static readonly TimeSpan Stale = TimeSpan.FromHours(12);

    /// <summary>取り出したあとも残しておくドライブの空き。</summary>
    private const long SpareBytes = 512L * 1024 * 1024;

    /// <summary>root の下に新しいフォルダーを作る（その前に古い残りを消す）。作れなければ IOException など。</summary>
    public static string NewFolder(string root)
    {
        Directory.CreateDirectory(root);
        RemoveStale(root);
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>落ちたときなどに残った古いフォルダーを消す（消せなければそのまま）。</summary>
    public static void RemoveStale(string root)
    {
        try
        {
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
            {
                if (DateTime.UtcNow - folder.LastWriteTimeUtc <= Stale)
                    continue;
                try
                {
                    folder.Delete(recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// folder のドライブに bytes を書くと空きが足りなくなると分かったとき true（少し残す）。空きを調べられなければ false（書くときの失敗で止める）。
    /// </summary>
    public static bool LacksSpace(string folder, long bytes)
    {
        try
        {
            var drive = Path.GetPathRoot(Path.GetFullPath(folder));
            return !string.IsNullOrEmpty(drive) && new DriveInfo(drive).AvailableFreeSpace < bytes + SpareBytes;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>フォルダーを中身ごと消す（消せなければ、次に作るときに古いものとして消す）。</summary>
    public static void TryDeleteFolder(string? folder)
    {
        if (folder is null)
            return;
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void TryDeleteFile(string? file)
    {
        if (file is null)
            return;
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
