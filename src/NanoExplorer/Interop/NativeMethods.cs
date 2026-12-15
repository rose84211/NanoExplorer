using System;
using System.Runtime.InteropServices;
using System.Text;

namespace NanoExplorer.Interop
{
    /// <summary>与 Win32 结构体对应的原生矩形（不依赖 WPF 的 Rect，避免语义混淆）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }

        public static NativeRect FromSize(int width, int height)
        {
            return new NativeRect { Left = 0, Top = 0, Right = width, Bottom = height };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativePoint
    {
        public int X;
        public int Y;
    }

    /// <summary>WM_GETMINMAXINFO 用的结构：ptMaxPosition / ptMaxSize 决定最大化后的位置与大小。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    /// <summary>
    /// LOGFONTW：CreateFontIndirect 的入参。
    /// 字段顺序必须与 wingdi.h 完全一致（GDI 是按顺序读的，错一个字段字体就乱了）。
    /// </summary>
    // CharSet 这里必须写全名：结构体里有个同名字段 CharSet，
    // 只写 CharSet.Unicode 会被解析成那个字段，编译器会报"需要对象引用"。
    [StructLayout(LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    public struct LogFont
    {
        public int Height;
        public int Width;
        public int Escapement;
        public int Orientation;
        public int Weight;
        public byte Italic;
        public byte Underline;
        public byte StrikeOut;
        public byte CharSet;
        public byte OutPrecision;
        public byte ClipPrecision;
        public byte Quality;
        public byte PitchAndFamily;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FaceName;
    }

    internal static class NativeMethods
    {
        // ---- 进程工作集 ----

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        /// <summary>
        /// 传 (-1, -1) 会把工作集里可回收的页面还给系统。用于启动稳定后
        /// 把临时对象造成的峰值释放掉，否则任务管理器会一直显示峰值。
        /// </summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetProcessWorkingSetSize(
            IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        // ---- 窗口样式 ----
        public const int WS_CHILD = 0x40000000;
        public const int WS_VISIBLE = 0x10000000;
        public const int WS_CLIPCHILDREN = 0x02000000;
        public const int WS_CLIPSIBLINGS = 0x04000000;
        public const int WS_EX_CONTROLPARENT = 0x00010000;
        // 冻结/恢复窗口重绘：切换目录时抑制原生视图重建期间的中间帧。
        // 注意别用 WS_EX_COMPOSITED：HwndHost 重建时会 CreateWindowEx 失败。
        public const int WM_SETREDRAW = 0x000B;

        public const uint WM_LBUTTONDBLCLK = 0x0203;
        public const uint WM_LBUTTONDOWN = 0x0201;
        public const uint WM_LBUTTONUP = 0x0202;
        public const uint WM_RBUTTONUP = 0x0205;
        // 鼠标侧键（前进/后退）：wParam 高位字指出哪个键，低位字是按键状态
        public const uint WM_XBUTTONDOWN = 0x020B;
        public const uint WM_XBUTTONUP = 0x020C;
        public const uint WM_APPCOMMAND = 0x0319;
        public const int XBUTTON1 = 0x0001;   // 通常是"后退"
        public const int XBUTTON2 = 0x0002;   // 通常是"前进"
        public const int APPCOMMAND_BROWSER_BACKWARD = 1;
        public const int APPCOMMAND_BROWSER_FORWARD = 2;
        public const int FAPPCOMMAND_MASK = 0xF000;   // HIWORD 里的设备类型标志位
        // 列表开了 LVS_EX_TRANSPARENTBKGND 之后，背景是靠父窗口回这个才画出来的
        public const uint WM_PRINTCLIENT = 0x0318;
        public const uint WM_SETTINGCHANGE = 0x001A;
        public const uint WM_DPICHANGED = 0x02E0;
        public const uint WM_GETMINMAXINFO = 0x0024;
        public const uint WM_APP = 0x8000;

        // 设备变化（插拔 U 盘 / 手机 / 读卡器 / 映射网络盘）：系统广播给所有顶层窗口
        public const uint WM_DEVICECHANGE = 0x0219;
        public const int DBT_DEVNODES_CHANGED = 0x0007;
        public const int DBT_DEVICEARRIVAL = 0x8000;
        public const int DBT_DEVICEREMOVEPENDING = 0x8003;
        public const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

        // 列表视图消息（自检时用来取某一项的屏幕矩形，投递真实双击）
        public const uint LVM_FIRST = 0x1000;
        public const uint LVM_GETITEMRECT = LVM_FIRST + 14;
        // Ctrl+A 全选：LVM_SETITEMSTATE 传 iItem = -1 表示"所有项"
        public const uint LVM_SETITEMSTATE = LVM_FIRST + 43;
        public const int LVIR_BOUNDS = 0;

        // 列表项状态位（LVITEM.state / stateMask）
        public const uint LVIS_FOCUSED = 0x0001;
        public const uint LVIS_SELECTED = 0x0002;

        /// <summary>
        /// LVITEM。只用到 state / stateMask 两个字段，但必须按真实布局声明：
        /// 系统按结构体偏移读 stateMask（64 位下偏移 12），字段顺序错了就全选不中。
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct LVITEM
        {
            public uint mask;
            public int iItem;
            public int iSubItem;
            public uint state;
            public uint stateMask;
            public IntPtr pszText;
            public int cchTextMax;
            public int iImage;
            public IntPtr lParam;
            public int iIndent;
            public int iGroupId;
            public uint cColumns;
            public IntPtr puColumns;
            public IntPtr piColFmt;
            public int iGroup;
        }

        public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        public const int SWP_NOZORDER = 0x0004;
        public const int SWP_NOACTIVATE = 0x0010;
        public const int SWP_FRAMECHANGED = 0x0020;
        public const int SWP_NOMOVE = 0x0002;
        public const int SWP_NOSIZE = 0x0001;
        public const int SWP_SHOWWINDOW = 0x0040;

        // 强制激活窗口用的常量
        public const int SW_RESTORE = 9;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint ASFW_ANY = 0xFFFFFFFF;
        public static readonly IntPtr HWND_TOP = IntPtr.Zero;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowEx(
            int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        /// <summary>取窗口类名（判断控件类型用，例如 SysHeader32 / DirectUIHWND）。</summary>
        public static string GetClassName(IntPtr hWnd)
        {
            var buffer = new StringBuilder(256);
            int length = GetClassName(hWnd, buffer, buffer.Capacity);
            return length > 0 ? buffer.ToString(0, length) : string.Empty;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        /// <summary>取窗口标题（只用于日志，取不到就返回空串）。</summary>
        public static string GetWindowTitle(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return string.Empty;

            try
            {
                int length = GetWindowTextLength(hWnd);
                if (length <= 0) return string.Empty;

                var buffer = new StringBuilder(length + 1);
                GetWindowText(hWnd, buffer, buffer.Capacity);
                return buffer.ToString();
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        public delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);

        [DllImport("user32.dll")]
        public static extern IntPtr ChildWindowFromPoint(IntPtr hWndParent, NativePoint point);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetFocus();

        [DllImport("user32.dll")]
        public static extern IntPtr SetFocus(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

        /// <summary>
        /// 当前焦点窗口的类名（没人有焦点就返回空串）。
        ///
        /// 只对"本线程的焦点"有效：GetFocus 问的是调用线程消息队列里的焦点窗口，
        /// 我们的快捷键拦截全在 UI 线程上，正好。
        /// </summary>
        public static string GetFocusedClassName()
        {
            IntPtr focus = GetFocus();
            return focus == IntPtr.Zero ? string.Empty : GetClassName(focus);
        }

        /// <summary>焦点窗口是否是某个窗口（含其全部子孙）里的原生编辑框。</summary>
        public static bool IsFocusedEditWithin(IntPtr root)
        {
            IntPtr focus = GetFocus();
            if (focus == IntPtr.Zero) return false;

            string cls = GetClassName(focus);
            if (cls != "Edit" && cls != "RICHEDIT50W" && cls != "RichEdit20W" && cls != "RichEdit20A")
                return false;

            if (root == IntPtr.Zero) return true;
            if (focus == root) return true;
            return IsChild(root, focus);
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        // ---- 强制激活窗口：绕开 Windows 的前台锁定（Foreground Lock） ----
        // 外部进程（双击文件夹启动的新实例）通过管道把请求转过来时，
        // 本进程并不是前台进程，也没有收到用户输入，直接 SetForegroundWindow
        // 会被系统拒绝——只会闪一下任务栏。下面这组 API 用来合法地把窗口抢到前面。

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

        /// <summary>把本线程的输入队列挂到前台窗口所在线程，短暂共享后即可设置前台窗口。</summary>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr SetActiveWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(IntPtr hWnd);

        /// <summary>模拟一次按键（用来制造"用户输入"，解除前台锁定）。</summary>
        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AllowSetForegroundWindow(uint dwProcessId);

        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        /// <summary>带结构体参数的 SendMessage（LVM_SETITEMSTATE 这类要传指针的消息用）。</summary>
        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        public static extern IntPtr SendMessageStruct(
            IntPtr hWnd, uint msg, IntPtr wParam, ref LVITEM lParam);

        // ---- 跨进程读写别的程序的控件文本 ----
        //
        // "打开/保存"对话框是别人进程里的窗口，只能靠 SendMessage 说话。
        // 字符串参数之所以还能传对，是因为系统对 WM_SETTEXT / WM_GETTEXT 这几条消息
        // 做了跨进程的编组（把本进程内存里的字符串复制到目标进程再投递），
        // 换成别的消息（比如 CDM_SETCONTROLTEXT）就没有这个待遇，传指针过去对方直接崩。
        //
        // 一律用 SendMessageTimeout：对方要是卡住了（对话框后面的程序没响应），
        // 我们最多等几百毫秒就走人，不会把钩子线程一起拖死。
        public const uint WM_SETTEXT = 0x000C;
        public const uint WM_GETTEXT = 0x000D;
        public const uint WM_GETTEXTLENGTH = 0x000E;
        public const uint WM_COMMAND = 0x0111;
        public const uint SMTO_ABORTIFHUNG = 0x0002;
        public const uint SMTO_BLOCK = 0x0001;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

        /// <summary>把文本写进别的进程的编辑框。成功返回 true。</summary>
        public static bool SetWindowTextCross(IntPtr hWnd, string text)
        {
            if (hWnd == IntPtr.Zero) return false;

            try
            {
                IntPtr result;
                IntPtr ok = SendMessageTimeout(hWnd, WM_SETTEXT, IntPtr.Zero, text,
                    SMTO_ABORTIFHUNG | SMTO_BLOCK, 400, out result);
                return ok != IntPtr.Zero || result != IntPtr.Zero;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>读别的进程编辑框里的文本（读不到返回 null，注意和"读到空串"区分）。</summary>
        public static string GetWindowTextCross(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return null;

            try
            {
                IntPtr lengthResult;
                IntPtr lengthOk = SendMessageTimeout(hWnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero,
                    SMTO_ABORTIFHUNG, 300, out lengthResult);
                if (lengthOk == IntPtr.Zero) return null;

                int length = lengthResult.ToInt32();
                if (length <= 0) return string.Empty;

                var buffer = new StringBuilder(length + 2);
                IntPtr result;
                IntPtr ok = SendMessageTimeout(hWnd, WM_GETTEXT, new IntPtr(buffer.Capacity), buffer,
                    SMTO_ABORTIFHUNG, 300, out result);
                return ok == IntPtr.Zero ? null : buffer.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>带 StringBuilder 参数的 SendMessageTimeout（WM_GETTEXT 专用）。</summary>
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out IntPtr result);


        // 子类化（comctl32 v6）
        public delegate IntPtr SubclassProc(
            IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowSubclass(
            IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RemoveWindowSubclass(
            IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

        [DllImport("comctl32.dll")]
        public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        // ---- Shell ----
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        public static extern void SHCreateItemFromParsingName(
            string pszPath, IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppv);

        /// <summary>
        /// 用「父文件夹 PIDL + 子项 PIDL」创建 IShellItem。
        /// 枚举外壳命名空间时手上有这两个 PIDL，走这条比再拼解析名去 Parse 更稳
        /// （手机这类便携设备的解析名很长，拼回去未必能原样解析）。
        /// </summary>
        [DllImport("shell32.dll", PreserveSig = true)]
        public static extern int SHCreateItemWithParent(
            IntPtr pidlParent, IntPtr psfParent, IntPtr pidl,
            ref Guid riid, out IntPtr ppvItem);

        /// <summary>由绝对 PIDL 创建 IShellItem（图标等只拿 PIDL 不持有名字时用）。</summary>
        [DllImport("shell32.dll", PreserveSig = true)]
        public static extern int SHCreateItemFromIDList(
            IntPtr pidl, ref Guid riid, out IntPtr ppvItem);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHGetNameFromIDList(
            IntPtr pidl, Sigdn sigdnName, out IntPtr ppszName);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHELLEXECUTEINFO
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            public string lpVerb;
            public string lpFile;
            public string lpParameters;
            public string lpDirectory;
            public int nShow;
            public IntPtr hInstApp;
            public IntPtr lpIDList;
            public string lpClass;
            public IntPtr hkeyClass;
            public uint dwHotKey;
            public IntPtr hIcon;
            public IntPtr hProcess;
        }

        private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
        private const uint SEE_MASK_NOASYNC = 0x00000100;
        private const int SW_SHOWNORMAL = 1;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

        /// <summary>
        /// 用 PIDL 打开一个 Shell 项。
        /// 控制面板项没有"文件路径"，只能走 IDList + IContextMenu，
        /// 直接 ShellExecute 一个 "::{CLSID}" 字符串并不可靠。
        /// </summary>
        public static bool ShellExecutePidl(IntPtr absolutePidl, string verb)
        {
            if (absolutePidl == IntPtr.Zero) return false;

            var info = new SHELLEXECUTEINFO();
            info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
            info.fMask = SEE_MASK_INVOKEIDLIST | SEE_MASK_NOASYNC;
            info.lpVerb = verb;
            info.lpIDList = absolutePidl;
            info.nShow = SW_SHOWNORMAL;

            return ShellExecuteEx(ref info);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHParseDisplayName(
            string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

        [DllImport("shell32.dll")]
        public static extern void ILFree(IntPtr pidl);

        [DllImport("shell32.dll")]
        public static extern IntPtr ILClone(IntPtr pidl);

        [DllImport("shell32.dll")]
        public static extern IntPtr ILCombine(IntPtr pidl1, IntPtr pidl2);

        [DllImport("shell32.dll")]
        public static extern int SHBindToParent(
            IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);

        [DllImport("shell32.dll")]
        public static extern int SHGetDesktopFolder(out IntPtr ppshf);

        /// <summary>
        /// 删除文件/目录用的老接口（SHFileOperation）。
        ///
        /// 没用 IFileOperation 是因为这个场景不需要 COM 回调：回收站、进度条、
        /// "项目太大是否永久删除"的提示都由系统接管，行为跟资源管理器一致。
        /// </summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            /// <summary>多个路径用 '\0' 分隔，末尾再来一个 '\0'（双 null 结尾）。</summary>
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        public const uint FO_MOVE = 0x0001;
        public const uint FO_COPY = 0x0002;
        public const uint FO_DELETE = 0x0003;

        public const ushort FOF_SILENT = 0x0004;
        public const ushort FOF_NOCONFIRMATION = 0x0010;
        public const ushort FOF_ALLOWUNDO = 0x0040;         // 进回收站
        public const ushort FOF_NOERRORUI = 0x0400;
        public const ushort FOF_WANTNUKEWARNING = 0x4000;   // 永久删除时仍弹"确定要永久删除吗"

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

        // ---- 剪贴板文件拖放（Ctrl+C / Ctrl+V）----
        // 内嵌 DefView 没有外壳站点，复制/粘贴按键不会自己生效，
        // 与删除一样由我们兜底：用标准的 CF_HDROP 格式读写文件列表。
        public const uint CF_HDROP = 15;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool IsClipboardFormatAvailable(uint format);

        /// <summary>注册自定义剪贴板格式（返回格式号）。资源管理器用这条区分"复制"和"剪切"。</summary>
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint RegisterClipboardFormat(string lpszFormat);

        /// <summary>
        /// 剪贴板里的自定义格式名。资源管理器（以及大部分支持剪切的程序）靠它告诉
        /// 粘贴方"这批文件是剪切的，粘完请从原处删掉"。值是 DWORD，取 DROPEFFECT_*。
        /// </summary>
        public const string PreferredDropEffectFormat = "Preferred DropEffect";
        public const uint DROPEFFECT_COPY = 1;
        public const uint DROPEFFECT_MOVE = 2;

        public const uint GMEM_MOVEABLE = 0x0002;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GlobalFree(IntPtr hMem);

        /// <summary>CF_HDROP 的头部；紧随其后是从 pFiles 字节偏移开始的双 null 结尾 Unicode 路径表。</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct DROPFILES
        {
            public uint pFiles;
            public NativePoint pt;
            [MarshalAs(UnmanagedType.Bool)] public bool fNC;
            [MarshalAs(UnmanagedType.Bool)] public bool fWide;
        }

        [DllImport("user32.dll")]
        public static extern short GetKeyState(int nVirtKey);

        public const int VK_SHIFT = 0x10;
        public const int VK_CONTROL = 0x11;
        public const int VK_MENU = 0x12;
        public const int VK_C = 0x43;
        public const int VK_V = 0x56;
        public const int VK_X = 0x58;
        public const int VK_A = 0x41;
        public const int VK_G = 0x47;
        public const int VK_DELETE = 0x2E;

        public const int WM_KEYDOWN = 0x0100;
        public const int WM_ERASEBKGND = 0x0014;
        public const int WM_PAINT = 0x000F;

        // ---- 让外壳重新读一次配置（显示隐藏文件 / 扩展名这类改动之后）----
        public const int SHCNE_ASSOCCHANGED = 0x08000000;
        public const uint SHCNF_IDLIST = 0x0000;

        /// <summary>
        /// 通知外壳"某项设置变了，请重新枚举/重画"。
        ///
        /// 改完 HKCU\...\Explorer\Advanced 里的值，注册表本身不会主动通知任何人：
        /// 资源管理器的窗口、以及我们内嵌的 DefView，都会继续用缓存里的旧设置。
        /// SHCNE_ASSOCCHANGED 是"全局设置变了"的通用信号，广播一次两边都会重新读。
        /// </summary>
        [DllImport("shell32.dll")]
        public static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

        // 未文档化的暗色模式接口。调用失败时静默降级，不影响功能。
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        public static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string pszSubIdList);

        [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
        public static extern int SetPreferredAppMode(int appMode);

        /// <summary>#104：允许某个窗口使用暗色主题（未文档化，Win10 1809+）。</summary>
        [DllImport("uxtheme.dll", EntryPoint = "#104", SetLastError = true)]
        public static extern bool AllowDarkModeForWindow(IntPtr hWnd, bool allow);

        /// <summary>#136：清掉菜单/控件的主题缓存，切换后立即生效。</summary>
        [DllImport("uxtheme.dll", EntryPoint = "#136")]
        public static extern void FlushMenuThemes();

        public const int RedrawInvalidate = 0x0001;
        public const int RedrawErase = 0x0004;
        public const int RedrawAllChildren = 0x0080;
        public const int RedrawFrame = 0x0400;

        [DllImport("user32.dll")]
        public static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, int flags);

        public const int WmThemeChanged = 0x031A;

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public const int SW_HIDE = 0;
        public const int SW_SHOW = 5;

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        /// <summary>
        /// 异步版：不阻塞调用线程。跨进程 ShowWindow 会同步等对方线程处理，
        /// 对方忙着建视图时能把我们的钩子线程卡住上百毫秒，期间就没法继续藏窗口了。
        /// </summary>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool erase);

        // ---- 窗口事件钩子：用来发现"别的程序新开了一个资源管理器窗口" ----

        public delegate void WinEventProc(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        public const uint EVENT_OBJECT_CREATE = 0x8000;
        public const uint EVENT_OBJECT_SHOW = 0x8002;
        /// <summary>前台窗口换了（"打开/保存"对话框跟随靠的就是这一条）。</summary>
        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        public const int OBJID_WINDOW = 0;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        public const uint WM_CLOSE = 0x0010;
        public const uint GA_ROOT = 2;

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // ---- 钩子线程用的消息循环 ----

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll")]
        public static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        /// <summary>PM_NOREMOVE：只建队列不取消息，用来在装钩子前确保线程有消息队列。</summary>
        public const uint PM_NOREMOVE = 0x0000;
        public const uint WM_USER = 0x0400;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PeekMessage(
            out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern UIntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);

        public const uint COINIT_APARTMENTTHREADED = 0x2;

        [DllImport("ole32.dll")]
        public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        public static extern void CoUninitialize();

        /// <summary>DwmSetWindowAttribute 的暗色边框属性（20 = Win10 2004+，19 = 1809）。</summary>
        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("ole32.dll")]
        public static extern void CoTaskMemFree(IntPtr ptr);

        // ---- 字体：让系统文件列表的字号跟着软件设置走 ----

        public const uint WM_SETFONT = 0x0030;
        public const int FW_NORMAL = 400;
        public const byte DEFAULT_CHARSET = 1;
        public const byte OUT_DEFAULT_PRECIS = 0;
        public const byte CLIP_DEFAULT_PRECIS = 0;
        public const byte CLEARTYPE_QUALITY = 5;
        public const byte DEFAULT_PITCH = 0;
        public const byte FF_DONTCARE = 0;

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFontIndirect(ref LogFont lf);

        /// <summary>
        /// 窗口所在显示器的 DPI。没这个导出（Win7）或调用失败时退回 96，
        /// 只是字号略小，不影响功能。
        /// </summary>
        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hwnd);

        /// <summary>
        /// 系统 DPI。不依赖窗口，后台线程也能调（导航树图标就是在后台线程取的）。
        /// </summary>
        [DllImport("user32.dll")]
        public static extern uint GetDpiForSystem();

        /// <summary>LOGPIXELSX = 88：每英寸像素数，用来在旧系统上推算 DPI。</summary>
        [DllImport("gdi32.dll")]
        public static extern int GetDeviceCaps(IntPtr hdc, int index);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        public static extern int SetBkColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        public static extern int SetTextColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateSolidBrush(int color);

        // FillRect 在 user32，不在 gdi32（写错会 EntryPointNotFoundException）
        [DllImport("user32.dll")]
        public static extern int FillRect(IntPtr hdc, ref NativeRect rc, IntPtr brush);

        [DllImport("ole32.dll")]
        public static extern int CoCreateInstance(
            [MarshalAs(UnmanagedType.LPStruct)] Guid rclsid,
            IntPtr pUnkOuter, uint dwClsContext,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppv);

        public const uint CLSCTX_INPROC_SERVER = 0x1;
        public const uint CLSCTX_ALL = 0x17;

        /// <summary>把 IShellItem 的显示名字符串取出来并释放原生内存。</summary>
        public static string GetNameFromIDList(IntPtr pidl, Sigdn sigdn)
        {
            if (pidl == IntPtr.Zero) return null;
            IntPtr ptr;
            if (SHGetNameFromIDList(pidl, sigdn, out ptr) != 0 || ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                CoTaskMemFree(ptr);
            }
        }
    }
}
