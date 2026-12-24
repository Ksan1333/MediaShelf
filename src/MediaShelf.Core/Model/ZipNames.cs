using System.IO.Compression;
using System.Text;

namespace MediaShelf.Core.Model;

/// <summary>
/// ZIP を読み取り専用で開く。UTF-8 の印がないエントリ名は Shift_JIS として読む
/// （DLsite などの日本の ZIP の多くは Shift_JIS。.NET の既定では文字化けする）。
/// ほかのアプリの読み書き・削除は妨げない。
/// </summary>
public static class ZipNames
{
    private static readonly Lazy<Encoding> Fallback = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932);
    });

    /// <summary>UTF-8 の印がないエントリ名の文字コード（Shift_JIS）。</summary>
    public static Encoding NameEncoding => Fallback.Value;

    public static ZipArchive OpenRead(string path) =>
        OpenRead(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    /// <summary>ストリームの ZIP を開く（閉じるとストリームも閉じる）。</summary>
    internal static ZipArchive OpenRead(Stream stream)
    {
        try
        {
            return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, NameEncoding);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>エントリがフォルダーか（名前が / で終わる）。</summary>
    public static bool IsDirectory(ZipArchiveEntry entry) => entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
}
