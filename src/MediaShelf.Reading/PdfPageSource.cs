using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PDFiumCore;
using PDFiumCore.Delegates;

namespace MediaShelf.Reading;

/// <summary>描画済みのページ（BGRA、上から下へ 1 行 Width*4 バイト）。</summary>
public sealed record PageBitmap(int Width, int Height, byte[] Bgra);

/// <summary>画像ファイルではなく、描画してページを作る本（PDF）。ReadPage は使わず RenderPage を呼ぶ。</summary>
public interface IRenderedPageSource : IPageSource
{
    /// <summary>長辺が longSide ピクセルになるように描画する。読めないときは ReadingException。複数のスレッドから呼んでよい。</summary>
    PageBitmap RenderPage(int index, int longSide);
}

/// <summary>
/// PDF のページを PDFium で描画する（ADR 0002）。V8 なしの PDFium なので、PDF の中の JavaScript は実行しない。
/// PDFium はスレッドセーフでないため、すべての呼び出しを 1 つのロックで順番に行う。
/// ファイルは読み取り専用で開き、必要な部分だけを PDFium に渡す（大きな PDF でも全体を読み込まない。日本語のパスも開ける）。
/// </summary>
public sealed unsafe class PdfPageSource : IRenderedPageSource
{
    private const int BgraFormat = 4; // FPDFBitmap_BGRA
    private const int RenderAnnotations = 0x01; // FPDF_ANNOT
    private static readonly Lock Gate = new();
    private static bool _initialized;

    private readonly SafeFileHandle _file;
    private readonly FpdfDocumentT _document;
    private readonly ReadingLimits _limits;
    // PDFium が呼び返す読み出しの関数。PDF を閉じるまで GC に回収させない
    private readonly Func_int___IntPtr_ulong_bytePtr_ulong _getBlock;
    private readonly FPDF_FILEACCESS _access;
    private bool _disposed;

    private PdfPageSource(SafeFileHandle file, FpdfDocumentT document, ReadingLimits limits,
        Func_int___IntPtr_ulong_bytePtr_ulong getBlock, FPDF_FILEACCESS access, int pageCount)
    {
        _file = file;
        _document = document;
        _limits = limits;
        _getBlock = getBlock;
        _access = access;
        Pages = Enumerable.Range(1, pageCount).Select(i => $"{i} ページ").ToList();
    }

    public IReadOnlyList<string> Pages { get; }

    public static PdfPageSource Open(string path, ReadingLimits? limits = null)
    {
        limits ??= ReadingLimits.Default;
        SafeFileHandle file;
        try
        {
            file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ReadingException($"「{Path.GetFileName(path)}」が見つかりません。再走査してください", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ReadingException($"「{Path.GetFileName(path)}」を開けませんでした: {ex.Message}", ex);
        }

        Func_int___IntPtr_ulong_bytePtr_ulong getBlock = (_, position, buffer, size) =>
        {
            try
            {
                var span = new Span<byte>(buffer, checked((int)size));
                var read = 0;
                while (read < span.Length)
                {
                    var n = RandomAccess.Read(file, span[read..], (long)position + read);
                    if (n == 0)
                        return 0;
                    read += n;
                }
                return 1;
            }
            catch (Exception ex) when (ex is IOException or OverflowException or ObjectDisposedException)
            {
                return 0; // PDFium には「読めなかった」と返す
            }
        };
        var access = new FPDF_FILEACCESS { MFileLen = (ulong)RandomAccess.GetLength(file), MGetBlock = getBlock, MParam = IntPtr.Zero };

        lock (Gate)
        {
            if (!_initialized)
            {
                fpdfview.FPDF_InitLibrary();
                _initialized = true;
            }
            var document = fpdfview.FPDF_LoadCustomDocument(access, null);
            if (document is null || document.__Instance == IntPtr.Zero)
            {
                var error = fpdfview.FPDF_GetLastError();
                file.Dispose();
                throw new ReadingException(error switch
                {
                    4 => "パスワード付きの PDF は開けません",
                    5 => "保護された PDF は開けません",
                    2 => $"「{Path.GetFileName(path)}」を読めませんでした",
                    _ => "PDF が壊れているため読めません",
                });
            }
            var count = fpdfview.FPDF_GetPageCount(document);
            if (count <= 0)
            {
                fpdfview.FPDF_CloseDocument(document);
                file.Dispose();
                throw new ReadingException("PDF にページがありません");
            }
            return new PdfPageSource(file, document, limits, getBlock, access, Math.Min(count, limits.MaxPages));
        }
    }

    /// <summary>画像ファイルのバイト列は持たない（RenderPage を使う）。</summary>
    public byte[] ReadPage(int index) => throw new NotSupportedException("PDF は RenderPage で描画する");

    public PageBitmap RenderPage(int index, int longSide)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var page = fpdfview.FPDF_LoadPage(_document, index);
            if (page is null || page.__Instance == IntPtr.Zero)
                throw new ReadingException($"{index + 1} ページ目が壊れているため読めません");
            try
            {
                var (pageWidth, pageHeight) = (fpdfview.FPDF_GetPageWidthF(page), fpdfview.FPDF_GetPageHeightF(page));
                if (!(pageWidth > 0 && pageHeight > 0))
                    throw new ReadingException($"{index + 1} ページ目の大きさが読めません");
                var scale = longSide / Math.Max(pageWidth, pageHeight);
                var width = Math.Max(1, (int)Math.Round(pageWidth * scale));
                var height = Math.Max(1, (int)Math.Round(pageHeight * scale));
                if ((long)width * height * 4 > _limits.MaxPageBytes)
                    throw new ReadingException($"{index + 1} ページ目が大きすぎるため表示しません");

                var pixels = new byte[width * height * 4];
                fixed (byte* first = pixels)
                {
                    var bitmap = fpdfview.FPDFBitmapCreateEx(width, height, BgraFormat, (IntPtr)first, width * 4);
                    if (bitmap is null || bitmap.__Instance == IntPtr.Zero)
                        throw new ReadingException($"{index + 1} ページ目を描画できません（メモリ不足）");
                    try
                    {
                        fpdfview.FPDFBitmapFillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF); // 白い紙
                        fpdfview.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, RenderAnnotations);
                    }
                    finally
                    {
                        fpdfview.FPDFBitmapDestroy(bitmap);
                    }
                }
                return new PageBitmap(width, height, pixels);
            }
            finally
            {
                fpdfview.FPDF_ClosePage(page);
            }
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            fpdfview.FPDF_CloseDocument(_document);
            GC.KeepAlive(_getBlock);
            GC.KeepAlive(_access);
            _file.Dispose();
        }
    }
}
