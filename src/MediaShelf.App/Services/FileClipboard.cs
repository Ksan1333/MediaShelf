using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace MediaShelf.App.Services;

/// <summary>
/// ファイルのクリップボード（2026-11-22 ユーザー希望「整理の 1: 切り取り・コピー・貼り付け（Ctrl+X/C/V）」）。
/// エクスプローラーと同じ形（ファイルの一覧 CF_HDROP と「Preferred DropEffect」。切り取りは 2、コピーは 5）で読み書きするので、
/// MediaShelf で切り取ったものをエクスプローラーに貼る・エクスプローラーでコピーしたものを MediaShelf に貼ることもできる。
/// </summary>
public interface IFileClipboard
{
    /// <summary>ファイル・フォルダーを置く。cut なら切り取り（貼ると移す）。</summary>
    bool SetFiles(IReadOnlyList<string> paths, bool cut);

    /// <summary>置いてあるファイル・フォルダー（なければ null）。</summary>
    FileClipboardContent? GetFiles();

    /// <summary>切り取ったものを貼り終えたら空にする（エクスプローラーと同じ）。</summary>
    void Clear();
}

public sealed record FileClipboardContent(IReadOnlyList<string> Paths, bool Cut);

/// <summary>Windows のクリップボード（画面のスレッドで使う）。ほかのアプリが開いていて使えないときは何もしない。</summary>
public sealed class SystemFileClipboard : IFileClipboard
{
    private const string DropEffectFormat = "Preferred DropEffect";

    public bool SetFiles(IReadOnlyList<string> paths, bool cut)
    {
        try
        {
            var data = new DataObject();
            var list = new StringCollection();
            list.AddRange([.. paths]);
            data.SetFileDropList(list);
            data.SetData(DropEffectFormat, new MemoryStream(BitConverter.GetBytes(cut ? 2 : 5)));
            Clipboard.SetDataObject(data, copy: true);
            return true;
        }
        catch (Exception e) when (e is COMException or ExternalException or ArgumentException)
        {
            return false;
        }
    }

    public FileClipboardContent? GetFiles()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList())
                return null;
            var paths = Clipboard.GetFileDropList().Cast<string>().Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count == 0)
                return null;
            var cut = Clipboard.GetData(DropEffectFormat) is MemoryStream { Length: >= 4 } stream
                && (BitConverter.ToInt32(stream.ToArray(), 0) & 2) != 0 && (BitConverter.ToInt32(stream.ToArray(), 0) & 1) == 0;
            return new FileClipboardContent(paths, cut);
        }
        catch (Exception e) when (e is COMException or ExternalException or ArgumentException)
        {
            return null;
        }
    }

    public void Clear()
    {
        try
        {
            Clipboard.Clear();
        }
        catch (Exception e) when (e is COMException or ExternalException)
        {
        }
    }
}
