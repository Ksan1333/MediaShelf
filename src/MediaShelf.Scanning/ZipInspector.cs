using MediaShelf.Core.Model;

namespace MediaShelf.Scanning;

public interface IZipInspector
{
    /// <summary>読めない書庫は例外を投げる（InvalidDataException・IOException など）。</summary>
    ZipSummary Inspect(string fullPath);

    /// <summary>フォルダーを読み終えた（途中でやめたときも）。覚えたものを書いておくところ。</summary>
    void Completed()
    {
    }
}

/// <summary>
/// 書庫の目録からファイル名だけを読む。中身は展開・実行しない。
/// ZIP は中央ディレクトリ（UTF-8 の印のない名前は Shift_JIS）、RAR・7z は SharpCompress で目録を読む（2026-11-28。ADR 0009）。
/// 画像がなく書庫が入った書庫（巻ごとの書庫をまとめたもの）だけは、名前の自然順で最初の中の書庫を一時フォルダーに取り出して目録を読み、
/// すぐ消す（<see cref="ZipSummary.Inner"/>。ADR 0010）。
/// 結果はファイルの場所・大きさ・更新日時といっしょに覚え、変わっていない書庫は開き直さない（<see cref="ArchiveMemory"/>。rar の目録は 1 ページごとに
/// 頭出しが要り、HDD では千個で何分もかかる）。cacheFile を渡すと、次の起動でも使う。
/// </summary>
public sealed class ZipInspector(string? tempRoot = null, string? cacheFile = null) : IZipInspector
{
    /// <summary>走査で取り出す中の書庫の大きさの上限（これより大きい巻は中を見ない）。</summary>
    private const long MaxInnerBytes = 2L * 1024 * 1024 * 1024;

    // 展開爆弾の見分け（ビューアの ReadingLimits と同じ値。走査はビューアの部品を参照しないので写す）
    private const long RatioCheckFrom = 16L * 1024 * 1024;
    private const int MaxCompressionRatio = 100;

    private readonly string _tempRoot = tempRoot ?? ArchiveTemp.Root;
    private readonly ArchiveMemory _memory = new(cacheFile);

    private int _reads, _innerReads;

    /// <summary>書庫を開いて目録を読んだ回数（覚えた結果を使ったときは数えない。診断・テスト用）。</summary>
    public int Reads => Volatile.Read(ref _reads);

    /// <summary>中の書庫を取り出して目録を読んだ回数（覚えた結果を使ったときは数えない。診断・テスト用）。</summary>
    public int InnerReads => Volatile.Read(ref _innerReads);

    public ZipSummary Inspect(string fullPath)
    {
        var file = new FileInfo(fullPath);
        var (length, modified) = (file.Length, file.LastWriteTimeUtc); // 読む前の値。読んでいる間に変わったら、次は違うものとして読み直す
        if (_memory.Find(fullPath, length, modified) is { } remembered)
            return remembered;
        Interlocked.Increment(ref _reads);
        var (summary, archives) = InspectFlat(fullPath);
        // 画像がなく書庫が入っている: 巻ごとの書庫をまとめたものかもしれないので、最初の巻の中を見る
        if (summary.Images == 0 && archives > 0)
        {
            var (inner, isSure) = InspectInner(fullPath, length);
            summary = summary with { Inner = inner };
            if (!isSure)
                return summary; // ディスク・一時フォルダーの失敗（覚えない。次の走査でまた見る）
        }
        _memory.Remember(fullPath, length, modified, summary);
        return summary;
    }

    public void Completed() => _memory.Save();

    /// <summary>書庫の目録の内訳と、中の書庫（名前で）の数。</summary>
    private static (ZipSummary Summary, int Archives) InspectFlat(string fullPath)
    {
        if (ArchiveFormats.Of(fullPath) == ArchiveFormat.Zip)
        {
            try
            {
                using var archive = ZipNames.OpenRead(fullPath);
                return Summarize(archive.Entries.Where(e => !ZipNames.IsDirectory(e)).Select(e => (e.FullName, e.Name)));
            }
            catch (InvalidDataException) when (ArchiveFormats.Detect(fullPath) != ArchiveFormat.Zip)
            {
                // 名前は .zip・.cbz でも中身が RAR・7z のもの（下で読み直す）
            }
        }
        using var reader = ArchiveReader.Open(fullPath);
        return Summarize(reader.Items.Select(i => (i.FullName, i.Name)));
    }

