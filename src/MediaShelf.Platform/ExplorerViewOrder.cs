using System.Runtime.InteropServices;

namespace MediaShelf.Platform;

/// <summary>
/// 開いているエクスプローラーの窓が、フォルダーの中身をどの順に並べているか（2026-11-21 ユーザー希望「並び順はエクスプローラーに準拠する」）。
/// エクスプローラーからファイルを開いたとき、その窓の表示の順（名前・更新日時・種類・グループなど、その窓での並べ方そのまま）を
/// IFolderView.Items(SVGIO_ALLVIEW | SVGIO_FLAG_VIEWORDER) で読む。窓が見つからない（デスクトップ・ほかのアプリから開いた・窓を閉じた）
/// ・読めないときは null を返し、呼ぶ側は名前の順（ExplorerOrder）にする。
/// エクスプローラーのプロセスに問い合わせるので、画面のスレッドでは呼ばない。待つのは timeout まで（それを過ぎたら null）。
/// </summary>
public static class ExplorerViewOrder
{
    /// <summary>
    /// folder を表示しているエクスプローラーの窓の、表示の順のフルパス（ファイル・フォルダーとも）。
    /// 同じフォルダーの窓が複数あるときは、file を選んでいる窓を使う（なければ最初の窓）。
    /// </summary>
    public static IReadOnlyList<string>? Read(string folder, string? file, TimeSpan timeout)
    {
        IReadOnlyList<string>? result = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = ReadCore(Normalize(folder), file);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidComObjectException
                or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or ArgumentException or UnauthorizedAccessException)
            {
                // エクスプローラーが応えない・窓が途中で閉じたなど。名前の順にする
            }
        })
        {
            IsBackground = true,
            Name = "ExplorerViewOrder",
        };
        thread.SetApartmentState(ApartmentState.STA); // シェルの窓の一覧は STA から使う
        thread.Start();
        return thread.Join(timeout) ? result : null;
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static IReadOnlyList<string>? ReadCore(string folder, string? file)
    {
        if (Type.GetTypeFromProgID("Shell.Application") is not { } type || Activator.CreateInstance(type) is not { } shell)
            return null;
        try
        {
            dynamic windows = ((dynamic)shell).Windows();
            int count = windows.Count;
            List<string>? first = null;
            for (var i = 0; i < count; i++)
            {
                object? window = windows.Item(i);
                if (window is null)
                    continue;
                try
                {
                    if (FolderPathOf(window) is not { } path || !string.Equals(Normalize(path), folder, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (FolderViewOf(window) is not { } view)
                        continue;
                    var items = PathsOf(view, SVGIO_ALLVIEW | SVGIO_FLAG_VIEWORDER);
                    if (items is null)
                        continue;
                    if (file is null || PathsOf(view, SVGIO_SELECTION)?.Contains(file, StringComparer.OrdinalIgnoreCase) == true)
                        return items;
                    first ??= items;
                }
                finally
                {
                    Marshal.ReleaseComObject(window);
                }
            }
            return first;
        }
        finally
        {
            Marshal.ReleaseComObject(shell);
        }
    }

    /// <summary>窓が表示しているフォルダーのパス（ファイルのフォルダーでない・エクスプローラーでない窓は null）。</summary>
    private static string? FolderPathOf(object window)
    {
        try
        {
            dynamic w = window;
            return (string?)w.Document?.Folder?.Self?.Path;
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null; // ブラウザーの窓など
        }
    }

    private static IFolderView? FolderViewOf(object window)
    {
        if (window is not IServiceProvider provider)
            return null;
        var service = SID_STopLevelBrowser;
        var iid = typeof(IShellBrowser).GUID;
        if (provider.QueryService(ref service, ref iid, out var browserObject) != 0 || browserObject is not IShellBrowser browser)
            return null;
        if (browser.QueryActiveShellView(out var viewObject) != 0)
            return null;
        return viewObject as IFolderView;
    }

    private static List<string>? PathsOf(IFolderView view, uint flags)
    {
        var iid = typeof(IShellItemArray).GUID;
        if (view.Items(flags, ref iid, out var arrayObject) != 0 || arrayObject is not IShellItemArray array)
            return null;
        try
        {
            if (array.GetCount(out var count) != 0)
                return null;
            var paths = new List<string>((int)count);
            for (uint i = 0; i < count; i++)
            {
                if (array.GetItemAt(i, out var item) != 0 || item is null)
                    continue;
                try
                {
                    if (item.GetDisplayName(SIGDN_FILESYSPATH, out var name) == 0 && name != IntPtr.Zero)
                    {
                        try
                        {
                            if (Marshal.PtrToStringUni(name) is { Length: > 0 } path)
                                paths.Add(path);
                        }
                        finally
                        {
                            Marshal.FreeCoTaskMem(name);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
            return paths;
        }
        finally
        {
            Marshal.ReleaseComObject(array);
        }
    }

    private const uint SVGIO_SELECTION = 0x1;
    private const uint SVGIO_ALLVIEW = 0x2;
    private const uint SVGIO_FLAG_VIEWORDER = 0x80000000;
    private const uint SIGDN_FILESYSPATH = 0x80058000;
    private static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");

    [ComImport]
    [Guid("6d5140c1-7436-11ce-8034-00aa006009fa")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? obj);
    }

    /// <summary>IShellBrowser（IOleWindow の 2 つと、QueryActiveShellView までの順を合わせる。使うのは QueryActiveShellView だけ）。</summary>
    [ComImport]
    [Guid("000214E2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();

        [PreserveSig]
        int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object? view);
    }

    /// <summary>IFolderView（Items までの順を合わせる。使うのは Items だけ）。</summary>
    [ComImport]
    [Guid("cde725b0-ccc9-4519-917e-325d72fab4ce")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        void GetCurrentViewMode();
        void SetCurrentViewMode();
        void GetFolder();
        void Item();
        void ItemCount();

        [PreserveSig]
        int Items(uint flags, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? items);
    }

    [ComImport]
    [Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler();
        void GetPropertyStore();
        void GetPropertyDescriptionList();
        void GetAttributes();

        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int GetItemAt(uint index, out IShellItem? item);
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler();
        void GetParent();

        [PreserveSig]
        int GetDisplayName(uint sigdn, out IntPtr name);
    }
}
