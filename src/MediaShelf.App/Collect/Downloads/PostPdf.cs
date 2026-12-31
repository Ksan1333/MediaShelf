using System.IO;
using System.IO.Compression;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Reading;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 保存した 1 つの投稿（hitomi.la・nhentai の作品・Pawchive の投稿）を 1 つの PDF にまとめる
/// （2026-12-16 ユーザー希望「pdfにそろえよう。これは設定から有効にした人だけの機能にしよう。デフォルトではオフ」）。
/// できた PDF を開けると確かめるまで、元のファイルには触らない。どれも画面のスレッドの外で呼ぶ。
/// </summary>
internal static class PostPdf
{
    public static bool Applies(string source) => source is Sources.Hitomi or Sources.Nhentai or Sources.Pawchive;

    public static bool IsOn(Store store, string source) => Applies(source) && store.GetSetting(SettingKeys.SaveAsPdf) == "true";

    /// <summary>PDF にできなかったときの説明。</summary>
    public const string KeptAsIs = "PDF にできなかったため、元の形のまま保存しました";

    /// <summary>PDF にするまでの、届いた画像の名前。「.part」なのでライブラリには載らず、残っても起動したときに片付く（<see cref="PartialFiles"/>）。</summary>
    public static string Staged(string target, string id) => $"{target}.{id}.part";

    /// <summary>
    /// files の画像を順に 1 ページずつ pdf に入れる。入れたファイルを返す（動く画像・読めない画像は入れない）。
    /// 1 枚も入らなければ PDF を作らず、空を返す。元のファイルは消さない。
    /// </summary>
    public static IReadOnlyList<string> FromFiles(string pdf, string title, IReadOnlyList<string> files, Action<int>? progress, CancellationToken ct)
    {
        var used = new List<string>();
        Write(pdf, title, files.Count, (writer, i) =>
        {
            if (writer.TryAdd(File.ReadAllBytes(files[i])))
                used.Add(files[i]);
        }, progress, ct);
        return used;
    }

    /// <summary>
    /// zip の画像を順に入れた PDF を作り、zip を消す。PDF にできなければ（動く画像・読めない画像・画像でないファイルが入っている、空き容量がないなど）、
    /// zip のまま「同じ名前.zip」で残す。残したものの場所と、PDF にできなかったときの説明を返す。
    /// </summary>
    /// <param name="zip">届いた zip（<see cref="Staged"/> の名前）。やめたときは消す。</param>
    public static (string Path, string? Note) FromZip(string zip, string pdf, string title, Action<int>? progress, CancellationToken ct)
    {
        string saved;
        try
        {
            int files;
            using (var archive = ZipFile.OpenRead(zip))
                files = archive.Entries.Count(e => e.Name.Length > 0);
            saved = FileNames.Unique(pdf);
            using var pages = ZipPageSource.Open(zip);
            if (pages.Pages.Count != files)
                throw new InvalidDataException("zip に画像でないファイルが入っています。");
            Write(saved, title, files, (writer, i) =>
            {
                if (!writer.TryAdd(pages.ReadPage(i)))
                    throw new InvalidDataException($"{i + 1} 枚目が、動く画像か、読めない画像です。");
            }, progress, ct);
        }
        catch (OperationCanceledException)
        {
            TryDelete(zip);
            throw;
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            var kept = FileNames.Unique(Path.ChangeExtension(pdf, ".zip"));
            File.Move(zip, kept);
            return (kept, KeptAsIs);
        }
        TryDelete(zip);
        return (saved, null);
    }

    /// <summary>PDF にできなかっただけで、元の形で残せば続けられる失敗か。</summary>
    public static bool IsFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException or ReadingException
        or ArgumentException or InvalidOperationException or OverflowException or NotSupportedException or OutOfMemoryException;

    private static void Write(string pdf, string title, int count, Action<ImagePdfWriter, int> add, Action<int>? progress, CancellationToken ct)
    {
        var part = pdf + ".part";
        try
        {
            int pages;
            using (var writer = new ImagePdfWriter(new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16)))
            {
                for (var i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    add(writer, i);
                    progress?.Invoke(i + 1);
                }
                pages = writer.Pages;
                if (pages > 0)
                    writer.Finish(title);
            }
            if (pages > 0)
            {
                Check(part, pages);
                ct.ThrowIfCancellationRequested();
                File.Move(part, pdf);
            }
        }
        finally
        {
            TryDelete(part);
        }
    }

    /// <summary>できた PDF をビューアと同じ部品で開き、ページの数と、最初と最後のページが描けることを確かめる。</summary>
    private static void Check(string pdf, int pages)
    {
        using var opened = PdfPageSource.Open(pdf);
        if (opened.Pages.Count != pages)
            throw new InvalidDataException("できた PDF のページの数が合いません。");
        opened.RenderPage(0, 64);
        opened.RenderPage(pages - 1, 64);
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 次に起動したときに片付く（.part）
        }
    }
}
