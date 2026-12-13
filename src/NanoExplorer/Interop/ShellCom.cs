using System;
using System.Runtime.InteropServices;

namespace NanoExplorer.Interop
{
    /// <summary>IShellItem.GetDisplayName 使用的显示名格式。</summary>
    public enum Sigdn : uint
    {
        NormalDisplay = 0x00000000,
        ParentRelativeParsing = 0x80018001,
        DesktopAbsoluteParsing = 0x80028000,
        ParentRelativeEditing = 0x80031001,
        DesktopAbsoluteEditing = 0x8004c000,
        FileSysPath = 0x80058000,
        Url = 0x80068000,
        ParentRelativeForAddressBar = 0x8007c001,
        ParentRelative = 0x80080001,
        ParentRelativeForUi = 0x80094001
    }

    public static class ShellGuids
    {
        public static readonly Guid IID_IShellItem = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
        public static readonly Guid IID_IShellFolder = new Guid("000214E6-0000-0000-C000-000000000046");
        public static readonly Guid IID_IShellView = new Guid("000214E3-0000-0000-C000-000000000046");
        public static readonly Guid IID_IFolderView = new Guid("cde725b0-ccc9-4519-917e-325d72fab4ce");
        public static readonly Guid IID_IEnumIDList = new Guid("000214F2-0000-0000-C000-000000000046");
        public static readonly Guid IID_IPersistFolder2 = new Guid("1AC3D9F0-175C-11d1-95BE-00609797EA4F");
        public static readonly Guid IID_IExplorerBrowser = new Guid("DFD3B6B5-C10C-4BE9-85F6-A66969F402F6");
        public static readonly Guid IID_IServiceProvider = new Guid("6d5140c1-7436-11ce-8034-00aa006009fa");
        public static readonly Guid IID_IExplorerBrowserEvents = new Guid("361BBAD4-16E4-44a7-9BAA-B2B0BB72ED57");
        public static readonly Guid GUID_ICommDlgBrowser = new Guid("000214F1-0000-0000-C000-000000000046");

        public static readonly Guid CLSID_ExplorerBrowser = new Guid("71f96385-ddd6-48d3-a0c1-ae06b8e085d2");
        public static readonly Guid CLSID_ShellWindows = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39");

        public static readonly Guid IID_IShellItemImageFactory = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
    }

    /// <summary>IShellItemImageFactory.GetImage 使用的尺寸（像素）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NativeSize
    {
        public int Width;
        public int Height;

        public NativeSize(int width, int height)
        {
            Width = width;
            Height = height;
        }
    }

    [Flags]
    public enum ShellItemImageFlags : uint
    {
        ResizeToFit = 0x00,
        BiggerSizeOk = 0x01,
        MemoryOnly = 0x02,
        IconOnly = 0x04,
        ThumbnailOnly = 0x08,
        InCacheOnly = 0x10
    }

    [Flags]
    public enum FolderViewOptions : uint
    {
        Default = 0x00000000,
        VistaLayout = 0x00000001,
        CustomComposition = 0x00000002,
        CustomOrdering = 0x00000004,
        SupportHyperlinks = 0x00000008,
        NoAnimations = 0x00000010,
        NoScrollTips = 0x00000020
    }

    public enum FolderViewMode : uint
    {
        Icon = 0x01,
        SmallIcon = 0x02,
        List = 0x03,
        Details = 0x04,
        Thumbnail = 0x05,
        Tile = 0x06,
        Thumbstrip = 0x07,
        Content = 0x08
    }

    /// <summary>SVGIO 标志，用于 IFolderView.ItemCount 选择统计范围。</summary>
    public enum ShellViewItemFlags : uint
    {
        Background = 0x00000000,
        Selection = 0x00000001,
        AllView = 0x00000002,
        Checked = 0x00000004,
        TypeMask = 0x0000000F,
        Filler = 0x10000000
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        [PreserveSig]
        int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);

        [PreserveSig]
        int GetParent(out IShellItem ppsi);

        [PreserveSig]
        int GetDisplayName(Sigdn sigdnName, out IntPtr ppszName);

        [PreserveSig]
        int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

        [PreserveSig]
        int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    /// <summary>
    /// ExplorerBrowser 的 coclass。CLR 会据此生成 CoCreateInstance 调用，
    /// 比手写 P/Invoke 的 GUID 封送更不容易出错。
    /// </summary>
    [ComImport]
    [Guid("71f96385-ddd6-48d3-a0c1-ae06b8e085d2")]
    [ClassInterface(ClassInterfaceType.None)]
    public class ExplorerBrowserCoClass
    {
    }

