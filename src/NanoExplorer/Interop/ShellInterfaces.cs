using System;
using System.Runtime.InteropServices;

namespace NanoExplorer.Interop
{
    [StructLayout(LayoutKind.Sequential)]
    public struct FolderSettings
    {
        public uint ViewMode;
        public uint Flags;
    }

    public static class ShellViewConstants
    {
        // FOLDERVIEWMODE
        public const uint FVM_ICON = 0x0001;
        public const uint FVM_SMALLICON = 0x0002;
        public const uint FVM_LIST = 0x0003;
        public const uint FVM_DETAILS = 0x0004;
        public const uint FVM_THUMBNAIL = 0x0005;
        public const uint FVM_TILE = 0x0006;
        public const uint FVM_THUMBSTRIP = 0x0007;
        public const uint FVM_CONTENT = 0x0008;

        // FOLDERFLAGS
        public const uint FWF_AUTOARRANGE = 0x0001;
        public const uint FWF_ABBREVIATEDNAMES = 0x0002;
        public const uint FWF_SNAPTOGRID = 0x0004;
        public const uint FWF_OWNERDATA = 0x0008;
        public const uint FWF_BESTFITWINDOW = 0x0010;
        public const uint FWF_DESKTOP = 0x0020;
        public const uint FWF_SINGLESEL = 0x0040;
        public const uint FWF_NOSUBFOLDERS = 0x0080;
        public const uint FWF_TRANSPARENT = 0x0100;
        public const uint FWF_NOCLIENTEDGE = 0x0200;
        public const uint FWF_NOSCROLL = 0x0400;
        public const uint FWF_ALIGNLEFT = 0x0800;
        public const uint FWF_NOICONS = 0x1000;
        public const uint FWF_SHOWSELALWAYS = 0x2000;

        // SVUIA_STATUS
        public const uint SVUIA_DEACTIVATE = 0;
        public const uint SVUIA_ACTIVATE_NOFOCUS = 1;
        public const uint SVUIA_ACTIVATE_FOCUS = 2;
        public const uint SVUIA_INPLACEACTIVATE = 3;

        // SBSP
        public const uint SBSP_DEFBROWSER = 0x0000;
        public const uint SBSP_SAMEBROWSER = 0x0001;
        public const uint SBSP_NEWBROWSER = 0x0002;
        public const uint SBSP_ABSOLUTE = 0x0000;
        public const uint SBSP_RELATIVE = 0x1000;
        public const uint SBSP_PARENT = 0x2000;

        // _SVSI：IShellView.SelectItem 的标志
        public const uint SVSI_DESELECTOTHERS = 0x0004;
        public const uint SVSI_EDIT = 0x0003;
        public const uint SVSI_ENSUREVISIBLE = 0x0008;
        public const uint SVSI_FOCUSED = 0x0010;
        public const uint SVSI_SELECT = 0x0001;
        public const uint SVSI_POSITIONITEM = 0x0080;
    }

    /// <summary>IFolderView.Items 返回的条目枚举器。</summary>
    [ComImport]
    [Guid("000214F2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEnumIDList
    {
        [PreserveSig]
        int Next(uint celt, out IntPtr rgelt, out uint pceltFetched);

        [PreserveSig]
        int Skip(uint celt);

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int Clone(out IntPtr ppenum);
    }

    [ComImport]
    [Guid("000214E6-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellFolder
    {
        [PreserveSig]
        int ParseDisplayName(
            IntPtr hwnd, IntPtr pbc,
            [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName,
            out uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);

        [PreserveSig]
        int EnumObjects(IntPtr hwnd, uint grfFlags, out IntPtr ppenumIDList);

        [PreserveSig]
        int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);

        [PreserveSig]
        int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);

        [PreserveSig]
        int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);

        [PreserveSig]
        int CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);

        [PreserveSig]
        int GetAttributesOf(uint cidl, IntPtr apidl, ref uint rgfInOut);

        [PreserveSig]
        int GetUIObjectOf(IntPtr hwndOwner, uint cidl, IntPtr apidl, ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);

        [PreserveSig]
        int GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);

        [PreserveSig]
        int SetNameOf(
            IntPtr hwnd, IntPtr pidl,
            [MarshalAs(UnmanagedType.LPWStr)] string pszName,
            uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport]
    [Guid("000214E3-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellView
    {
        [PreserveSig]
        int GetWindow(out IntPtr phwnd);

        [PreserveSig]
        int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);

        [PreserveSig]
        int TranslateAccelerator(IntPtr pmsg);

        [PreserveSig]
        int EnableModeless([MarshalAs(UnmanagedType.Bool)] bool fEnable);

        [PreserveSig]
        int UIActivate(uint uState);

        [PreserveSig]
        int Refresh();

        [PreserveSig]
        int CreateViewWindow(
            [MarshalAs(UnmanagedType.Interface)] IShellView psvPrevious,
            ref FolderSettings pfs,
            [MarshalAs(UnmanagedType.Interface)] IShellBrowser psb,
            ref NativeRect prcView,
            out IntPtr phWnd);

        [PreserveSig]
        int DestroyViewWindow();

        [PreserveSig]
        int GetCurrentInfo(ref FolderSettings pfs);

        [PreserveSig]
        int AddPropertySheetPages(uint dwReserved, IntPtr pfn, IntPtr lParam);

        [PreserveSig]
        int SaveViewState();

        [PreserveSig]
        int SelectItem(IntPtr pidlItem, uint uFlags);

        [PreserveSig]
        int GetItemObject(uint uItem, ref Guid riid, out IntPtr ppv);
    }

    /// <summary>
    /// 由我们实现、交给 Shell 视图回调的浏览器接口（CCW）。
    /// 视图通过它索取宿主窗口、请求导航、报告激活状态。
    /// </summary>
    [ComVisible(true)]
    [Guid("000214E2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellBrowser
    {
        [PreserveSig]
        int GetWindow(out IntPtr phwnd);

        [PreserveSig]
        int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);

        [PreserveSig]
        int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);

        [PreserveSig]
        int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);

        [PreserveSig]
        int RemoveMenusSB(IntPtr hmenuShared);

        [PreserveSig]
        int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string pszStatusText);

        [PreserveSig]
        int EnableModelessSB([MarshalAs(UnmanagedType.Bool)] bool fEnable);

        [PreserveSig]
        int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);

        [PreserveSig]
        int BrowseObject(IntPtr pidl, uint wFlags);

        [PreserveSig]
        int GetViewStateStream(uint grfMode, out IntPtr ppStrm);

        [PreserveSig]
        int GetControlWindow(uint id, out IntPtr phwnd);

        [PreserveSig]
        int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);

        [PreserveSig]
        int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView ppshv);

        [PreserveSig]
        int OnViewWindowActive([MarshalAs(UnmanagedType.Interface)] IShellView pshv);

        [PreserveSig]
        int SetToolbarItems(IntPtr lpButtons, uint nButtons, uint uFlags);
    }
}
