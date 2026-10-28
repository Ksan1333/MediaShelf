using System.Runtime.InteropServices;
using System.Windows;

namespace MediaShelf.App.Services;

/// <summary>クリップボードへの書き込み（テストで差し替える）。</summary>
public interface IClipboardService
{
    bool SetText(string text);
}

public sealed class WpfClipboardService : IClipboardService
{
    public bool SetText(string text)
    {
        try
        {
            // 他のアプリがクリップボードを開いていると失敗することがある
            Clipboard.SetDataObject(text, copy: true);
            return true;
        }
        catch (COMException)
        {
            return false;
        }
    }
}
