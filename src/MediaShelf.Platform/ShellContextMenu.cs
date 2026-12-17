using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace MediaShelf.Platform;

/// <summary>エクスプローラーの右クリックのメニューの 1 項目。</summary>
/// <param name="Text">書いてある文（「&amp;」はアクセスキー。区切りなら空）。</param>
/// <param name="Verb">決まった操作の名前（open・cut など。分からなければ空）。</param>
/// <param name="Id">選んだときの番号。中に項目があるものは -1。</param>
/// <param name="Submenu">中の項目を読むときの番号（なければ 0。<see cref="ShellContextMenu.Read"/> に渡す）。</param>
public sealed record ShellMenuEntry(string Text, string Verb, int Id, nint Submenu, bool IsEnabled, bool IsChecked, bool IsDefault, ShellMenuIcon? Icon)
{
    public bool IsSeparator => Text.Length == 0;
}

/// <summary>項目の絵（BGRA。アルファを掛けた値。上の行から）。</summary>
public sealed record ShellMenuIcon(int Width, int Height, byte[] Pixels);

/// <summary>
/// エクスプローラーの右クリックのメニューの中身（送る・圧縮・セキュリティのスキャン・ほかのアプリが足した項目など）を、Windows のシェルから読む。
/// 描くのはアプリの側で、選んだら <see cref="Invoke"/> で Windows に実行してもらう。
/// 項目を足したアプリの部品がこのプロセスの中で動き、時間がかかることがあるので、作る・読む・実行するのは <see cref="ShellMenuThread"/> のスレッドだけで行う。
/// </summary>
public sealed class ShellContextMenu : IDisposable
{
    private const uint FirstId = 1, LastId = 0x7FFF;
    private const uint CmfNormal = 0, CmfExplore = 4, CmfCanRename = 0x10, CmfExtendedVerbs = 0x100;
    private const uint WmInitMenuPopup = 0x0117;

    private readonly IContextMenu _menu;
    private readonly nint _handle;
    private bool _disposed;

    private ShellContextMenu(IContextMenu menu, nint handle) => (_menu, _handle) = (menu, handle);

    /// <summary>paths（ファイル・フォルダー）を一緒に選んだときのメニューを作る。読めなければ null。</summary>
    /// <param name="extended">Shift を押しながら右クリックしたときの、ふだん出ない項目も入れる。</param>
    public static ShellContextMenu? Create(IReadOnlyList<string> paths, bool extended)
    {
        var ids = new List<nint>();
        try
        {
            foreach (var path in paths)
            {
                if (SHParseDisplayName(path, 0, out var id, 0, out _) != 0)
                    return null; // 消えた・つながっていない
                ids.Add(id);
            }
            if (ids.Count == 0 || (MenuOf([.. ids]) ?? MenuAcrossFolders([.. ids])) is not { } menu)
                return null;
            var handle = CreatePopupMenu();
            var made = menu.QueryContextMenu(handle, 0, FirstId, LastId, CmfNormal | CmfExplore | CmfCanRename | (extended ? CmfExtendedVerbs : 0));
            if (made >= 0)
                return new ShellContextMenu(menu, handle);
            DestroyMenu(handle);
            Marshal.FinalReleaseComObject(menu);
            return null;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or UnauthorizedAccessException or NotImplementedException)
        {
            return null;
        }
        finally
        {
            foreach (var id in ids)
                Marshal.FreeCoTaskMem(id);
        }
    }

    /// <summary>同じフォルダーの中のもの。</summary>
    private static IContextMenu? MenuOf(nint[] ids)
    {
        if (SHCreateShellItemArrayFromIDLists((uint)ids.Length, ids, out var array) != 0)
            return null;
        var handler = UiObject;
        var wanted = typeof(IContextMenu).GUID;
        return array.BindToHandler(null, ref handler, ref wanted, out var found) == 0 ? found as IContextMenu : null;
    }

    /// <summary>別々のフォルダーのもの（上のやり方では作れない）: デスクトップからの道で指す。</summary>
    private static IContextMenu? MenuAcrossFolders(nint[] ids)
    {
        if (SHGetDesktopFolder(out var desktop) != 0)
            return null;
        var wanted = typeof(IContextMenu).GUID;
        return desktop.GetUIObjectOf(0, (uint)ids.Length, ids, ref wanted, 0, out var found) == 0 ? found as IContextMenu : null;
    }