    [ComImport]
    [Guid("DFD3B6B5-C10C-4BE9-85F6-A66969F402F6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IExplorerBrowser
    {
        [PreserveSig]
        int Initialize(IntPtr hwndParent, ref NativeRect prc, FolderViewOptions dwFlags);

        [PreserveSig]
        int Destroy();

        [PreserveSig]
        int SetRect(IntPtr hdwp, ref NativeRect rcBrowser);

        [PreserveSig]
        int SetPropertyBag([MarshalAs(UnmanagedType.LPWStr)] string pszPropertyBag);

        [PreserveSig]
        int SetEmptyText([MarshalAs(UnmanagedType.LPWStr)] string pszEmptyText);

        [PreserveSig]
        int SetFolderSettings(FolderViewMode mode, uint viewFlags);

        [PreserveSig]
        int Advise([MarshalAs(UnmanagedType.Interface)] object psbe, out uint pdwCookie);

        [PreserveSig]
        int Unadvise(uint dwCookie);

        [PreserveSig]
        int SetOptions(FolderViewOptions dwFlag);

        [PreserveSig]
        int GetOptions(out FolderViewOptions pdwFlag);

        [PreserveSig]
        int BrowseToIDList(IntPtr pidl, uint uFlags);

        [PreserveSig]
        int BrowseToObject([MarshalAs(UnmanagedType.Interface)] object punk, uint uFlags);

        [PreserveSig]
        int FillFromObject([MarshalAs(UnmanagedType.Interface)] object punk, uint uFlags);

        [PreserveSig]
        int RemoveAll();

        [PreserveSig]
        int GetCurrentView(ref Guid riid, out IntPtr ppv);
    }

    // 下面三个接口由 Windows Shell 反向调用到托管对象（CCW），
    // 因此不能标记 ComImport，只声明 Guid + InterfaceIsIUnknown 让 CLR 生成正确的 vtable。
    [ComVisible(true)]
    [Guid("361BBAD4-16E4-44a7-9BAA-B2B0BB72ED57")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IExplorerBrowserEvents
    {
        [PreserveSig]
        int OnNavigationPending(IntPtr pidlFolder);

        [PreserveSig]
        int OnViewCreated(IntPtr hwndView);

        [PreserveSig]
        int OnNavigationComplete(IntPtr pidlFolder);

        [PreserveSig]
        int OnNavigationFailed(IntPtr pidlFolder);
    }

    [ComVisible(true)]
    [Guid("000214F1-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ICommDlgBrowser
    {
        [PreserveSig]
        int OnDefaultCommand(IntPtr ppshv);

        [PreserveSig]
        int OnStateChange(IntPtr ppshv, int uChange);

        [PreserveSig]
        int IncludeObject(IntPtr ppshv, IntPtr pidl);
    }

    [ComVisible(true)]
    [Guid("6d5140c1-7436-11ce-8034-00aa006009fa")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IComServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
    }

    /// <summary>
    /// IFolderView：从 IExplorerBrowser 的当前视图上取"选中了几项"，
    /// 用于区分"双击空白"和"双击文件/文件夹"。
    /// </summary>
    [ComImport]
    [Guid("cde725b0-ccc9-4519-917e-325d72fab4ce")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFolderView
    {
        [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
        [PreserveSig] int SetCurrentViewMode(uint viewMode);
        [PreserveSig] int GetFolder(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
        [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
        [PreserveSig] int Items(uint uFlags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetSelectionMarkedItem(out int piItem);
        [PreserveSig] int GetFocusedItem(out int piItem);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out NativePoint ppt);
        [PreserveSig] int GetSpacing(ref NativePoint ppt);
        [PreserveSig] int GetDefaultSpacing(out NativePoint ppt);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int iItem, uint dwFlags);
        [PreserveSig] int SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint dwFlags);
    }

    /// <summary>IFolderView2::SetViewModeAndIconSize 的逻辑视图模式。</summary>
    public enum FolderLogicalViewMode
    {
        Unspecified = -1,
        First = 1,
        Tiles = 1,
        Details = 2,
        List = 3,
        Content = 4,
        Icons = 5,
        Last = 5
    }

    /// <summary>
    /// IFolderView2：只有一件事要做 —— 指定图标视图的像素尺寸。
    ///
    /// FOLDERVIEWMODE 里没有"超大 / 大 / 中图标"的区分，它们统统是 FVM_ICON，
    /// 真正的边长要额外传给 SetViewModeAndIconSize。视图不支持这个接口时
    /// 会 QueryInterface 失败（返回 null），调用方退回 FVM_ICON 即可。
    ///
    /// 注意：为了让 SetViewModeAndIconSize 落在正确的 vtable 槽位上，
    /// 前面所有方法必须按 shobjidl_core.h 的顺序一个不落地声明 —— 参数类型
    /// 只在真正调用时才有意义，但这几个槽位不能少。
    /// </summary>
    [ComImport]
    [Guid("1af3a467-214f-4298-908e-06b03e0b39f9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFolderView2
    {
        // ---- IFolderView ----
        [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
        [PreserveSig] int SetCurrentViewMode(uint viewMode);
        [PreserveSig] int GetFolder(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
        [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
        [PreserveSig] int Items(uint uFlags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetSelectionMarkedItem(out int piItem);
        [PreserveSig] int GetFocusedItem(out int piItem);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out NativePoint ppt);
        [PreserveSig] int GetSpacing(ref NativePoint ppt);
        [PreserveSig] int GetDefaultSpacing(out NativePoint ppt);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int iItem, uint dwFlags);
        [PreserveSig] int SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint dwFlags);

        // ---- IFolderView2 ----
        [PreserveSig] int SetGroupBy(IntPtr key, bool ascending);
        [PreserveSig] int GetGroupBy(IntPtr key, out bool ascending);
        [PreserveSig] int SetViewProperty(IntPtr pidl, IntPtr propkey, IntPtr propvalue);
        [PreserveSig] int GetViewProperty(IntPtr pidl, IntPtr propkey, IntPtr propvalue);
        [PreserveSig] int SetTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string propList);
        [PreserveSig] int SetExtendedTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string propList);
        [PreserveSig] int SetText(int type, [MarshalAs(UnmanagedType.LPWStr)] string text);
        [PreserveSig] int SetCurrentFolderFlags(uint mask, uint flags);
        [PreserveSig] int GetCurrentFolderFlags(out uint flags);
        [PreserveSig] int GetSortColumnCount(out int columns);
        [PreserveSig] int SetSortColumns(IntPtr sortColumns, int columns);
        [PreserveSig] int GetSortColumns(IntPtr sortColumns, int columns);
        [PreserveSig] int GetItem(int item, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetVisibleItem(int start, bool previous, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetSelectedItem(int start, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetSelection(bool noneImpliesFolder, out IntPtr shellItemArray);
        [PreserveSig] int GetSelectionState(IntPtr pidl, out uint flags);
        [PreserveSig] int InvokeVerbOnSelection([MarshalAs(UnmanagedType.LPStr)] string verb);

        [PreserveSig] int SetViewModeAndIconSize(FolderLogicalViewMode mode, int imageSize);
        [PreserveSig] int GetViewModeAndIconSize(out FolderLogicalViewMode mode, out int imageSize);
    }

    /// <summary>
    /// IPersistFolder2：从 IShellView 反查它当前真正打开的目录 PIDL。
    /// 用来保证地址栏显示的是"视图实际所在的目录"，而不是用户输入串。
    /// </summary>
    [ComImport]
    [Guid("1AC3D9F0-175C-11d1-95BE-00609797EA4F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPersistFolder2
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int Initialize(IntPtr pidl);
        [PreserveSig] int GetCurFolder(out IntPtr ppidl);
    }

    /// <summary>
    /// IShellItemImageFactory：拿 Shell 条目的真实图标位图。
    ///
    /// 为什么不用 SHGetFileInfo：那个函数按“路径 + 属性”猜图标，
    /// 桌面 / 下载 / 文档 这类已知文件夹只会返回一个通用文件夹图标。
    /// 走 IShellItemImageFactory 得到的才是资源管理器里看到的那些专用图标。
    /// </summary>
    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, ShellItemImageFlags flags, out IntPtr phbm);
    }

    /// <summary>空壳接口，仅用于 IExplorerBrowser.GetCurrentView 取得视图对象。</summary>
    [ComImport]
    [Guid("000214E3-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellViewPlaceholder
    {
        [PreserveSig] int GetWindow(out IntPtr phwnd);
    }

    public static class ShellItemFactory
    {
        /// <summary>由路径（支持 "C:\x" 与 "::{CLSID}" 两类）创建 IShellItem。</summary>
        public static IShellItem FromPath(string path)
        {
            object item;
            NativeMethods.SHCreateItemFromParsingName(
                path, IntPtr.Zero, ShellGuids.IID_IShellItem, out item);
            return (IShellItem)item;
        }

        public static string GetDisplayName(IShellItem item, Sigdn format)
        {
            if (item == null) return null;
            IntPtr ptr;
            if (item.GetDisplayName(format, out ptr) != 0 || ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
    }
}
