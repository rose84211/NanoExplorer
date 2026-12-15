using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace NanoExplorer.Interop
{
    /// <summary>
    /// 给“此电脑”自绘磁贴弹出 Windows 原生右键菜单。
    ///
    /// 文件区是系统原生视图，右键菜单是它自带的；自绘磁贴没有外壳站点，
    /// 只能自己走 IShellFolder → IContextMenu 这条路。好处是拿到的菜单和资源管理器
    /// 完全一致：属性、格式化、弹出、固定到快速访问这些外壳扩展项都在。
    ///
    /// 两个容易踩的点：
    ///  1. 菜单是 TrackPopupMenuEx 的模态循环，期间外壳会把 WM_DRAWITEM /
    ///     WM_MEASUREITEM / WM_INITMENUPOPUP / WM_MENUSELECT 发到菜单属主窗口，
    ///     必须转给 IContextMenu2/3（HandleMenuMsg/HandleMenuMsg2），否则菜单项画不出来。
    ///  2. InvokeCommand 的 lpVerb 要传「菜单命令号 − idCmdFirst」当 MAKEINTRESOURCE，
    ///     不是字符串。
    /// </summary>
    public static class ShellContextMenu
    {
        /// <summary>本程序追加的菜单项：在新标签页中打开（返回给调用方处理）。</summary>
        public const int CommandOpenInNewTab = 0x7001;

        /// <summary>本程序追加的菜单项：复制路径。</summary>
        public const int CommandCopyPath = 0x7002;

        private const uint CMF_NORMAL = 0x00000000;
        private const uint MF_STRING = 0x00000000;
        private const uint MF_SEPARATOR = 0x00000800;

        private const uint TPM_LEFTALIGN = 0x0000;
        private const uint TPM_TOPALIGN = 0x0000;
        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint TPM_RETURNCMD = 0x0100;

        private const int SW_SHOWNORMAL = 1;

        private const uint WM_NULL = 0x0000;
        private const uint WM_DRAWITEM = 0x002B;
        private const uint WM_MEASUREITEM = 0x002C;
        private const uint WM_INITMENUPOPUP = 0x0117;
        private const uint WM_MENUSELECT = 0x011F;

        /// <summary>外壳菜单命令号占用 1..0x6FFF，0x7000 起留给本程序追加的项。</summary>
        private const int ShellCommandMax = 0x6FFF;
        private const uint IdCmdFirst = 1;
        private const uint IdCmdLast = ShellCommandMax;

        private static readonly Guid IID_IContextMenu = new Guid("000214e4-0000-0000-c000-000000000046");

        /// <summary>
        /// 在光标位置弹出菜单。返回 false 表示连菜单都没能建起来（调用方走兜底菜单）。
        /// customCommand：0 = 没选本程序追加项（或被取消），否则是 CommandOpenInNewTab / CommandCopyPath。
        /// 选中外壳项时这里直接 InvokeCommand 执行掉。
        /// </summary>
        public static bool TryShowAtCursor(IntPtr ownerHwnd, string path, out int customCommand)
        {
            POINT pt;
            if (!GetCursorPos(out pt)) return TryShow(ownerHwnd, path, 0, 0, out customCommand);
            return TryShow(ownerHwnd, path, pt.X, pt.Y, out customCommand);
        }

        public static bool TryShow(IntPtr ownerHwnd, string path, int screenX, int screenY, out int customCommand)
        {
            customCommand = 0;
            if (ownerHwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(path)) return false;

            IntPtr pidl = IntPtr.Zero;
            IntPtr psfPtr = IntPtr.Zero;
            IntPtr pcmPtr = IntPtr.Zero;
            IntPtr hMenu = IntPtr.Zero;
            HwndSource source = null;
            HwndSourceHook hook = null;
            IShellFolder folder = null;
            IContextMenu menu = null;

            try
            {
                uint attrs;
                int hr = NativeMethods.SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out attrs);
                if (hr != 0 || pidl == IntPtr.Zero)
                {
                    App.Note("此电脑右键: 解析路径失败 " + path + " hr=0x" + hr.ToString("X8"));
                    return false;
                }

                Guid iidFolder = ShellGuids.IID_IShellFolder;
                IntPtr childPidl;
                hr = NativeMethods.SHBindToParent(pidl, ref iidFolder, out psfPtr, out childPidl);
                if (hr != 0 || psfPtr == IntPtr.Zero)
                {
                    App.Note("此电脑右键: SHBindToParent 失败 " + path + " hr=0x" + hr.ToString("X8"));
                    return false;
                }

                folder = (IShellFolder)Marshal.GetObjectForIUnknown(psfPtr);
                Marshal.Release(psfPtr);
                psfPtr = IntPtr.Zero;

                // apidl 是一个「PIDL 指针数组」，cidl=1 时就是存放 childPidl 的那 4/8 个字节。
                IntPtr apidl = Marshal.AllocCoTaskMem(IntPtr.Size);
                try
                {
                    Marshal.WriteIntPtr(apidl, childPidl);
                    Guid iidMenu = IID_IContextMenu;
                    hr = folder.GetUIObjectOf(IntPtr.Zero, 1, apidl, ref iidMenu, IntPtr.Zero, out pcmPtr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(apidl);
                }

                if (hr != 0 || pcmPtr == IntPtr.Zero)
                {
                    App.Note("此电脑右键: GetUIObjectOf(IContextMenu) 失败 " + path + " hr=0x" + hr.ToString("X8"));
                    return false;
                }

                menu = (IContextMenu)Marshal.GetObjectForIUnknown(pcmPtr);
                Marshal.Release(pcmPtr);
                pcmPtr = IntPtr.Zero;

                // 有的外壳扩展要考 IContextMenu2/3 才能画自绘菜单项，能 QI 到就留着用
                IContextMenu3 menu3 = menu as IContextMenu3;
                IContextMenu2 menu2 = menu3 == null ? menu as IContextMenu2 : null;

                hMenu = CreatePopupMenu();
                if (hMenu == IntPtr.Zero) return false;

                hr = menu.QueryContextMenu(hMenu, 0, IdCmdFirst, IdCmdLast, CMF_NORMAL);
                if (hr < 0)
                {
                    App.Note("此电脑右键: QueryContextMenu 失败 " + path + " hr=0x" + hr.ToString("X8"));
                    return false;
                }

                if (GetMenuItemCount(hMenu) > 0)
                {
                    AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                }
                AppendMenuW(hMenu, MF_STRING, new UIntPtr((uint)CommandOpenInNewTab), "在新标签页中打开(&T)");
                AppendMenuW(hMenu, MF_STRING, new UIntPtr((uint)CommandCopyPath), "复制路径(&C)");

                hook = (IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    uint code = (uint)msg;
                    if (code != WM_DRAWITEM && code != WM_MEASUREITEM &&
                        code != WM_INITMENUPOPUP && code != WM_MENUSELECT)
                    {
                        return IntPtr.Zero;
                    }

                    if (menu3 != null)
                    {
                        IntPtr result;
                        if (menu3.HandleMenuMsg2(code, wParam, lParam, out result) == 0)
                        {
                            handled = true;
                            return result;
                        }
                    }
                    else if (menu2 != null)
                    {
                        if (menu2.HandleMenuMsg(code, wParam, lParam) == 0)
                        {
                            handled = true;
                            return new IntPtr(1);
                        }
                    }

                    return IntPtr.Zero;
                };

                source = HwndSource.FromHwnd(ownerHwnd);
                if (source != null) source.AddHook(hook);

                // 不先置前台的话，点菜单外面菜单不会自己收起（资源管理器也是这么做的）
                NativeMethods.SetForegroundWindow(ownerHwnd);

                int cmd = TrackPopupMenuEx(
                    hMenu,
                    TPM_LEFTALIGN | TPM_TOPALIGN | TPM_RIGHTBUTTON | TPM_RETURNCMD,
                    screenX, screenY, ownerHwnd, IntPtr.Zero);

                // 菜单循环退出后补一条空消息，清掉窗口的"菜单模式"
                NativeMethods.PostMessage(ownerHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

                App.Diag("此电脑右键: " + path + " → 命令 " + cmd);

                if (cmd >= (int)IdCmdFirst && cmd <= ShellCommandMax)
                {
                    var info = new CMINVOKECOMMANDINFO
                    {
                        cbSize = Marshal.SizeOf(typeof(CMINVOKECOMMANDINFO)),
                        hwnd = ownerHwnd,
                        lpVerb = new IntPtr(cmd - (int)IdCmdFirst),
                        nShow = SW_SHOWNORMAL
                    };

                    hr = menu.InvokeCommand(ref info);
                    if (hr != 0)
                    {
                        App.Note("此电脑右键: InvokeCommand 失败 cmd=" + cmd + " hr=0x" + hr.ToString("X8"));
                    }
                    return true;
                }

                if (cmd == CommandOpenInNewTab || cmd == CommandCopyPath)
                {
                    customCommand = cmd;
                }

                return true;
            }
            catch (Exception ex)
            {
                App.Note("此电脑右键菜单异常: " + path + " -> " + ex.Message);
                return false;
            }
            finally
            {
                if (source != null && hook != null)
                {
                    try { source.RemoveHook(hook); } catch (Exception) { }
                }
                if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
                if (menu != null)
                {
                    try { Marshal.FinalReleaseComObject(menu); } catch (Exception) { }
                }
                if (folder != null)
                {
                    try { Marshal.FinalReleaseComObject(folder); } catch (Exception) { }
                }
                if (pcmPtr != IntPtr.Zero) Marshal.Release(pcmPtr);
                if (psfPtr != IntPtr.Zero) Marshal.Release(psfPtr);
                if (pidl != IntPtr.Zero) NativeMethods.ILFree(pidl);
            }
        }

        // ---- Win32 ----

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CMINVOKECOMMANDINFO
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            public IntPtr lpVerb;
            public IntPtr lpParameters;
            public IntPtr lpDirectory;
            public int nShow;
            public uint dwHotKey;
            public IntPtr hIcon;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);

        [DllImport("user32.dll")]
        private static extern int GetMenuItemCount(IntPtr hMenu);

        [DllImport("user32.dll")]
        private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

        // ---- COM 接口 ----

        [ComImport]
        [Guid("000214E6-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellFolder
        {
            [PreserveSig]
            int ParseDisplayName(IntPtr hwnd, IntPtr pbc,
                [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName,
                ref uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);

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
            int GetUIObjectOf(IntPtr hwndOwner, uint cidl, IntPtr apidl,
                ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);

            [PreserveSig]
            int GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);

            [PreserveSig]
            int SetNameOf(IntPtr hwnd, IntPtr pidl,
                [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
        }

        [ComImport]
        [Guid("000214e4-0000-0000-c000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu
        {
            [PreserveSig]
            int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

            [PreserveSig]
            int InvokeCommand(ref CMINVOKECOMMANDINFO pici);

            [PreserveSig]
            int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
        }

        [ComImport]
        [Guid("000214f4-0000-0000-c000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu2
        {
            [PreserveSig]
            int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

            [PreserveSig]
            int InvokeCommand(ref CMINVOKECOMMANDINFO pici);

            [PreserveSig]
            int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);

            [PreserveSig]
            int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        }

        [ComImport]
        [Guid("bcfce0a0-ec17-11d0-9501-00aa003761c5")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu3
        {
            [PreserveSig]
            int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

            [PreserveSig]
            int InvokeCommand(ref CMINVOKECOMMANDINFO pici);

            [PreserveSig]
            int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);

            [PreserveSig]
            int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);

            [PreserveSig]
            int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
        }
    }
}