    /// <summary>
    /// 名前の自然順で最初の、読める中の書庫の内訳（壊れた巻は飛ばして 3 つ目まで見る。中の書庫の中の書庫は見ない）。
    /// 中の書庫がない・読めない・大きすぎる・展開爆弾のときは null。
    /// 外側の書庫は読めることが分かっているので、ここでの失敗は投げない（今までどおりの分け方になる）。
    /// IsSure は、もう一度見ても同じになるか（ディスクや空きの都合で見られなかったときは false）。
    /// </summary>
    private (ZipSummary? Inner, bool IsSure) InspectInner(string fullPath, long length)
    {
        string? folder = null;
        try
        {
            ZipSummary? result = null;
            using (var outer = ArchiveReader.Open(fullPath))
            {
                var total = outer.Items.Sum(i => i.Length);
                var bomb = outer.Format != ArchiveFormat.Zip && total > RatioCheckFrom && total / Math.Max(1, length) > MaxCompressionRatio;
                var tried = 0;
                foreach (var inner in NestedArchives.InnerOf(outer.Items).Take(bomb ? 0 : 3))
                {
                    tried++;
                    // 無圧縮で入った ZIP の巻は、取り出さずに目録を読む（まとめた ZIP。ADR 0015。前は 1 つ調べるのに 2 分かかることがあった）
                    using (var direct = NestedArchives.OpenInPlace(fullPath, outer, inner))
                    {
                        if (direct is not null)
                        {
                            result = Summarize(direct.Items.Select(i => (i.FullName, i.Name))).Summary;
                            break;
                        }
                    }
                    if (inner.Length > MaxInnerBytes || NestedArchives.IsTooCompressed(inner, RatioCheckFrom, MaxCompressionRatio))
                        continue;
                    folder ??= ArchiveTemp.NewFolder(_tempRoot);
                    if (ArchiveTemp.LacksSpace(folder, inner.Length))
                        return (null, false); // 空きが足りない
                    var target = Path.Combine(folder, $"{tried}{Path.GetExtension(inner.Name).ToLowerInvariant()}");
                    Interlocked.Increment(ref _innerReads);
                    try
                    {
                        using (var content = outer.OpenItem(inner))
                            NestedArchives.Extract(content, inner, target);
                        result = InspectFlat(target).Summary;
                        break;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        // 壊れた巻・パスワード付きの巻は飛ばして、次の巻を見る
                    }
                }
            }
            return (result, true); // 読めなかったときも同じ（ファイルが変わらなければ）
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            return (null, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, false);
        }
        finally
        {
            ArchiveTemp.TryDeleteFolder(folder);
        }
    }

    private static (ZipSummary Summary, int Archives) Summarize(IEnumerable<(string FullName, string Name)> files)
    {
        int total = 0, images = 0, executables = 0, audio = 0, video = 0, pdf = 0, archives = 0;
        string? root = null;
        var sameRoot = true;
        foreach (var (fullName, fileName) in files)
        {
            total++;
            var name = fullName.Replace('\\', '/');
            var top = name.IndexOf('/') is var slash and > 0 ? name[..slash] : null;
            if (top is null || (root is not null && !string.Equals(root, top, StringComparison.OrdinalIgnoreCase)))
                sameRoot = false;
            root ??= top;
            switch (FileClassifier.Classify(fileName))
            {
                case FileCategory.Image: images++; break;
                case FileCategory.Executable: executables++; break;
                case FileCategory.Audio: audio++; break;
                case FileCategory.Video: video++; break;
                case FileCategory.Pdf: pdf++; break;
            }
            if (ArchiveFormats.Of(fileName) != ArchiveFormat.None)
                archives++;
        }
        return (new ZipSummary(total, images, executables, audio, video, pdf, sameRoot ? root : null), archives);
    }
}