    /// <summary>項目を読む。submenu は、中を読む項目の番号（0 ならいちばん外）。「送る」などの中は、ここで初めて作られる。</summary>
    public IReadOnlyList<ShellMenuEntry> Read(nint submenu = 0)
    {
        if (_disposed)
            return [];
        var handle = submenu == 0 ? _handle : submenu;
        Prepare(handle);
        var entries = new List<ShellMenuEntry>();
        var count = GetMenuItemCount(handle);
        for (var i = 0; i < count; i++)
        {
            if (ReadItem(handle, i) is { } entry)
                entries.Add(entry);
        }
        return entries;
    }

    /// <summary>これから開くことを、項目を足した部品に知らせる（中の項目は、このときに足される）。</summary>
    private void Prepare(nint handle)
    {
        try
        {
            if (_menu is IContextMenu3 third)
                third.HandleMenuMsg2(WmInitMenuPopup, handle, 0, out _);
            else if (_menu is IContextMenu2 second)
                second.HandleMenuMsg(WmInitMenuPopup, handle, 0);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotImplementedException or ArgumentException) { } // 足せなかった分は出さない
    }

    private ShellMenuEntry? ReadItem(nint handle, int index)
    {
        const uint type = 0x100, state = 0x1, id = 0x2, sub = 0x4, text = 0x40, bitmap = 0x80; // MIIM_FTYPE・STATE・ID・SUBMENU・STRING・BITMAP
        var buffer = Marshal.AllocHGlobal(1024);
        try
        {
            var info = new MenuItemInfo { Size = (uint)Marshal.SizeOf<MenuItemInfo>(), Mask = type | state | id | sub | text | bitmap, Text = buffer, TextLength = 511 };
            Marshal.WriteInt16(buffer, 0);
            if (!GetMenuItemInfoW(handle, (uint)index, true, ref info))
                return null;
            if ((info.Type & 0x800) != 0) // MFT_SEPARATOR
                return new("", "", -1, 0, false, false, false, null);
            var label = Marshal.PtrToStringUni(buffer)?.Trim() ?? "";
            if (label.Length == 0)
                return null; // 自分で描く項目など、文の分からないもの
            var command = info.Submenu == 0 && info.Id is >= FirstId and <= LastId ? (int)(info.Id - FirstId) : -1;
            if (command < 0 && info.Submenu == 0)
                return null;
            return new(label, command >= 0 ? VerbOf(command) : "", command, info.Submenu, (info.State & 0x3) == 0, (info.State & 0x8) != 0, (info.State & 0x1000) != 0, IconOf(info.Bitmap));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private string VerbOf(int command)
    {
        const uint verb = 4; // GCS_VERBW
        var name = new byte[512];
        try
        {
            return _menu.GetCommandString((nuint)command, verb, 0, name, 255) == 0 ? Encoding.Unicode.GetString(name).Split('\0')[0] : "";
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or ArgumentException or InvalidCastException)
        {
            return ""; // 名前を返さない部品もある
        }
    }

    /// <summary>選んだ項目を、Windows に実行してもらう。</summary>
    /// <param name="owner">確認の窓などの親にする窓。</param>
    /// <returns>始められたら true（取り消したときも true）。</returns>
    public bool Invoke(int id, nint owner, string? folder)
    {
        if (_disposed || id < 0)
            return false;
        var info = new InvokeInfo
        {
            Size = Marshal.SizeOf<InvokeInfo>(),
            Mask = 0x4000 | 0x20000000 | 0x00100000, // CMIC_MASK_UNICODE・PTINVOKE・ASYNCOK
            Window = owner,
            Verb = id,
            VerbW = id,
            Directory = folder,
            DirectoryW = folder,
            Show = 1,
        };
        GetCursorPos(out info.Point);
        try
        {
            return _menu.InvokeCommand(ref info) is >= 0 or unchecked((int)0x800704C7); // ERROR_CANCELLED
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotImplementedException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DestroyMenu(_handle);
        Marshal.FinalReleaseComObject(_menu);
    }

    /// <summary>項目の絵を読む（32 ビットのものだけ。ほかは絵なしで出す）。</summary>
    private static ShellMenuIcon? IconOf(nint bitmap)
    {
        if (bitmap is >= -1 and <= 12) // なし・自分で描く・システムの印
            return null;
        if (GetObjectW(bitmap, Marshal.SizeOf<BitmapObject>(), out var shape) == 0 || shape is not { BitsPixel: 32, Width: > 0 and <= 256 } || Math.Abs(shape.Height) is 0 or > 256)
            return null;
        var (width, height) = (shape.Width, Math.Abs(shape.Height));
        var pixels = new byte[width * height * 4];
        var header = new BitmapHeader { Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var screen = GetDC(0);
        try
        {
            if (GetDIBits(screen, bitmap, 0, (uint)height, pixels, ref header, 0) == 0)
                return null;
        }
        finally
        {
            ReleaseDC(0, screen);
        }
        var hasAlpha = false;
        for (var i = 3; i < pixels.Length && !hasAlpha; i += 4)
            hasAlpha = pixels[i] != 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (!hasAlpha)
                pixels[i + 3] = 255; // 透けを持たない絵
            for (var c = 0; c < 3; c++)
                pixels[i + c] = Math.Min(pixels[i + c], pixels[i + 3]); // 掛けた値として正しい範囲に
        }
        return new(width, height, pixels);
    }

    // ---- Windows ----

    private static readonly Guid UiObject = new("3981E225-F559-11D3-8E3A-00C04F6837D5"); // BHID_SFUIObject

    [ComImport, Guid("000214e4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);

        [PreserveSig] int InvokeCommand(ref InvokeInfo info);

        [PreserveSig] int GetCommandString(nuint id, uint type, nint reserved, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 4)] byte[] name, uint length);
    }

    [ComImport, Guid("000214f4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);

        [PreserveSig] int InvokeCommand(nint info);

        [PreserveSig] int GetCommandString(nuint id, uint type, nint reserved, nint name, uint length);

        [PreserveSig] int HandleMenuMsg(uint message, nint wParam, nint lParam);
    }

    [ComImport, Guid("bcfce0a0-ec17-11d0-8d10-00a0c90f2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(nint menu, uint index, uint first, uint last, uint flags);

        [PreserveSig] int InvokeCommand(nint info);

        [PreserveSig] int GetCommandString(nuint id, uint type, nint reserved, nint name, uint length);

        [PreserveSig] int HandleMenuMsg(uint message, nint wParam, nint lParam);

        [PreserveSig] int HandleMenuMsg2(uint message, nint wParam, nint lParam, out nint result);
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IBindCtx? context, ref Guid handler, ref Guid wanted, [MarshalAs(UnmanagedType.IUnknown)] out object? found);
    }

    [ComImport, Guid("000214e6-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        void ParseDisplayName();

        void EnumObjects();

        void BindToObject();

        void BindToStorage();

        void CompareIDs();

        void CreateViewObject();

        void GetAttributesOf();

        [PreserveSig] int GetUIObjectOf(nint owner, uint count, [MarshalAs(UnmanagedType.LPArray)] nint[] ids, ref Guid wanted, nint reserved, [MarshalAs(UnmanagedType.IUnknown)] out object? found);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InvokeInfo
    {
        public int Size;
        public uint Mask;
        public nint Window;
        public nint Verb;
        [MarshalAs(UnmanagedType.LPStr)] public string? Parameters;
        [MarshalAs(UnmanagedType.LPStr)] public string? Directory;
        public int Show;
        public uint HotKey;
        public nint Icon;
        [MarshalAs(UnmanagedType.LPStr)] public string? Title;
        public nint VerbW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ParametersW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? DirectoryW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TitleW;
        public ScreenPoint Point;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MenuItemInfo
    {
        public uint Size, Mask, Type, State, Id;
        public nint Submenu, CheckedBitmap, UncheckedBitmap;
        public nuint Data;
        public nint Text;
        public uint TextLength;
        public nint Bitmap;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapObject
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPerMeter, YPerMeter;
        public uint Used, Important;
        public uint Color0, Color1, Color2; // GetDIBits が書くことのある色の表の分
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint context, out nint id, uint wanted, out uint found);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromIDLists(uint count, nint[] ids, out IShellItemArray array);

    [DllImport("shell32.dll")]
    private static extern int SHGetDesktopFolder(out IShellFolder desktop);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(nint menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMenuItemInfoW(nint menu, uint item, [MarshalAs(UnmanagedType.Bool)] bool byPosition, ref MenuItemInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out ScreenPoint point);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll")]
    private static extern int GetObjectW(nint handle, int size, out BitmapObject found);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, byte[] bits, ref BitmapHeader header, uint usage);
}
